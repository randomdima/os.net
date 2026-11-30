using OsNet.Kernel.Arch.X64;

namespace OsNet.Kernel.Platform
{
    /// <summary>
    /// QEMU <c>isa-debug-exit</c> device (<c>-device isa-debug-exit,iobase=0xf4,iosize=0x04</c>).
    /// QEMU exits with status <c>(value &lt;&lt; 1) | 1</c>, so status 0 is unreachable; the host runner
    /// maps the two statuses below back to pass/fail.
    /// </summary>
    /// <remarks>Without the device the write is ignored and the caller falls through to halt.</remarks>
    internal static class QemuDebugExit
    {
        private const ushort Port = 0xF4;

        /// <summary>QEMU process exit status 33.</summary>
        public const uint Success = 0x10;

        /// <summary>QEMU process exit status 35.</summary>
        public const uint Failure = 0x11;

        /// <summary>Ends QEMU with <paramref name="code"/>, once the log's buffered output is out.</summary>
        public static void Exit(uint code)
        {
            Diagnostics.Log.Flush();
            Cpu.Out32(Port, code);
        }
    }
}
