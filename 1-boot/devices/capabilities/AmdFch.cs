using System.Threading;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Boot;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Drivers.Pci;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;
using static OsNet.Kernel.Platform.FchWatchdogBits;

namespace OsNet.Kernel.Platform
{
    /// <summary>
    /// The AMD FCH's reset status and hardware watchdog (Remote-Diagnostics-Plan.md A6, §9): at boot, why the last reset
    /// happened (PMxC0), how resets are done (PMx10, PMxBE, PMxC4), whether the watchdog can be used (PMx00, WDTx00) and
    /// whether memory is encrypted; then the watchdog's driver, which <see cref="Diagnostics.Watchdog"/> runs while it runs and
    /// every reset arms (<see cref="ArmForReset"/>, A7), through <see cref="HardwareWatchdog"/>.
    /// </summary>
    /// <remarks>
    /// <para>Registers from AMD's BKDG #50742 (Family 15h models 60h–6Fh), the FCH family of the Ryzen 7 255's SMBus function
    /// (1022:790B), whose Phoenix PPR is not public; reached through the ACPI MMIO region, not the index ports 0xCD6/0xCD7,
    /// which newer FCHs may not decode. Only on a machine with that SMBus function: never under QEMU, whose q35 has an ICH9.</para>
    /// <para>The report is read-only unless <c>fch=probe</c>, which also turns the watchdog's decoding on for a moment to
    /// see whether firmware left it disabled, puts PMx00 back, and clears the reset status so the next boot's reading is
    /// its own. Arming writes PMx00's watchdog bits (on, 1 s resolution) and WDTx00/WDTx04, and nothing else: never the
    /// reset type (PMx10, PMxBE) or the power-off action. Stopping puts PMx00's two bytes back as this boot found them.</para>
    /// <para><c>fch.watchdog=SECONDS</c> sets the hardware timeout instead of the software watchdog's plus
    /// <see cref="WatchdogPolicy.HardwareMarginSeconds"/>; <c>fch.watchdog=off</c> never arms it.</para>
    /// </remarks>
    internal static unsafe class AmdFch
    {
        private const ushort Amd = 0x1022, KernczSmbus = 0x790B;
        private const ushort PspPhoenix = 0x15C7, PspRembrandt = 0x1649;
        /// <summary>The PSP's capability register in BAR 2 (C2PMSG_63; Linux's <c>psp_vdata.feature_reg</c>), bit 13 TSME active.</summary>
        private const uint PspCapability = 0x109FC, PspTsmeActive = 1u << 13;
        private const uint Syscfg = 0xC001_0010;
        private const ulong SyscfgMemEncryptionModeEn = 1UL << 23;
        private const ulong AcpiMmio = 0xFED8_0000, AcpiMmioBytes = 0x1000;
        private const ulong Pm = 0x300, WatchdogRegisters = 0xB00;
        private const ulong WatchdogAlternate = 0xFEB0_0000;
        private const int DecodeEn = 0x00, IsaControl = 0x04, ResetControl = 0x10, ResetCommand = 0xBE, ResetStatus = 0xC0, ResetControl1 = 0xC4;
        private const int Control = 0x00, Count = 0x04;
        private const uint MmioEn = 1u << 1;

        private static byte* s_mmio;
        /// <summary>WDTx00 in the ACPI MMIO region; null where the driver cannot run (no FCH, or PMx04[1] clear).</summary>
        private static byte* s_watchdog;
        /// <summary>PMx00's bytes 0 and 3 as this boot found them, put back when the watchdog stops.</summary>
        private static byte s_foundDecode0, s_foundDecode3;
        private static int s_running;
        private static int s_lock;

        /// <summary>Whether this boot's nucleus has the hardware watchdog running.</summary>
        public static bool WatchdogRunning => Volatile.Read(ref s_running) != 0;

        public static void Report()
        {
            PciDevice smbus = PciBus.Find(Amd, KernczSmbus);
            if (smbus == null)
                return;
            var mmio = (byte*)KernelAddressSpace.MapMmio(AcpiMmio, AcpiMmioBytes);
            uint decode = Read(mmio, Pm + DecodeEn);
            Log.Write("  fch: SMBus 1022:790b revision ");
            Log.WriteHexShort(smbus.ReadByte(0x08));
            if (decode == uint.MaxValue)
            {
                Log.WriteLine("; ACPI MMIO at 0xfed80000 not decoded");
                return;
            }
            uint isa = Read(mmio, Pm + IsaControl), status = Read(mmio, Pm + ResetStatus);
            Log.Write("; PMx00 ");
            Log.WriteHexShort(decode);
            Log.Write(" PMx04 ");
            Log.WriteHexShort(isa);
            Log.Write(" PMx10 ");
            Log.WriteHexShort(Read(mmio, Pm + ResetControl));
            Log.Write(" PMxBC ");
            Log.WriteHexShort(Read(mmio, Pm + (ResetCommand & ~3)));
            Log.Write(" PMxC4 ");
            Log.WriteHexShort(Read(mmio, Pm + ResetControl1));
            Log.WriteChar('\n');
            ReportResetRouting(mmio);
            Log.Write("  fch: last reset (PMxC0 ");
            Log.WriteHexShort(status);
            Log.Write("):");
            WriteResetCauses(status);
            Log.WriteChar('\n');

            s_mmio = mmio;
            s_foundDecode0 = ReadByte(mmio, Pm + DecodeEn);
            s_foundDecode3 = ReadByte(mmio, Pm + DecodeEn + 3);
            if ((isa & MmioEn) != 0)
                s_watchdog = mmio + WatchdogRegisters;

            bool probe = CommandLine.Option("fch") == "probe";
            if (probe && (decode & DecodeTimerEnable) == 0)
                WriteByte(mmio, Pm + DecodeEn, (byte)(s_foundDecode0 | DecodeTimerEnable));
            ReportWatchdog(mmio, (isa & MmioEn) != 0, (Read(mmio, Pm + DecodeEn) & DecodeTimerEnable) != 0);
            if (probe)
            {
                WriteByte(mmio, Pm + DecodeEn, s_foundDecode0);
                Write(mmio, Pm + ResetStatus, status);
                Log.WriteLine("  fch: probed (fch=probe): PMx00 put back, the reset status cleared");
            }
            ReportMemoryEncryption();
        }

        /// <summary>
        /// Arms the hardware watchdog: <paramref name="seconds"/> without a <see cref="FeedWatchdog"/> resets the machine
        /// (unless <c>fch.watchdog=</c> says otherwise). Restarts it if it already runs, as after a reload's hand-over.
        /// </summary>
        /// <returns>Whether it runs.</returns>
        public static bool StartWatchdog(ulong seconds, string what = "armed")
        {
            if (s_watchdog == null)
                return false;
            if (CommandLine.HasOption("fch.watchdog") && !CommandLine.TryNumber("fch.watchdog", out seconds))
            {
                Log.WriteLine("  fch: hardware watchdog not armed (fch.watchdog=off)");
                StopWatchdogIfRunning("fch.watchdog=off");
                return false;
            }
            return Arm(seconds, what, waitForLock: true);
        }

        /// <summary>
        /// From <see cref="Machine.Reboot"/>, interrupts off, before any reset way: <paramref name="seconds"/> until the
        /// hardware watchdog resets the machine, so a way that hangs or does nothing still ends in a reset
        /// (Remote-Diagnostics-Plan.md A7). <c>fch.watchdog=off</c> leaves it as it is; <c>fch.watchdog=SECONDS</c> does not
        /// change this timeout.
        /// </summary>
        /// <remarks>Waits for the driver's lock only a moment: the CPU holding it may be one that stopped.</remarks>
        /// <returns>Whether it runs.</returns>
        public static bool ArmForReset(ulong seconds)
        {
            if (s_watchdog == null || CommandLine.HasOption("fch.watchdog") && !CommandLine.TryNumber("fch.watchdog", out _))
                return false;
            return Arm(seconds, "armed for the reset", waitForLock: false);
        }

        private static bool Arm(ulong seconds, string what, bool waitForLock)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            bool locked = waitForLock ? Lock() : TryLock();
            WriteByte(s_mmio, Pm + DecodeEn, (byte)(s_foundDecode0 | DecodeTimerEnable));
            WriteByte(s_mmio, Pm + DecodeEn + 3, DecodeByte3(s_foundDecode3));
            uint control = Read(s_watchdog, Control);
            bool disabled = (control & Disabled) != 0;
            if (disabled)
                RestoreDecode();
            else
            {
                Write(s_watchdog, Control, Stopped(control, clearFired: true));
                Write(s_watchdog, Count, FchWatchdogBits.Count(seconds));
                Write(s_watchdog, Control, Running(Read(s_watchdog, Control)));
                Write(s_watchdog, Control, Feed(Read(s_watchdog, Control)));
                Volatile.Write(ref s_running, 1);
            }
            uint after = Read(s_watchdog, Control), left = Read(s_watchdog, Count) & 0xFFFF;
            if (locked)
                Unlock();
            guard.Exit();
            if (disabled)
            {
                Log.Write("  fch: hardware watchdog not armed: disabled by firmware (WDTx00 ");
                Log.WriteHexShort(control);
                Log.WriteLine(" with PMx00[7] set and bits 27:26 clear)");
                return false;
            }
            Log.Write("  fch: hardware watchdog ");
            Log.Write(what);
            Log.Write(": ");
            Log.WriteDecimal(FchWatchdogBits.Count(seconds));
            Log.Write(" s without a feed resets the machine (WDTx00 ");
            Log.WriteHexShort(after);
            Log.Write(", WDTx04 ");
            Log.WriteDecimal(left);
            Log.WriteLine(" s left)");
            return true;
        }

        /// <summary>Restarts the hardware watchdog's count; from the software watchdog's passing check, interrupts off.</summary>
        public static void FeedWatchdog()
        {
            if (Volatile.Read(ref s_running) == 0 || Interlocked.CompareExchange(ref s_lock, 1, 0) != 0)
                return;
            Write(s_watchdog, Control, Feed(Read(s_watchdog, Control)));
            Volatile.Write(ref s_lock, 0);
        }

        /// <summary>
        /// Before a reload's jump, interrupts off: gives the new nucleus <see cref="WatchdogPolicy.HandOverSeconds"/> to
        /// start its own watchdog when its boot will run one (<paramref name="nextSeconds"/> above 0), else stops it.
        /// </summary>
        /// <remarks>A new nucleus without this driver on a watched boot is therefore reset after that time.</remarks>
        public static void HandOverWatchdog(ulong nextSeconds)
        {
            if (s_watchdog == null)
                return;
            if (nextSeconds == 0 || CommandLine.HasOption("fch.watchdog") && !CommandLine.TryNumber("fch.watchdog", out _))
            {
                StopWatchdogIfRunning("the new boot runs no watchdog");
                return;
            }
            if (!WatchdogRunning)
            {
                StartWatchdog(WatchdogPolicy.HandOverSeconds);
                return;
            }
            Lock();
            Write(s_watchdog, Count, FchWatchdogBits.Count(WatchdogPolicy.HandOverSeconds));
            Write(s_watchdog, Control, Feed(Read(s_watchdog, Control)));
            Unlock();
            Log.Write("  fch: hardware watchdog handed over: ");
            Log.WriteDecimal(WatchdogPolicy.HandOverSeconds);
            Log.WriteLine(" s for the new nucleus to start its own");
        }

        /// <summary>
        /// Stops the hardware watchdog if it runs, whoever started it (this boot, or the nucleus before a reload), and puts
        /// PMx00 back as this boot found it.
        /// </summary>
        public static void StopWatchdogIfRunning(string why)
        {
            if (s_watchdog == null)
                return;
            InterruptGuard guard = InterruptGuard.Enter();
            Lock();
            uint control = Read(s_watchdog, Control);
            bool wasRunning = (control & Run) != 0 && (control & Disabled) == 0;
            uint left = Read(s_watchdog, Count) & 0xFFFF;
            if (wasRunning)
                Write(s_watchdog, Control, Stopped(control, clearFired: false));
            if (wasRunning || WatchdogRunning)
                RestoreDecode();
            Volatile.Write(ref s_running, 0);
            Unlock();
            guard.Exit();
            if (!wasRunning)
                return;
            Log.Write("  fch: hardware watchdog stopped with ");
            Log.WriteDecimal(left);
            Log.Write(" s left: ");
            Log.WriteLine(why);
        }

        /// <summary>The watchdog as its registers read now: running and the seconds left, or stopped; null without the driver.</summary>
        public static string WatchdogState()
        {
            if (s_watchdog == null)
                return null;
            uint control = Read(s_watchdog, Control), left = Read(s_watchdog, Count) & 0xFFFF;
            bool running = (control & Run) != 0 && (control & Disabled) == 0;
            return running ? "fch: running, " + left.ToString() + " s left (WDTx00 0x" + control.ToString("x") + ")"
                : "fch: stopped (WDTx00 0x" + control.ToString("x") + ")";
        }

        private static void RestoreDecode()
        {
            WriteByte(s_mmio, Pm + DecodeEn + 3, s_foundDecode3);
            WriteByte(s_mmio, Pm + DecodeEn, s_foundDecode0);
        }

        private static bool Lock()
        {
            while (Interlocked.CompareExchange(ref s_lock, 1, 0) != 0)
                Cpu.Pause();
            return true;
        }

        /// <summary>The lock, given up after about a millisecond; the writes then go ahead without it.</summary>
        private static bool TryLock()
        {
            for (int spins = 0; spins < 100_000; spins++)
            {
                if (Interlocked.CompareExchange(ref s_lock, 1, 0) == 0)
                    return true;
                Cpu.Pause();
            }
            return false;
        }

        private static void Unlock() => Volatile.Write(ref s_lock, 0);

        /// <summary>
        /// Read only: the PM registers public sources tie to how resets are routed, for why the watchdog's expiry resets
        /// nothing on the device (Remote-Diagnostics-Plan.md §9, A9 and A10; Tech-Debt S98).
        /// </summary>
        /// <remarks>
        /// PMx08 (coreboot's <c>PM_PCI_CTRL</c>), PMx74 (<c>PM_ACPI_CONF</c>, with the reset and power-good bits coreboot
        /// names for Phoenix, without their <c>PM_ACPI_</c> prefix), and PMx44 to PMx4C, where the SB800 kept its watchdog's
        /// configuration (Linux's <c>SB800_PM_WATCHDOG_CONTROL</c>, 0x48, and <c>_CONFIG</c>, 0x4C), in case the EFCH still
        /// does. None is written anywhere in os.net.
        /// </remarks>
        private static void ReportResetRouting(byte* mmio)
        {
            const int PciControl = 0x08, AcpiConfig = 0x74;
            uint acpi = Read(mmio, Pm + AcpiConfig);
            Log.Write("  fch: reset routing: PMx08 ");
            Log.WriteHexShort(Read(mmio, Pm + PciControl));
            Log.Write(" PMx44 ");
            Log.WriteHexShort(Read(mmio, Pm + 0x44));
            Log.Write(" PMx48 ");
            Log.WriteHexShort(Read(mmio, Pm + 0x48));
            Log.Write(" PMx4C ");
            Log.WriteHexShort(Read(mmio, Pm + 0x4C));
            Log.Write(" PMx74 ");
            Log.WriteHexShort(acpi);
            Log.Write(":");
            WriteBit(acpi, 12, "LPC_RST_DIS");
            WriteBit(acpi, 13, "SEL_PWRGD_PAD");
            WriteBit(acpi, 14, "SEL_SMU_THERMTRIP");
            WriteBit(acpi, 17, "EN_SHUTDOWN_MSG");
            WriteBit(acpi, 18, "EN_SYNC_FLOOD");
            WriteBit(acpi, 21, "MASK_USB_S5_RST");
            WriteBit(acpi, 22, "USE_RSMU_RESET");
            WriteBit(acpi, 23, "RST_USB_S5");
            Log.WriteChar('\n');
        }

        private static void WriteBit(uint value, int bit, string name)
        {
            Log.Write(" [");
            Log.WriteDecimal((ulong)bit);
            Log.Write("] ");
            Log.Write(name);
            Log.Write((value & (1u << bit)) != 0 ? " set" : " clear");
        }

        private static void ReportWatchdog(byte* mmio, bool mmioDecoded, bool timerEnabled)
        {
            byte* registers = mmioDecoded ? mmio + WatchdogRegisters
                : timerEnabled ? (byte*)KernelAddressSpace.MapMmio(WatchdogAlternate, 0x1000) : null;
            Log.Write("  fch: watchdog ");
            if (registers == null)
            {
                Log.WriteLine("not reachable: neither PMx04[1] nor PMx00[7] decodes it");
                return;
            }
            uint control = Read(registers, Control), count = Read(registers, Count);
            Log.Write("WDTx00 ");
            Log.WriteHexShort(control);
            Log.Write(" WDTx04 ");
            Log.WriteHexShort(count & 0xFFFF);
            Log.Write(timerEnabled ? "; PMx00[7] set" : "; PMx00[7] clear");
            Log.Write((control & Disabled) == 0 ? ", usable"
                : timerEnabled ? ", disabled (WDTx00[3])"
                : ", off while PMx00[7] is clear (WDTx00[3])");
            Log.Write((control & Run) != 0 ? ", running" : ", stopped");
            Log.Write((control & ActionPowerOff) != 0 ? ", action power-off" : ", action reset");
            Log.WriteLine((control & Fired) != 0 ? ", fired since power-on" : "");
        }

        /// <summary>
        /// TSME (memory encrypted by firmware with a key made at each boot, so RAM reads back as noise after any reset) from
        /// the PSP's capability register, as Linux's ccp driver reads it; SME's support and SYSCFG's enable beside it.
        /// </summary>
        private static void ReportMemoryEncryption()
        {
            bool sme = Cpu.Cpuid(0x8000_0000).Eax >= 0x8000_001F && (Cpu.Cpuid(0x8000_001F).Eax & 1) != 0;
            ulong syscfg = Cpu.ReadMsr(Syscfg);
            Log.Write(sme ? "  fch: memory encryption: SME supported, SYSCFG " : "  fch: memory encryption: SME not supported, SYSCFG ");
            Log.WriteHexShort(syscfg);
            Log.Write((syscfg & SyscfgMemEncryptionModeEn) != 0 ? " (MemEncryptionModeEn set)" : " (MemEncryptionModeEn clear)");
            PciDevice psp = PciBus.Find(Amd, PspPhoenix) ?? PciBus.Find(Amd, PspRembrandt);
            if (psp == null || (psp.ReadWord(0x04) & 2) == 0 || psp.BarAddress(2) == 0)
            {
                Log.WriteLine(psp == null ? "; no PSP found for TSME" : "; the PSP's BAR 2 is not decoded: TSME unknown");
                return;
            }
            uint capability = Read(psp.MapBar(2, PspCapability, 4), 0);
            Log.Write("; PSP ");
            Log.WriteHexShort(psp.DeviceId);
            Log.Write(" capability ");
            Log.WriteHexShort(capability);
            Log.WriteLine(capability == uint.MaxValue ? ": not readable, TSME unknown"
                : (capability & PspTsmeActive) != 0 ? ": TSME on" : ": TSME off");
        }

        private static void WriteResetCauses(uint status)
        {
            bool first = true;
            for (int bit = 0; bit < 32; bit++)
            {
                if ((status & (1u << bit)) == 0)
                    continue;
                Log.Write(first ? " " : " | ");
                first = false;
                string cause = ResetCause(bit);
                if (cause != null)
                    Log.Write(cause);
                else
                {
                    Log.Write("bit ");
                    Log.WriteDecimal((ulong)bit);
                }
            }
        }

        /// <summary>PMxC0's bits (S5/reset status; the meanings Linux's <c>s5_reset_reason_txt</c> gives); null where none is known.</summary>
        private static string ResetCause(int bit) => bit switch
        {
            0 => "the thermal-trip pin",
            1 => "the power button held 4 s",
            2 => "the shutdown pin",
            4 => "a remote ASF power-off",
            9 => "the CPU's thermal limit",
            16 => "the reset pin",
            17 => "a software PCI reset",
            18 => "0xcf9=4 (INIT)",
            19 => "0xcf9=6 (reset)",
            20 => "0xcf9=0xe (full reset)",
            21 => "an ACPI power-state transition",
            22 => "the keyboard reset pin",
            23 => "a CPU shutdown (triple fault)",
            24 => "the boot-fail timer",
            25 => "the watchdog",
            26 => "a remote ASF reset",
            27 => "a sync flood (uncorrected error)",
            29 => "a failed warm-reset handshake with MP1",
            30 => "a parity error",
            31 => "a software sync flood",
            _ => null,
        };

        private static uint Read(byte* registers, ulong offset) => Volatile.Read(ref *(uint*)(registers + offset));

        private static void Write(byte* registers, ulong offset, uint value) => Volatile.Write(ref *(uint*)(registers + offset), value);

        private static byte ReadByte(byte* registers, ulong offset) => Volatile.Read(ref registers[offset]);

        private static void WriteByte(byte* registers, ulong offset, byte value) => Volatile.Write(ref registers[offset], value);
    }
}
