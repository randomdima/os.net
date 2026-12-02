using System.Runtime;
using System.Runtime.CompilerServices;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Boot;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Platform.Acpi;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Platform
{
    /// <summary>Stopping the machine, for the recovery shell, the test runs and the host's <c>IPowerControl</c>.</summary>
    /// <remarks>
    /// Each way is tried in turn, the next only if the machine is still running a moment later, and each attempt is
    /// logged: on a machine without a serial port, the screen is all there is to tell which one failed. The boot record
    /// keeps those lines across the reset (Remote-Diagnostics-Plan.md A6).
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
            HardwareWatchdog.StopIfRunning("powering off");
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
        /// <remarks>
        /// <para>A clean end in the boot record unless a failure sealed it first; the caches are written back before the first
        /// attempt, so the record survives.</para>
        /// <para>The hardware watchdog is armed first, with <see cref="WatchdogPolicy.ResetBackstopSeconds"/>
        /// (<c>reboot.backstop=SECONDS</c> for the tiers), whether it ran or not: a way that hangs (an SMI handler that never
        /// returns) or a triple fault that does not reset still ends in a hardware reset (Remote-Diagnostics-Plan.md A7). On the
        /// device every reset way stops it (A7, A9), and its expiry fires without resetting the machine (Tech-Debt S98), so
        /// there it backs up nothing yet. Every boot of this nucleus stops or re-arms one it finds running
        /// (<see cref="Watchdog.Start"/>).</para>
        /// <para>Test switches: <c>reboot.via=cf9</c> starts at 0xCF9, <c>reboot.via=triple</c> goes straight to a triple
        /// fault, <c>reboot.via=none</c> tries no way and spins, which only the hardware watchdog ends.</para>
        /// </remarks>
        public static void Reboot()
        {
            BootRecord.End(BootCause.Reboot);
            bool viaCf9 = CommandLine.HasFlag("reboot.via=cf9"), viaTriple = CommandLine.HasFlag("reboot.via=triple"), viaNone = CommandLine.HasFlag("reboot.via=none");
            Log.WriteLine(viaTriple ? "os.net: rebooting (reboot.via=triple)" : viaCf9 ? "os.net: rebooting (reboot.via=cf9)"
                : viaNone ? "os.net: rebooting (reboot.via=none)" : "os.net: rebooting");
            Stop();
            HardwareWatchdog.ArmForReset(CommandLine.Number("reboot.backstop", WatchdogPolicy.ResetBackstopSeconds));
            if (viaNone)
            {
                BeforeResetWay("os.net: no reset way tried (reboot.via=none): only a hardware watchdog resets the machine now");
                while (true)
                    Cpu.Pause();
            }
            if (!viaCf9 && !viaTriple && AcpiPower.CanReset)
            {
                BeforeResetWay("os.net: trying the FADT's reset register");
                ulong start = Tsc.NanosecondsSinceBoot;
                AcpiPower.TryReset();
                ulong returnedMicroseconds = (Tsc.NanosecondsSinceBoot - start) / 1000;
                Tsc.SpinMicroseconds(SettleMicroseconds);
                Log.Write("os.net: still running after the ACPI reset register (its write returned after ");
                Log.WriteDecimal(returnedMicroseconds);
                Log.WriteLine(" us)");
            }
            if (!viaTriple)
            {
                BeforeResetWay("os.net: trying 0xcf9");
                Cpu.Out8(ResetControl, FullReset);
                Tsc.SpinMicroseconds(10);
                Cpu.Out8(ResetControl, StartReset);
                Tsc.SpinMicroseconds(SettleMicroseconds);
            }
            if (!viaTriple && Drivers.Ps2Keyboard.IsPresent)
            {
                BeforeResetWay("os.net: still running after 0xcf9; trying the 8042's reset line");
                Cpu.Out8(KeyboardControllerCommand, PulseResetLine);
                Tsc.SpinMicroseconds(SettleMicroseconds);
            }
            BeforeResetWay("os.net: still running; triple fault");
            TripleFault();
        }

        /// <summary>The line, then the caches written back, so the boot record shows which way the reset went.</summary>
        /// <remarks>
        /// The device's resets are cold and lose what the caches held, while its DRAM keeps the record (Remote-Diagnostics-Plan.md
        /// §9, A9): a line left in the cache before a way that resets is gone from the next boot's reading.
        /// </remarks>
        private static void BeforeResetWay(string line)
        {
            Log.WriteLine(line);
            Cpu.WriteBackCaches();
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
