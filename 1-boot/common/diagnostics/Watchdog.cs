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
    /// <para>On for a reloaded boot on trial (<see cref="DefaultSeconds"/>), for its whole run, not just the trial; on any
    /// boot with <c>watchdog=SECONDS</c>; off with <c>watchdog=off</c>. A boot with it on also resets after a panic.</para>
    /// <para>It needs one CPU still taking interrupts: every CPU stuck with interrupts off is the FCH hardware watchdog's
    /// case. The host is watched from its first feed until it ends; before that, a trial's deadline bounds it.</para>
    /// <para>Test switches: <c>hang=cpu</c> spins a CPU with interrupts off, and <c>hang=host</c> blocks the host's
    /// feeding thread, a few seconds after boot.</para>
    /// </remarks>
    internal static unsafe class Watchdog
    {
        public const ulong DefaultSeconds = 10;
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
        /// <summary>The TSC at the host's last feed; 0 while the host is not watched.</summary>
        private static ulong s_hostFed;
        private static int s_hostRunning;
        private static int s_fired;
        private static bool s_hangHost;
        private static int s_feeds;

        public static bool On => Volatile.Read(ref s_timeout) != 0;

        /// <summary>At boot, once every CPU is online and takes interrupts, after the trial started.</summary>
        public static void Start()
        {
            ulong seconds = DefaultSeconds;
            if (CommandLine.HasOption("watchdog"))
            {
                if (!CommandLine.TryNumber("watchdog", out seconds) || seconds == 0)
                {
                    Log.WriteLine("watchdog: off (watchdog=off)");
                    return;
                }
            }
            else if (!Reload.TrialBoot.Active)
                return;
            ulong now = Tsc.Now;
            for (int i = 0; i < Scheduler.MaxCpus; i++)
                s_beats.At[i] = now;
            Volatile.Write(ref s_nextCheck, now + PeriodNanoseconds * Tsc.Frequency / 1_000_000_000);
            Volatile.Write(ref s_timeout, seconds * Tsc.Frequency);
            Log.Write("watchdog: on: a CPU that takes no timer interrupt, or a host that stops feeding it, for ");
            Log.WriteDecimal(seconds);
            Log.WriteLine(" s resets the machine");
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

        private static void Check(InterruptFrame* frame, ulong now, ulong timeout)
        {
            bool stalled = false;
            int cpus = Scheduler.CpuCount;
            for (int i = 0; i < cpus; i++)
                stalled |= Late(Volatile.Read(ref s_beats.At[i]), now, timeout);
            stalled |= Late(Volatile.Read(ref s_hostFed), now, timeout);
            if (stalled)
                Fire(frame, now, timeout);
            Reload.TrialBoot.ExpireIfDue();
        }

        private static bool Late(ulong at, ulong now, ulong timeout) => at != 0 && now > at && now - at > timeout;

        /// <summary>Logs what stalled, dumps every CPU and thread, seals the boot record and resets; once.</summary>
        private static void Fire(InterruptFrame* frame, ulong now, ulong timeout)
        {
            if (Interlocked.Exchange(ref s_fired, 1) != 0)
                return;
            ulong position = Log.HistoryEnd;
            int cpus = Scheduler.CpuCount;
            for (int i = 0; i < cpus; i++)
            {
                ulong beat = Volatile.Read(ref s_beats.At[i]);
                if (!Late(beat, now, timeout))
                    continue;
                Log.Write("watchdog: cpu ");
                Log.WriteDecimal((ulong)i);
                Log.Write(" has taken no timer interrupt for ");
                Log.WriteDecimal(Tsc.TicksToNanoseconds(now - beat) / 1_000_000);
                Log.WriteLine(" ms");
            }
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
