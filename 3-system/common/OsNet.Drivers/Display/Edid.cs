using System;

namespace OsNet.Drivers.Display
{
    /// <summary>What the display reads from an EDID 1.x block (VESA E-EDID): its preferred mode and that mode's refresh rate.</summary>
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

        /// <summary>
        /// The preferred mode's refresh rate in millihertz: the first detailed timing's pixel clock over its total pixels
        /// per frame, active and blanking.
        /// </summary>
        /// <returns>False where <see cref="TryPreferredMode"/> is, or the timing's totals are 0.</returns>
        public static bool TryRefreshMillihertz(ReadOnlySpan<byte> edid, out int millihertz)
        {
            millihertz = 0;
            if (!TryPreferredMode(edid, out int width, out int height))
                return false;
            ReadOnlySpan<byte> timing = edid.Slice(FirstDetailedTiming, 18);
            long pixelClockHertz = (timing[0] | timing[1] << 8) * 10_000L;
            int horizontalBlank = timing[3] | (timing[4] & 0x0F) << 8;
            int verticalBlank = timing[6] | (timing[7] & 0x0F) << 8;
            long pixelsPerFrame = (long)(width + horizontalBlank) * (height + verticalBlank);
            millihertz = (int)((pixelClockHertz * 1000 + pixelsPerFrame / 2) / pixelsPerFrame);
            return millihertz > 0;
        }
    }
}
