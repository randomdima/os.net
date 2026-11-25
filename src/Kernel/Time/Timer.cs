using OsNet.Kernel.Arch.X64;

namespace OsNet.Kernel.Time
{
    /// <summary>Periodic kernel tick from the local APIC timer; the scheduler's time base from M2.</summary>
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

        private static void OnTick(InterruptFrame* frame)
        {
            s_ticks++;
            LocalApic.EndOfInterrupt();             // before a possible switch: the next tick must not wait for this thread
            Threading.Scheduler.OnTimerTick();
        }
    }
}
