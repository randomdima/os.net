using System.Runtime;
using System.Runtime.CompilerServices;

namespace OsNet.Kernel.Threading
{
    /// <summary>
    /// Critical section on the (single) CPU: interrupts are disabled until <see cref="Exit"/> restores the
    /// previous interrupt state. Nests correctly. The scheduler and every allocator use it until SMP brings spinlocks.
    /// </summary>
    internal readonly struct InterruptGuard
    {
        [RuntimeImport("osnet_save_flags_and_disable_interrupts"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern ulong SaveFlagsAndDisable();

        [RuntimeImport("osnet_restore_flags"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void RestoreFlags(ulong flags);

        private readonly ulong _flags;

        private InterruptGuard(ulong flags) => _flags = flags;

        public static InterruptGuard Enter() => new InterruptGuard(SaveFlagsAndDisable());

        public void Exit() => RestoreFlags(_flags);
    }
}
