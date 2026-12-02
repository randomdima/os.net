namespace OsNet.Kernel.Platform
{
    /// <summary>
    /// The values <see cref="I6300Esb"/> writes: pure, shared with the unit tests. The register layout is Intel's 6300ESB
    /// datasheet as Linux's <c>i6300esb.c</c> and QEMU's <c>wdt_i6300esb.c</c> use it.
    /// </summary>
    /// <remarks>
    /// The count runs in two stages of the same preload; the first one's end raises nothing (interrupt type 3), the second
    /// one's resets. At the 1 kHz clock (PCI clock / 2^15, 0.983 ms at 33 MHz) a preload of <c>seconds &lt;&lt; 9</c> is
    /// half the time per stage, so both stages together take <c>seconds</c>.
    /// </remarks>
    internal static class I6300EsbBits
    {
        /// <summary>PCI configuration: the config word (bit 5 clear: reset on the second stage; bit 2 clear: 1 kHz; bits 1:0 = 3: no interrupt).</summary>
        public const int ConfigRegister = 0x60;
        public const ushort ConfigResetNoInterrupt = 0x0003;
        /// <summary>PCI configuration: the lock byte; bit 1 enables the count, bit 0 locks it until reset (never set here).</summary>
        public const int LockRegister = 0x68;
        public const byte LockEnable = 1 << 1, LockLocked = 1 << 0;

        /// <summary>BAR 0: the two stages' preloads (32-bit, 20 bits used) and the reload register (16-bit).</summary>
        public const int Timer1 = 0x00, Timer2 = 0x04, ReloadRegister = 0x0C;
        /// <summary>The reload register: the two-write unlock before each write to a preload or to itself.</summary>
        public const ushort Unlock1 = 0x80, Unlock2 = 0x86;
        /// <summary>The reload register: restart the count (bit 8); the last reset was this watchdog's (bit 9, write 1 to clear).</summary>
        public const ushort ReloadCount = 1 << 8, TimedOut = 1 << 9;

        public const uint MaxPreload = 0xF_FFFF;

        /// <summary>Each stage's preload for <paramref name="seconds"/> in all, at most 20 bits (about 2060 s).</summary>
        public static uint Preload(ulong seconds) => seconds == 0 ? 1u << 9 : seconds > MaxPreload >> 9 ? MaxPreload : (uint)(seconds << 9);
    }
}
