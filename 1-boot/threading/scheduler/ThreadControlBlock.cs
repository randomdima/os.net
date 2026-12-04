using System.Runtime.InteropServices;

namespace OsNet.Kernel.Threading
{
    internal enum ThreadState
    {
        Ready,
        Running,
        Sleeping,
        Blocked,
        Exited,
    }

    /// <summary>What a thread is for (Scheduling-Plan.md S2). App-world values match <c>OsNet.Runtime.ThreadRoles.Role</c>.</summary>
    internal enum ThreadRole : byte
    {
        Nucleus,
        App,
        PoolWorker,
        PoolGate,
        PoolCompensation,
        Timer,
        SocketEngine,
        Driver,
        Service,
        Idle,
    }

    /// <summary>Why a thread waits. App-world values match <c>OsNet.Runtime.ThreadRoles.Wait</c>.</summary>
    internal enum WaitKind : byte
    {
        None,
        /// <summary>A pool worker with nothing to do, parked in the kernel (<see cref="PoolScheduling"/>).</summary>
        IdlePark,
        /// <summary>Blocked in a lock, a monitor, an event or a join.</summary>
        UserBlock,
        Sleep,
        /// <summary>Waiting for a device, a socket or console input.</summary>
        Io,
    }

    /// <summary>
    /// Kernel thread. Lives in unmanaged memory: interrupt handlers and the scheduler touch it, and those paths
    /// must not allocate.
    /// </summary>
    /// <remarks>
    /// The first two fields are read by 1-boot/machine/boot/entry.S (TCB_ExInfoHead); keep them in place.
    /// </remarks>
    [StructLayout(LayoutKind.Explicit, Size = 0x1D0)]
    internal unsafe struct ThreadControlBlock
    {
        /// <summary>Stack pointer saved by osnet_switch_context while the thread is not running.</summary>
        [FieldOffset(0x00)] public ulong SavedRsp;
        /// <summary>Head of this thread's exception-dispatch chain (upstream Thread::m_pExInfoStackHead).</summary>
        [FieldOffset(0x08)] public void* ExInfoHead;
        /// <summary>Link in the run queue, a sleep list, or a wait queue: a thread is in at most one.</summary>
        [FieldOffset(0x10)] public ThreadControlBlock* Next;
        [FieldOffset(0x18)] public ThreadState State;
        /// <summary>Interrupt handler nesting depth while switched out; restored when the thread resumes.</summary>
        [FieldOffset(0x1C)] public int InterruptNesting;
        [FieldOffset(0x20)] public ulong StackBottom;
        [FieldOffset(0x28)] public ulong StackTop;
        /// <summary>When a timed wait ends, in nanoseconds since boot.</summary>
        [FieldOffset(0x30)] public ulong Deadline;
        [FieldOffset(0x38)] public delegate*<void*, void> Entry;
        [FieldOffset(0x40)] public void* Argument;
        [FieldOffset(0x48)] public ulong Id;
        /// <summary>Link in the list of every live thread (stack scanning for the GC).</summary>
        [FieldOffset(0x58)] public ThreadControlBlock* NextLive;
        /// <summary>True when someone will call <see cref="Scheduler.Join"/>; the block is then freed by the joiner.</summary>
        [FieldOffset(0x60)] public bool Joinable;
        /// <summary>True for the boot thread: its stack is not owned by the scheduler.</summary>
        [FieldOffset(0x61)] public bool BorrowedStack;
        /// <summary>FS base: the thread pointer of this thread's TLS block (<see cref="ThreadLocalStorage"/>).</summary>
        [FieldOffset(0x68)] public ulong ThreadPointer;
        [FieldOffset(0x70)] public ulong TlsBlock;
        /// <summary>errno of the BCL's OS ABI (SystemNative_GetErrNo/SetErrNo).</summary>
        [FieldOffset(0x78)] public int Errno;
        /// <summary>Wait queue the thread is blocked on, so its timeout can take it off again (under <see cref="WaitLock"/>).</summary>
        [FieldOffset(0x80)] public WaitQueue* WaitingOn;
        [FieldOffset(0x88)] public bool TimedOut;
        /// <summary>In the timed-wait list of CPU <see cref="SleeperCpu"/>; changed under that CPU's timer lock.</summary>
        [FieldOffset(0x89)] public bool Sleeping;
        /// <summary>Address a futex waiter waits on (<see cref="Futex"/>).</summary>
        [FieldOffset(0x90)] public void* FutexAddress;
        /// <summary>Link in a CPU's timed-wait list, separate from <see cref="Next"/> because a timed waiter is in both.</summary>
        [FieldOffset(0x98)] public ThreadControlBlock* NextSleeper;
        /// <summary>CoreLib's storage for thread statics that are not inlined in TLS (an object[][]; a GC root).</summary>
        [FieldOffset(0xA0)] public void* ThreadStaticStorage;
        /// <summary>
        /// 1 from when a CPU switches to the thread until another one's switch away from it has saved its context; no
        /// other CPU queues it before then (<see cref="Scheduler"/>).
        /// </summary>
        [FieldOffset(0xA8)] public int OnCpu;
        /// <summary>The CPU the thread last ran on, where it goes back to unless another CPU idles.</summary>
        [FieldOffset(0xAC)] public int Cpu;
        /// <summary>
        /// While a collection has this thread's CPU parked: the stack pointer its registers were spilled below (the
        /// collector scans from here instead of <see cref="SavedRsp"/>, which is stale for a running thread). 0 otherwise.
        /// </summary>
        [FieldOffset(0xB0)] public ulong SuspendedRsp;
        /// <summary>The app world's thread statics for this thread (Execution.Statics); freed when an app thread exits.</summary>
        [FieldOffset(0xB8)] public void* AppThreadStatics;
        [FieldOffset(0xC0)] public ThreadRole Role;
        /// <summary>The wait the thread is in; <see cref="WaitKind.None"/> while it runs or is ready.</summary>
        [FieldOffset(0xC1)] public WaitKind WaitKind;
        /// <summary>What the thread announced its next user-level wait to be (<c>OsNetApps_ExpectWait</c>); consumed by that wait.</summary>
        [FieldOffset(0xC2)] public WaitKind ExpectedWait;
        /// <summary>A pool worker in a wait other than an idle park, counted for blocking compensation (<see cref="PoolScheduling"/>).</summary>
        [FieldOffset(0xC3)] public bool CountedBlocked;
        /// <summary>1 while waiting; the wake and the timeout that would end the wait race to claim it (2).</summary>
        [FieldOffset(0xC4)] public int WaitState;
        /// <summary>The lock that guards <see cref="WaitingOn"/>.</summary>
        [FieldOffset(0xC8)] public SpinLock* WaitLock;
        [FieldOffset(0xD0)] public ThreadControlBlock* PreviousSleeper;
        [FieldOffset(0xD8)] public int SleeperCpu;
        [FieldOffset(0xDC)] public SpinLock JoinLock;
        /// <summary>The slice a woken thread runs with: what its waker had left (0: a full quantum).</summary>
        [FieldOffset(0xE0)] public ulong InheritedSlice;
        /// <summary>Threads waiting in <see cref="Scheduler.Join"/>, under <see cref="JoinLock"/>.</summary>
        [FieldOffset(0xE8)] public WaitQueue Joiners;
        /// <summary>
        /// Nonzero while the thread is inside the execution engine compiling code: its waits there are for another
        /// thread's compilation, not blocking work, and do not count for compensation.
        /// </summary>
        [FieldOffset(0xF8)] public int EngineDepth;
        /// <summary>The thread's allocation context: small objects are bumped out of it (Runtime.GcHeap).</summary>
        [FieldOffset(0x100)] public Runtime.GcAllocContext AllocContext;
        /// <summary>The type universe whose code the thread was started for (OS-Plan.md §3.11): 0 for the trusted one.</summary>
        [FieldOffset(0x140)] public int UniverseId;
        /// <summary>Set when the thread's isolated universe is torn down: its next wait from that universe's code ends it.</summary>
        [FieldOffset(0x144)] public byte Doomed;
        /// <summary>Nonzero while the thread waits on behalf of its isolated universe's code, where teardown may end it.</summary>
        [FieldOffset(0x145)] public byte IsolatedWait;
        /// <summary>The thread pool the thread's universe runs (<see cref="PoolScheduling"/>); null for the trusted one's.</summary>
        [FieldOffset(0x148)] public PoolDomain* Pool;
        /// <summary>The CPU's <see cref="Arch.X64.PerCpu.HandlingVector"/> while the thread is switched out: a handler may switch.</summary>
        [FieldOffset(0x150)] public int HandlingVector;
        /// <summary>The engine's allocation context on this thread, out of use while it is swapped with <see cref="AllocContext"/> (Runtime.EngineAllocations).</summary>
        [FieldOffset(0x158)] public Runtime.GcAllocContext EngineAllocContext;
        /// <summary>Nested <c>EngineAllocations</c> scopes: the contexts are swapped while it is nonzero.</summary>
        [FieldOffset(0x198)] public int EngineAllocationDepth;
        /// <summary>
        /// What the thread's CPU time and allocations are charged to, as the host numbers it (its app's id; 0 the system's,
        /// -1 once charged at exit). Changed only under the thread list's lock (<see cref="Scheduler.SetOwner"/>).
        /// </summary>
        [FieldOffset(0x1A0)] public int Owner;
        /// <summary>Time the thread ran until it was last switched away from, interrupt handlers it was interrupted by included.</summary>
        [FieldOffset(0x1A8)] public ulong RunNanoseconds;
        /// <summary>When it was last switched to, in nanoseconds since boot.</summary>
        [FieldOffset(0x1B0)] public ulong RunningSince;
        /// <summary><see cref="RunNanoseconds"/> and its allocated bytes when <see cref="Owner"/> last changed: what is charged to an owner starts there.</summary>
        [FieldOffset(0x1B8)] public ulong OwnerRunBase;
        [FieldOffset(0x1C0)] public long OwnerAllocatedBase;
    }

    /// <summary>FIFO of threads (a wait queue or a run queue), guarded by its owner's <see cref="SpinLock"/>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct WaitQueue
    {
        public ThreadControlBlock* Head;
        public ThreadControlBlock* Tail;

        /// <summary>Puts <paramref name="thread"/> first: the next to wake (last in, first out).</summary>
        public void Push(ThreadControlBlock* thread)
        {
            thread->Next = Head;
            Head = thread;
            if (Tail == null)
                Tail = thread;
        }

        public void Enqueue(ThreadControlBlock* thread)
        {
            thread->Next = null;
            if (Tail == null)
                Head = thread;
            else
                Tail->Next = thread;
            Tail = thread;
        }

        public bool Remove(ThreadControlBlock* thread)
        {
            ThreadControlBlock* previous = null;
            for (ThreadControlBlock* current = Head; current != null; previous = current, current = current->Next)
            {
                if (current != thread)
                    continue;
                if (previous == null)
                    Head = thread->Next;
                else
                    previous->Next = thread->Next;
                if (Tail == thread)
                    Tail = previous;
                thread->Next = null;
                return true;
            }
            return false;
        }

        public ThreadControlBlock* Dequeue()
        {
            ThreadControlBlock* thread = Head;
            if (thread != null)
            {
                Head = thread->Next;
                if (Head == null)
                    Tail = null;
                thread->Next = null;
            }
            return thread;
        }

        public bool IsEmpty => Head == null;
    }
}
