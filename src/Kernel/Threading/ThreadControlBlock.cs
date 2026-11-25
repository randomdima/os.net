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

    /// <summary>
    /// Kernel thread. Lives in unmanaged memory: interrupt handlers and the scheduler touch it, and those paths
    /// must not allocate.
    /// </summary>
    /// <remarks>
    /// The first two fields are read by boot/entry.S (TCB_ExInfoHead); keep them in place.
    /// </remarks>
    [StructLayout(LayoutKind.Explicit, Size = 0x80)]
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
    }

    /// <summary>FIFO of threads blocked on something; manipulated only inside an <see cref="InterruptGuard"/>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct WaitQueue
    {
        public ThreadControlBlock* Head;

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
