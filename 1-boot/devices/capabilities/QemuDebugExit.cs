using OsNet.Kernel.Arch.X64;

namespace OsNet.Kernel.Platform
{
    /// <summary>
    /// QEMU <c>isa-debug-exit</c> device (<c>-device isa-debug-exit,iobase=0xf4,iosize=0x04</c>): how a test run that
    /// failed, or a panic, ends QEMU at once. QEMU exits with status <c>(value &lt;&lt; 1) | 1</c>; the host runner maps
    /// status 35 to "the kernel reported failure". A run that passed powers off through ACPI instead (<see cref="Machine"/>).
    /// </summary>
    /// <remarks>Written only under QEMU (<see cref="Qemu"/>); without the device the write is ignored and the caller halts.</remarks>
    internal static class QemuDebugExit
    {
        private const ushort Port = 0xF4;

        /// <summary>QEMU process exit status 35.</summary>
        public const uint Failure = 0x11;

        /// <summary>Ends QEMU with <paramref name="code"/>, once the log's buffered output is out; nothing on another machine.</summary>
        public static void Exit(uint code)
        {
            Diagnostics.Log.Flush();
            if (Qemu.Detected)
                Cpu.Out32(Port, code);
        }
    }
}
