using System.Runtime;
using System.Runtime.CompilerServices;

namespace OsNet.Kernel.Threading
{
    /// <summary>
    /// Kernel critical section: interrupts disabled on this CPU and <see cref="KernelLock"/> held, until
    /// <see cref="Exit"/> releases the lock and restores the previous interrupt state. Nests correctly.
    /// </summary>
    internal readonly struct InterruptGuard
    {
        [RuntimeImport("osnet_save_flags_and_disable_interrupts"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern ulong SaveFlagsAndDisable();

        [RuntimeImport("osnet_restore_flags"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void RestoreFlags(ulong flags);

        private readonly ulong _flags;

        private InterruptGuard(ulong flags) => _flags = flags;

        public static InterruptGuard Enter()
        {
            var guard = new InterruptGuard(SaveFlagsAndDisable());
            KernelLock.Acquire();
            return guard;
        }

        public void Exit()
        {
            KernelLock.Release();
            RestoreFlags(_flags);
        }
    }
}
