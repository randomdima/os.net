using System.Runtime;
using System.Runtime.CompilerServices;
using System.Threading;
using OsNet.Kernel.Arch.X64;

namespace OsNet.Kernel.Threading
{
    /// <summary>
    /// An IRQ-safe spinlock (OS-Plan.md §3.8): interrupts off on this CPU, then spin. For state that interrupt handlers
    /// or the scheduler also touch: run queues, timers, wait queues and the objects that own them. Zero is unlocked, so
    /// it lives in zeroed native memory or statics as it is.
    /// </summary>
    /// <remarks>
    /// <para>Ordering, outermost first: the big <see cref="KernelLock"/>; a wait object's lock (an event, a futex bucket,
    /// a monitor, a thread's joiners, the pool's parking); a CPU's timer lock; one run-queue lock (two, lowest CPU first,
    /// only when stealing); the thread list. The kernel lock is never taken under a spinlock: a CPU spinning for it parks
    /// for a collection, and a parked CPU must hold no spinlock that a running one waits for.</para>
    /// <para>A thread never switches holding one, except its CPU's run-queue lock, which the switch hands to the thread
    /// switched to (<see cref="Scheduler"/>).</para>
    /// </remarks>
    internal struct SpinLock
    {
        [RuntimeImport("osnet_save_flags_and_disable_interrupts"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern ulong SaveFlagsAndDisable();

        [RuntimeImport("osnet_restore_flags"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void RestoreFlags(ulong flags);

        private int _held;

        /// <returns>The interrupt state to give back to <see cref="Release(ulong)"/>.</returns>
        public ulong Acquire()
        {
            ulong flags = SaveFlagsAndDisable();
            AcquireWithInterruptsOff();
            return flags;
        }

        /// <summary>For callers that already disabled interrupts.</summary>
        public unsafe void AcquireWithInterruptsOff()
        {
            PerCpu.This->SpinLockDepth++;
            while (Interlocked.CompareExchange(ref _held, 1, 0) != 0)
            {
                while (Volatile.Read(ref _held) != 0)
                    Cpu.Pause();
            }
        }

        public void Release(ulong flags)
        {
            ReleaseKeepingInterruptsOff();
            RestoreFlags(flags);
        }

        public unsafe void ReleaseKeepingInterruptsOff()
        {
            Volatile.Write(ref _held, 0);
            PerCpu.This->SpinLockDepth--;
        }

        public bool IsHeld => Volatile.Read(ref _held) != 0;
    }
}
