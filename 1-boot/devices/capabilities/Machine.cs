using System.Runtime;
using System.Runtime.CompilerServices;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Platform.Acpi;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Platform
{
    /// <summary>Stopping the machine, for the recovery shell, the test runs and the host's <c>IPowerControl</c>.</summary>
    /// <remarks>
    /// Each way is tried in turn, the next only if the machine is still running a moment later, and each attempt is
    /// logged: on a machine without a serial port, the screen is all there is to tell which one failed.
    /// </remarks>
    internal static unsafe class Machine
    {
        /// <summary>Intel ICH and AMD FCH reset control register: SYS_RST (bit 1), then RST_CPU (bit 2) to start it.</summary>
        private const ushort ResetControl = 0xCF9;
        private const byte FullReset = 0x02, StartReset = 0x06;
        private const ushort KeyboardControllerCommand = 0x64;
        private const byte PulseResetLine = 0xFE;
        private const ulong SettleMicroseconds = 100_000;
        private const ulong PowerOffSettleMicroseconds = 2_000_000;

        [RuntimeImport("osnet_triple_fault"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void TripleFault();

        /// <summary>
        /// ACPI S5 (<c>\_S5</c>). If that is not possible or does not take, QEMU's exit port with the failure status, so a
        /// test run there fails rather than passes without power-off; then halts.
        /// </summary>
        public static void PowerOff()
        {
            BootRecord.End(BootCause.PowerOff);
            Log.WriteLine("os.net: powering off");
            Stop();
            if (AcpiPower.TryEnterS5())
            {
                Tsc.SpinMicroseconds(PowerOffSettleMicroseconds);
                Log.WriteLine("os.net: still on after ACPI S5");
            }
            else
                Log.WriteLine("os.net: no ACPI S5 to enter");
            QemuDebugExit.Exit(QemuDebugExit.Failure);
            Log.WriteLine("os.net: halted; the machine can be switched off");
            Cpu.HaltForever();
        }

        /// <summary>The FADT's reset register, then the chipset's 0xCF9, then the 8042's reset line where one answered, then a triple fault.</summary>
        /// <remarks>A clean end in the boot record unless a failure sealed it first; the caches are written back before the first attempt, so the record survives.</remarks>
        public static void Reboot()
        {
            BootRecord.End(BootCause.Reboot);
            Log.WriteLine("os.net: rebooting");
            Stop();
            if (AcpiPower.TryReset())
            {
                Tsc.SpinMicroseconds(SettleMicroseconds);
                Log.WriteLine("os.net: still running after the ACPI reset register; trying 0xcf9");
            }
            Cpu.Out8(ResetControl, FullReset);
            Tsc.SpinMicroseconds(10);
            Cpu.Out8(ResetControl, StartReset);
            Tsc.SpinMicroseconds(SettleMicroseconds);
            if (Drivers.Ps2Keyboard.IsPresent)
            {
                Log.WriteLine("os.net: still running after 0xcf9; trying the 8042's reset line");
                Cpu.Out8(KeyboardControllerCommand, PulseResetLine);
                Tsc.SpinMicroseconds(SettleMicroseconds);
            }
            Log.WriteLine("os.net: still running; triple fault");
            TripleFault();
        }

        /// <summary>From here the log goes straight out, since interrupts stay off for good.</summary>
        private static void Stop()
        {
            Log.BeginDirect();
            Cpu.DisableInterrupts();
            Cpu.WriteBackCaches();
        }
    }
}
