using System;
using System.Collections.Generic;

namespace OsNet.Ui.Text
{
    /// <summary>Where a glyph's mask lies in the atlas: its page, its rectangle, and its placement from the pen.</summary>
    public readonly record struct AtlasEntry(int Page, int X, int Y, int Width, int Height, int Left, int Top);

    /// <summary>A rectangle in pixels.</summary>
    public readonly record struct PixelRect(int X, int Y, int Width, int Height)
    {
        public bool IsEmpty => Width <= 0 || Height <= 0;

        public PixelRect Union(PixelRect other) => IsEmpty ? other : other.IsEmpty ? this
            : FromEdges(Math.Min(X, other.X), Math.Min(Y, other.Y), Math.Max(X + Width, other.X + other.Width), Math.Max(Y + Height, other.Y + other.Height));

        private static PixelRect FromEdges(int left, int top, int right, int bottom) => new PixelRect(left, top, right - left, bottom - top);
    }

    /// <summary>
    /// Glyph masks packed into square 8-bit pages (UI-Engine-Plan.md §4.6, §4.9): shelves of similar heights, filled left
    /// to right, a pixel of space around each mask so linear sampling never reaches a neighbour. The renderer uploads each
    /// page's dirty rectangle and clears it. Masks are keyed by font, glyph, size and subpixel position.
    /// </summary>
    /// <remarks>
    /// When every page is full the atlas starts again empty (<see cref="Generation"/> changes), and the renderer asks for
    /// the glyphs it draws anew: U1's pages hold far more glyphs than a screen shows, so this is rare, and simpler than
    /// evicting per glyph.
    /// </remarks>
    public sealed class GlyphAtlas
    {
        private const int Padding = 1;

        /// <summary>Heights round up to multiples of this, so a shelf serves glyphs of nearly its height.</summary>
        private const int ShelfStep = 4;

        private readonly List<byte[]> _pages = new List<byte[]>();
        private readonly List<PixelRect> _dirty = new List<PixelRect>();
        private readonly List<Shelf> _shelves = new List<Shelf>();
        private readonly Dictionary<GlyphKey, AtlasEntry> _entries = new Dictionary<GlyphKey, AtlasEntry>();
        private readonly GlyphRasterizer _rasterizer = new GlyphRasterizer();
        private int _nextShelfY;

        public GlyphAtlas(int pageSize = 1024, int maxPages = 4)
        {
            PageSize = pageSize;
            MaxPages = maxPages;
        }

        public int PageSize { get; }
        public int MaxPages { get; }
        public int PageCount => _pages.Count;
        public int GlyphCount => _entries.Count;

        /// <summary>Changes each time the atlas starts again empty: entries from before are gone.</summary>
        public int Generation { get; private set; }

        /// <summary>Subpixel positions: a glyph is rasterised at one of this many offsets within a pixel.</summary>
        public const int SubpixelSteps = 4;

        private sealed class Shelf(int page, int y, int height)
        {
            public int Page { get; } = page;
            public int Y { get; } = y;
            public int Height { get; } = height;
            public int NextX;
        }

        private readonly record struct GlyphKey(Font Font, int Glyph, int SizeIn64ths, int Subpixel);

        public ReadOnlySpan<byte> Page(int page) => _pages[page];

        /// <summary>The page's area written since the renderer last took it, and now clean.</summary>
        public PixelRect TakeDirty(int page)
        {
            PixelRect dirty = _dirty[page];
            _dirty[page] = default;
            return dirty;
        }

        /// <summary>
        /// The glyph's entry, rasterised and packed on first use; null for a glyph with no ink (a space). The pen's
        /// fractional x picks one of <see cref="SubpixelSteps"/> rasterisations.
        /// </summary>
        public AtlasEntry? Get(Font font, int glyph, float pixelsPerEm, float subpixelX)
        {
            int subpixel = (int)MathF.Floor((subpixelX - MathF.Floor(subpixelX)) * SubpixelSteps) % SubpixelSteps;
            var key = new GlyphKey(font, glyph, (int)MathF.Round(pixelsPerEm * 64), subpixel);
            if (_entries.TryGetValue(key, out AtlasEntry entry))
                return entry.Width == 0 ? null : entry;
            GlyphMask mask = _rasterizer.Rasterize(font, glyph, pixelsPerEm, (float)subpixel / SubpixelSteps);
            if (mask == null)
            {
                _entries[key] = default;
                return null;
            }
            if (mask.Width + 2 * Padding > PageSize || mask.Height + 2 * Padding > PageSize)
                throw new ArgumentOutOfRangeException(nameof(pixelsPerEm), "a glyph larger than an atlas page");
            if (!TryPlace(mask.Width + 2 * Padding, mask.Height + 2 * Padding, out int page, out int x, out int y))
            {
                Reset();
                TryPlace(mask.Width + 2 * Padding, mask.Height + 2 * Padding, out page, out x, out y);
            }
            x += Padding;
            y += Padding;
            byte[] pixels = _pages[page];
            for (int row = 0; row < mask.Height; row++)
                mask.Coverage.AsSpan(row * mask.Width, mask.Width).CopyTo(pixels.AsSpan((y + row) * PageSize + x));
            _dirty[page] = _dirty[page].Union(new PixelRect(x, y, mask.Width, mask.Height));
            entry = new AtlasEntry(page, x, y, mask.Width, mask.Height, mask.Left, mask.Top);
            _entries[key] = entry;
            return entry;
        }

        /// <summary>The first shelf of the rounded height with room, else a new shelf on the current page, else a new page.</summary>
        private bool TryPlace(int width, int height, out int page, out int x, out int y)
        {
            int shelfHeight = (height + ShelfStep - 1) / ShelfStep * ShelfStep;
            foreach (Shelf shelf in _shelves)
            {
                if (shelf.Height == shelfHeight && shelf.NextX + width <= PageSize)
                {
                    (page, x, y) = (shelf.Page, shelf.NextX, shelf.Y);
                    shelf.NextX += width;
                    return true;
                }
            }
            if (_pages.Count == 0 || _nextShelfY + shelfHeight > PageSize)
            {
                if (_pages.Count == MaxPages)
                {
                    (page, x, y) = (0, 0, 0);
                    return false;
                }
                _pages.Add(new byte[PageSize * PageSize]);
                _dirty.Add(default);
                _nextShelfY = 0;
            }
            var added = new Shelf(_pages.Count - 1, _nextShelfY, shelfHeight) { NextX = width };
            _shelves.Add(added);
            _nextShelfY += shelfHeight;
            (page, x, y) = (added.Page, 0, added.Y);
            return true;
        }

        private void Reset()
        {
            _entries.Clear();
            _shelves.Clear();
            _nextShelfY = 0;
            for (int page = 0; page < _pages.Count; page++)
            {
                Array.Clear(_pages[page]);
                _dirty[page] = new PixelRect(0, 0, PageSize, PageSize);
            }
            _nextShelfY = 0;
            while (_pages.Count > 1)
            {
                _pages.RemoveAt(_pages.Count - 1);
                _dirty.RemoveAt(_dirty.Count - 1);
            }
            Generation++;
        }
    }
}
