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
    /// The first two fields are read by boot/entry.S (TCB_ExInfoHead); keep them in place.
    /// </remarks>
    [StructLayout(LayoutKind.Explicit, Size = 0x100)]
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
        [FieldOffset(0x30)] public ulong WakeTick;
        [FieldOffset(0x38)] public delegate*<void*, void> Entry;
        [FieldOffset(0x40)] public void* Argument;
        [FieldOffset(0x48)] public ulong Id;
        /// <summary>Threads waiting in <see cref="Scheduler.Join"/>.</summary>
        [FieldOffset(0x50)] public WaitQueue Joiners;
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
        /// <summary>Wait queue the thread is blocked on with a timeout, so the timer can take it off again.</summary>
        [FieldOffset(0x80)] public WaitQueue* WaitingOn;
        [FieldOffset(0x88)] public bool TimedOut;
        [FieldOffset(0x89)] public bool Sleeping;
        /// <summary>Address a futex waiter waits on (<see cref="Futex"/>).</summary>
        [FieldOffset(0x90)] public void* FutexAddress;
        /// <summary>Link in the sleep list, separate from <see cref="Next"/> because a timed waiter is in both.</summary>
        [FieldOffset(0x98)] public ThreadControlBlock* NextSleeper;
        /// <summary>CoreLib's storage for thread statics that are not inlined in TLS (an object[][]; a GC root).</summary>
        [FieldOffset(0xA0)] public void* ThreadStaticStorage;
        /// <summary>The thread's <see cref="KernelLock"/> depth while it is switched out (restored on its CPU when it runs).</summary>
        [FieldOffset(0xA8)] public int KernelLockDepth;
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
    }

    /// <summary>FIFO of threads blocked on something; manipulated only inside an <see cref="InterruptGuard"/>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct WaitQueue
    {
        public ThreadControlBlock* Head;

        /// <summary>Puts <paramref name="thread"/> first: the next to wake (last in, first out).</summary>
        public void Push(ThreadControlBlock* thread)
        {
            thread->Next = Head;
            Head = thread;
        }

        public void Enqueue(ThreadControlBlock* thread)
        {
            thread->Next = null;
            if (Head == null)
            {
                Head = thread;
                return;
            }
            ThreadControlBlock* tail = Head;
            while (tail->Next != null)
                tail = tail->Next;
            tail->Next = thread;
        }

        public bool Remove(ThreadControlBlock* thread)
        {
            fixed (ThreadControlBlock** head = &Head)
            {
                ThreadControlBlock** link = head;
                while (*link != null && *link != thread)
                    link = &(*link)->Next;
                if (*link == null)
                    return false;
                *link = thread->Next;
                thread->Next = null;
                return true;
            }
        }

        public ThreadControlBlock* Dequeue()
        {
            ThreadControlBlock* thread = Head;
            if (thread != null)
            {
                Head = thread->Next;
                thread->Next = null;
            }
            return thread;
        }

        public bool IsEmpty => Head == null;
    }
}
