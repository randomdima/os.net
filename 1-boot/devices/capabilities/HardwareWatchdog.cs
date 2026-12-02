using OsNet.Kernel.Diagnostics;

namespace OsNet.Kernel.Platform
{
    /// <summary>
    /// The machine's hardware watchdog, whichever it has: the AMD FCH's on the device (<see cref="AmdFch"/>), Intel's 6300ESB
    /// under QEMU when the tier adds one (<see cref="I6300Esb"/>), else none and every call does nothing
    /// (Remote-Diagnostics-Plan.md A6, A7).
    /// </summary>
    /// <remarks>
    /// It runs while the software watchdog runs, fed by its passing checks (<see cref="Watchdog"/>), and from the moment a
    /// reset begins (<see cref="ArmForReset"/>), so that a reset way that hangs still ends in a reset.
    /// </remarks>
    internal static class HardwareWatchdog
    {
        public static void Start(ulong seconds, string what = "armed")
        {
            AmdFch.StartWatchdog(seconds, what);
            I6300Esb.Start(seconds, what);
        }

        /// <summary>From the software watchdog's passing check; nothing once a reset armed it: that count runs out.</summary>
        public static void Feed()
        {
            if (ResetBackstopArmed)
                return;
            AmdFch.FeedWatchdog();
            I6300Esb.Feed();
        }

        /// <summary>Before a reload's jump: the new nucleus's start is covered when its boot runs a watchdog (<paramref name="nextSeconds"/> above 0).</summary>
        public static void HandOver(ulong nextSeconds)
        {
            AmdFch.HandOverWatchdog(nextSeconds);
            if (nextSeconds == 0)
                I6300Esb.StopIfRunning("the new boot runs no watchdog");
            else
                I6300Esb.Start(WatchdogPolicy.HandOverSeconds, "handed over");
        }

        /// <summary>For the shell's <c>watchdog</c>: the hardware watchdog's own reading, or that there is none.</summary>
        public static string State() => AmdFch.WatchdogState() ?? I6300Esb.State() ?? "no hardware watchdog";

        public static void StopIfRunning(string why)
        {
            AmdFch.StopWatchdogIfRunning(why);
            I6300Esb.StopIfRunning(why);
        }

        private static int s_armedForReset;
        private static int s_backstop;

        /// <summary>A reset began and a hardware watchdog was armed to end it: the software watchdog then stands aside.</summary>
        public static bool ResetBackstopArmed => System.Threading.Volatile.Read(ref s_backstop) != 0;

        /// <summary>From <see cref="Machine.Reboot"/>, interrupts off, before the first reset way; once.</summary>
        /// <remarks>
        /// Once, and unfed from then on: a reset that hangs on one CPU is seen by the software watchdog on the others, whose
        /// passing checks or own reset must not put the backstop off; nor does its hang dump, which would outgrow what the
        /// sealed record's checksum leaves out (<see cref="Diagnostics.Watchdog"/>).
        /// </remarks>
        public static void ArmForReset(ulong seconds)
        {
            if (System.Threading.Interlocked.Exchange(ref s_armedForReset, 1) != 0)
                return;
            bool armed = AmdFch.ArmForReset(seconds);
            armed |= I6300Esb.Start(seconds, "armed for the reset");
            System.Threading.Volatile.Write(ref s_backstop, armed ? 1 : 0);
        }
    }
}
