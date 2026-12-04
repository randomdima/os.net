using System.Runtime;
using System.Runtime.CompilerServices;
using System.Threading;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Threading
{
    /// <summary>
    /// Preemptive scheduler with a run queue per CPU (OS-Plan.md §3.8, Scheduling-Plan.md S5). A thread made ready goes
    /// to its last CPU if that one idles, else to any idle CPU, which a wake IPI starts at once, else back to its last CPU;
    /// a CPU with nothing to run steals before it halts. Woken threads run before preempted ones and keep what was left
    /// of their waker's time slice. Each CPU's one-shot timer fires at the end of the running thread's slice or at the
    /// earliest timeout it holds, whichever comes first; an idle CPU wakes only for its timeouts.
    /// </summary>
    /// <remarks>
    /// <para>Locks (<see cref="SpinLock"/>): a CPU's run-queue lock guards its queues and is held across a switch: the
    /// thread switched to releases it (<see cref="FinishSwitch"/>), so no other CPU takes a thread from a queue before its
    /// context is saved. A wait queue is guarded by its owner's lock, which <see cref="Block"/> drops only once the thread
    /// is queued; a CPU's timer lock guards the timed waits that started on it. A waiter is woken once: the wake and its
    /// timeout race for <see cref="ThreadControlBlock.WaitState"/>, and the loser leaves it alone.</para>
    /// <para>None of this allocates, and it may run in interrupt handlers, which take no other kernel lock (Tech-Debt R13).
    /// A thread interrupted by the timer keeps its full register and extended state in the interrupt frame on its own
    /// stack; a switch is a callee-saved register swap (osnet_switch_context).</para>
    /// </remarks>
    internal static unsafe partial class Scheduler
    {
        /// <remarks>Large enough for RyuJIT, which any thread entering not-yet-compiled app code runs on.</remarks>
        public const ulong DefaultStackBytes = 256 * 1024;

        public const int MaxCpus = 64;
        public const ulong QuantumNanoseconds = 10_000_000;
        /// <summary>The least a woken thread gets of its waker's slice.</summary>
        private const ulong MinimumSliceNanoseconds = 1_000_000;

        private const int Waiting = 1;
        private const int Claimed = 2;

        [RuntimeImport("osnet_switch_context"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void SwitchContext(ulong* saveRsp, ulong loadRsp);

        [RuntimeImport("osnet_thread_trampoline"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void ThreadTrampoline();

        [RuntimeImport("osnet_set_current_thread"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void SetCurrentThreadPointer(ThreadControlBlock* thread);

        [RuntimeImport("osnet_save_flags_and_disable_interrupts"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern ulong SaveFlagsAndDisable();

        [RuntimeImport("osnet_restore_flags"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void RestoreFlags(ulong flags);

        private struct CpuTable { public fixed ulong Blocks[MaxCpus]; }

#pragma warning disable CS0169, CS0649 // accessed through `fixed`
        private static CpuTable s_cpus;
        private static SpinLock s_threadsLock;
        private static SpinLock s_zombiesLock;
#pragma warning restore CS0169, CS0649
        private static int s_cpuCount;
        /// <summary>CPUs halted in their idle loop, one bit per CPU index.</summary>
        private static long s_idleMask;
        private static WaitQueue s_zombies;
        private static ThreadControlBlock* s_live;
        private static ulong s_nextId;
        private static long s_idleNanoseconds;

        /// <summary>The thread running on the calling CPU.</summary>
        public static ThreadControlBlock* Current => PerCpu.ReadCurrentThread();
        public static bool IsRunning => PerCpu.This->IdleThread != null;

        public static ulong ContextSwitches
        {
            get
            {
                ulong total = 0;
                for (int i = 0; i < Volatile.Read(ref s_cpuCount); i++)
                    total += Volatile.Read(ref Cpu(i)->Switches);
                return total;
            }
        }

        /// <summary>Wake IPIs sent to halted CPUs, on every CPU.</summary>
        public static ulong WakeIpis
        {
            get
            {
                ulong total = 0;
                for (int i = 0; i < Volatile.Read(ref s_cpuCount); i++)
                    total += Volatile.Read(ref Cpu(i)->WakeIpisSent);
                return total;
            }
        }

        /// <summary>Time all CPUs together have spent halted with nothing to run, in nanoseconds, halts in progress included.</summary>
        public static ulong IdleNanoseconds
        {
            get
            {
                ulong now = Tsc.NanosecondsSinceBoot;
                ulong idle = (ulong)Volatile.Read(ref s_idleNanoseconds);
                for (int i = 0; i < Volatile.Read(ref s_cpuCount); i++)
                {
                    ulong since = Volatile.Read(ref Cpu(i)->HaltedSince);
                    if (since != 0 && since < now)
                        idle += now - since;
                }
                return idle;
            }
        }

        /// <summary>IPI that starts a halted CPU when a thread is queued for it.</summary>
        public const byte WakeVector = 0xF2;

        /// <summary>Adopts the running boot code as the first thread and creates the idle thread.</summary>
        public static void Initialize()
        {
            RegisterCpu(PerCpu.This);
            ThreadControlBlock* boot = AllocateBlock();
            boot->State = ThreadState.Running;
            boot->OnCpu = 1;
            boot->BorrowedStack = true;
            boot->ThreadPointer = ThreadLocalStorage.Create(out boot->TlsBlock);
            ThreadLocalStorage.Activate(boot->ThreadPointer);
            AddLive(boot);
            SetCurrentThreadPointer(boot);

            ThreadControlBlock* idle = CreateCore(&IdleLoop, null, joinable: false, ThreadRole.Idle, DefaultStackBytes, commitStack: true);
            PerCpu.This->IdleThread = idle;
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
            thread->OnCpu = 1;
            thread->BorrowedStack = true;
            thread->StackBottom = stackBottom;
            thread->StackTop = stackTop;
            thread->ThreadPointer = ThreadLocalStorage.Create(out thread->TlsBlock);
            return thread;
        }

        /// <summary>
        /// On an application processor, interrupts off: the prepared thread becomes its current and idle thread, then the
        /// CPU idles, taking threads queued for it or stolen from others. Never returns.
        /// </summary>
        public static void AdoptApplicationProcessor(ThreadControlBlock* thread)
        {
            ThreadLocalStorage.Activate(thread->ThreadPointer);
            SetCurrentThreadPointer(thread);
            PerCpu* cpu = PerCpu.This;
            thread->Cpu = cpu->Index;
            cpu->IdleThread = thread;
            AddLive(thread);
            RegisterCpu(cpu);
            IdleLoop(null);
        }

        private static void RegisterCpu(PerCpu* cpu)
        {
            cpu->TimerDeadline = ulong.MaxValue;
            fixed (ulong* blocks = s_cpus.Blocks)
                blocks[cpu->Index] = (ulong)cpu;
            int count;
            do
                count = Volatile.Read(ref s_cpuCount);
            while (count <= cpu->Index && Interlocked.CompareExchange(ref s_cpuCount, cpu->Index + 1, count) != count);
        }

        /// <summary>CPUs that registered with the scheduler (indices 0 to <see cref="CpuCount"/> - 1).</summary>
        public static int CpuCount => Volatile.Read(ref s_cpuCount);

        /// <summary>CPU <paramref name="index"/>'s block; null for one not registered yet.</summary>
        public static PerCpu* CpuAt(int index) => Cpu(index);

        private static PerCpu* Cpu(int index)
        {
            fixed (ulong* blocks = s_cpus.Blocks)
                return (PerCpu*)blocks[index];
        }

        /// <summary>Records the kernel stack the boot thread moved to (it started on the bootloader's).</summary>
        public static void AdoptBootStack(ulong bottom, ulong top)
        {
            Current->StackBottom = bottom;
            Current->StackTop = top;
        }

        /// <summary>Creates a ready thread running <paramref name="entry"/>(<paramref name="argument"/>).</summary>
        /// <param name="joinable">If true, exactly one <see cref="Join"/> must follow; it releases the thread.</param>
        /// <param name="universe">The type universe the thread runs code of (<see cref="ThreadControlBlock.UniverseId"/>).</param>
        /// <param name="pool">That universe's thread pool; null for the trusted one.</param>
        /// <param name="owner">What the thread's time and allocations are charged to (<see cref="ThreadControlBlock.Owner"/>).</param>
        public static ThreadControlBlock* Create(delegate*<void*, void> entry, void* argument, bool joinable,
            ulong stackBytes = DefaultStackBytes, ThreadRole role = ThreadRole.Nucleus, int universe = 0, PoolDomain* pool = null, int owner = 0)
        {
            ThreadControlBlock* thread = CreateCore(entry, argument, joinable, role, stackBytes);
            thread->UniverseId = universe;
            thread->Pool = pool;
            thread->Owner = owner;
            ulong flags = SaveFlagsAndDisable();
            thread->Cpu = PerCpu.This->Index;
            MakeReady(thread, woken: false);
            RestoreFlags(flags);
            return thread;
        }

        private static ThreadControlBlock* CreateCore(delegate*<void*, void> entry, void* argument, bool joinable,
            ThreadRole role, ulong stackBytes, bool commitStack = false)
        {
            ThreadControlBlock* thread = AllocateBlock();
            thread->Role = role;
            thread->Entry = entry;
            thread->Argument = argument;
            thread->Joinable = joinable;
            thread->StackTop = KernelAddressSpace.AllocateStack(stackBytes, out thread->StackBottom, commitStack);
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
            AddLive(thread);
            return thread;
        }

        /// <summary>Entry of every new thread (from osnet_thread_trampoline): interrupts off, the CPU's run-queue lock held.</summary>
        [RuntimeExport("osnet_thread_main")]
        private static void ThreadMain(ThreadControlBlock* thread)
        {
            FinishSwitch();
            Arch.X64.Cpu.EnableInterrupts();
            thread->Entry(thread->Argument);
            Exit();
        }

        /// <summary>Lets the threads waiting on this CPU run first, if there are any.</summary>
        public static void Yield()
        {
            ulong flags = SaveFlagsAndDisable();
            PerCpu* cpu = PerCpu.This;
            if (Volatile.Read(ref cpu->Queued) != 0)
            {
                cpu->RunLock.AcquireWithInterruptsOff();
                ThreadControlBlock* self = cpu->CurrentThread;
                if (cpu->Queued != 0 && self != cpu->IdleThread)
                {
                    self->State = ThreadState.Ready;
                    cpu->Ready.Enqueue(self);
                    cpu->Queued++;
                }
                Schedule(cpu);
            }
            RestoreFlags(flags);
        }

        /// <summary>Blocks for at least <paramref name="milliseconds"/>.</summary>
        public static void Sleep(ulong milliseconds)
        {
            ulong flags = SaveFlagsAndDisable();
            PerCpu* cpu = PerCpu.This;
            ThreadControlBlock* self = cpu->CurrentThread;
            self->State = ThreadState.Sleeping;
            self->WaitingOn = null;
            self->WaitState = Waiting;
            AddSleeper(cpu, self, DeadlineAfter(milliseconds));
            BeginWait(self, WaitKind.Sleep);
            cpu->RunLock.AcquireWithInterruptsOff();
            Schedule(cpu);
            EndWait(self);
            RestoreFlags(flags);
        }

        private static ulong DeadlineAfter(ulong milliseconds)
            => milliseconds >= ulong.MaxValue / 1_000_000 ? ulong.MaxValue : Tsc.NanosecondsSinceBoot + milliseconds * 1_000_000;

        /// <summary>Waits until <paramref name="thread"/> exits, then releases it. Valid once per joinable thread.</summary>
        public static void Join(ThreadControlBlock* thread)
        {
            if (!thread->Joinable)
                Panic.Halt("Join on a thread created as not joinable");
            ulong flags = thread->JoinLock.Acquire();
            while (thread->State != ThreadState.Exited)
                Block(&thread->Joiners, &thread->JoinLock, WaitKind.UserBlock);
            thread->JoinLock.Release(flags);
            while (Volatile.Read(ref thread->OnCpu) != 0)
                Arch.X64.Cpu.Pause();
            Release(thread);
        }

        /// <summary>Ends the current thread. Its stack is freed later by an idle thread or the joiner.</summary>
        public static void Exit()
        {
            SaveFlagsAndDisable();
            ThreadControlBlock* self = Current;
            Exited(self);
            Runtime.GcEnvironment.RetireAllocContext(self);
            self->JoinLock.AcquireWithInterruptsOff();
            self->State = ThreadState.Exited;
            WakeAll(&self->Joiners);
            self->JoinLock.ReleaseKeepingInterruptsOff();
            PerCpu* cpu = PerCpu.This;
            cpu->RunLock.AcquireWithInterruptsOff();
            Schedule(cpu);
            Panic.Halt("an exited thread was scheduled");
        }

        /// <summary>
        /// Puts the current thread on <paramref name="queue"/>, which <paramref name="held"/> guards and the caller holds, and
        /// runs another thread until a wake. The lock is dropped while the thread waits and held again when it returns.
        /// </summary>
        /// <param name="lastInFirstOut">Queue the thread first instead of last.</param>
        public static void Block(WaitQueue* queue, SpinLock* held, WaitKind kind, bool lastInFirstOut = false)
            => Wait(queue, held, ulong.MaxValue, kind, lastInFirstOut);

        /// <summary>Like <see cref="Block"/>, but gives up after <paramref name="milliseconds"/>.</summary>
        /// <returns>True if woken through the queue, false on timeout.</returns>
        public static bool BlockWithTimeout(WaitQueue* queue, SpinLock* held, ulong milliseconds, WaitKind kind, bool lastInFirstOut = false)
            => Wait(queue, held, DeadlineAfter(milliseconds), kind, lastInFirstOut);

        private static bool Wait(WaitQueue* queue, SpinLock* held, ulong deadline, WaitKind kind, bool lastInFirstOut)
        {
            PerCpu* cpu = PerCpu.This;
            ThreadControlBlock* self = cpu->CurrentThread;
            self->State = ThreadState.Blocked;
            self->TimedOut = false;
            self->WaitState = Waiting;
            self->WaitLock = held;
            self->WaitingOn = queue;
            if (lastInFirstOut)
                queue->Push(self);
            else
                queue->Enqueue(self);
            if (deadline != ulong.MaxValue)
                AddSleeper(cpu, self, deadline);
            BeginWait(self, kind);
            held->ReleaseKeepingInterruptsOff();
            cpu->RunLock.AcquireWithInterruptsOff();
            Schedule(cpu);
            EndWait(self);
            held->AcquireWithInterruptsOff();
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
            if (self->Role == ThreadRole.PoolWorker && kind != WaitKind.IdlePark && self->EngineDepth == 0)
                PoolScheduling.OnWorkerBlocked(self);
        }

        private static void EndWait(ThreadControlBlock* self)
        {
            self->WaitKind = WaitKind.None;
            self->WaitState = 0;
            if (self->CountedBlocked)
                PoolScheduling.OnWorkerUnblocked(self);
        }

        /// <summary>Makes every thread on <paramref name="queue"/> ready. The caller holds the queue's lock.</summary>
        public static void WakeAll(WaitQueue* queue)
        {
            while (WakeOne(queue))
            {
            }
        }

        /// <summary>Makes the first thread on <paramref name="queue"/> ready; false if none waited. The caller holds the queue's lock.</summary>
        public static bool WakeOne(WaitQueue* queue)
        {
            ThreadControlBlock* thread;
            while ((thread = queue->Dequeue()) != null)
            {
                if (TryWake(thread))
                    return true;
            }
            return false;
        }

        /// <summary>Wakes <paramref name="thread"/>, which the caller took off a wait queue it holds the lock of; false if its timeout won.</summary>
        public static bool TryWake(ThreadControlBlock* thread)
        {
            thread->WaitingOn = null;
            if (Interlocked.CompareExchange(ref thread->WaitState, Claimed, Waiting) != Waiting)
                return false;
            CancelSleep(thread);
            MakeReady(thread, woken: true);
            return true;
        }

        /// <summary>A timed wait ran out and the timer claimed it (no lock held): the thread leaves its queue and runs.</summary>
        private static void TimeOut(ThreadControlBlock* thread)
        {
            WaitQueue* queue = thread->WaitingOn;
            if (queue != null)
            {
                SpinLock* held = thread->WaitLock;
                held->AcquireWithInterruptsOff();
                queue->Remove(thread);
                thread->WaitingOn = null;
                held->ReleaseKeepingInterruptsOff();
            }
            thread->TimedOut = true;
            MakeReady(thread, woken: true);
        }

        /// <summary>
        /// Queues <paramref name="thread"/> to run (interrupts off). It goes to its last CPU if that one idles, else to an
        /// idle CPU, else to its last CPU; a halted CPU gets a wake IPI.
        /// </summary>
        private static void MakeReady(ThreadControlBlock* thread, bool woken)
        {
            while (Volatile.Read(ref thread->OnCpu) != 0)
                Arch.X64.Cpu.Pause();           // its CPU is still switching away from it

            PerCpu* self = PerCpu.This;
            thread->InheritedSlice = 0;
            if (woken && self->InterruptNesting == 0 && self->CurrentThread != self->IdleThread)
            {
                ulong now = Tsc.NanosecondsSinceBoot;
                ulong left = self->SliceEnd > now ? self->SliceEnd - now : 0;
                thread->InheritedSlice = left < MinimumSliceNanoseconds ? MinimumSliceNanoseconds : left;
            }

            PerCpu* target = SelectCpu(thread->Cpu);
            target->RunLock.AcquireWithInterruptsOff();
            thread->State = ThreadState.Ready;
            if (woken)
                target->Woken.Enqueue(thread);
            else
                target->Ready.Enqueue(thread);
            target->Queued++;
            if (target == self && self->InterruptNesting != 0 && self->CurrentThread != self->IdleThread)
                self->NeedsReschedule = true;   // an interrupt woke it here: run it when the handler returns
            target->RunLock.ReleaseKeepingInterruptsOff();
            if (target != self)
                Kick(target);
        }

        private static PerCpu* SelectCpu(int last)
        {
            long idle = Volatile.Read(ref s_idleMask);
            if (idle == 0 || (idle & (1L << last)) != 0)
                return Cpu(last);
            // The idle CPU nearest after the last one, so wakes spread rather than pile onto CPU 0.
            ulong rotated = System.Numerics.BitOperations.RotateRight((ulong)idle, last);
            return Cpu((last + System.Numerics.BitOperations.TrailingZeroCount(rotated)) % MaxCpus);
        }

        private static int s_nextInterruptTarget;

        /// <summary>The local APIC ID of the next CPU in turn, for spreading device interrupts (Tech-Debt R26).</summary>
        public static int NextInterruptTarget()
        {
            int count = Volatile.Read(ref s_cpuCount);
            PerCpu* cpu = Cpu((int)((uint)(Interlocked.Increment(ref s_nextInterruptTarget) - 1) % (uint)count));
            return cpu != null ? cpu->ApicId : (int)LocalApic.Id;
        }

        /// <summary>Whether CPU <paramref name="index"/> is halted with nothing to run.</summary>
        public static bool IsIdle(int index) => (Volatile.Read(ref s_idleMask) & (1L << index)) != 0;

        /// <summary>
        /// Starts <paramref name="cpu"/> if it halted: it set its idle bit before its last look at its queue, and clears its
        /// polling flag before the look that precedes its halt.
        /// </summary>
        private static void Kick(PerCpu* cpu)
        {
            Interlocked.MemoryBarrier();
            if ((Volatile.Read(ref s_idleMask) & (1L << cpu->Index)) != 0 && Volatile.Read(ref cpu->Polling) == 0)
            {
                PerCpu.This->WakeIpisSent++;
                LocalApic.SendTo(cpu->ApicId, WakeVector);
            }
        }

        /// <summary>
        /// Switches to the next thread queued on <paramref name="cpu"/>, woken ones first, or to its idle thread. Interrupts
        /// off, the CPU's run-queue lock held; the caller has set the current thread's state and queued it if it stays
        /// runnable. Returns, lock released, once the current thread runs again.
        /// </summary>
        private static void Schedule(PerCpu* cpu)
        {
            ThreadControlBlock* previous = cpu->CurrentThread;
            if (cpu->KernelLockDepth != 0 || cpu->SpinLockDepth != 1)
                Panic.Halt("thread switch while holding a kernel lock");
            ThreadControlBlock* next = cpu->Woken.Dequeue();
            if (next == null)
                next = cpu->Ready.Dequeue();
            if (next != null)
                cpu->Queued--;
            else if (previous->State == ThreadState.Running)
                next = previous;
            else
                next = cpu->IdleThread;
            cpu->NeedsReschedule = false;
            if (next == previous)
            {
                previous->State = ThreadState.Running;
                cpu->RunLock.ReleaseKeepingInterruptsOff();
                ArmTimer(cpu);
                return;
            }
            if (previous == cpu->IdleThread)
                EndHalt(cpu);

            ulong now = Tsc.NanosecondsSinceBoot;
            previous->RunNanoseconds += now - previous->RunningSince;
            next->RunningSince = now;
            cpu->SliceEnd = now + (next->InheritedSlice != 0 ? next->InheritedSlice : QuantumNanoseconds);
            next->InheritedSlice = 0;
            next->State = ThreadState.Running;
            next->Cpu = cpu->Index;
            next->OnCpu = 1;
            previous->InterruptNesting = cpu->InterruptNesting;
            previous->HandlingVector = cpu->HandlingVector;
            cpu->PreviousThread = previous;
            SetCurrentThreadPointer(next);
            cpu->InterruptNesting = next->InterruptNesting;
            cpu->HandlingVector = next->HandlingVector;
            ThreadLocalStorage.Activate(next->ThreadPointer);
            cpu->Switches++;
            SwitchContext(&previous->SavedRsp, next->SavedRsp);
            FinishSwitch();
        }

        /// <summary>
        /// First thing on the thread switched to, interrupts off: the thread switched away from is saved, so other CPUs
        /// may run it now, and the run-queue lock the switch was made under is released.
        /// </summary>
        private static void FinishSwitch()
        {
            PerCpu* cpu = PerCpu.This;
            ThreadControlBlock* previous = cpu->PreviousThread;
            cpu->PreviousThread = null;
            bool reap = previous->State == ThreadState.Exited && !previous->Joinable;
            Volatile.Write(ref previous->OnCpu, 0);
            cpu->RunLock.ReleaseKeepingInterruptsOff();
            if (reap)
            {
                s_zombiesLock.AcquireWithInterruptsOff();
                s_zombies.Enqueue(previous);
                s_zombiesLock.ReleaseKeepingInterruptsOff();
            }
            ArmTimer(cpu);
        }

        /// <summary>
        /// The timer interrupt: ends this CPU's timed waits that are due and preempts the running thread once its slice is
        /// over and another waits here. Interrupts are disabled.
        /// </summary>
        public static void OnTimer()
        {
            PerCpu* cpu = PerCpu.This;
            if (cpu->IdleThread == null)
                return;
            cpu->TimerDeadline = ulong.MaxValue;
            ulong now = Tsc.NanosecondsSinceBoot;

            cpu->TimerLock.AcquireWithInterruptsOff();
            ThreadControlBlock* due = null;
            while (cpu->Sleepers != null && cpu->Sleepers->Deadline <= now)
            {
                ThreadControlBlock* thread = cpu->Sleepers;
                UnlinkSleeper(cpu, thread);
                // Claimed under the lock (Tech-Debt T13, T20): a wake that won instead may run the thread at once on another
                // CPU, whose next timed wait relinks NextSleeper, which chains the due threads here.
                if (Interlocked.CompareExchange(ref thread->WaitState, Claimed, Waiting) != Waiting)
                    continue;
                thread->NextSleeper = due;
                due = thread;
            }
            cpu->TimerLock.ReleaseKeepingInterruptsOff();
            while (due != null)
            {
                ThreadControlBlock* thread = due;
                due = thread->NextSleeper;
                thread->NextSleeper = null;
                TimeOut(thread);
            }

            if (cpu->CurrentThread != cpu->IdleThread && now >= cpu->SliceEnd)
                Preempt(cpu, toFront: false);
            else
                ArmTimer(cpu);
        }

        /// <summary>From the interrupt dispatcher, back at thread level: a handler woke a thread on this CPU.</summary>
        public static void RescheduleIfNeeded()
        {
            PerCpu* cpu = PerCpu.This;
            if (cpu->NeedsReschedule)
                Preempt(cpu, toFront: true);
        }

        /// <summary>Requeues the running thread behind the woken ones if anything waits here; else it gets a new slice.</summary>
        /// <param name="toFront">Before the other preempted threads: it was cut short, not done with its slice.</param>
        private static void Preempt(PerCpu* cpu, bool toFront)
        {
            cpu->RunLock.AcquireWithInterruptsOff();
            cpu->NeedsReschedule = false;
            ThreadControlBlock* current = cpu->CurrentThread;
            if (cpu->Queued == 0 || current == cpu->IdleThread)
            {
                if (!toFront)
                    cpu->SliceEnd = Tsc.NanosecondsSinceBoot + QuantumNanoseconds;
                cpu->RunLock.ReleaseKeepingInterruptsOff();
                ArmTimer(cpu);
                return;
            }
            current->State = ThreadState.Ready;
            if (toFront)
                cpu->Ready.Push(current);
            else
                cpu->Ready.Enqueue(current);
            cpu->Queued++;
            Schedule(cpu);
        }

        /// <summary>The boot thread runs without having been switched to: its first slice starts with the timer.</summary>
        public static void StartBootSlice()
        {
            ulong flags = SaveFlagsAndDisable();
            PerCpu* cpu = PerCpu.This;
            cpu->SliceEnd = Tsc.NanosecondsSinceBoot + QuantumNanoseconds;
            ArmTimer(cpu);
            RestoreFlags(flags);
        }

        /// <summary>Programs this CPU's one-shot timer: the slice end of a running thread, or its earliest timed wait.</summary>
        private static void ArmTimer(PerCpu* cpu)
        {
            ulong deadline = cpu->CurrentThread != cpu->IdleThread ? cpu->SliceEnd : ulong.MaxValue;
            cpu->TimerLock.AcquireWithInterruptsOff();
            if (cpu->Sleepers != null && cpu->Sleepers->Deadline < deadline)
                deadline = cpu->Sleepers->Deadline;
            cpu->TimerLock.ReleaseKeepingInterruptsOff();
            Time.Timer.Arm(cpu, deadline);
        }

        private static void AddSleeper(PerCpu* cpu, ThreadControlBlock* thread, ulong deadline)
        {
            thread->Deadline = deadline;
            cpu->TimerLock.AcquireWithInterruptsOff();
            ThreadControlBlock* after = null;
            ThreadControlBlock* before = cpu->Sleepers;
            while (before != null && before->Deadline <= deadline)
            {
                after = before;
                before = before->NextSleeper;
            }
            thread->PreviousSleeper = after;
            thread->NextSleeper = before;
            if (before != null)
                before->PreviousSleeper = thread;
            if (after != null)
                after->NextSleeper = thread;
            else
                cpu->Sleepers = thread;
            thread->SleeperCpu = cpu->Index;
            thread->Sleeping = true;
            cpu->TimerLock.ReleaseKeepingInterruptsOff();
        }

        private static void CancelSleep(ThreadControlBlock* thread)
        {
            if (!thread->Sleeping)
                return;
            PerCpu* cpu = Cpu(thread->SleeperCpu);
            cpu->TimerLock.AcquireWithInterruptsOff();
            if (thread->Sleeping)
                UnlinkSleeper(cpu, thread);
            cpu->TimerLock.ReleaseKeepingInterruptsOff();
        }

        private static void UnlinkSleeper(PerCpu* cpu, ThreadControlBlock* thread)
        {
            if (thread->PreviousSleeper != null)
                thread->PreviousSleeper->NextSleeper = thread->NextSleeper;
            else
                cpu->Sleepers = thread->NextSleeper;
            if (thread->NextSleeper != null)
                thread->NextSleeper->PreviousSleeper = thread->PreviousSleeper;
            thread->NextSleeper = null;
            thread->PreviousSleeper = null;
            thread->Sleeping = false;
        }

        /// <summary>
        /// Teardown of isolated universe <paramref name="universe"/>: marks each of its threads doomed and ends the wait of
        /// those waiting for that universe's code (<see cref="ThreadControlBlock.IsolatedWait"/>), as a timeout would; each
        /// then ends itself where its wait returns.
        /// </summary>
        /// <returns>How many of its threads have not exited.</returns>
        /// <remarks>
        /// A wait object's, a timer and a run-queue lock are taken under the thread list's, against the usual order: safe
        /// because nothing takes the thread list's lock while holding one of those. The list's lock keeps each block alive.
        /// </remarks>
        public static int InterruptUniverse(int universe)
        {
            int alive = 0;
            ulong flags = s_threadsLock.Acquire();
            for (ThreadControlBlock* thread = s_live; thread != null; thread = thread->NextLive)
            {
                if (thread->UniverseId != universe || thread->State == ThreadState.Exited)
                    continue;
                alive++;
                thread->Doomed = 1;
                if (Volatile.Read(ref thread->IsolatedWait) != 0 && Interlocked.CompareExchange(ref thread->WaitState, Claimed, Waiting) == Waiting)
                {
                    WaitQueue* queue = thread->WaitingOn;
                    if (queue != null)
                    {
                        SpinLock* held = thread->WaitLock;
                        held->AcquireWithInterruptsOff();
                        queue->Remove(thread);
                        thread->WaitingOn = null;
                        held->ReleaseKeepingInterruptsOff();
                    }
                    CancelSleep(thread);
                    thread->TimedOut = true;
                    MakeReady(thread, woken: true);
                }
            }
            s_threadsLock.Release(flags);
            return alive;
        }

        /// <summary>Visits every live thread (GC stack roots, diagnostics). The visitor must not take a kernel lock.</summary>
        public static void ForEachThread(delegate*<ThreadControlBlock*, void> visit)
        {
            ulong flags = s_threadsLock.Acquire();
            for (ThreadControlBlock* thread = s_live; thread != null; thread = thread->NextLive)
                visit(thread);
            s_threadsLock.Release(flags);
        }

        /// <summary>The thread list's head, for the NMI hang dump only (every other CPU is held in its NMI handler).</summary>
        internal static ThreadControlBlock* FirstLiveUnlocked => s_live;

        /// <summary>
        /// For the NMI hang dump, read without locks: each CPU's queues, timer and timed waits. Counts timed waits missing
        /// from their CPU's list (lost timeouts) and ones in it more than <paramref name="overdueNanoseconds"/> past due (a
        /// timer that does not fire).
        /// </summary>
        internal static void DumpUnlocked(ulong now, ulong overdueNanoseconds, out int missing, out int overdue)
        {
            const int MaxListed = 64;
            Log.Write("  scheduler: idle mask ");
            Log.WriteHex((ulong)Volatile.Read(ref s_idleMask));
            Log.Write(", ");
            Log.WriteDecimal(ContextSwitches);
            Log.WriteLine(" switches");
            for (int i = 0; i < CpuCount; i++)
            {
                PerCpu* cpu = Cpu(i);
                if (cpu == null)
                    continue;
                Log.Write("  cpu ");
                Log.WriteDecimal((ulong)i);
                Log.Write(": queued ");
                Log.WriteDecimal((ulong)cpu->Queued);
                WriteQueue(" woken", cpu->Woken.Head, MaxListed);
                WriteQueue(" ready", cpu->Ready.Head, MaxListed);
                Log.Write(cpu->NeedsReschedule ? ", reschedule pending" : "");
                Log.Write(", timer ");
                ThreadDump.WriteRelativeMilliseconds(cpu->TimerDeadline, now);
                Log.Write(", timed waits");
                int listed = 0;
                for (ThreadControlBlock* t = cpu->Sleepers; t != null && listed < MaxListed; t = t->NextSleeper, listed++)
                {
                    Log.Write(" ");
                    Log.WriteDecimal(t->Id);
                    Log.Write("(");
                    ThreadDump.WriteRelativeMilliseconds(t->Deadline, now);
                    Log.Write(")");
                }
                Log.WriteChar('\n');
            }

            missing = 0;
            overdue = 0;
            for (ThreadControlBlock* thread = s_live; thread != null; thread = thread->NextLive)
            {
                if (!thread->Sleeping || (uint)thread->SleeperCpu >= (uint)CpuCount)
                    continue;
                bool found = false;
                int steps = 0;
                for (ThreadControlBlock* t = Cpu(thread->SleeperCpu)->Sleepers; t != null && steps < 100_000 && !found; t = t->NextSleeper, steps++)
                    found = t == thread;
                if (!found)
                {
                    missing++;
                    Log.Write("  LOST: thread ");
                    Log.WriteDecimal(thread->Id);
                    Log.Write(" waits timed on cpu ");
                    Log.WriteDecimal((ulong)thread->SleeperCpu);
                    Log.WriteLine(" but is not in its list: its timeout will never fire");
                }
                else if (thread->Deadline + overdueNanoseconds < now)
                {
                    overdue++;
                    Log.Write("  OVERDUE: thread ");
                    Log.WriteDecimal(thread->Id);
                    Log.Write("'s timeout on cpu ");
                    Log.WriteDecimal((ulong)thread->SleeperCpu);
                    Log.Write(" was due ");
                    ThreadDump.WriteRelativeMilliseconds(thread->Deadline, now);
                    Log.WriteChar('\n');
                }
            }
        }

        private static void WriteQueue(string label, ThreadControlBlock* head, int max)
        {
            Log.Write(label);
            if (head == null)
                Log.Write(" none");
            for (int n = 0; head != null && n < max; head = head->Next, n++)
            {
                Log.Write(" ");
                Log.WriteDecimal(head->Id);
            }
        }

        private static void OnWakeInterrupt(InterruptFrame* frame) => LocalApic.EndOfInterrupt();

        /// <summary>Runs what is queued here or can be stolen; otherwise halts until an interrupt (a timeout or a wake IPI).</summary>
        private static void IdleLoop(void* argument)
        {
            while (true)
            {
                SaveFlagsAndDisable();
                PerCpu* cpu = PerCpu.This;
                EndHalt(cpu);
                ReleaseZombies();
                if (Volatile.Read(ref cpu->Queued) != 0 || Steal(cpu))
                {
                    cpu->RunLock.AcquireWithInterruptsOff();
                    Schedule(cpu);                      // the idle thread is never queued; it resumes here later
                    continue;
                }
                // Idle before the last look at the queue: a CPU that queues a thread here afterwards sees the bit and
                // sends the wake IPI, which sti's shadow holds until hlt.
                Interlocked.Or(ref s_idleMask, 1L << cpu->Index);
                if (Volatile.Read(ref cpu->Queued) != 0 || (s_idlePollTicks != 0 && Poll(cpu)))
                    continue;
                cpu->HaltedSince = Tsc.NanosecondsSinceBoot;
                ArmTimer(cpu);
                Arch.X64.Cpu.EnableInterruptsAndHalt();
            }
        }

        /// <summary>
        /// The idle poll under a hypervisor (OS-Plan D60): long enough to catch the next wake of a request's chain of
        /// threads, short against KVM's own halt polling.
        /// </summary>
        public const ulong DefaultIdlePollMicroseconds = 50;

        /// <summary>How long an idle CPU polls its queue before it halts, in TSC ticks (<c>sched.idlepoll</c>, microseconds).</summary>
        private static ulong s_idlePollTicks;

        /// <summary>Sets the idle poll (<see cref="Poll"/>); 0 halts at once.</summary>
        public static void SetIdlePoll(ulong microseconds) => s_idlePollTicks = microseconds * (Tsc.Frequency / 1_000_000);

        /// <summary>
        /// Polls this CPU's queue with interrupts on for <see cref="s_idlePollTicks"/> before the idle loop halts: a thread
        /// queued here meanwhile starts without a wake IPI and without leaving HLT, each a VM exit under a hypervisor.
        /// Interrupts off on entry and return.
        /// </summary>
        /// <returns>True if a thread was queued here.</returns>
        private static bool Poll(PerCpu* cpu)
        {
            Volatile.Write(ref cpu->Polling, 1);
            ArmTimer(cpu);
            ulong end = Tsc.Now + s_idlePollTicks;
            Arch.X64.Cpu.EnableInterrupts();
            while (Volatile.Read(ref cpu->Queued) == 0 && Tsc.Now < end)
                Arch.X64.Cpu.Pause();
            Arch.X64.Cpu.DisableInterrupts();
            Volatile.Write(ref cpu->Polling, 0);
            Interlocked.MemoryBarrier();             // against Kick: queue, fence, read the flag
            return Volatile.Read(ref cpu->Queued) != 0;
        }

        /// <summary>Takes one thread waiting on a busier CPU's queue, longest preempted first; true if one was moved here.</summary>
        private static bool Steal(PerCpu* cpu)
        {
            int count = Volatile.Read(ref s_cpuCount);
            for (int i = 1; i < count; i++)
            {
                PerCpu* victim = Cpu((cpu->Index + i) % count);
                if (victim == null || Volatile.Read(ref victim->Queued) == 0)
                    continue;
                victim->RunLock.AcquireWithInterruptsOff();
                ThreadControlBlock* thread = victim->Ready.Dequeue();
                if (thread == null)
                    thread = victim->Woken.Dequeue();
                if (thread != null)
                    victim->Queued--;
                victim->RunLock.ReleaseKeepingInterruptsOff();
                if (thread == null)
                    continue;
                cpu->RunLock.AcquireWithInterruptsOff();
                cpu->Woken.Enqueue(thread);
                cpu->Queued++;
                cpu->RunLock.ReleaseKeepingInterruptsOff();
                return true;
            }
            return false;
        }

        /// <summary>
        /// Ends the CPU's halted time, if any: after the halt returns, or when a wake-up switches away from the idle
        /// thread inside the interrupt that ended it. Interrupts are disabled.
        /// </summary>
        private static void EndHalt(PerCpu* cpu)
        {
            Interlocked.And(ref s_idleMask, ~(1L << cpu->Index));
            ulong since = cpu->HaltedSince;
            if (since == 0)
                return;
            Volatile.Write(ref cpu->HaltedSince, 0);        // before the add: a reader may miss this halt, never count it twice
            Interlocked.Add(ref s_idleNanoseconds, (long)(Tsc.NanosecondsSinceBoot - since));
        }

        /// <summary>Frees exited threads nobody joins (idle threads, interrupts off).</summary>
        private static void ReleaseZombies()
        {
            if (s_zombies.IsEmpty)
                return;
            while (true)
            {
                s_zombiesLock.AcquireWithInterruptsOff();
                ThreadControlBlock* zombie = s_zombies.Dequeue();
                s_zombiesLock.ReleaseKeepingInterruptsOff();
                if (zombie == null)
                    return;
                Release(zombie);
            }
        }

        /// <summary>Frees an exited thread's stack and control block; never the current thread, which is off every CPU.</summary>
        private static void Release(ThreadControlBlock* thread)
        {
            RemoveLive(thread);
            if (!thread->BorrowedStack)
                KernelAddressSpace.FreeStack(thread->StackBottom, thread->StackTop);
            ThreadLocalStorage.Free(thread->TlsBlock);
            NativeHeap.Free(thread);
        }

        private static ThreadControlBlock* AllocateBlock()
        {
            var thread = (ThreadControlBlock*)NativeHeap.AllocateZeroed((ulong)sizeof(ThreadControlBlock));
            thread->Id = Interlocked.Increment(ref s_nextId);
            thread->SleeperCpu = -1;
            return thread;
        }

        private static void AddLive(ThreadControlBlock* thread)
        {
            ulong flags = s_threadsLock.Acquire();
            thread->NextLive = s_live;
            s_live = thread;
            s_threadsLock.Release(flags);
        }

        private static void RemoveLive(ThreadControlBlock* thread)
        {
            ulong flags = s_threadsLock.Acquire();
            fixed (ThreadControlBlock** head = &s_live)
            {
                ThreadControlBlock** link = head;
                while (*link != null && *link != thread)
                    link = &(*link)->NextLive;
                if (*link == thread)
                    *link = thread->NextLive;
            }
            s_threadsLock.Release(flags);
        }
    }
}
