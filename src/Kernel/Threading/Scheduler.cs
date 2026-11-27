using System.Runtime;
using System.Runtime.CompilerServices;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Threading
{
    /// <summary>
    /// Preemptive round-robin scheduler (OS-Plan.md §3.8) over one run queue shared by all CPUs. Every CPU's timer
    /// tick preempts its running thread when another is ready; a halted CPU is woken by IPI when a thread becomes ready.
    /// </summary>
    /// <remarks>
    /// All state changes happen inside an <see cref="InterruptGuard"/> (interrupts off, kernel lock held), never allocate, and
    /// may run inside the timer interrupt. A thread interrupted by the timer keeps its full register and
    /// extended state in the interrupt frame on its own stack. Switching is a callee-saved register swap
    /// (osnet_switch_context), done from whichever context called <see cref="Schedule"/>.
    /// </remarks>
    internal static unsafe class Scheduler
    {
        /// <remarks>Large enough for RyuJIT, which any thread entering not-yet-compiled app code runs on.</remarks>
        public const ulong DefaultStackBytes = 256 * 1024;

        [RuntimeImport("osnet_switch_context"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void SwitchContext(ulong* saveRsp, ulong loadRsp);

        [RuntimeImport("osnet_thread_trampoline"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void ThreadTrampoline();

        [RuntimeImport("osnet_set_current_thread"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void SetCurrentThreadPointer(ThreadControlBlock* thread);

        private static WaitQueue s_ready;
        /// <summary>Sleeping threads ordered by wake tick.</summary>
        private static ThreadControlBlock* s_sleepers;
        /// <summary>Exited non-joinable threads whose stacks the idle thread frees.</summary>
        private static WaitQueue s_zombies;
        private static ThreadControlBlock* s_live;
        private static ulong s_nextId;
        private static ulong s_switches;

        /// <summary>The thread running on the calling CPU.</summary>
        public static ThreadControlBlock* Current => PerCpu.ReadCurrentThread();
        public static ulong ContextSwitches => s_switches;
        public static bool IsRunning => PerCpu.This->IdleThread != null;

        /// <summary>Adopts the running boot code as the first thread and creates the idle thread.</summary>
        public static void Initialize()
        {
            ThreadControlBlock* boot = AllocateBlock();
            boot->State = ThreadState.Running;
            boot->BorrowedStack = true;
            boot->ThreadPointer = ThreadLocalStorage.Create(out boot->TlsBlock);
            ThreadLocalStorage.Activate(boot->ThreadPointer);
            AddLive(boot);
            SetCurrentThreadPointer(boot);

            PerCpu.This->IdleThread = CreateCore(&IdleLoop, null, joinable: false, enqueue: false, ThreadRole.Idle);
            Interrupts.SetHandler(WakeVector, &OnWakeInterrupt);
        }

        /// <summary>
        /// A control block for an application processor's start stack, prepared on the bootstrap CPU (the AP cannot
        /// allocate before it has a thread). <see cref="AdoptApplicationProcessor"/> makes it the AP's idle thread.
        /// </summary>
        public static ThreadControlBlock* PrepareApplicationProcessorThread(ulong stackBottom, ulong stackTop)
        {
            ThreadControlBlock* thread = AllocateBlock();
            thread->State = ThreadState.Running;
            thread->Role = ThreadRole.Idle;
            thread->BorrowedStack = true;
            thread->StackBottom = stackBottom;
            thread->StackTop = stackTop;
            thread->ThreadPointer = ThreadLocalStorage.Create(out thread->TlsBlock);
            return thread;
        }

        /// <summary>
        /// On an application processor: the prepared thread becomes its current and idle thread, then the CPU idles,
        /// taking ready threads at its timer ticks. Never returns.
        /// </summary>
        public static void AdoptApplicationProcessor(ThreadControlBlock* thread)
        {
            ThreadLocalStorage.Activate(thread->ThreadPointer);
            SetCurrentThreadPointer(thread);
            PerCpu.This->IdleThread = thread;
            InterruptGuard guard = InterruptGuard.Enter();
            AddLive(thread);
            guard.Exit();
            IdleLoop(null);
        }

        /// <summary>Records the kernel stack the boot thread moved to (it started on the bootloader's).</summary>
        public static void AdoptBootStack(ulong bottom, ulong top)
        {
            Current->StackBottom = bottom;
            Current->StackTop = top;
        }

        /// <summary>Creates a ready thread running <paramref name="entry"/>(<paramref name="argument"/>).</summary>
        /// <param name="joinable">If true, exactly one <see cref="Join"/> must follow; it releases the thread.</param>
        public static ThreadControlBlock* Create(delegate*<void*, void> entry, void* argument, bool joinable,
            ulong stackBytes = DefaultStackBytes, ThreadRole role = ThreadRole.Nucleus) =>
            CreateCore(entry, argument, joinable, enqueue: true, role, stackBytes);

        private static ThreadControlBlock* CreateCore(delegate*<void*, void> entry, void* argument, bool joinable, bool enqueue,
            ThreadRole role, ulong stackBytes = DefaultStackBytes)
        {
            ThreadControlBlock* thread = AllocateBlock();
            thread->Role = role;
            thread->Entry = entry;
            thread->Argument = argument;
            thread->Joinable = joinable;
            thread->StackTop = KernelAddressSpace.AllocateStack(stackBytes, out thread->StackBottom);
            thread->ThreadPointer = ThreadLocalStorage.Create(out thread->TlsBlock);

            // Initial frame consumed by osnet_switch_context: r15, r14, r13, r12, rbx, rbp, then the return address.
            ulong* sp = (ulong*)thread->StackTop;
            *--sp = 0;                                                  // keeps the trampoline's stack 16-byte aligned
            *--sp = (ulong)(delegate*<void>)&ThreadTrampoline;
            *--sp = 0;                                                  // rbp
            *--sp = 0;                                                  // rbx
            *--sp = (ulong)thread;                                      // r12: the trampoline's argument
            *--sp = 0;                                                  // r13
            *--sp = 0;                                                  // r14
            *--sp = 0;                                                  // r15
            thread->SavedRsp = (ulong)sp;
            thread->KernelLockDepth = 1;                                // released by ThreadMain

            InterruptGuard guard = InterruptGuard.Enter();
            AddLive(thread);
            if (enqueue)
            {
                thread->State = ThreadState.Ready;
                s_ready.Enqueue(thread);
            }
            guard.Exit();
            return thread;
        }

        /// <summary>Entry of every new thread (from osnet_thread_trampoline): interrupts off, the kernel lock held once.</summary>
        [RuntimeExport("osnet_thread_main")]
        private static void ThreadMain(ThreadControlBlock* thread)
        {
            KernelLock.Release();
            Cpu.EnableInterrupts();
            thread->Entry(thread->Argument);
            Exit();
        }

        public static void Yield()
        {
            InterruptGuard guard = InterruptGuard.Enter();
            if (!s_ready.IsEmpty)
            {
                Current->State = ThreadState.Ready;
                s_ready.Enqueue(Current);
                Schedule();
            }
            guard.Exit();
        }

        /// <summary>Blocks for at least <paramref name="milliseconds"/> (rounded up to timer ticks).</summary>
        public static void Sleep(ulong milliseconds)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            ThreadControlBlock* self = Current;
            self->WakeTick = WakeTickAfter(milliseconds);
            self->State = ThreadState.Sleeping;
            InsertSleeper(self);
            BeginWait(self, WaitKind.Sleep);
            Schedule();
            EndWait(self);
            guard.Exit();
        }

        /// <summary>
        /// The first tick at which at least <paramref name="milliseconds"/> have passed: the current tick is already
        /// partly over, so it does not count.
        /// </summary>
        private static ulong WakeTickAfter(ulong milliseconds) => Timer.Ticks + 1 + (milliseconds * Timer.Hz + 999) / 1000;

        /// <summary>Waits until <paramref name="thread"/> exits, then releases it. Valid once per joinable thread.</summary>
        public static void Join(ThreadControlBlock* thread)
        {
            if (!thread->Joinable)
                Panic.Halt("Join on a thread created as not joinable");
            InterruptGuard guard = InterruptGuard.Enter();
            while (thread->State != ThreadState.Exited)
                Block(&thread->Joiners, WaitKind.UserBlock);
            Release(thread);
            guard.Exit();
        }

        /// <summary>Ends the current thread. Its stack is freed later by the idle thread or the joiner.</summary>
        public static void Exit()
        {
            InterruptGuard.Enter();
            ThreadControlBlock* self = Current;
            self->State = ThreadState.Exited;
            WakeAll(&self->Joiners);
            if (!self->Joinable)
                s_zombies.Enqueue(self);
            Schedule();
            Panic.Halt("an exited thread was scheduled");
        }

        /// <summary>Puts the current thread on <paramref name="queue"/> and runs another. Requires an InterruptGuard.</summary>
        /// <param name="lastInFirstOut">Queue the thread first instead of last.</param>
        public static void Block(WaitQueue* queue, WaitKind kind, bool lastInFirstOut = false)
        {
            ThreadControlBlock* self = Current;
            self->State = ThreadState.Blocked;
            if (lastInFirstOut)
                queue->Push(self);
            else
                queue->Enqueue(self);
            BeginWait(self, kind);
            Schedule();
            EndWait(self);
        }

        /// <summary>
        /// Like <see cref="Block"/>, but gives up after <paramref name="milliseconds"/>. Requires an InterruptGuard.
        /// </summary>
        /// <returns>True if woken through the queue, false on timeout.</returns>
        public static bool BlockWithTimeout(WaitQueue* queue, ulong milliseconds, WaitKind kind, bool lastInFirstOut = false)
        {
            ThreadControlBlock* self = Current;
            self->State = ThreadState.Blocked;
            self->TimedOut = false;
            self->WaitingOn = queue;
            if (lastInFirstOut)
                queue->Push(self);
            else
                queue->Enqueue(self);
            self->WakeTick = WakeTickAfter(milliseconds);
            InsertSleeper(self);
            BeginWait(self, kind);
            Schedule();
            EndWait(self);
            return !self->TimedOut;
        }

        /// <summary>
        /// Records why the current thread is about to wait; a user-level wait takes the kind the thread announced for it.
        /// A pool worker blocked other than idle is counted for compensation (<see cref="PoolScheduling"/>).
        /// </summary>
        private static void BeginWait(ThreadControlBlock* self, WaitKind kind)
        {
            if (kind == WaitKind.UserBlock && self->ExpectedWait != WaitKind.None)
                kind = self->ExpectedWait;
            self->ExpectedWait = WaitKind.None;
            self->WaitKind = kind;
            if (self->Role == ThreadRole.PoolWorker && kind != WaitKind.IdlePark)
                PoolScheduling.OnWorkerBlocked(self);
        }

        private static void EndWait(ThreadControlBlock* self)
        {
            self->WaitKind = WaitKind.None;
            if (self->CountedBlocked)
                PoolScheduling.OnWorkerUnblocked(self);
        }

        /// <summary>Makes every thread on <paramref name="queue"/> ready. Requires an InterruptGuard.</summary>
        public static void WakeAll(WaitQueue* queue)
        {
            ThreadControlBlock* thread;
            while ((thread = queue->Dequeue()) != null)
                MakeReady(thread);
        }

        /// <summary>Makes the first thread on <paramref name="queue"/> ready; false if none waited. Requires an InterruptGuard.</summary>
        public static bool WakeOne(WaitQueue* queue)
        {
            ThreadControlBlock* thread = queue->Dequeue();
            if (thread == null)
                return false;
            MakeReady(thread);
            return true;
        }

        /// <summary>Timer interrupt hook: wakes due sleepers and preempts the running thread. Interrupts are disabled.</summary>
        public static void OnTimerTick()
        {
            if (!IsRunning)
                return;
            ulong now = Timer.Ticks;
            while (PerCpu.This->Index == 0 && s_sleepers != null && s_sleepers->WakeTick <= now)
            {
                ThreadControlBlock* thread = s_sleepers;
                s_sleepers = thread->NextSleeper;
                thread->NextSleeper = null;
                thread->Sleeping = false;
                if (thread->WaitingOn != null)
                {
                    thread->WaitingOn->Remove(thread);
                    thread->WaitingOn = null;
                    thread->TimedOut = true;
                }
                MakeReady(thread);
            }

            if (s_ready.IsEmpty)
                return;
            if (Current != PerCpu.This->IdleThread)
            {
                Current->State = ThreadState.Ready;
                s_ready.Enqueue(Current);
            }
            Schedule();
        }

        /// <summary>Visits every live thread (GC stack roots).</summary>
        public static void ForEachThread(delegate*<ThreadControlBlock*, void> visit)
        {
            for (ThreadControlBlock* thread = s_live; thread != null; thread = thread->NextLive)
                visit(thread);
        }

        /// <summary>Switches to the next ready thread, or idle. The caller has set the current thread's state and queued it as needed.</summary>
        private static void Schedule()
        {
            PerCpu* cpu = PerCpu.This;
            ThreadControlBlock* previous = cpu->CurrentThread;
            ThreadControlBlock* next = s_ready.Dequeue();
            if (next == null)
                next = cpu->IdleThread;
            if (next == previous)
            {
                previous->State = ThreadState.Running;
                return;
            }
            if (previous == cpu->IdleThread)
                EndHalt(cpu);

            previous->InterruptNesting = cpu->InterruptNesting;
            previous->KernelLockDepth = cpu->KernelLockDepth;
            next->State = ThreadState.Running;
            SetCurrentThreadPointer(next);
            cpu->InterruptNesting = next->InterruptNesting;
            cpu->KernelLockDepth = next->KernelLockDepth;
            ThreadLocalStorage.Activate(next->ThreadPointer);
            s_switches++;
            SwitchContext(&previous->SavedRsp, next->SavedRsp);
        }

        private static void MakeReady(ThreadControlBlock* thread)
        {
            if (thread->Sleeping)
                RemoveSleeper(thread);                  // timed waiter woken through its queue
            thread->WaitingOn = null;
            thread->State = ThreadState.Ready;
            s_ready.Enqueue(thread);
            if (System.Threading.Volatile.Read(ref s_idleCpus) != 0 && Smp.OnlineCount > 1)
                LocalApic.SendToOthers(WakeVector);     // a halted CPU takes it now rather than at its next tick
        }

        /// <summary>IPI that wakes halted CPUs when a thread becomes ready.</summary>
        public const byte WakeVector = 0xF2;

        private static int s_idleCpus;
        private static long s_idleNanoseconds;

        /// <summary>Time all CPUs together have spent halted with nothing to run, in nanoseconds.</summary>
        public static ulong IdleNanoseconds => (ulong)System.Threading.Volatile.Read(ref s_idleNanoseconds);

        private static void OnWakeInterrupt(InterruptFrame* frame) => LocalApic.EndOfInterrupt();

        private static void RemoveSleeper(ThreadControlBlock* thread)
        {
            fixed (ThreadControlBlock** head = &s_sleepers)
            {
                ThreadControlBlock** link = head;
                while (*link != null && *link != thread)
                    link = &(*link)->NextSleeper;
                if (*link == thread)
                    *link = thread->NextSleeper;
            }
            thread->NextSleeper = null;
            thread->Sleeping = false;
        }

        private static void InsertSleeper(ThreadControlBlock* thread)
        {
            fixed (ThreadControlBlock** head = &s_sleepers)
            {
                ThreadControlBlock** link = head;
                while (*link != null && (*link)->WakeTick <= thread->WakeTick)
                    link = &(*link)->NextSleeper;
                thread->NextSleeper = *link;
                *link = thread;
            }
            thread->Sleeping = true;
        }

        /// <summary>Runs ready threads when there are any; otherwise halts until an interrupt (a tick or a wake IPI).</summary>
        private static void IdleLoop(void* argument)
        {
            while (true)
            {
                InterruptGuard guard = InterruptGuard.Enter();
                EndHalt(PerCpu.This);
                ThreadControlBlock* zombie;
                while ((zombie = s_zombies.Dequeue()) != null)
                    Release(zombie);
                if (!s_ready.IsEmpty)
                {
                    Schedule();                         // the idle thread is never queued; it resumes here later
                    guard.Exit();
                    continue;
                }
                // Counted idle before the lock is released, so any later MakeReady sends the wake IPI. Interrupts
                // stay off until sti, whose shadow holds that IPI until hlt. The guard ends here: lock released, interrupts on.
                PerCpu.This->HaltedSince = Tsc.NanosecondsSinceBoot;
                System.Threading.Interlocked.Increment(ref s_idleCpus);
                KernelLock.Release();
                Cpu.EnableInterruptsAndHalt();
            }
        }

        /// <summary>
        /// Ends the CPU's halted time, if any: after the halt returns, or when a wake-up switches away from the idle
        /// thread inside the interrupt that ended it. Interrupts are disabled.
        /// </summary>
        private static void EndHalt(PerCpu* cpu)
        {
            if (cpu->HaltedSince == 0)
                return;
            System.Threading.Interlocked.Add(ref s_idleNanoseconds, (long)(Tsc.NanosecondsSinceBoot - cpu->HaltedSince));
            cpu->HaltedSince = 0;
            System.Threading.Interlocked.Decrement(ref s_idleCpus);
        }

        /// <summary>Frees an exited thread's stack and control block. Requires an InterruptGuard; never the current thread.</summary>
        private static void Release(ThreadControlBlock* thread)
        {
            RemoveLive(thread);
            if (!thread->BorrowedStack)
                KernelAddressSpace.FreeStack(thread->StackBottom, thread->StackTop);
            ThreadLocalStorage.Free(thread->TlsBlock);
            PhysicalMemory.FreeFrame(PhysicalMemory.FromVirtual((ulong)thread));
        }

        private static ThreadControlBlock* AllocateBlock()
        {
            var thread = (ThreadControlBlock*)PhysicalMemory.ToVirtual(PhysicalMemory.AllocateZeroedFrame());
            thread->Id = System.Threading.Interlocked.Increment(ref s_nextId);
            return thread;
        }

        private static void AddLive(ThreadControlBlock* thread)
        {
            thread->NextLive = s_live;
            s_live = thread;
        }

        private static void RemoveLive(ThreadControlBlock* thread)
        {
            fixed (ThreadControlBlock** head = &s_live)
            {
                ThreadControlBlock** link = head;
                while (*link != null && *link != thread)
                    link = &(*link)->NextLive;
                if (*link == thread)
                    *link = thread->NextLive;
            }
        }
    }
}
