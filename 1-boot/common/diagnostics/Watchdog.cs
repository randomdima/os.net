using System.Runtime.InteropServices;
using System.Threading;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Boot;
using OsNet.Kernel.Threading;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Diagnostics
{
    /// <summary>
    /// The software watchdog (Remote-Diagnostics-Plan.md §3.6, layer 4; A6): every CPU's timer fires at least once a
    /// second, records that it did, and the first to find the check due looks at all of them. A CPU whose timer has not
    /// fired, or a host that has not fed the watchdog (<c>OsNetHost_WatchdogFeed</c>), for the timeout is logged with the
    /// NMI hang dump, sealed in the boot record and reset; so is a trial past its deadline, even with no thread able to run.
    /// </summary>
    /// <remarks>
    /// <para>On for a reloaded boot on trial (<see cref="WatchdogPolicy.DefaultSeconds"/>), for its whole run, not just the
    /// trial; on any boot with <c>watchdog=SECONDS</c>; off with <c>watchdog=off</c> (<see cref="WatchdogPolicy"/>). A boot
    /// with it on also resets after a panic.</para>
    /// <para>Its check needs one CPU still taking interrupts. Every CPU stuck with interrupts off is the NMI check's case
    /// (Watchdog.Nmi.cs, A10): each CPU's performance counter raises an NMI, which resets the machine when no CPU has run
    /// the check for the timeout. A stalled memory fabric stops NMIs too, and is the hardware watchdog's alone:
    /// <see cref="Platform.HardwareWatchdog"/> (the FCH's on the device) runs while this one runs, fed by each passing
    /// check. The host is watched from its first feed until it ends; before that, a trial's deadline bounds it.</para>
    /// <para>Test switches, a few seconds after boot: <c>hang=cpu</c> spins a CPU with interrupts off, <c>hang=host</c>
    /// blocks the host's feeding thread, and <c>hang=all</c> stops every CPU with interrupts off in its next timer
    /// interrupt, which only the NMI check (or, with <c>watchdog.nmi=off</c>, the hardware watchdog) can end.</para>
    /// </remarks>
    internal static unsafe partial class Watchdog
    {
        private const ulong PeriodNanoseconds = 1_000_000_000;
        private const ulong PeriodMilliseconds = PeriodNanoseconds / 1_000_000;
        private const ulong TestHangDelayMilliseconds = 3000;
        private const int TestHangFeeds = 3;

        [StructLayout(LayoutKind.Sequential)]
        private struct Beats { public fixed ulong At[Scheduler.MaxCpus]; }

        /// <summary>The TSC at each CPU's last timer interrupt.</summary>
        private static Beats s_beats;
        /// <summary>The timeout in TSC ticks; 0 while off.</summary>
        private static ulong s_timeout;
        private static ulong s_nextCheck;
        /// <summary>The TSC when a CPU last ran <see cref="Check"/>; the NMI check resets when it falls a timeout behind.</summary>
        private static ulong s_checkedAt;
        /// <summary>The TSC at the host's last feed; 0 while the host is not watched.</summary>
        private static ulong s_hostFed;
        private static int s_hostRunning;
        private static int s_fired;
        private static bool s_hangHost;
        /// <summary><c>hang=all</c>: set once every CPU is to stop in its next timer interrupt.</summary>
        private static int s_stopAll;
        private static int s_feeds;
        /// <summary>Checks that found every CPU and the host on time, and the TSC at the last; one CPU checks at a time.</summary>
        private static long s_passes;
        private static ulong s_passedAt;

        public static bool On => Volatile.Read(ref s_timeout) != 0;

        /// <summary>
        /// Whether this boot runs the watchdog, from its command line alone (<see cref="Start"/>'s rule): known from the
        /// nucleus's first moments, long before <see cref="On"/>, so a panic there resets too and the hardware watchdog is
        /// armed before the application processors start (Remote-Diagnostics-Plan.md §9, A9).
        /// </summary>
        public static bool Requested => CommandLine.HasOption("watchdog")
            ? CommandLine.TryNumber("watchdog", out ulong seconds) && seconds != 0
            : CommandLine.TryNumber("reload.trial", out ulong trial) && trial != 0;

        /// <summary>
        /// Before the application processors start, on a boot that will run the watchdog: the hardware watchdog for
        /// <see cref="WatchdogPolicy.HandOverSeconds"/>, until <see cref="Start"/> sets its own timeout. A boot that hangs
        /// with every CPU stopped before then still resets.
        /// </summary>
        public static void ArmHardwareForBoot()
        {
            if (Requested)
                Platform.HardwareWatchdog.Start(WatchdogPolicy.HandOverSeconds, "armed for the boot");
        }

        /// <summary>At boot, once every CPU is online and takes interrupts, after the trial started.</summary>
        public static void Start()
        {
            ulong seconds = WatchdogPolicy.DefaultSeconds;
            if (CommandLine.HasOption("watchdog"))
            {
                if (!CommandLine.TryNumber("watchdog", out seconds) || seconds == 0)
                {
                    Log.WriteLine("watchdog: off (watchdog=off)");
                    Platform.HardwareWatchdog.StopIfRunning("this boot runs no watchdog");
                    return;
                }
            }
            else if (!Reload.TrialBoot.Active)
            {
                Platform.HardwareWatchdog.StopIfRunning("this boot runs no watchdog");
                return;
            }
            ulong now = Tsc.Now;
            for (int i = 0; i < Scheduler.MaxCpus; i++)
                s_beats.At[i] = now;
            Volatile.Write(ref s_nextCheck, now + PeriodNanoseconds * Tsc.Frequency / 1_000_000_000);
            Volatile.Write(ref s_checkedAt, now);
            StartNmiCheck();
            Volatile.Write(ref s_timeout, seconds * Tsc.Frequency);
            Log.Write("watchdog: on: a CPU that takes no timer interrupt, or a host that stops feeding it, for ");
            Log.WriteDecimal(seconds);
            Log.WriteLine(" s resets the machine");
            Platform.HardwareWatchdog.Start(WatchdogPolicy.HardwareSeconds(seconds));
        }

        /// <summary>For <see cref="Timer.Arm"/>: no CPU's timer is set beyond the next whole second while the watchdog is on.</summary>
        public static ulong Clamp(ulong deadlineNanoseconds, ulong nowNanoseconds)
        {
            if (Volatile.Read(ref s_timeout) == 0)
                return deadlineNanoseconds;
            ulong next = (nowNanoseconds / PeriodNanoseconds + 1) * PeriodNanoseconds;
            return deadlineNanoseconds < next ? deadlineNanoseconds : next;
        }

        /// <summary>Every timer interrupt, interrupts off: this CPU's beat, and the check when it is due.</summary>
        public static void OnTimer(InterruptFrame* frame)
        {
            ulong timeout = Volatile.Read(ref s_timeout);
            if (timeout == 0)
                return;
            ulong now = Tsc.Now;
            Volatile.Write(ref s_beats.At[PerCpu.This->Index], now);
            ArmNmiCheckOnThisCpu();
            if (Volatile.Read(ref s_stopAll) != 0)
                StopThisCpu();
            ulong due = Volatile.Read(ref s_nextCheck);
            if (now < due || Interlocked.CompareExchange(ref s_nextCheck, now + PeriodNanoseconds * Tsc.Frequency / 1_000_000_000, due) != due)
                return;
            Check(frame, now, timeout);
        }

        /// <summary>
        /// OsNetHost_WatchdogFeed: the host is alive; the first feed starts watching it.
        /// </summary>
        /// <returns>How often to feed, in milliseconds; 0 when the watchdog is off, and the host need not feed it.</returns>
        public static int Feed()
        {
            if (!On)
                return 0;
            if (Volatile.Read(ref s_hostRunning) != 0)
                Volatile.Write(ref s_hostFed, Tsc.Now);
            if (s_hangHost && Interlocked.Increment(ref s_feeds) == TestHangFeeds)
            {
                Log.Write("watchdog test: the host's feeding thread is stuck (hang=host), ");
                Log.WriteDecimal(Tsc.NanosecondsSinceBoot / 1_000_000);
                Log.WriteLine(" ms after boot");
                new KernelEvent(autoReset: false).Wait();
            }
            return (int)PeriodMilliseconds;
        }

        /// <summary>
        /// OsNetHost_WatchdogStatus, the shell's <c>watchdog</c>: whether it runs, its passing checks (each one feeds the
        /// hardware watchdog), the host's last feed and the hardware watchdog's own state (A7).
        /// </summary>
        /// <returns>The text's length, written to <paramref name="buffer"/> up to <paramref name="capacity"/>.</returns>
        public static int Status(char* buffer, int capacity)
        {
            ulong timeout = Volatile.Read(ref s_timeout), now = Tsc.Now;
            string text;
            if (timeout == 0)
                text = "off";
            else
            {
                ulong fed = Volatile.Read(ref s_hostFed);
                text = "on, " + (timeout / Tsc.Frequency).ToString() + " s; " + Volatile.Read(ref s_passes).ToString() + " passing checks, the last "
                    + Milliseconds(now, Volatile.Read(ref s_passedAt)) + " ago; the host fed it " + (fed == 0 ? "never (not watched)" : Milliseconds(now, fed) + " ago");
            }
            if (timeout != 0)
                text += "; " + NmiCheckState();
            text += "; " + Platform.HardwareWatchdog.State();
            int length = text.Length < capacity ? text.Length : capacity;
            for (int i = 0; i < length; i++)
                buffer[i] = text[i];
            return length;
        }

        private static string Milliseconds(ulong now, ulong at) => at == 0 || at > now ? "never" : (Tsc.TicksToNanoseconds(now - at) / 1_000_000).ToString() + " ms";

        /// <summary>The host is starting: it is watched from its first feed.</summary>
        public static void HostStarting()
        {
            Volatile.Write(ref s_hostFed, 0);
            Volatile.Write(ref s_hostRunning, 1);
        }

        /// <summary>The host's entry point returned: the recovery shell runs without it, so it is no longer watched.</summary>
        public static void HostEnded()
        {
            Volatile.Write(ref s_hostRunning, 0);
            if (Interlocked.Exchange(ref s_hostFed, 0) != 0 && On)
                Log.WriteLine("watchdog: the host ended; only the CPUs are watched");
        }

        /// <summary><c>hang=cpu</c> or <c>hang=host</c>: a hang for the watchdog's tier, a few seconds after boot.</summary>
        public static void StartTestHang()
        {
            string hang = CommandLine.Option("hang");
            if (hang == "cpu")
                Scheduler.Create(&SpinWithInterruptsOff, null, joinable: false);
            else if (hang == "all" && On)
                Scheduler.Create(&StopEveryCpu, null, joinable: false);
            else if (hang == "all")
                Log.WriteLine("watchdog test: hang=all ignored: the other CPUs stop in the watchdog's timer interrupts, and it is off");
            else if (hang == "host")
                s_hangHost = true;
        }

        private static void SpinWithInterruptsOff(void* argument)
        {
            Scheduler.Sleep(TestHangDelayMilliseconds);
            Cpu.DisableInterrupts();
            Log.Write("watchdog test: cpu ");
            Log.WriteDecimal((ulong)PerCpu.This->Index);
            Log.Write(" spins with interrupts off (hang=cpu), ");
            Log.WriteDecimal(Tsc.NanosecondsSinceBoot / 1_000_000);
            Log.WriteLine(" ms after boot");
            while (true)
                Cpu.Pause();
        }

        private static void StopEveryCpu(void* argument)
        {
            Scheduler.Sleep(TestHangDelayMilliseconds);
            Log.Write("watchdog test: every CPU stops with interrupts off in its next timer interrupt (hang=all), ");
            Log.WriteDecimal(Tsc.NanosecondsSinceBoot / 1_000_000);
            Log.WriteLine(" ms after boot");
            Volatile.Write(ref s_stopAll, 1);
            Cpu.DisableInterrupts();
            StopThisCpu();
        }

        /// <summary>One line per CPU, written whole so the lines of 16 CPUs do not interleave, then a spin that nothing ends.</summary>
        private static void StopThisCpu()
        {
            char* line = stackalloc char[48];
            int length = Append(line, 0, "watchdog test: cpu ");
            length = AppendDecimal(line, length, (ulong)PerCpu.This->Index);
            length = Append(line, length, " stopped\n");
            Log.Write(line, length);
            while (true)
                Cpu.Pause();
        }

        private static int Append(char* line, int length, string text)
        {
            foreach (char c in text)
                line[length++] = c;
            return length;
        }

        private static int AppendDecimal(char* line, int length, ulong value)
        {
            char* digits = stackalloc char[20];
            int count = 0;
            do
            {
                digits[count++] = (char)('0' + (int)(value % 10));
                value /= 10;
            } while (value != 0);
            while (count > 0)
                line[length++] = digits[--count];
            return length;
        }

        /// <remarks>Nothing once a reset armed the hardware watchdog: that ends a reset that does not take (Machine.Reboot).</remarks>
        private static void Check(InterruptFrame* frame, ulong now, ulong timeout)
        {
            Volatile.Write(ref s_checkedAt, now);
            if (Platform.HardwareWatchdog.ResetBackstopArmed)
                return;
            bool stalled = false;
            int cpus = Scheduler.CpuCount;
            for (int i = 0; i < cpus; i++)
                stalled |= Late(Volatile.Read(ref s_beats.At[i]), now, timeout);
            stalled |= Late(Volatile.Read(ref s_hostFed), now, timeout);
            if (stalled)
                Fire(frame, now, timeout);
            else
            {
                Platform.HardwareWatchdog.Feed();
                s_passes++;
                Volatile.Write(ref s_passedAt, now);
            }
            Reload.TrialBoot.ExpireIfDue();
        }

        private static bool Late(ulong at, ulong now, ulong timeout) => WatchdogPolicy.Late(at, now, timeout);

        /// <summary>Logs what stalled, dumps every CPU and thread, seals the boot record and resets; once.</summary>
        /// <remarks>
        /// A CPU is named once it has missed two beats, not only past the timeout: a host stalled behind a stuck CPU (its
        /// feeding thread queued there) can cross the timeout first, and the stuck CPU is then the cause to name.
        /// </remarks>
        private static void Fire(InterruptFrame* frame, ulong now, ulong timeout)
        {
            if (Interlocked.Exchange(ref s_fired, 1) != 0)
                return;
            ulong position = Log.HistoryEnd;
            ulong stuck = 2 * PeriodNanoseconds * Tsc.Frequency / 1_000_000_000;
            int cpus = Scheduler.CpuCount;
            for (int i = 0; i < cpus; i++)
                ReportLateCpu(i, now, stuck < timeout ? stuck : timeout);
            ulong fed = Volatile.Read(ref s_hostFed);
            if (Late(fed, now, timeout))
            {
                Log.Write("watchdog: the host has not fed the watchdog for ");
                Log.WriteDecimal(Tsc.TicksToNanoseconds(now - fed) / 1_000_000);
                Log.WriteLine(" ms");
            }
            Log.Write("watchdog: cpu ");
            Log.WriteDecimal((ulong)PerCpu.This->Index);
            Log.Write(" resets the machine, ");
            Log.WriteDecimal(Tsc.NanosecondsSinceBoot / 1_000_000);
            Log.WriteLine(" ms after boot");
            ThreadDump.DumpEveryCpu(frame);
            BootRecord.Fail(BootCause.Watchdog, position);
            Platform.Machine.Reboot();
        }
    }
}
