using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Arch.X64
{
    /// <summary>
    /// State that belongs to one CPU, reached through the GS base (<c>gs:[0]</c> holds the block's own address).
    /// Assembly reads the current thread at <c>gs:[8]</c> (boot/entry.S), so the first fields' offsets are fixed.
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

        [RuntimeImport("osnet_set_gs_base"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void SetGsBase(PerCpu* block);

        [RuntimeImport("osnet_this_cpu"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern PerCpu* ReadThis();

        private static PerCpu s_bootstrap;

        /// <summary>The calling CPU's block.</summary>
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
