namespace OsNet.Kernel.Platform
{
    /// <summary>
    /// The values the FCH watchdog's driver writes (<see cref="AmdFch"/>; Remote-Diagnostics-Plan.md §9, A6's register
    /// table): pure, shared with the unit tests.
    /// </summary>
    /// <remarks>
    /// WDTx00's bit 1 (fired) is write-1-to-clear and bit 3 (disabled) read-only; bits 4–6 and 8–31 are kept as read.
    /// Starting takes two writes, run and then trigger: one write with both does not start the count.
    /// </remarks>
    internal static class FchWatchdogBits
    {
        /// <summary>PMx00 byte 0, bit 7 <c>WatchdogTmrEn</c>: decodes 0xFEB00000 and turns the watchdog's hardware on.</summary>
        public const byte DecodeTimerEnable = 1 << 7;
        /// <summary>PMx00 byte 3: bits 1:0 the resolution (3 = 1 s), bits 3:2 the watchdog's disable (0 = enabled).</summary>
        public const byte ResolutionMask = 0x03, ResolutionSecond = 0x03, DisableMask = 0x0C;

        public const uint Run = 1u << 0, Fired = 1u << 1, ActionPowerOff = 1u << 2, Disabled = 1u << 3, Trigger = 1u << 7;
        public const ulong MaxCount = 0xFFFF;

        /// <summary>PMx00 byte 3 for the watchdog: 1 s resolution, not disabled, its other bits as found.</summary>
        public static byte DecodeByte3(byte found) => (byte)((found & ~(ResolutionMask | DisableMask)) | ResolutionSecond);

        /// <summary>WDTx00 stopped, with the reset action; the fired bit is cleared when <paramref name="clearFired"/>.</summary>
        public static uint Stopped(uint control, bool clearFired) => (control & ~(Run | Fired | ActionPowerOff | Trigger)) | (clearFired ? control & Fired : 0);

        /// <summary>WDTx00 running with the reset action; the fired bit left alone.</summary>
        public static uint Running(uint control) => (control & ~(Fired | ActionPowerOff | Trigger)) | Run;

        /// <summary>WDTx00 to restart the count from WDTx04, while running.</summary>
        public static uint Feed(uint control) => Running(control) | Trigger;

        /// <summary>WDTx04 for <paramref name="seconds"/> at 1 s resolution, at most 0xFFFF (18 h).</summary>
        public static uint Count(ulong seconds) => (uint)(seconds == 0 ? 1 : seconds > MaxCount ? MaxCount : seconds);
    }
}
