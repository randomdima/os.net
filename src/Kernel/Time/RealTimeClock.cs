using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Time
{
    /// <summary>
    /// Wall-clock time: the CMOS real-time clock read once at boot (UTC, as QEMU and firmware keep it by default),
    /// then advanced by the TSC.
    /// </summary>
    /// <remarks>
    /// Registers per the MC146818 layout: seconds 0x00, minutes 0x02, hours 0x04, day 0x07, month 0x08, year 0x09,
    /// status B 0x0B (bit 2: binary, bit 1: 24-hour). Years are taken as 20xx; ACPI's century register is not read
    /// yet.
    /// </remarks>
    internal static class RealTimeClock
    {
        private const ushort IndexPort = 0x70;
        private const ushort DataPort = 0x71;
        private const long TicksPerSecond = 10_000_000;

        /// <summary>DateTime ticks at 1970-01-01.</summary>
        public const long UnixEpochTicks = 621_355_968_000_000_000;

        private static long s_bootTicks;

        /// <summary>DateTime ticks (100 ns since 0001-01-01) at boot.</summary>
        public static long BootTicks => s_bootTicks;

        /// <summary>DateTime ticks now.</summary>
        public static long UtcNowTicks => s_bootTicks + (long)(Tsc.NanosecondsSinceBoot / 100);

        public static void Initialize()
        {
            InterruptGuard guard = InterruptGuard.Enter();
            while ((Read(0x0A) & 0x80) != 0)
            {
                // update in progress: the registers are about to change
            }
            int second = Read(0x00), minute = Read(0x02), hour = Read(0x04);
            int day = Read(0x07), month = Read(0x08), year = Read(0x09);
            byte statusB = Read(0x0B);
            guard.Exit();

            bool binary = (statusB & 0x04) != 0;
            bool pm = (hour & 0x80) != 0;
            hour &= 0x7F;
            if (!binary)
            {
                second = FromBcd(second);
                minute = FromBcd(minute);
                hour = FromBcd(hour);
                day = FromBcd(day);
                month = FromBcd(month);
                year = FromBcd(year);
            }
            if ((statusB & 0x02) == 0)
                hour = hour % 12 + (pm ? 12 : 0);
            year += 2000;

            long days = DaysFromCivil(year, month, day);
            long seconds = ((days * 24 + hour) * 60 + minute) * 60 + second;
            s_bootTicks = seconds * TicksPerSecond - (long)(Tsc.NanosecondsSinceBoot / 100);
        }

        private static byte Read(byte register)
        {
            Cpu.Out8(IndexPort, register);
            return Cpu.In8(DataPort);
        }

        private static int FromBcd(int value) => (value & 0x0F) + (value >> 4) * 10;

        /// <summary>Days from 0001-01-01 to the given proleptic Gregorian date (Howard Hinnant's days_from_civil, shifted).</summary>
        private static long DaysFromCivil(int year, int month, int day)
        {
            year -= month <= 2 ? 1 : 0;
            long era = year / 400;
            long yearOfEra = year - era * 400;
            long dayOfYear = (153 * (month + (month > 2 ? -3 : 9)) + 2) / 5 + day - 1;
            long dayOfEra = yearOfEra * 365 + yearOfEra / 4 - yearOfEra / 100 + dayOfYear;
            long daysSince1970 = era * 146097 + dayOfEra - 719468;
            return daysSince1970 + 719162;                       // 0001-01-01 to 1970-01-01
        }
    }
}
