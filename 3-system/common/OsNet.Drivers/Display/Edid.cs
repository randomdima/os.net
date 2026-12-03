using System;
using System.Collections.Generic;
using System.Text;

namespace OsNet.Drivers.Display
{
    /// <summary>
    /// A detailed timing descriptor (VESA E-EDID 1.4 §3.10.2, CTA-861's are the same): the mode's active and total pixels,
    /// its pixel clock, and the image size the display gives for it.
    /// </summary>
    /// <param name="PixelClockHertz">Whole 10 kHz steps, as the descriptor holds it.</param>
    /// <param name="WidthMillimetres">The addressable image's size (bytes 12–14); 0 when the descriptor gives none.</param>
    public sealed record EdidTiming(long PixelClockHertz, int Width, int Height, int HorizontalTotal, int VerticalTotal,
        int WidthMillimetres, int HeightMillimetres, bool Interlaced)
    {
        /// <summary>Where the timing was found: the base block, a CTA-861 extension, or a DisplayID type I or VII block.</summary>
        public string Source { get; init; } = "base block";

        /// <summary>The frame rate the timing implies: the pixel clock over the frame's total pixels, active and blanking.</summary>
        public int RefreshMillihertz => (int)((PixelClockHertz * 1000 + PixelsPerFrame / 2) / PixelsPerFrame);

        private long PixelsPerFrame => (long)HorizontalTotal * VerticalTotal;
    }

    /// <summary>The display range limits descriptor (E-EDID 1.4 §3.10.3.3), its EDID 1.4 255 offsets applied.</summary>
    public sealed record EdidRangeLimits(int MinimumVerticalHertz, int MaximumVerticalHertz, int MinimumHorizontalKilohertz, int MaximumHorizontalKilohertz, int MaximumPixelClockMegahertz);

    /// <summary>
    /// What a display says about itself in its EDID (VESA E-EDID 1.4, with CTA-861 extension blocks): who made it, its name,
    /// its size and its timings. The serial number (bytes 12–15 and a 0xFF descriptor) and free text (0xFE) are not read,
    /// so nothing that identifies the one unit leaves the parser.
    /// </summary>
    /// <param name="Manufacturer">The three-letter PNP ID (bytes 8–9).</param>
    /// <param name="Name">The display product name descriptor (0xFC); null when there is none.</param>
    /// <param name="WidthCentimetres">The basic block's screen size (bytes 21–22), whole centimetres; 0 for none, or when the
    /// other byte is an aspect ratio (E-EDID 1.4 §3.6.2: one of the two is 0).</param>
    /// <param name="Timings">Every detailed timing, the base block's first; E-EDID 1.3 and later make that one the preferred mode.</param>
    public sealed record EdidInfo(string Manufacturer, ushort ProductCode, string Name, int Version, int Revision,
        int WidthCentimetres, int HeightCentimetres, IReadOnlyList<EdidTiming> Timings)
    {
        /// <summary>The preferred mode: the first detailed timing; null when the block has none.</summary>
        public EdidTiming Preferred => Timings.Count > 0 ? Timings[0] : null;

        /// <summary>The bytes given, and the extension blocks the base block says follow (byte 126): fewer than it says means a firmware passed on only part.</summary>
        public int Bytes { get; init; }
        public int Extensions { get; init; }

        /// <summary>Each extension block present, by its tag (0x02 CTA-861, 0x70 DisplayID), or "bad checksum".</summary>
        public IReadOnlyList<string> ExtensionBlocks { get; init; } = [];

        /// <summary>The standard timings (bytes 38–53): size and a whole refresh rate of 60–123 Hz, no exact clock.</summary>
        public IReadOnlyList<(int Width, int Height, int Hertz)> StandardTimings { get; init; } = [];

        /// <summary>CTA-861 short video descriptors: the VICs the display lists (the native ones flagged in their bit 7 are given as is).</summary>
        public IReadOnlyList<int> VideoCodes { get; init; } = [];

        /// <summary>The range limits descriptor (0xFD): the vertical and horizontal rates the display takes and its fastest pixel clock; null when there is none.</summary>
        public EdidRangeLimits RangeLimits { get; init; }

        /// <summary>
        /// The visible area in millimetres for <paramref name="timing"/>: its own image size where it gives one whose shape
        /// is near the basic block's (the descriptor's millimetres are finer than the block's centimetres), else the basic
        /// block's, else (0, 0).
        /// </summary>
        /// <remarks>
        /// A descriptor's size that disagrees with the block by more than a centimetre and a fifth is not trusted: monitors
        /// that put an aspect ratio or a placeholder there (16×9 mm) agree with nothing.
        /// </remarks>
        public (int Width, int Height) SizeMillimetres(EdidTiming timing)
        {
            int blockWidth = WidthCentimetres * 10, blockHeight = HeightCentimetres * 10;
            if (timing is { WidthMillimetres: > 0, HeightMillimetres: > 0 }
                && (blockWidth == 0 || (Near(timing.WidthMillimetres, blockWidth) && Near(timing.HeightMillimetres, blockHeight))))
                return (timing.WidthMillimetres, timing.HeightMillimetres);
            return (blockWidth, blockHeight);

            static bool Near(int millimetres, int fromCentimetres) => Math.Abs(millimetres - fromCentimetres) <= Math.Max(10, fromCentimetres / 5);
        }

        /// <summary>The detailed timing with this active size and these totals; null when the display lists none (a mode it was given another way).</summary>
        public EdidTiming Find(int width, int height, int horizontalTotal, int verticalTotal)
        {
            foreach (EdidTiming timing in Timings)
            {
                if (timing.Width == width && timing.Height == height && timing.HorizontalTotal == horizontalTotal && timing.VerticalTotal == verticalTotal && !timing.Interlaced)
                    return timing;
            }
            return null;
        }

        /// <summary>The contract's view (<see cref="OsNet.Devices.DisplayIdentity"/>): the name, the preferred mode's size in millimetres, its resolution and rate.</summary>
        public OsNet.Devices.DisplayIdentity Identity()
        {
            (int width, int height) = SizeMillimetres(Preferred);
            return new OsNet.Devices.DisplayIdentity(Name ?? Manufacturer, width, height, Preferred?.Width ?? 0, Preferred?.Height ?? 0, Preferred?.RefreshMillihertz ?? 0);
        }

        /// <summary>The fastest rate any timing names: the detailed timings' exact ones, the standard timings', the range limits' top.</summary>
        public int HighestRefreshHertz
        {
            get
            {
                int highest = RangeLimits?.MaximumVerticalHertz ?? 0;
                foreach (EdidTiming timing in Timings)
                    highest = Math.Max(highest, (timing.RefreshMillihertz + 500) / 1000);
                foreach ((_, _, int hertz) in StandardTimings)
                    highest = Math.Max(highest, hertz);
                return highest;
            }
        }

        /// <summary>
        /// Everything the EDID offers, a line each: what arrived (bytes, the extensions the base block announces and those
        /// present), every timing with its exact rate and where it was found, the standard timings, the CTA video codes, the
        /// range limits.
        /// </summary>
        public IEnumerable<string> DescribeAll()
        {
            yield return $"edid: {Bytes} bytes; the base block announces {Extensions} extension block{(Extensions == 1 ? "" : "s")}, " +
                         (ExtensionBlocks.Count == 0 ? "none arrived" : $"{ExtensionBlocks.Count} arrived: {string.Join(", ", ExtensionBlocks)}");
            foreach (EdidTiming t in Timings)
                yield return FormattableString.Invariant($"edid: timing {t.Width}x{t.Height}{(t.Interlaced ? "i" : "")} at {t.RefreshMillihertz / 1000.0:F3} Hz, {t.PixelClockHertz / 1e6:0.###} MHz, {t.HorizontalTotal}x{t.VerticalTotal} total ({t.Source}{(t == Preferred ? ", preferred" : "")})");
            foreach ((int width, int height, int hertz) in StandardTimings)
                yield return $"edid: standard timing {width}x{height} at {hertz} Hz";
            if (VideoCodes.Count > 0)
                yield return $"edid: CTA-861 video codes (VICs) {string.Join(", ", VideoCodes)}";
            if (RangeLimits is { } r)
                yield return $"edid: range limits: vertical {r.MinimumVerticalHertz}-{r.MaximumVerticalHertz} Hz, horizontal {r.MinimumHorizontalKilohertz}-{r.MaximumHorizontalKilohertz} kHz, pixel clock up to {r.MaximumPixelClockMegahertz} MHz";
            yield return $"edid: the highest rate it names: {HighestRefreshHertz} Hz";
        }

        /// <summary>One line: maker, name, size, the preferred mode and its exact rate.</summary>
        public string Describe()
        {
            var text = new StringBuilder();
            text.Append(Name ?? "(no name)").Append(" (").Append(Manufacturer).Append(' ').Append(ProductCode.ToString("x4")).Append(", EDID ")
                .Append(Version).Append('.').Append(Revision).Append(')');
            (int width, int height) = SizeMillimetres(Preferred);
            text.Append(width > 0 && height > 0 ? FormattableString.Invariant($", {width}x{height} mm") : ", no size");
            if (Preferred is { } preferred)
            {
                text.Append(FormattableString.Invariant($", preferred {preferred.Width}x{preferred.Height} at {preferred.RefreshMillihertz / 1000.0:F3} Hz"))
                    .Append(FormattableString.Invariant($" ({preferred.PixelClockHertz / 1e6:0.###} MHz, {preferred.HorizontalTotal}x{preferred.VerticalTotal} total)"));
                if (width > 0 && height > 0)
                    text.Append(FormattableString.Invariant($", {Edid.Dpi(preferred.Width, preferred.Height, width, height):F0} dpi"));
            }
            if (Timings.Count > 1)
                text.Append(", ").Append(Timings.Count - 1).Append(" other timings");
            return text.ToString();
        }
    }

    /// <summary>Reads EDID 1.x blocks (VESA E-EDID).</summary>
    public static class Edid
    {
        private static ReadOnlySpan<byte> Header => [0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00];
        private const int BlockBytes = 128;
        private const int FirstDescriptor = 54, Descriptors = 4, DescriptorBytes = 18;
        private const byte ProductNameTag = 0xFC;
        private const byte CtaExtensionTag = 0x02, DisplayIdTag = 0x70, RangeLimitsTag = 0xFD;

        /// <summary>
        /// The base block and its extensions (CTA-861's detailed timings and video codes, DisplayID's type I and VII timings);
        /// null when the base block is short, lacks the header, or fails its checksum. An extension that fails its checksum
        /// is named, not read.
        /// </summary>
        public static EdidInfo Parse(ReadOnlySpan<byte> edid)
        {
            if (edid.Length < BlockBytes || !edid.StartsWith(Header) || !ChecksumHolds(edid[..BlockBytes]))
                return null;
            int letters = edid[8] << 8 | edid[9];
            string manufacturer = new string([Letter(letters >> 10), Letter(letters >> 5), Letter(letters)]);
            var timings = new List<EdidTiming>();
            string name = null;
            EdidRangeLimits limits = null;
            for (int i = 0; i < Descriptors; i++)
            {
                ReadOnlySpan<byte> descriptor = edid.Slice(FirstDescriptor + i * DescriptorBytes, DescriptorBytes);
                if (Timing(descriptor) is { } timing)
                    timings.Add(timing);
                else if (descriptor[3] == ProductNameTag)
                    name = Text(descriptor[5..]);
                else if (descriptor[3] == RangeLimitsTag)
                    limits = RangeLimits(descriptor);
            }
            var standard = new List<(int, int, int)>();
            for (int at = 38; at < 54; at += 2)
            {
                if (edid[at] is 0x00 or 0x01 && edid[at + 1] is 0x00 or 0x01)
                    continue;                                           // unused
                int width = (edid[at] + 31) * 8;
                int height = (edid[at + 1] >> 6) switch
                {
                    0 => edid[18] == 1 && edid[19] < 3 ? width : width * 10 / 16,   // 1:1 before EDID 1.3, 16:10 since
                    1 => width * 3 / 4,
                    2 => width * 4 / 5,
                    _ => width * 9 / 16,
                };
                standard.Add((width, height, (edid[at + 1] & 0x3F) + 60));
            }
            var blocks = new List<string>();
            var codes = new List<int>();
            int extensions = edid[126];
            for (int block = 1; block <= extensions && (block + 1) * BlockBytes <= edid.Length; block++)
            {
                ReadOnlySpan<byte> extension = edid.Slice(block * BlockBytes, BlockBytes);
                if (!ChecksumHolds(extension))
                    blocks.Add($"0x{extension[0]:x2} (bad checksum)");
                else if (extension[0] == CtaExtensionTag)
                {
                    blocks.Add($"CTA-861 revision {extension[1]}");
                    Cta(extension, timings, codes);
                }
                else if (extension[0] == DisplayIdTag)
                {
                    blocks.Add($"DisplayID {extension[1] >> 4}.{extension[1] & 0xF}");
                    DisplayId(extension[1..], timings);
                }
                else
                    blocks.Add($"0x{extension[0]:x2}");
            }
            int widthCm = edid[21], heightCm = edid[22];
            if (widthCm == 0 || heightCm == 0)
                widthCm = heightCm = 0;
            return new EdidInfo(manufacturer, (ushort)(edid[10] | edid[11] << 8), name, edid[18], edid[19], widthCm, heightCm, timings)
            {
                Bytes = edid.Length, Extensions = extensions, ExtensionBlocks = blocks, StandardTimings = standard, VideoCodes = codes, RangeLimits = limits,
            };

            static char Letter(int code) => (char)('A' - 1 + (code & 0x1F));
        }

        /// <summary>E-EDID 1.4 §3.10.3.3: rates in bytes 5–8, each +255 when byte 4's flags say; the pixel clock in 10 MHz steps at byte 9.</summary>
        private static EdidRangeLimits RangeLimits(ReadOnlySpan<byte> d)
            => new(d[5] + ((d[4] & 0x03) == 0x03 ? 255 : 0), d[6] + ((d[4] & 0x02) != 0 ? 255 : 0),
                   d[7] + ((d[4] & 0x0C) == 0x0C ? 255 : 0), d[8] + ((d[4] & 0x08) != 0 ? 255 : 0), d[9] * 10);

        /// <summary>
        /// CTA-861 §7.5: the data block collection from byte 4 to the offset in byte 2 (short video descriptors in tag 2
        /// blocks), then detailed timings to the padding before the checksum.
        /// </summary>
        private static void Cta(ReadOnlySpan<byte> extension, List<EdidTiming> timings, List<int> codes)
        {
            int end = Math.Min((int)extension[2], BlockBytes - 1);
            for (int at = 4; at < end;)
            {
                int tag = extension[at] >> 5, length = extension[at] & 0x1F;
                if (tag == 2)
                {
                    for (int i = 1; i <= length && at + i < end; i++)
                        codes.Add(extension[at + i]);
                }
                at += 1 + length;
            }
            for (int at = extension[2]; at >= 4 && at + DescriptorBytes <= BlockBytes - 1; at += DescriptorBytes)
            {
                if (Timing(extension.Slice(at, DescriptorBytes)) is not { } timing)
                    break;
                timings.Add(timing with { Source = "CTA-861" });
            }
        }

        /// <summary>
        /// A DisplayID section (1.3 §2, 2.0 §2): version, payload length, product type, extension count, then data blocks of
        /// tag, revision, length. Type I detailed timings (tag 0x03, DisplayID 1.3 §4.4.1) and type VII (tag 0x22, 2.0 §4.4)
        /// are 20 bytes each; their pixel clocks count 10 kHz and 1 kHz steps, less one, and every size is less one.
        /// </summary>
        private static void DisplayId(ReadOnlySpan<byte> section, List<EdidTiming> timings)
        {
            int end = Math.Min(4 + section[1], section.Length);
            for (int at = 4; at + 3 <= end;)
            {
                int tag = section[at], length = section[at + 2];
                if (at + 3 + length > end)
                    break;
                if (tag is 0x03 or 0x22)
                {
                    for (int d = at + 3; d + 20 <= at + 3 + length; d += 20)
                    {
                        ReadOnlySpan<byte> t = section.Slice(d, 20);
                        long clock = (t[0] | t[1] << 8 | t[2] << 16) + 1L;
                        int width = (t[4] | t[5] << 8) + 1, horizontalBlank = (t[6] | t[7] << 8) + 1;
                        int height = (t[12] | t[13] << 8) + 1, verticalBlank = (t[14] | t[15] << 8) + 1;
                        timings.Add(new EdidTiming(clock * (tag == 0x03 ? 10_000L : 1_000L), width, height, width + horizontalBlank, height + verticalBlank, 0, 0, (t[3] & 0x10) != 0)
                        {
                            Source = tag == 0x03 ? "DisplayID type I" : "DisplayID type VII",
                        });
                    }
                }
                at += 3 + length;
            }
        }

        /// <summary>A detailed timing; null for a display descriptor (pixel clock 0) or a timing with no size.</summary>
        private static EdidTiming Timing(ReadOnlySpan<byte> d)
        {
            int clock = d[0] | d[1] << 8;
            if (clock == 0)
                return null;
            int width = d[2] | (d[4] & 0xF0) << 4, horizontalBlank = d[3] | (d[4] & 0x0F) << 8;
            int height = d[5] | (d[7] & 0xF0) << 4, verticalBlank = d[6] | (d[7] & 0x0F) << 8;
            if (width == 0 || height == 0)
                return null;
            return new EdidTiming(clock * 10_000L, width, height, width + horizontalBlank, height + verticalBlank,
                d[12] | (d[14] & 0xF0) << 4, d[13] | (d[14] & 0x0F) << 8, (d[17] & 0x80) != 0);
        }

        /// <summary>A descriptor's text: up to 13 ASCII characters, ended by a line feed.</summary>
        private static string Text(ReadOnlySpan<byte> bytes)
        {
            var text = new StringBuilder();
            foreach (byte b in bytes)
            {
                if (b == 0x0A)
                    break;
                text.Append(b is >= 0x20 and < 0x7F ? (char)b : '?');
            }
            string trimmed = text.ToString().Trim();
            return trimmed.Length > 0 ? trimmed : null;
        }

        private static bool ChecksumHolds(ReadOnlySpan<byte> block)
        {
            byte sum = 0;
            foreach (byte b in block)
                sum += b;
            return sum == 0;
        }

        /// <summary>Pixels along the diagonal per inch of it.</summary>
        public static double Dpi(int width, int height, int widthMillimetres, int heightMillimetres)
            => Math.Sqrt((double)width * width + (double)height * height) / Math.Sqrt((double)widthMillimetres * widthMillimetres + (double)heightMillimetres * heightMillimetres) * 25.4;

        /// <summary>The first detailed timing descriptor's active size, which EDID 1.3 and later make the preferred mode.</summary>
        /// <returns>False for a block that is too short, lacks the header, or starts with a display descriptor instead.</returns>
        /// <remarks>The checksum is not checked, as before <see cref="Parse"/>: QEMU's blocks are read this way.</remarks>
        public static bool TryPreferredMode(ReadOnlySpan<byte> edid, out int width, out int height)
        {
            EdidTiming timing = FirstTiming(edid);
            (width, height) = timing == null ? (0, 0) : (timing.Width, timing.Height);
            return timing != null;
        }

        /// <summary>The preferred mode's refresh rate in millihertz (<see cref="EdidTiming.RefreshMillihertz"/>).</summary>
        /// <returns>False where <see cref="TryPreferredMode"/> is.</returns>
        public static bool TryRefreshMillihertz(ReadOnlySpan<byte> edid, out int millihertz)
        {
            EdidTiming timing = FirstTiming(edid);
            millihertz = timing?.RefreshMillihertz ?? 0;
            return millihertz > 0;
        }

        private static EdidTiming FirstTiming(ReadOnlySpan<byte> edid)
            => edid.Length >= BlockBytes && edid.StartsWith(Header) ? Timing(edid.Slice(FirstDescriptor, DescriptorBytes)) : null;
    }
}
