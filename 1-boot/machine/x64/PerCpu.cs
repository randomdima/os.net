using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Arch.X64
{
    /// <summary>
    /// State that belongs to one CPU, reached through the GS base (<c>gs:[0]</c> holds the block's own address).
    /// Assembly reads the current thread at <c>gs:[8]</c> and the interrupt nesting at <c>gs:[24]</c> (1-boot/machine/boot/entry.S),
    /// so those offsets are fixed.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct PerCpu
    {
        public PerCpu* Self;                            // offset 0
        public ThreadControlBlock* CurrentThread;       // offset 8
        public ThreadControlBlock* IdleThread;
        /// <summary>Interrupt and exception handler nesting of the running thread (saved per thread across switches).</summary>
        public int InterruptNesting;
        public int Index;
        /// <summary>How many times this CPU holds <see cref="Threading.KernelLock"/> (0: not held).</summary>
        public int KernelLockDepth;
        /// <summary>When the idle thread last halted, in nanoseconds since boot; 0 while not halted.</summary>
        public ulong HaltedSince;
        /// <summary>How many <see cref="Threading.SpinLock"/>s this CPU holds.</summary>
        public int SpinLockDepth;
        public int ApicId;
        /// <summary>An interrupt handler queued a woken thread here: switch to it when the handler returns.</summary>
        public bool NeedsReschedule;

        // The scheduler's per-CPU state (Threading.Scheduler): run queues and timed waits, each under its lock.
        public Threading.SpinLock RunLock;
        /// <summary>Threads made ready by a wake; they run before <see cref="Ready"/>'s.</summary>
        public WaitQueue Woken;
        /// <summary>Threads preempted, yielding, or new.</summary>
        public WaitQueue Ready;
        public int Queued;
        /// <summary>The thread a switch in progress leaves (<c>Scheduler.FinishSwitch</c>).</summary>
        public ThreadControlBlock* PreviousThread;
        /// <summary>When the running thread's slice ends, in nanoseconds since boot.</summary>
        public ulong SliceEnd;
        public Threading.SpinLock TimerLock;
        /// <summary>Timed waits begun on this CPU, earliest first.</summary>
        public ThreadControlBlock* Sleepers;
        /// <summary>When the one-shot timer is set to fire (ulong.MaxValue: not set).</summary>
        public ulong TimerDeadline;
        public ulong Switches;
        /// <summary>The last TLB shootdown this CPU served (Memory.TlbShootdown).</summary>
        public long TlbGeneration;
        /// <summary>Zeroed frames for stack growth that faults under a spinlock (Memory.KernelAddressSpace.TryCommitStackPage).</summary>
        public fixed ulong FrameReserve[Memory.KernelAddressSpace.FrameReserveSize];
        public int FrameReserveCount;

        /// <summary>
        /// In the GC's cooperative mode (Runtime.GcEnvironment): interrupts are off because a GC entry point turned them off,
        /// so the GC may turn them on while it waits.
        /// </summary>
        public bool GcCooperative;

        /// <summary>Wake IPIs this CPU sent to halted CPUs (Threading.Scheduler).</summary>
        public ulong WakeIpisSent;
        /// <summary>1 while the idle thread polls its run queue before halting: a thread queued here then needs no wake IPI.</summary>
        public int Polling;

        /// <summary>The external vector (32 and up) whose handler the running thread is in; 0 at thread level. Saved per thread.</summary>
        public int HandlingVector;
        /// <summary>
        /// The last external vector dispatched here, and when (TSC); with <see cref="LastAcknowledged"/>, for the NMI hang
        /// dump (Tech-Debt T20: a vector left in service).
        /// </summary>
        public int LastEntered;
        public ulong LastEnteredAt;
        /// <summary>
        /// <see cref="HandlingVector"/> when this CPU last wrote its EOI register (0: written at thread level, which only a
        /// handler that switched threads before its EOI does), when (TSC), and by which thread.
        /// </summary>
        public int LastAcknowledged;
        public ulong LastAcknowledgedAt;
        public ulong LastAcknowledgedBy;
        /// <summary>External vectors dispatched and EOIs written here: a gap of more than the handler running means a lost EOI.</summary>
        public ulong ExternalEntries;
        public ulong Acknowledgements;

        [RuntimeImport("osnet_set_gs_base"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void SetGsBase(PerCpu* block);

        [RuntimeImport("osnet_this_cpu"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern PerCpu* ReadThis();

        /// <summary>The calling CPU's current thread, read in one instruction (safe with interrupts enabled).</summary>
        [RuntimeImport("osnet_current_thread"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern ThreadControlBlock* ReadCurrentThread();

        /// <summary>The calling CPU's handler nesting, read in one instruction (safe with interrupts enabled).</summary>
        [RuntimeImport("osnet_interrupt_nesting"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern int ReadInterruptNesting();

        private static PerCpu s_bootstrap;

        /// <summary>The calling CPU's block. With interrupts enabled the thread may move to another CPU right after: use the atomic reads.</summary>
        public static PerCpu* This
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => ReadThis();
        }

        /// <summary>Gives the bootstrap CPU its block; first thing at boot, before anything reads per-CPU state.</summary>
        public static void InitializeBootstrap()
        {
            fixed (PerCpu* block = &s_bootstrap)
                Install(block, 0);
        }

        /// <summary>Makes <paramref name="block"/> the calling CPU's (application processors; allocation-free).</summary>
        public static void Install(PerCpu* block, int index)
        {
            block->Self = block;
            block->Index = index;
            SetGsBase(block);
        }
    }
}
