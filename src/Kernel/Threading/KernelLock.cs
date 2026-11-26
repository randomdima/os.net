using System.Threading;
using OsNet.Kernel.Arch.X64;

namespace OsNet.Kernel.Threading
{
    /// <summary>
    /// The kernel's one big lock (OS-Plan.md §3.8): what <see cref="InterruptGuard"/> sections and
    /// interrupt handlers exclude each other with across CPUs. A CPU owns it, recursively; callers have interrupts
    /// disabled, so the owner is never preempted while holding it.
    /// </summary>
    /// <remarks>
    /// Context switches happen with the lock held. It stays with the CPU, and the scheduler saves the outgoing
    /// thread's depth and restores the incoming one's, so each thread's guards still balance. A new thread starts
    /// at depth 1, which it releases before running its entry point.
    /// </remarks>
    internal static unsafe class KernelLock
    {
        private const int Free = 0;
        private static int s_owner;        // owning CPU's index + 1

        public static void Acquire()
        {
            PerCpu* cpu = PerCpu.This;
            if (cpu->KernelLockDepth != 0)
            {
                cpu->KernelLockDepth++;
                return;
            }
            // The depth is set only once owned: an NMI or #MC arriving during the spin must not see itself as owner.
            int me = cpu->Index + 1;
            while (Interlocked.CompareExchange(ref s_owner, me, Free) != Free)
            {
                while (Volatile.Read(ref s_owner) != Free)
                {
                    if (Smp.StopRequested)
                        Smp.Park();             // the owner is collecting: stay out until it is done
                    Cpu.Pause();
                }
            }
            cpu->KernelLockDepth = 1;
        }

        public static void Release()
        {
            PerCpu* cpu = PerCpu.This;
            if (--cpu->KernelLockDepth == 0)
                Volatile.Write(ref s_owner, Free);
        }

        /// <summary>Whether the calling CPU holds the lock.</summary>
        public static bool IsHeld => PerCpu.This->KernelLockDepth != 0;
    }
}
