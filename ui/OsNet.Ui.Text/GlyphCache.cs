using System;
using OsNet.Ui.Paint;

namespace OsNet.Ui.Text
{
    /// <summary>The glyph port over a <see cref="GlyphAtlas"/>, for the fonts of a <see cref="TextPort"/>.</summary>
    public sealed class GlyphCache(TextPort text, GlyphAtlas atlas) : IGlyphCache
    {
        public GlyphCache(TextPort text) : this(text, new GlyphAtlas())
        {
        }

        public int PageSize => atlas.PageSize;
        public int PageCount => atlas.PageCount;
        public int Generation => atlas.Generation;

        public bool TryGet(int font, int glyph, float size, int subpixel, out GlyphSprite sprite)
        {
            AtlasEntry? entry = atlas.Get(text.Font(font), glyph, size, (float)subpixel / PlacedGlyph.SubpixelSteps);
            if (entry is not AtlasEntry e)
            {
                sprite = default;
                return false;
            }
            sprite = new GlyphSprite(e.Page, e.X, e.Y, e.Width, e.Height, e.Left, e.Top);
            return true;
        }

        public ReadOnlySpan<byte> Page(int page) => atlas.Page(page);

        public Paint.PixelRect TakeDirty(int page)
        {
            Text.PixelRect dirty = atlas.TakeDirty(page);
            return new Paint.PixelRect(dirty.X, dirty.Y, dirty.Width, dirty.Height);
        }
    }
}
