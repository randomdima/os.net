using System.Runtime;
using System.Runtime.CompilerServices;

namespace OsNet.Kernel.Arch.X64
{
    /// <summary>Privileged x86_64 instructions, implemented in <c>boot/entry.S</c>.</summary>
    /// <remarks>
    /// The single seam between kernel C# and the hardware: host unit tests substitute it,
    /// and nothing else in the kernel may reach the asm shim directly.
    /// </remarks>
    internal static unsafe class Cpu
    {
        [RuntimeImport("osnet_in8"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern byte In8(ushort port);

        [RuntimeImport("osnet_out8"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void Out8(ushort port, byte value);

        [RuntimeImport("osnet_out32"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void Out32(ushort port, uint value);

        [RuntimeImport("osnet_pause"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void Pause();

        /// <summary>Disables interrupts and halts this CPU permanently.</summary>
        [RuntimeImport("osnet_halt_forever"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void HaltForever();
    }
}
