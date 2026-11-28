using System;

namespace OsNet.Ui.Paint
{
    /// <summary>Where a glyph's coverage mask lies in the cache's pages, and where it goes from the pen: <see cref="Left"/> px right, <see cref="Top"/> px up.</summary>
    public readonly record struct GlyphSprite(int Page, int X, int Y, int Width, int Height, int Left, int Top);

    /// <summary>
    /// The glyph port (UI-Engine-Plan.md §4.6, §4.9): coverage masks of a display list's glyphs, rasterised on first use
    /// into square 8-bit pages, which a renderer uploads as they change. Implemented by the text library.
    /// </summary>
    public interface IGlyphCache
    {
        /// <summary>
        /// The sprite of <paramref name="glyph"/> of text-port font <paramref name="font"/> at <paramref name="size"/> px,
        /// its pen <paramref name="subpixel"/> quarters of a pixel right of a whole pixel; false for a glyph with no ink.
        /// </summary>
        bool TryGet(int font, int glyph, float size, int subpixel, out GlyphSprite sprite);

        int PageSize { get; }
        int PageCount { get; }

        /// <summary>Changes when the cache starts again empty: sprites from before are gone and every page is new.</summary>
        int Generation { get; }

        ReadOnlySpan<byte> Page(int page);

        /// <summary>The page's area written since last taken (empty: Width 0), and now clean.</summary>
        PixelRect TakeDirty(int page);
    }
}
