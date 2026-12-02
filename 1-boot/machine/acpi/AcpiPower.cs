using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Diagnostics;

namespace OsNet.Kernel.Platform.Acpi
{
    /// <summary>
    /// Reset and soft-off as the FADT and the DSDT's <c>\_S5</c> describe them, without AML (Hardware-Plan.md §3.3):
    /// <see cref="Machine"/> tries these before its fallbacks.
    /// </summary>
    /// <remarks>
    /// Registers in I/O space only, which is where every PC-compatible (not hardware-reduced) FADT seen so far puts them:
    /// QEMU's and the Ryzen 7 255 mini PC's. A register in memory or PCI configuration space is refused and the caller
    /// falls back. <c>\_PTS</c> and <c>\_GTS</c>, the AML that firmware may want run before sleeping, are not run.
    /// </remarks>
    internal static unsafe class AcpiPower
    {
        /// <summary>PM1 control (ACPI 6.5 §4.8, PM1 Control Registers): SCI_EN, SLP_TYPx in bits 12:10, SLP_EN.</summary>
        private const uint SciEnable = 1u << 0;
        private const int SleepTypeShift = 10;
        private const uint SleepTypeMask = 7u << SleepTypeShift;
        private const uint SleepEnable = 1u << 13;
        /// <summary>PM1 status: WAK_STS, write 1 to clear.</summary>
        private const uint WakeStatus = 1u << 15;
        private const ulong AcpiModeTimeoutMicroseconds = 1_000_000;

        private static Fadt s_fadt;
        private static bool s_hasFadt;
        private static bool s_hasS5;
        private static byte s_s5TypeA, s_s5TypeB;

        /// <summary>Reads the FADT and <c>\_S5</c> from the DSDT; after <see cref="AcpiTables.Initialize"/>.</summary>
        public static void Initialize()
        {
            AcpiTables.Header* facp = AcpiTables.Find("FACP");
            if (facp == null || !Fadt.TryParse(AcpiTables.Bytes(facp), out s_fadt))
                return;
            s_hasFadt = true;
            AcpiTables.Header* dsdt = AcpiTables.At(s_fadt.Dsdt);
            if (dsdt != null)
                s_hasS5 = SleepPackage.TryReadS5(AcpiTables.Bytes(dsdt)[sizeof(AcpiTables.Header)..], out s_s5TypeA, out s_s5TypeB);
        }

        /// <summary>Whether the FADT declares an 8042 (IAPC_BOOT_ARCH); a probe decides, since firmware can be wrong.</summary>
        public static bool Declares8042 => s_hasFadt && s_fadt.Declares8042;

        /// <summary>One line for the boot report: what reset and power-off will use.</summary>
        public static void Report()
        {
            if (!s_hasFadt)
            {
                Log.WriteLine("  acpi: no FADT: reboot through 0xcf9, power-off halts");
                return;
            }
            Log.Write("  acpi: FADT revision ");
            Log.WriteDecimal(s_fadt.Revision);
            Log.Write(s_fadt.Declares8042 ? ", declares an 8042" : ", no 8042 declared");
            if (s_fadt.ResetSupported)
            {
                Log.Write("; reset register ");
                Log.Write(s_fadt.ResetRegister.IsIoPort ? "port " : "unsupported space at ");
                Log.WriteHexShort(s_fadt.ResetRegister.Address);
                Log.Write(" value ");
                Log.WriteHexShort(s_fadt.ResetValue);
            }
            else
                Log.Write("; no reset register");
            if (s_hasS5)
            {
                Log.Write("; \\_S5 SLP_TYP ");
                Log.WriteDecimal(s_s5TypeA);
                Log.Write("/");
                Log.WriteDecimal(s_s5TypeB);
                Log.Write(", PM1a control port ");
                Log.WriteHexShort(s_fadt.Pm1aControl.Address);
                if (s_fadt.HardwareReduced || !s_fadt.Pm1aControl.IsIoPort)
                    Log.Write(" (unsupported: power-off halts)");
                Log.WriteChar('\n');
            }
            else
                Log.WriteLine("; no \\_S5 package found: power-off halts");
        }

        /// <summary>Whether the FADT has a reset register the nucleus can write.</summary>
        public static bool CanReset => s_hasFadt && s_fadt.ResetSupported && s_fadt.ResetRegister.IsIoPort;

        /// <summary>Writes the FADT's reset register; false if there is none the nucleus can write. Returns if the write did not reset.</summary>
        public static bool TryReset()
        {
            if (!CanReset)
                return false;
            Cpu.Out8((ushort)s_fadt.ResetRegister.Address, s_fadt.ResetValue);      // RESET_REG is 8 bits wide (§5.2.9)
            return true;
        }

        /// <summary>
        /// Enters S5: ACPI mode if firmware left the machine in legacy mode, WAK_STS cleared, then SLP_TYPx written to
        /// PM1a and PM1b control and SLP_EN set (ACPI 6.5 §16.1.6; §7.4.2). False if that is not possible; returns if the
        /// machine is still on.
        /// </summary>
        public static bool TryEnterS5()
        {
            if (!s_hasS5 || s_fadt.HardwareReduced || !s_fadt.Pm1aControl.IsIoPort)
                return false;
            GenericAddress controlB = s_fadt.Pm1bControl.IsIoPort ? s_fadt.Pm1bControl : default;
            EnableAcpiMode();
            ClearWakeStatus(s_fadt.Pm1aEvent);
            ClearWakeStatus(s_fadt.Pm1bEvent);
            uint a = Read(s_fadt.Pm1aControl) & ~(SleepTypeMask | SleepEnable) | (uint)s_s5TypeA << SleepTypeShift;
            uint b = controlB.IsPresent ? Read(controlB) & ~(SleepTypeMask | SleepEnable) | (uint)s_s5TypeB << SleepTypeShift : 0;
            Write(s_fadt.Pm1aControl, a);
            if (controlB.IsPresent)
                Write(controlB, b);
            Write(s_fadt.Pm1aControl, a | SleepEnable);
            if (controlB.IsPresent)
                Write(controlB, b | SleepEnable);
            return true;
        }

        /// <summary>
        /// SMI_CMD ← ACPI_ENABLE, then SCI_EN within a second (FADT fields, ACPI 6.5 §5.2.9). Firmware that boots in legacy
        /// mode may not honour SLP_EN before it; the SCI this enables stays masked, since no handler is installed (H7).
        /// </summary>
        private static void EnableAcpiMode()
        {
            if ((Read(s_fadt.Pm1aControl) & SciEnable) != 0 || s_fadt.SmiCommand == 0 || s_fadt.AcpiEnable == 0 || s_fadt.SmiCommand > ushort.MaxValue)
                return;
            Cpu.Out8((ushort)s_fadt.SmiCommand, s_fadt.AcpiEnable);
            for (ulong waited = 0; waited < AcpiModeTimeoutMicroseconds && (Read(s_fadt.Pm1aControl) & SciEnable) == 0; waited += 1000)
                Time.Tsc.SpinMicroseconds(1000);
        }

        private static void ClearWakeStatus(GenericAddress eventBlock)
        {
            GenericAddress status = Fadt.StatusHalf(eventBlock);
            if (status.IsIoPort)
                Write(status, WakeStatus);
        }

        private static uint Read(GenericAddress register) => register.BitWidth switch
        {
            8 => Cpu.In8((ushort)register.Address),
            16 => Cpu.In16((ushort)register.Address),
            _ => Cpu.In32((ushort)register.Address),
        };

        private static void Write(GenericAddress register, uint value)
        {
            switch (register.BitWidth)
            {
                case 8: Cpu.Out8((ushort)register.Address, (byte)value); break;
                case 16: Cpu.Out16((ushort)register.Address, (ushort)value); break;
                default: Cpu.Out32((ushort)register.Address, value); break;
            }
        }
    }
}
