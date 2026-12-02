using System;
using System.Runtime.InteropServices;
using OsNet.Kernel.Boot;

namespace OsNet.Kernel.Diagnostics
{
    /// <summary>How a boot ended, as its record says.</summary>
    internal enum BootEnd : uint
    {
        /// <summary>Still running when the record was last written: a reset nothing in the nucleus saw.</summary>
        Running = 1,
        Ended = 2,
        Failed = 3,
    }

    internal enum BootCause : uint
    {
        None = 0,
        Reboot = 1,
        PowerOff = 2,
        Reload = 3,
        Panic = 4,
        Watchdog = 5,
        TrialExpired = 6,
        /// <summary>The host's supervision reset the machine (Remote-Diagnostics-Plan.md A7): the boot stayed unreachable.</summary>
        Recovery = 7,
    }

    /// <summary>The boot record's first page (<see cref="BootRecordFormat"/>).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct BootRecordHeader
    {
        // Written once at boot, under HeaderSum.
        public ulong Magic;
        public uint Version;
        /// <summary>Which of the two text slots this boot logs into: the other one holds the previous boot's.</summary>
        public uint Slot;
        public ulong BootId;
        /// <summary><c>reload.boot=N</c> of this boot; 0 for one the bootloader started.</summary>
        public ulong ReloadBoot;
        public ulong TextBytes;
        public ulong HeaderSum;

        /// <summary>The log's end, written by every logged byte (<c>Log.KeepTailIn</c>).</summary>
        public ulong TextEnd;

        // Written when the boot ends, under SealSum.
        public BootEnd End;
        public BootCause Cause;
        /// <summary>Where in the log the failure's report starts.</summary>
        public ulong CausePosition;
        public ulong UptimeMilliseconds;
        public ulong SealEnd;
        /// <summary>The text before <see cref="SealEnd"/> that <see cref="SealSum"/> covers.</summary>
        public ulong SealedBytes;
        public ulong SealSum;
    }

    /// <summary>
    /// The boot record (Remote-Diagnostics-Plan.md §3.6, A6): a header page, then two slots for the log's history, one
    /// for this boot and one holding the previous boot's, in memory a warm reset may leave alone. Hardware-free, so the host
    /// unit tests cover it.
    /// </summary>
    /// <remarks>
    /// The header is checked by its magic, version and a sum over its boot-time fields; the text only by a sum taken when
    /// the boot ended through the nucleus. A reset from outside leaves the record <see cref="BootEnd.Running"/> and its
    /// text unchecked. The sum covers all but <see cref="SealSlackBytes"/> of the ring, so the few lines logged after
    /// sealing (the reset's own) overwrite nothing it covers.
    /// </remarks>
    internal static unsafe class BootRecordFormat
    {
        /// <summary>"osnetREC" in ASCII.</summary>
        public const ulong Magic = 0x4345_5274_656E_736F;
        public const uint Version = 1;
        public const ulong HeaderBytes = 4096;
        public const ulong SealSlackBytes = 4096;
        /// <summary>The longest cause line taken from the text.</summary>
        public const int CauseLineBytes = 200;

        private const ulong FnvOffset = 0xCBF2_9CE4_8422_2325;
        private const ulong FnvPrime = 0x100_0000_01B3;

        public static ulong WindowBytes(ulong textBytes) => HeaderBytes + 2 * textBytes;

        public static byte* Text(byte* window, uint slot, ulong textBytes) => window + HeaderBytes + slot * textBytes;

        /// <summary>Whether [<paramref name="start"/>, + <paramref name="bytes"/>) lies within one usable entry.</summary>
        public static bool InUsableMemory(ReadOnlySpan<MemmapEntry> map, ulong start, ulong bytes)
        {
            foreach (MemmapEntry entry in map)
            {
                if (entry.Type == MemmapType.Usable && start >= entry.Base && start + bytes <= entry.Base + entry.Length)
                    return true;
            }
            return false;
        }

        /// <summary>A new record for this boot, logging into <paramref name="slot"/>.</summary>
        public static void Begin(BootRecordHeader* header, uint slot, ulong bootId, ulong reloadBoot, ulong textBytes)
        {
            *header = default;
            header->Magic = Magic;
            header->Version = Version;
            header->Slot = slot;
            header->BootId = bootId;
            header->ReloadBoot = reloadBoot;
            header->TextBytes = textBytes;
            header->HeaderSum = HeaderSum(header);
            header->End = BootEnd.Running;
        }

        /// <summary>Whether the header is a record's, written for text slots of <paramref name="textBytes"/>.</summary>
        public static bool HeaderValid(BootRecordHeader* header, ulong textBytes) =>
            header->Magic == Magic && header->Version == Version && header->Slot < 2 && header->TextBytes == textBytes
            && header->HeaderSum == HeaderSum(header);

        /// <summary>Records how the boot ended, with a sum over the text logged until now.</summary>
        public static void Seal(BootRecordHeader* header, byte* text, BootEnd end, BootCause cause, ulong causePosition, ulong uptimeMilliseconds)
        {
            header->End = end;
            header->Cause = cause;
            header->CausePosition = causePosition;
            header->UptimeMilliseconds = uptimeMilliseconds;
            ulong sealEnd = header->TextEnd;
            header->SealEnd = sealEnd;
            header->SealedBytes = Math.Min(sealEnd, header->TextBytes - SealSlackBytes);
            header->SealSum = SealSum(header, text);
        }

        /// <summary>Whether a sealed record's sum matches its text, and too little was logged after the seal to overwrite what it covers.</summary>
        public static bool SealValid(BootRecordHeader* header, byte* text) =>
            header->End != BootEnd.Running && header->SealEnd <= header->TextEnd && header->TextEnd - header->SealEnd <= SealSlackBytes
            && header->SealedBytes <= header->SealEnd && header->SealedBytes <= header->TextBytes - SealSlackBytes
            && header->SealSum == SealSum(header, text);

        /// <summary>
        /// The text the slot still holds, oldest first, into <paramref name="output"/>; bytes no log line would hold become '?'.
        /// </summary>
        /// <returns>Bytes written, at most <paramref name="capacity"/> (the newest are kept).</returns>
        public static ulong Linearize(BootRecordHeader* header, byte* text, byte* output, ulong capacity)
        {
            ulong end = header->TextEnd;
            ulong count = Math.Min(Math.Min(end, header->TextBytes), capacity);
            for (ulong i = 0, at = end - count; i < count; i++, at++)
                output[i] = Printable(text[at % header->TextBytes]);
            return count;
        }

        /// <summary>The line at <see cref="BootRecordHeader.CausePosition"/>, if the slot still holds it.</summary>
        /// <returns>Bytes written, at most <see cref="CauseLineBytes"/>; 0 when it is gone.</returns>
        public static int CauseLine(BootRecordHeader* header, byte* text, byte* output)
        {
            ulong end = header->TextEnd, oldest = end > header->TextBytes ? end - header->TextBytes : 0;
            if (header->Cause == BootCause.None || header->CausePosition < oldest || header->CausePosition >= end)
                return 0;
            int count = 0;
            for (ulong at = header->CausePosition; at < end && count < CauseLineBytes; at++)
            {
                byte b = text[at % header->TextBytes];
                if (b == (byte)'\n' || b == (byte)'\r')
                    break;
                output[count++] = Printable(b);
            }
            return count;
        }

        public static string Name(BootCause cause) => cause switch
        {
            BootCause.Reboot => "reboot",
            BootCause.PowerOff => "power-off",
            BootCause.Reload => "reload",
            BootCause.Panic => "panic",
            BootCause.Watchdog => "watchdog",
            BootCause.TrialExpired => "trial expired",
            BootCause.Recovery => "recovery",
            _ => "unknown",
        };

        private static byte Printable(byte b) => b == (byte)'\n' || b == (byte)'\t' || (b >= 0x20 && b < 0x7F) ? b : (byte)'?';

        private static ulong HeaderSum(BootRecordHeader* header) =>
            Fnv(FnvOffset, (byte*)header, (ulong)((byte*)&header->HeaderSum - (byte*)header));

        private static ulong SealSum(BootRecordHeader* header, byte* text)
        {
            ulong sum = Fnv(FnvOffset ^ header->BootId, (byte*)&header->End, (ulong)((byte*)&header->SealSum - (byte*)&header->End));
            for (ulong at = header->SealEnd - header->SealedBytes; at < header->SealEnd; at++)
                sum = (sum ^ text[at % header->TextBytes]) * FnvPrime;
            return sum;
        }

        private static ulong Fnv(ulong sum, byte* data, ulong length)
        {
            for (ulong i = 0; i < length; i++)
                sum = (sum ^ data[i]) * FnvPrime;
            return sum;
        }
    }
}
