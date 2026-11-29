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
        }

        public static ulong Now => Cpu.ReadTimestampCounter();

        public static ulong NanosecondsSinceBoot => TicksToNanoseconds(Now - s_bootTimestamp);

        public static ulong TicksToNanoseconds(ulong ticks) =>
            ticks / s_hz * 1_000_000_000 + ticks % s_hz * 1_000_000_000 / s_hz;

        /// <summary>Busy-waits; usable before the timer interrupt runs and with interrupts disabled.</summary>
        public static void SpinMicroseconds(ulong microseconds)
        {
            ulong deadline = Now + microseconds * (s_hz / 1_000_000);
            while (Now < deadline)
                Cpu.Pause();
        }
    }
}
