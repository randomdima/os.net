using System.Threading;
using OsNet.Kernel.Arch.X64;

namespace OsNet.Kernel.Threading
{
    /// <summary>
    /// The kernel's big lock (OS-Plan.md §3.8) for what has no lock of its own yet: the frame allocator, page tables, the
    /// native and GC heaps' slow paths, the collector. A CPU owns it, recursively, with interrupts off (<see cref="InterruptGuard"/>).
    /// </summary>
    /// <remarks>
    /// The scheduler, wait queues and interrupt dispatch do not use it (<see cref="SpinLock"/>), so no thread switches
    /// while holding it and interrupt handlers do not wait for it, except device handlers that touch state it guards.
    /// A CPU spinning for it parks for a collection; it is therefore never taken under a spinlock.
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
            if (cpu->SpinLockDepth != 0)
                Diagnostics.Panic.Halt("kernel lock taken under a spinlock");
            // The depth is set only once owned: an NMI or #MC arriving during the spin must not see itself as owner.
            int me = cpu->Index + 1;
            while (Interlocked.CompareExchange(ref s_owner, me, Free) != Free)
            {
                while (Volatile.Read(ref s_owner) != Free)
                {
                    if (Smp.StopRequested)
                        Smp.Park();             // the owner is collecting: stay out until it is done
                    Memory.TlbShootdown.Serve();    // the owner may be waiting for this CPU's TLB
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
