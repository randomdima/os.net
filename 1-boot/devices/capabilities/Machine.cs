using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Diagnostics;

namespace OsNet.Kernel.Platform
{
    /// <summary>Stopping the machine, for the recovery shell and the host's <c>IPowerControl</c>.</summary>
    internal static class Machine
    {
        private const ushort KeyboardControllerCommand = 0x64;
        private const byte PulseResetLine = 0xFE;

        public static void PowerOff()
        {
            Log.WriteLine("os.net: powering off");
            QemuDebugExit.Exit(QemuDebugExit.Success);
            Cpu.HaltForever();     // real hardware: ACPI S5 needs AML (uACPI)
        }

        /// <remarks>Through the 8042's reset line, which QEMU's q35 and most PCs still wire to the CPU.</remarks>
        public static void Reboot()
        {
            Log.WriteLine("os.net: rebooting");
            Log.Flush();
            Cpu.DisableInterrupts();
            Cpu.Out8(KeyboardControllerCommand, PulseResetLine);
            Cpu.HaltForever();
        }
    }
}
