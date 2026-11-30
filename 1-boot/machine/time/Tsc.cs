using System;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Boot;
using OsNet.Kernel.Diagnostics;

namespace OsNet.Kernel.Time
{
    /// <summary>Time Stamp Counter: the kernel's monotonic clock source.</summary>
    /// <remarks>
    /// Without an invariant TSC the rate may follow CPU frequency changes; the kernel logs that and keeps
    /// going, since QEMU TCG does not advertise invariance yet keeps a constant rate.
    /// </remarks>
    internal static class Tsc
    {
        private static ulong s_hz;
        private static ulong s_bootTimestamp;
        /// <summary>Nanoseconds = (ticks × multiplier) >> shift, the largest shift whose multiplier fits 64 bits.</summary>
        private static ulong s_nanosecondMultiplier;
        private static int s_nanosecondShift;

        public static ulong Frequency => s_hz;

        public static unsafe void Initialize(BootRequests* boot)
        {
            s_bootTimestamp = Cpu.ReadTimestampCounter();

            var response = (TscFrequencyResponse*)boot->TscFrequency.Response;
            s_hz = response != null && response->Frequency != 0
                ? response->Frequency
                : Pit.MeasureTimestampFrequency();
            if (s_hz == 0)
                Panic.Halt("TSC frequency could not be determined");
            SetNanosecondScale();
        }

        private static void SetNanosecondScale()
        {
            int shift = 64;
            while (((UInt128)1_000_000_000 << shift) / s_hz > ulong.MaxValue)
                shift--;
            s_nanosecondMultiplier = (ulong)(((UInt128)1_000_000_000 << shift) / s_hz);
            s_nanosecondShift = shift;
        }

        public static ulong Now => Cpu.ReadTimestampCounter();

        public static ulong NanosecondsSinceBoot => TicksToNanoseconds(Now - s_bootTimestamp);

        public static ulong TicksToNanoseconds(ulong ticks)
        {
            ulong high = Math.BigMul(ticks, s_nanosecondMultiplier, out ulong low);
            int shift = s_nanosecondShift;
            return shift == 64 ? high : high << (64 - shift) | low >> shift;
        }

        /// <summary>Busy-waits; usable before the timer interrupt runs and with interrupts disabled.</summary>
        public static void SpinMicroseconds(ulong microseconds)
        {
            ulong deadline = Now + microseconds * (s_hz / 1_000_000);
            while (Now < deadline)
                Cpu.Pause();
        }
    }
}
