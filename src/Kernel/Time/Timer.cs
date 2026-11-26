using OsNet.Kernel.Arch.X64;

namespace OsNet.Kernel.Time
{
    /// <summary>
    /// Periodic kernel tick from each CPU's local APIC timer. Every CPU's tick preempts; only the bootstrap CPU's
    /// advances <see cref="Ticks"/> (the scheduler's time base).
    /// </summary>
    internal static unsafe class Timer
    {
        public const byte Vector = 0x20;
        public const ulong Hz = 100;

        private static ulong s_ticks;

        public static ulong Ticks => s_ticks;

        public static void Start()
        {
            Interrupts.SetHandler(Vector, &OnTick);
            LocalApic.StartPeriodicTimer(Vector, Hz);
        }

        /// <summary>Starts the calling application processor's tick (same vector and period as the bootstrap CPU's).</summary>
        public static void StartOnThisCpu() => LocalApic.StartPeriodicTimerOnThisCpu(Vector);

        private static void OnTick(InterruptFrame* frame)
        {
            Diagnostics.Profiler.Sample(frame);
            if (PerCpu.This->Index == 0)
                s_ticks++;
            LocalApic.EndOfInterrupt();             // before a possible switch: the next tick must not wait for this thread
            Threading.Scheduler.OnTimerTick();
        }
    }
}
