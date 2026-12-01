using OsNet.Kernel.Arch.X64;

namespace OsNet.Kernel.Time
{
    /// <summary>
    /// Each CPU's local APIC timer, one-shot: the scheduler sets it for the end of the running thread's slice or the
    /// CPU's earliest timed wait (<see cref="Threading.Scheduler"/>), so an idle CPU sleeps until it has something to do.
    /// </summary>
    internal static unsafe class Timer
    {
        public const byte Vector = 0x20;

        /// <summary>The shortest delay the timer is set for, so a deadline already passed still gets its interrupt.</summary>
        private const ulong MinimumDelayNanoseconds = 20_000;
        /// <summary>
        /// While profiling, every CPU's timer fires at each multiple of this period, so idle time is sampled too. The grid
        /// is fixed: a deadline moved on at every re-arm would never come for a CPU the scheduler re-arms more often.
        /// </summary>
        private const ulong ProfilingPeriodNanoseconds = 2_000_000;

        private static ulong s_interrupts;

        /// <summary>Timer interrupts taken on every CPU.</summary>
        public static ulong Interrupts => System.Threading.Volatile.Read(ref s_interrupts);

        /// <summary>Bootstrap CPU: calibrates the timer and takes its vector.</summary>
        public static void Start()
        {
            Arch.X64.Interrupts.SetHandler(Vector, &OnInterrupt);
            LocalApic.CalibrateTimer(Vector);
            StartOnThisCpu();
            Threading.Scheduler.StartBootSlice();
        }

        /// <summary>Puts the calling CPU's timer in one-shot mode; the scheduler arms it.</summary>
        public static void StartOnThisCpu()
        {
            PerCpu.This->ApicId = (int)LocalApic.Id;
            LocalApic.EnableTimerOnThisCpu(Vector);
        }

        /// <summary>Sets <paramref name="cpu"/>'s (the calling CPU's) timer for <paramref name="deadline"/> (ulong.MaxValue: none).</summary>
        public static void Arm(PerCpu* cpu, ulong deadline)
        {
            ulong now = Tsc.NanosecondsSinceBoot;
            if (Diagnostics.Profiler.IsEnabled)
            {
                ulong nextSample = (now / ProfilingPeriodNanoseconds + 1) * ProfilingPeriodNanoseconds;
                if (deadline > nextSample)
                    deadline = nextSample;
            }
            deadline = Diagnostics.Watchdog.Clamp(deadline, now);
            if (deadline == cpu->TimerDeadline)
                return;
            cpu->TimerDeadline = deadline;
            if (deadline == ulong.MaxValue)
                LocalApic.ArmTimer(0);
            else
                LocalApic.ArmTimer(deadline > now + MinimumDelayNanoseconds ? deadline - now : MinimumDelayNanoseconds);
        }

        private static void OnInterrupt(InterruptFrame* frame)
        {
            Diagnostics.Profiler.Sample(frame);
            System.Threading.Interlocked.Increment(ref s_interrupts);
            LocalApic.EndOfInterrupt();             // before a possible switch: the next interrupt must not wait for this thread
            Diagnostics.Watchdog.OnTimer(frame);
            Threading.Scheduler.OnTimer();
        }
    }
}
