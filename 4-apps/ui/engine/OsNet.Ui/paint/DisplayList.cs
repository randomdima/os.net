using System;
using System.Collections.Generic;
using OsNet.Ui.Dom;

namespace OsNet.Ui.Paint
{
    /// <summary>A rectangle in whole device pixels, snapped as Chromium snaps a box: edges rounded, so the size follows them.</summary>
    public readonly record struct PixelRect(int X, int Y, int Width, int Height)
    {
        public int Right => X + Width;
        public int Bottom => Y + Height;
    }

    /// <summary>A corner's radii in px, horizontal and vertical (CSS Backgrounds 3 §5.1).</summary>
    public readonly record struct CornerRadius(float X, float Y)
    {
        public bool IsZero => X <= 0 || Y <= 0;
    }

    /// <summary>Radii of the four corners, clockwise from the top left; already scaled down where adjacent ones would overlap (§5.5).</summary>
    public readonly record struct CornerRadii(CornerRadius TopLeft, CornerRadius TopRight, CornerRadius BottomRight, CornerRadius BottomLeft)
    {
        public bool IsZero => TopLeft.IsZero && TopRight.IsZero && BottomRight.IsZero && BottomLeft.IsZero;
    }

    /// <summary>A border's four sides, clockwise from the top: widths in whole px, colours as RGBA, styles as keyword atoms.</summary>
    public readonly record struct BorderSides(int Top, int Right, int Bottom, int Left, uint TopColor, uint RightColor, uint BottomColor, uint LeftColor,
                                              int TopStyle, int RightStyle, int BottomStyle, int LeftStyle);

    /// <summary>A gradient stop: its offset along the gradient line (0 at the start point, 1 at the end) and its RGBA colour.</summary>
    public readonly record struct GradientStop(float Offset, uint Color);

    /// <summary>A linear gradient's line in page px and its stops (CSS Images 3 §3.1.1), resolved for the box it fills.</summary>
    public readonly record struct GradientFill(float StartX, float StartY, float EndX, float EndY, int FirstStop, int StopCount);

    /// <summary>
    /// A glyph placed on the page: its id in the run's font, and its origin (pen position on the baseline): whole px, and
    /// in x a phase of <see cref="Subpixel"/> quarters of a pixel more, which picks the glyph's rasterisation.
    /// </summary>
    public readonly record struct PlacedGlyph(int Glyph, int X, int Y, int Subpixel)
    {
        public const int SubpixelSteps = 4;
    }

    /// <summary>A run of glyphs in one font, size and colour; <see cref="FirstGlyph"/> indexes <see cref="DisplayList.Glyphs"/>.</summary>
    public readonly record struct GlyphRun(int Font, float Size, uint Color, int FirstGlyph, int GlyphCount);

    public enum DisplayCommandKind : byte
    {
        /// <summary>Fills <see cref="DisplayCommand.Rect"/> (rounded by its radii) with <see cref="DisplayCommand.Color"/>.</summary>
        Rect,

        /// <summary>Fills the rect (rounded) with <see cref="DisplayList.Gradients"/>[Index].</summary>
        Gradient,

        /// <summary>The border ring inside the rect (the border box) with <see cref="DisplayList.Borders"/>[Index]; the radii are the outer edge's.</summary>
        Border,

        /// <summary><see cref="DisplayList.Runs"/>[Index]; the rect bounds the text fragment.</summary>
        Glyphs,

        /// <summary>Image <see cref="DisplayCommand.Index"/> (an <see cref="Images.ImageStore"/> id) scaled into the rect, sampled smoothly.</summary>
        Image,

        /// <summary>Clips what follows, up to the matching pop, to the rect (rounded).</summary>
        PushClip,
        PopClip,

        /// <summary>Composites what follows, up to the matching pop, as one layer at <see cref="DisplayCommand.Opacity"/>.</summary>
        PushLayer,
        PopLayer,

        /// <summary>
        /// Draws what follows, up to the matching pop, through <see cref="DisplayList.Transforms"/>[Index] (Interaction-Plan.md
        /// §4.8): its matrix, composed with every enclosing one, from the commands' coordinates to the target's. Clips
        /// pushed inside are in those coordinates; the transform keeps the target clip in force where it was pushed.
        /// </summary>
        PushTransform,
        PopTransform,
    }

    /// <summary>One command of the display list: plain data, with resource ids and indices into the list's side arrays, never GPU handles or font objects.</summary>
    public struct DisplayCommand
    {
        public DisplayCommandKind Kind;
        public PixelRect Rect;
        public CornerRadii Radii;
        public uint Color;
        public float Opacity;
        public int Index;
    }

    /// <summary>
    /// A stacking context's commands, [<see cref="Start"/>, <see cref="End"/>) of the list, its nested contexts' included.
    /// U3 rebuilds the partitions whose paint is dirty and splices them back.
    /// </summary>
    public readonly record struct DisplayPartition(Element Element, int Parent, int Start, int End);

    /// <summary>
    /// What the pointer can hit (Interaction-Plan.md §4.3): an element's border box (or an inline box's piece, or a text
    /// fragment) where it is painted, clipped as its paint is. Recorded in paint order, so the last region holding a point
    /// is the topmost there.
    /// </summary>
    public readonly record struct HitRegion(PixelRect Rect, PixelRect Clip, Element Element, HitPart Part, int Transform = -1);

    /// <summary>A transform of the list: its composed matrix, and the target clip in force where it was pushed.</summary>
    public readonly record struct DisplayTransform(Affine Matrix, PixelRect Outer);

    /// <summary>What of an element a region is.</summary>
    public enum HitPart : byte
    {
        Box,
        Text,

        /// <summary>The thumb of the element's vertical overlay scrollbar (Interaction-Plan.md §4.6).</summary>
        VerticalThumb,
        HorizontalThumb,
    }

    /// <summary>The topmost element under a point, and which part of it (its text, for <c>cursor: auto</c>; a scrollbar's thumb).</summary>
    public readonly record struct HitResult(Element Element, HitPart Part, PixelRect Rect)
    {
        public bool OverText => Part == HitPart.Text;
    }

    /// <summary>
    /// The display list (UI-Engine-Plan.md §4.8): a flat, backend-neutral sequence of commands in paint order, partitioned
    /// by stacking context, with side arrays for what does not fit a command. Arrays are reused across builds.
    /// </summary>
    public sealed class DisplayList
    {
        public List<DisplayCommand> Commands { get; } = new List<DisplayCommand>();
        public List<DisplayPartition> Partitions { get; } = new List<DisplayPartition>();
        public List<BorderSides> Borders { get; } = new List<BorderSides>();
        public List<GradientFill> Gradients { get; } = new List<GradientFill>();
        public List<GradientStop> Stops { get; } = new List<GradientStop>();
        public List<GlyphRun> Runs { get; } = new List<GlyphRun>();
        public List<PlacedGlyph> Glyphs { get; } = new List<PlacedGlyph>();
        public List<HitRegion> HitRegions { get; } = new List<HitRegion>();
        public List<DisplayTransform> Transforms { get; } = new List<DisplayTransform>();

        // The transforms pushed and not popped, innermost last, and where the clip stack stood when each was pushed.
        private readonly List<(int Transform, int Clips)> _transforms = new List<(int, int)>();

        // The intersection of the clips pushed so far, for the hit regions recorded under them.
        private readonly List<PixelRect> _clips = new List<PixelRect>();
        private static readonly PixelRect Unclipped = new PixelRect(int.MinValue / 2, int.MinValue / 2, int.MaxValue, int.MaxValue);

        /// <summary>The viewport's size in px: what the canvas covers.</summary>
        public int Width { get; internal set; }
        public int Height { get; internal set; }

        public void Clear()
        {
            Commands.Clear();
            Partitions.Clear();
            Borders.Clear();
            Gradients.Clear();
            Stops.Clear();
            Runs.Clear();
            Glyphs.Clear();
            HitRegions.Clear();
            _clips.Clear();
            Transforms.Clear();
            _transforms.Clear();
        }

        /// <summary>Records that <paramref name="element"/> can be hit over <paramref name="rect"/>, under the clips in effect.</summary>
        public void AddHitRegion(PixelRect rect, Element element, HitPart part = HitPart.Box)
        {
            if (element != null && rect.Width > 0 && rect.Height > 0)
                HitRegions.Add(new HitRegion(rect, LocalClip, element, part, _transforms.Count > 0 ? _transforms[^1].Transform : -1));
        }

        /// <summary>The topmost region holding pixel (<paramref name="x"/>, <paramref name="y"/>); no element when none does.</summary>
        /// <remarks>Clips are rectangles here: a rounded clip's corners still hit.</remarks>
        public HitResult HitTest(int x, int y)
        {
            for (int i = HitRegions.Count - 1; i >= 0; i--)
            {
                HitRegion region = HitRegions[i];
                float px = x + 0.5f, py = y + 0.5f;
                if (region.Transform >= 0)
                {
                    // A transformed region: tested in its own coordinates, inside the clip its transform was pushed under.
                    DisplayTransform transform = Transforms[region.Transform];
                    if (!Contains(transform.Outer, px, py))
                        continue;
                    (px, py) = transform.Matrix.Inverse().Apply(px, py);
                }
                if (Contains(region.Rect, px, py) && Contains(region.Clip, px, py))
                    return new HitResult(region.Element, region.Part, region.Rect);
            }
            return default;

            static bool Contains(PixelRect r, float x, float y) => x >= r.X && y >= r.Y && x < (long)r.X + r.Width && y < (long)r.Y + r.Height;
        }

        public void FillRect(PixelRect rect, CornerRadii radii, uint color)
            => Commands.Add(new DisplayCommand { Kind = DisplayCommandKind.Rect, Rect = rect, Radii = radii, Color = color });

        public void FillGradient(PixelRect rect, CornerRadii radii, GradientFill gradient)
        {
            Gradients.Add(gradient);
            Commands.Add(new DisplayCommand { Kind = DisplayCommandKind.Gradient, Rect = rect, Radii = radii, Index = Gradients.Count - 1 });
        }

        public void Border(PixelRect rect, CornerRadii radii, BorderSides sides)
        {
            Borders.Add(sides);
            Commands.Add(new DisplayCommand { Kind = DisplayCommandKind.Border, Rect = rect, Radii = radii, Index = Borders.Count - 1 });
        }

        public void DrawGlyphs(PixelRect bounds, GlyphRun run)
        {
            Runs.Add(run);
            Commands.Add(new DisplayCommand { Kind = DisplayCommandKind.Glyphs, Rect = bounds, Color = run.Color, Index = Runs.Count - 1 });
        }

        public void DrawImage(PixelRect rect, int image) => Commands.Add(new DisplayCommand { Kind = DisplayCommandKind.Image, Rect = rect, Index = image });

        public void PushClip(PixelRect rect, CornerRadii radii)
        {
            Commands.Add(new DisplayCommand { Kind = DisplayCommandKind.PushClip, Rect = rect, Radii = radii });
            PixelRect local = LocalClip;
            _clips.Add(local == Unclipped ? rect : Intersect(local, rect));
        }

        /// <summary>The clips pushed since the innermost transform, intersected: what hit regions and instances test locally.</summary>
        private PixelRect LocalClip => _clips.Count > (_transforms.Count > 0 ? _transforms[^1].Clips : 0) ? _clips[^1] : Unclipped;

        /// <summary>Starts drawing through <paramref name="matrix"/> (absolute: already composed with the enclosing transforms).</summary>
        public void PushTransform(Affine matrix)
        {
            PixelRect outer = _transforms.Count > 0 ? Transforms[_transforms[^1].Transform].Outer : _clips.Count > 0 ? _clips[^1] : Unclipped;
            Transforms.Add(new DisplayTransform(matrix, outer));
            _transforms.Add((Transforms.Count - 1, _clips.Count));
            Commands.Add(new DisplayCommand { Kind = DisplayCommandKind.PushTransform, Index = Transforms.Count - 1 });
        }

        public void PopTransform()
        {
            _transforms.RemoveAt(_transforms.Count - 1);
            Commands.Add(new DisplayCommand { Kind = DisplayCommandKind.PopTransform });
        }

        /// <summary>The composed matrix in force, for a transform pushed inside it.</summary>
        public Affine CurrentTransform => _transforms.Count > 0 ? Transforms[_transforms[^1].Transform].Matrix : Affine.Identity;

        /// <summary>Ends the clip; one that clipped nothing is dropped with its push.</summary>
        public void PopClip()
        {
            Pop(DisplayCommandKind.PushClip, DisplayCommandKind.PopClip);
            _clips.RemoveAt(_clips.Count - 1);
        }

        private static PixelRect Intersect(PixelRect a, PixelRect b)
        {
            int left = Math.Max(a.X, b.X), top = Math.Max(a.Y, b.Y);
            int right = (int)Math.Min((long)a.X + a.Width, (long)b.X + b.Width), bottom = (int)Math.Min((long)a.Y + a.Height, (long)b.Y + b.Height);
            return new PixelRect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
        }

        public void PushLayer(float opacity) => Commands.Add(new DisplayCommand { Kind = DisplayCommandKind.PushLayer, Opacity = opacity });

        public void PopLayer() => Pop(DisplayCommandKind.PushLayer, DisplayCommandKind.PopLayer);

        private void Pop(DisplayCommandKind push, DisplayCommandKind pop)
        {
            if (Commands.Count > 0 && Commands[^1].Kind == push)
                Commands.RemoveAt(Commands.Count - 1);
            else
                Commands.Add(new DisplayCommand { Kind = pop });
        }

        internal int BeginPartition(Element element, int parent)
        {
            Partitions.Add(new DisplayPartition(element, parent, Commands.Count, -1));
            return Partitions.Count - 1;
        }

        internal void EndPartition(int partition) => Partitions[partition] = Partitions[partition] with { End = Commands.Count };

        /// <summary>The glyphs of <paramref name="run"/>.</summary>
        public ReadOnlySpan<PlacedGlyph> GlyphsOf(GlyphRun run) => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(Glyphs).Slice(run.FirstGlyph, run.GlyphCount);
    }
}
