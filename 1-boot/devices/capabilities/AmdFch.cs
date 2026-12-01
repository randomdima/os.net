using OsNet.Kernel.Boot;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Drivers.Pci;
using OsNet.Kernel.Memory;

namespace OsNet.Kernel.Platform
{
    /// <summary>
    /// The AMD FCH's reset status and hardware watchdog, reported at boot (Remote-Diagnostics-Plan.md A6, §9): why the
    /// last reset happened (PMxC0), how resets are done (PMx10, PMxBE, PMxC4), and whether the watchdog can be used
    /// (PMx00, WDTx00). Read-only unless <c>fch=probe</c>, which also turns the watchdog's decoding on for a moment to see
    /// whether firmware left it disabled, puts PMx00 back, and clears the reset status so the next boot's reading is its own.
    /// </summary>
    /// <remarks>
    /// Registers from AMD's BKDG #50742 (Family 15h models 60h–6Fh), the FCH family of the Ryzen 7 255's SMBus function
    /// (1022:790B), whose Phoenix PPR is not public; reached through the ACPI MMIO region, not the index ports 0xCD6/0xCD7,
    /// which newer FCHs may not decode. Only on a machine with that SMBus function: never under QEMU, whose q35 has an ICH9.
    /// </remarks>
    internal static unsafe class AmdFch
    {
        private const ushort Amd = 0x1022, KernczSmbus = 0x790B;
        private const ulong AcpiMmio = 0xFED8_0000, AcpiMmioBytes = 0x1000;
        private const ulong Pm = 0x300, Watchdog = 0xB00;
        private const ulong WatchdogAlternate = 0xFEB0_0000;
        private const int DecodeEn = 0x00, IsaControl = 0x04, ResetControl = 0x10, ResetCommand = 0xBE, ResetStatus = 0xC0, ResetControl1 = 0xC4;
        private const uint WatchdogTimerEn = 1u << 7, MmioEn = 1u << 1;
        private const uint WatchdogRun = 1u << 0, WatchdogFired = 1u << 1, WatchdogActionPowerOff = 1u << 2, WatchdogDisabled = 1u << 3;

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
            Log.Write("  fch: last reset (PMxC0 ");
            Log.WriteHexShort(status);
            Log.Write("):");
            WriteResetCauses(status);
            Log.WriteChar('\n');

            bool probe = CommandLine.Option("fch") == "probe";
            uint before = decode;
            if (probe && (decode & WatchdogTimerEn) == 0)
                Write(mmio, Pm + DecodeEn, decode | WatchdogTimerEn);
            ReportWatchdog(mmio, (isa & MmioEn) != 0, (Read(mmio, Pm + DecodeEn) & WatchdogTimerEn) != 0);
            if (probe)
            {
                Write(mmio, Pm + DecodeEn, before);
                Write(mmio, Pm + ResetStatus, status);
                Log.WriteLine("  fch: probed (fch=probe): PMx00 put back, the reset status cleared");
            }
        }

        private static void ReportWatchdog(byte* mmio, bool mmioDecoded, bool timerEnabled)
        {
            byte* registers = mmioDecoded ? mmio + Watchdog
                : timerEnabled ? (byte*)KernelAddressSpace.MapMmio(WatchdogAlternate, 0x1000) : null;
            Log.Write("  fch: watchdog ");
            if (registers == null)
            {
                Log.WriteLine("not reachable: neither PMx04[1] nor PMx00[7] decodes it");
                return;
            }
            uint control = Read(registers, 0), count = Read(registers, 4);
            Log.Write("WDTx00 ");
            Log.WriteHexShort(control);
            Log.Write(" WDTx04 ");
            Log.WriteHexShort(count & 0xFFFF);
            Log.Write(timerEnabled ? "; PMx00[7] set" : "; PMx00[7] clear");
            Log.Write((control & WatchdogDisabled) != 0 ? ", disabled (WDTx00[3])" : ", usable");
            Log.Write((control & WatchdogRun) != 0 ? ", running" : ", stopped");
            Log.Write((control & WatchdogActionPowerOff) != 0 ? ", action power-off" : ", action reset");
            Log.WriteLine((control & WatchdogFired) != 0 ? ", fired since power-on" : "");
        }

        private static void WriteResetCauses(uint status)
        {
            if ((status & (1u << 16)) != 0) Log.Write(" the reset pin");
            if ((status & (1u << 18)) != 0) Log.Write(" 0xcf9=4 (INIT)");
            if ((status & (1u << 19)) != 0) Log.Write(" 0xcf9=6 (reset)");
            if ((status & (1u << 20)) != 0) Log.Write(" 0xcf9=0xe (full reset)");
            if ((status & (1u << 24)) != 0) Log.Write(" the boot-fail timer");
            if ((status & (1u << 25)) != 0) Log.Write(" the watchdog");
            if ((status & (1u << 29)) != 0) Log.Write(" a failed warm-reset handshake");
        }

        private static uint Read(byte* registers, ulong offset) => System.Threading.Volatile.Read(ref *(uint*)(registers + offset));

        private static void Write(byte* registers, ulong offset, uint value) => System.Threading.Volatile.Write(ref *(uint*)(registers + offset), value);
    }
}
