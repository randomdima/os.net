using System;

namespace OsNet.Drivers.Display
{
    /// <summary>What the display reads from an EDID 1.x block (VESA E-EDID): its preferred mode.</summary>
    public static class Edid
    {
        private static ReadOnlySpan<byte> Header => [0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00];
        private const int FirstDetailedTiming = 54;

        /// <summary>The first detailed timing descriptor's active size, which EDID 1.3 and later make the preferred mode.</summary>
        /// <returns>False for a block that is too short, lacks the header, or starts with a display descriptor instead.</returns>
        public static bool TryPreferredMode(ReadOnlySpan<byte> edid, out int width, out int height)
        {
            width = height = 0;
            if (edid.Length < 128 || !edid.StartsWith(Header))
                return false;
            ReadOnlySpan<byte> timing = edid.Slice(FirstDetailedTiming, 18);
            if (timing[0] == 0 && timing[1] == 0)          // pixel clock 0: a display descriptor, not a timing
                return false;
            width = timing[2] | (timing[4] & 0xF0) << 4;
            height = timing[5] | (timing[7] & 0xF0) << 4;
            return width > 0 && height > 0;
        }
    }
}
