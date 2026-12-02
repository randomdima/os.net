using System.Threading;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Boot;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Diagnostics
{
    /// <summary>
    /// This boot's record and the previous boot's, in a fixed physical window a warm reset may leave alone
    /// (Remote-Diagnostics-Plan.md §3.6, A6; layout in <see cref="BootRecordFormat"/>). The log's newest
    /// <see cref="TextBytes"/> are kept there too from early boot on (<see cref="Log.KeepTailIn"/>), so whatever ends a boot,
    /// the next one finds its tail; a panic, the watchdog, an expired trial or a clean
    /// end also seal it with a cause and a checksum. The next boot serves what it found as <c>/system/previous-boot.log</c>,
    /// unless a reload handed one over.
    /// </summary>
    /// <remarks>
    /// <para>The window is <c>bootrecord=ADDRESS</c> (default <see cref="DefaultBase"/>), or none with <c>bootrecord=off</c>;
    /// it is used only when it lies in one usable memory-map entry, and taken out of the frame allocator. Finding nothing
    /// there is normal: a cold start, firmware or the bootloader using that memory, or memory not kept across the reset.</para>
    /// <para>Allocation-free before the GC starts: <see cref="Initialize"/> and <see cref="Recover"/> run before it.</para>
    /// </remarks>
    internal static unsafe class BootRecord
    {
        /// <summary>
        /// 64 MiB: above what firmware takes low (OVMF decompresses its volumes below 32 MiB) and far below where Limine
        /// allocates, top-down from the highest usable memory under 4 GiB.
        /// </summary>
        public const ulong DefaultBase = 0x0400_0000;
        public const string PreviousLogPath = "boot():/system/previous-boot.log";
        /// <summary>
        /// Where the record's log goes when a reload handed over its own <see cref="PreviousLogPath"/>: the boot before the
        /// reload's nucleus, when that nucleus kept no record (an image older than A6, as the device's stick may be).
        /// </summary>
        public const string RecordLogPath = "boot():/system/boot-record.log";
        /// <summary>The log tail each slot keeps: a boot's last minutes with a hang dump of 16 CPUs, in a 516 KiB window.</summary>
        public const ulong TextBytes = 256 * 1024;

        private static ulong s_base;
        private static byte* s_window;
        private static BootRecordHeader* s_header;
        private static BootRecordHeader s_previous;
        private static bool s_previousFound;
        private static int s_sealed;

        /// <summary>The window's physical start and size, which the frame allocator leaves alone; 0 bytes when there is none.</summary>
        public static ulong WindowBase => s_base;
        public static ulong WindowBytes => s_header == null ? 0 : BootRecordFormat.WindowBytes(TextBytes);
        public static ulong BootId => s_header == null ? 0 : s_header->BootId;

        /// <summary>Before the frame allocator: finds the previous boot's record and starts this boot's beside it.</summary>
        public static void Initialize(BootRequests* boot)
        {
            ulong windowBase = DefaultBase;
            if (CommandLine.HasOption("bootrecord") && !CommandLine.TryNumber("bootrecord", out windowBase))
            {
                Log.WriteLine("  boot record: off (bootrecord=off)");
                return;
            }
            ulong bytes = BootRecordFormat.WindowBytes(TextBytes);
            var memmap = (MemmapResponse*)boot->Memmap.Response;
            var hhdm = (HhdmResponse*)boot->Hhdm.Response;
            if (windowBase % BootRecordFormat.HeaderBytes != 0 || !InUsableMemory(memmap, windowBase, bytes))
            {
                Log.Write("  boot record: none, ");
                Log.WriteHex(windowBase);
                Log.WriteLine(" is not in one usable memory-map entry");
                return;
            }
            s_base = windowBase;
            s_window = (byte*)(windowBase + hhdm->Offset);
            s_header = (BootRecordHeader*)s_window;

            uint slot = 0;
            if (BootRecordFormat.HeaderValid(s_header, TextBytes))
            {
                s_previous = *s_header;
                s_previousFound = true;
                slot = 1 - s_previous.Slot;
            }
            BootRecordFormat.Begin(s_header, slot, NewBootId(), CommandLine.Number("reload.boot", 0), TextBytes);
            Log.KeepTailIn(BootRecordFormat.Text(s_window, slot, TextBytes), TextBytes, &s_header->TextEnd);
        }

        /// <summary>
        /// Once native memory can be allocated, before the GC: reports the previous boot's record and serves its log as
        /// <see cref="PreviousLogPath"/>, or as <see cref="RecordLogPath"/> when a reload handed that file over.
        /// </summary>
        public static void Recover()
        {
            if (s_header == null)
                return;
            Log.Write("  boot record: this boot ");
            Log.WriteHex(s_header->BootId);
            Log.Write(" at ");
            Log.WriteHex(s_base);
            Log.WriteLine(s_previousFound ? "" : "; no previous boot's record there");
            if (!s_previousFound)
                return;

            fixed (BootRecordHeader* previous = &s_previous)
            {
                byte* text = BootRecordFormat.Text(s_window, previous->Slot, TextBytes);
                bool handedOver = BootModules.Find("previous-boot.log") != null;
                ulong capacity = 1024 + TextBytes;
                var file = (byte*)NativeHeap.Allocate(capacity);
                ulong length = 0;
                Append(file, ref length, "os.net: the previous boot's log, recovered from memory after a reset: ");
                ulong summary = length;
                length += Summary(previous, text, file + summary);
                file[length] = 0;
                Log.Write("  previous boot: ");
                Log.WriteAscii(file + summary);
                Log.WriteLine(handedOver ? "; the reload handed over its own log, this one is /system/boot-record.log" : "; its log is /system/previous-boot.log");
                file[length++] = (byte)'\n';
                length += BootRecordFormat.Linearize(previous, text, file + length, capacity - length);
                BootModules.AddFile(handedOver ? RecordLogPath : PreviousLogPath, file, length);
            }
        }

        /// <summary>
        /// Seals the record as failed, once: the first failure's cause and where its report starts in the log (from
        /// <see cref="Log.HistoryEnd"/> before it was written). Then the caches are written back, so a reset keeps it.
        /// </summary>
        public static void Fail(BootCause cause, ulong reportPosition) => Seal(BootEnd.Failed, cause, reportPosition);

        /// <summary>A clean end (reboot, power-off, reload), unless a failure sealed the record first.</summary>
        public static void End(BootCause cause) => Seal(BootEnd.Ended, cause, 0);

        private static void Seal(BootEnd end, BootCause cause, ulong position)
        {
            if (s_header == null || Interlocked.Exchange(ref s_sealed, 1) != 0)
                return;
            ulong uptime = Tsc.Frequency == 0 ? 0 : Tsc.NanosecondsSinceBoot / 1_000_000;
            BootRecordFormat.Seal(s_header, BootRecordFormat.Text(s_window, s_header->Slot, TextBytes), end, cause, position, uptime);
            Cpu.WriteBackCaches();
        }

        /// <summary>The previous boot in one line, without a newline, into <paramref name="output"/>.</summary>
        private static ulong Summary(BootRecordHeader* previous, byte* text, byte* output)
        {
            ulong length = 0;
            Append(output, ref length, "boot ");
            AppendHex(output, ref length, previous->BootId);
            if (previous->ReloadBoot != 0)
            {
                Append(output, ref length, " (reload ");
                AppendDecimal(output, ref length, previous->ReloadBoot);
                Append(output, ref length, ")");
            }
            if (previous->End == BootEnd.Running)
            {
                Append(output, ref length, ": reset while running, with no record of why (a hang nothing caught, or a reset from outside), its log unchecked");
                return length;
            }
            Append(output, ref length, previous->End == BootEnd.Failed ? ": failed: " : ": ended: ");
            Append(output, ref length, BootRecordFormat.Name(previous->Cause));
            Append(output, ref length, " after ");
            AppendDecimal(output, ref length, previous->UptimeMilliseconds);
            Append(output, ref length, " ms");
            Append(output, ref length, BootRecordFormat.SealValid(previous, text) ? ", checksum ok" : ", its log does not match its checksum");
            byte* line = stackalloc byte[BootRecordFormat.CauseLineBytes];
            int lineLength = BootRecordFormat.CauseLine(previous, text, line);
            if (lineLength > 0)
            {
                Append(output, ref length, ": ");
                for (int i = 0; i < lineLength; i++)
                    output[length++] = line[i];
            }
            return length;
        }

        private static void Append(byte* output, ref ulong length, string text)
        {
            foreach (char c in text)
                output[length++] = (byte)c;
        }

        private static void AppendHex(byte* output, ref ulong length, ulong value)
        {
            Append(output, ref length, "0x");
            for (int shift = 60; shift >= 0; shift -= 4)
            {
                int nibble = (int)(value >> shift) & 0xF;
                output[length++] = (byte)(nibble < 10 ? '0' + nibble : 'a' + nibble - 10);
            }
        }

        private static void AppendDecimal(byte* output, ref ulong length, ulong value)
        {
            byte* digits = stackalloc byte[20];
            int count = 0;
            do
            {
                digits[count++] = (byte)('0' + (int)(value % 10));
                value /= 10;
            } while (value != 0);
            while (count > 0)
                output[length++] = digits[--count];
        }

        private static bool InUsableMemory(MemmapResponse* memmap, ulong start, ulong bytes)
        {
            for (ulong i = 0; i < memmap->EntryCount; i++)
            {
                if (BootRecordFormat.InUsableMemory(new System.ReadOnlySpan<MemmapEntry>(memmap->Entries[i], 1), start, bytes))
                    return true;
            }
            return false;
        }

        /// <summary>RDRAND where the CPU has it, mixed with the TSC, which alone repeats closely from one reset to the next.</summary>
        private static ulong NewBootId()
        {
            ulong id = Cpu.ReadTimestampCounter() * 0x9E37_79B9_7F4A_7C15;
            ulong random;
            if (CpuFeatures.Rdrand && Cpu.TryReadRandom(&random) != 0)
                id ^= random;
            return id == 0 ? 1 : id;
        }
    }
}
