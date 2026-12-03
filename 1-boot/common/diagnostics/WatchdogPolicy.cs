namespace OsNet.Kernel.Diagnostics
{
    /// <summary>
    /// When the watchdogs run and for how long (Remote-Diagnostics-Plan.md §3.6, layer 4; A6): the software watchdog's rule
    /// from a command line, and the FCH hardware watchdog's timeouts derived from it. Pure, shared with the unit tests.
    /// </summary>
    /// <remarks>
    /// The hardware watchdog runs exactly while the software one does and is fed by the software one's passing checks, so
    /// it fires only when the software one cannot: every CPU stuck with interrupts off (which the NMI check resets first,
    /// A10), or a stalled memory fabric.
    /// </remarks>
    internal static class WatchdogPolicy
    {
        /// <summary>The software watchdog's timeout on a trial boot without <c>watchdog=</c>.</summary>
        public const ulong DefaultSeconds = 10;

        /// <summary>
        /// What the hardware watchdog allows beyond the software one's timeout: the software watchdog's own reset (the NMI
        /// dump of every CPU onto the screen, the seal, the reset paths) must end before the hardware one fires.
        /// </summary>
        public const ulong HardwareMarginSeconds = 20;

        /// <summary>
        /// The hardware watchdog's timeout across a reload's jump, and from a guarded boot's arming before its application
        /// processors start (<c>Watchdog.ArmHardwareForBoot</c>), until <c>watchdog: on</c> sets its own: the new
        /// nucleus's start, the GC heap's mapping and every CPU's bring-up (a few seconds on the device).
        /// </summary>
        public const ulong HandOverSeconds = 60;

        /// <summary>
        /// The hardware watchdog's timeout once a reset begins (<c>Machine.Reboot</c>, A7): a reset way that hangs or does
        /// nothing ends in a hardware reset this long after.
        /// </summary>
        /// <remarks>
        /// Short against a person's visit, long enough for an agent to replace a boot that never feeds it, should a reset not
        /// stop the FCH watchdog (a 0xCF9 reset does on the device; the watchdog's own is Tech-Debt S98's): the stick answers 26 s after a reset, and a reload of the whole
        /// image takes about 35 s on the device (A1–A5 on the device), so a nucleus that stops or re-arms it starts about a
        /// minute after the reset.
        /// </remarks>
        public const ulong ResetBackstopSeconds = 120;

        /// <summary>
        /// The software watchdog's timeout for a boot with <paramref name="commandLine"/>, 0 for off: the first
        /// <c>watchdog=SECONDS</c> (a value that is not a number, <c>off</c>, turns it off), else
        /// <see cref="DefaultSeconds"/> on a trial (the first <c>reload.trial=</c> above 0), else off.
        /// </summary>
        /// <remarks>The nucleus takes a name's first value (<c>CommandLine.TryNumber</c>); this reads it the same way.</remarks>
        public static ulong SoftwareSeconds(string commandLine)
        {
            if (TryFirst(commandLine, "watchdog", out string watchdog))
                return TryParse(watchdog, out ulong seconds) ? seconds : 0;
            return TryFirst(commandLine, "reload.trial", out string trial) && TryParse(trial, out ulong trialSeconds) && trialSeconds != 0
                ? DefaultSeconds : 0;
        }

        /// <summary>The hardware watchdog's timeout while the software one runs with <paramref name="softwareSeconds"/>.</summary>
        public static ulong HardwareSeconds(ulong softwareSeconds) => softwareSeconds + HardwareMarginSeconds;

        /// <summary>
        /// Whether <paramref name="at"/> (a TSC; 0 for never) lies more than <paramref name="timeout"/> before
        /// <paramref name="now"/>. A time after <paramref name="now"/>, written by another CPU since it read the TSC, is not late.
        /// </summary>
        public static bool Late(ulong at, ulong now, ulong timeout) => at != 0 && now > at && now - at > timeout;

        /// <summary>
        /// How long after the NMI check's counter NMI an NMI without an overflow is taken for that counter's own, arriving
        /// late (A10): as Linux's <c>perf_nmi_window</c> on AMD (<c>amd_pmu_adjust_nmi_window</c>), so it starts no hang dump.
        /// </summary>
        public const ulong LateCounterNmiMilliseconds = 100;

        private static bool TryFirst(string commandLine, string name, out string value)
        {
            value = null;
            if (commandLine == null)
                return false;
            foreach (string word in commandLine.Split(' '))
            {
                if (word.Length > name.Length && word[name.Length] == '=' && word.StartsWith(name, System.StringComparison.Ordinal))
                {
                    value = word.Substring(name.Length + 1);
                    return true;
                }
            }
            return false;
        }

        /// <summary>Decimal, or hexadecimal after <c>0x</c>, as <c>CommandLine.TryNumber</c> reads it.</summary>
        private static bool TryParse(string text, out ulong value)
        {
            value = 0;
            ulong radix = 10;
            int start = 0;
            if (text.Length > 2 && text[0] == '0' && (text[1] == 'x' || text[1] == 'X'))
            {
                radix = 16;
                start = 2;
            }
            for (int i = start; i < text.Length; i++)
            {
                char c = text[i];
                int d = c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : 99;
                if ((ulong)d >= radix)
                    return false;
                value = value * radix + (ulong)d;
            }
            return true;
        }
    }
}
