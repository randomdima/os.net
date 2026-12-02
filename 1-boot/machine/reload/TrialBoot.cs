using System.Threading;
using OsNet.Kernel.Boot;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Threading;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Reload
{
    /// <summary>
    /// A reloaded boot on trial (Remote-Diagnostics-Plan.md §3.6, layers 2 and 3): <c>reload.trial=SECONDS</c> on its command
    /// line resets the machine unless <c>confirm</c> comes in time, and a panic during the trial resets after a few seconds
    /// instead of halting. Any reset brings back the machine's own image: the stick, or in QEMU the ISO it started from.
    /// </summary>
    internal static unsafe class TrialBoot
    {
        private const ulong PanicHoldMicroseconds = 5_000_000;
        private const ulong WatcherStackBytes = 16 * 1024;

        /// <summary>The TSC at which the trial ends; 0 when not on trial, or confirmed.</summary>
        private static ulong s_deadline;

        public static bool Active => Volatile.Read(ref s_deadline) != 0;

        /// <summary>At boot, once threads run.</summary>
        public static void Start()
        {
            if (!CommandLine.TryNumber("reload.trial", out ulong seconds) || seconds == 0)
                return;
            Volatile.Write(ref s_deadline, Tsc.Now + seconds * Tsc.Frequency);
            Log.Write("reload: on trial: `confirm` within ");
            Log.WriteDecimal(seconds);
            Log.WriteLine(" s, or the machine resets");
            Scheduler.Create(&Watch, null, joinable: false, WatcherStackBytes);
        }

        /// <summary>OsNetHost_ReloadConfirm: ends the trial; 1 if there was one, 0 if not.</summary>
        public static int Confirm()
        {
            if (Interlocked.Exchange(ref s_deadline, 0) == 0)
                return 0;
            Log.WriteLine("reload: boot confirmed");
            return 1;
        }

        /// <summary>OsNetHost_ReloadTrial: whole seconds left in the trial; -1 when not on trial.</summary>
        public static int SecondsLeft()
        {
            ulong deadline = Volatile.Read(ref s_deadline), now = Tsc.Now;
            return deadline == 0 ? -1 : deadline <= now ? 0 : (int)((deadline - now) / Tsc.Frequency);
        }

        /// <summary>
        /// From a panic, once it is reported and sealed in the boot record: on a trial, or on a boot that runs the watchdog,
        /// holds it on the screen a few seconds, then resets. The command line decides (<see cref="Watchdog.Requested"/>), so a
        /// panic before the watchdog or the trial has started resets too (Remote-Diagnostics-Plan.md §9, A9).
        /// </summary>
        public static void ResetAfterPanic()
        {
            if (Active)
                Log.WriteLine("reload: panic on trial: resetting in 5 s");
            else if (Watchdog.On || Watchdog.Requested)
                Log.WriteLine("watchdog: panic on a boot that runs the watchdog: resetting in 5 s");
            else
                return;
            Tsc.SpinMicroseconds(PanicHoldMicroseconds);
            Platform.Machine.Reboot();
        }

        /// <summary>Resets if the trial's deadline has passed: from its own thread, and from the watchdog's check, which needs no thread.</summary>
        public static void ExpireIfDue()
        {
            ulong deadline = Volatile.Read(ref s_deadline);
            if (deadline == 0 || Tsc.Now < deadline || Interlocked.CompareExchange(ref s_deadline, 0, deadline) != deadline)
                return;
            ulong position = Log.HistoryEnd;
            Log.WriteLine("reload: trial expired; resetting");
            BootRecord.Fail(BootCause.TrialExpired, position);
            Platform.Machine.Reboot();
        }

        private static void Watch(void* argument)
        {
            while (Volatile.Read(ref s_deadline) != 0)
            {
                ExpireIfDue();
                Scheduler.Sleep(500);
            }
        }
    }
}
