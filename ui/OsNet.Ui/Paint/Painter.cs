using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using OsNet.Ui.Css;
using OsNet.Ui.Dom;
using OsNet.Ui.Layout;
using OsNet.Ui.Style;

namespace OsNet.Ui.Paint
{
    /// <summary>
    /// Paints a laid-out document into a display list (UI-Engine-Plan.md §4.8) in CSS 2.1 Appendix E's order: per stacking
    /// context its background and border, negative z-index layers, block backgrounds, inline content and atomic boxes
    /// (inline-blocks, flex items), positioned descendants in tree order, then positive z-index layers. Snaps to device
    /// pixels here, once, so every backend sees the same rectangles (glyphs: x to quarter pixels, y to whole ones).
    /// </summary>
    /// <remarks>
    /// Simplifications for U1: a positioned box whose z-index is auto, and an atomic box, paint their positioned
    /// descendants within themselves rather than handing them to the enclosing stacking context; a positioned inline box
    /// paints in flow.
    /// </remarks>
    /// <remarks>
    /// Scrolling (Interaction-Plan.md §4.6): a scroller's content is painted moved by its offset in <paramref name="scroll"/>,
    /// inside its clip; the viewport's offset moves the whole document but not fixed boxes. Absolute boxes whose containing
    /// block is outside a scroller still move with it here.
    /// </remarks>
    public sealed class Painter(LayoutEngine layout, ScrollState scroll = null)
    {
        private readonly record struct Layer(LayoutBox Box, int X, int Y, int Z);

        /// <summary>Insertion sort by Z (unique: z-index, then tree order): layers are few and mostly in order, and List.Sort with a comparer allocates.</summary>
        private void SortByZ(int first, int count)
        {
            for (int i = first + 1; i < first + count; i++)
            {
                Layer layer = _layers[i];
                int j = i - 1;
                for (; j >= first && _layers[j].Z > layer.Z; j--)
                    _layers[j + 1] = _layers[j];
                _layers[j + 1] = layer;
            }
        }

        // Stacks shared by the recursion: a context's layers, and a layer's clips, are a range at the end, removed when done.
        private readonly List<Layer> _layers = new List<Layer>();
        private readonly List<(LayoutBox Box, int X, int Y)> _clips = new List<(LayoutBox, int, int)>();

        // Outlines met while painting a stacking context, painted over all of its content when it ends (Appendix E step 10).
        private readonly List<(ComputedStyle Style, PixelRect Rect)> _outlines = new List<(ComputedStyle, PixelRect)>();

        // Scrollers under the pointer met while painting a stacking context: their thumbs go over all of it, with the outlines.
        private readonly List<(LayoutBox Box, PixelRect Padding)> _thumbs = new List<(LayoutBox, PixelRect)>();

        private DisplayList _list;
        private LayoutBox _canvasSource;

        /// <summary>
        /// A canvas without a background stays transparent instead of white (a browser's default): for a document composited
        /// over something else, as a window's frame over the desktop.
        /// </summary>
        public bool TransparentCanvas { get; set; }

        public void Paint(DisplayList list)
        {
            _list = list;
            list.Clear();
            list.Width = Snap(layout.ViewportWidth);
            list.Height = Snap(layout.ViewportHeight);
            LayoutBox root = layout.Root;
            _canvasSource = CanvasSource(root);
            uint canvas = _canvasSource != null ? ColorOf(_canvasSource.Style, _canvasSource.Style.BackgroundColor) : 0;
            Classify(root);
            int partition = list.BeginPartition(root.Element, -1);
            if (Alpha(canvas) != 0 || !TransparentCanvas)
                list.FillRect(new PixelRect(0, 0, list.Width, list.Height), default, Alpha(canvas) == 0 ? 0xFFFFFFFF : canvas);
            (int viewportX, int viewportY) = scroll?.Offset(root.Element) ?? default;
            PaintContext(root, root.X + root.RelativeX - viewportX * LayoutUnits.PerPixel, root.Y + root.RelativeY - viewportY * LayoutUnits.PerPixel,
                partition, stackingContext: false);
            list.EndPartition(partition);
            _list = null;
        }

        /// <summary>The box whose background paints the canvas (CSS Backgrounds 3 §2.11.2): the root's, else the body's.</summary>
        private static LayoutBox CanvasSource(LayoutBox root)
        {
            if (Alpha(ColorOf(root.Style, root.Style.BackgroundColor)) != 0)
                return root;
            foreach (LayoutBox child in root.Children)
            {
                if (child.Element?.Tag == KnownAtoms.Body)
                    return Alpha(ColorOf(child.Style, child.Style.BackgroundColor)) != 0 ? child : null;
            }
            return null;
        }

        // ---- stacking contexts and layers ----

        private const byte Positioned = 1, StackingContext = 2, Atomic = 4, Clipping = 8, Decorated = 16, Translucent = 32, Transformed = 64;

        /// <summary>Reads what painting needs of each box's style once, into its flags.</summary>
        private static void Classify(LayoutBox box)
        {
            byte flags = 0;
            if (box.Element != null)
            {
                ComputedStyle style = box.Style;
                bool flexItem = box.Parent?.Element != null && box.Parent.Style.Display.Keyword is CssKeywords.Flex or CssKeywords.InlineFlex;
                if (style.Opacity.Number < 1)
                    flags |= Translucent;
                if (style.Transform.Kind == CssValueKind.Transform && box.Kind != BoxKind.Inline)
                    flags |= Transformed | StackingContext;             // CSS Transforms 1 §3: a transform makes a stacking context
                if (box.Kind != BoxKind.Inline)
                {
                    bool positioned = style.Position.Keyword != CssKeywords.Static;
                    if (positioned)
                        flags |= Positioned;
                    if (((positioned || flexItem) && style.ZIndex.Kind == CssValueKind.Number) || (flags & Translucent) != 0)
                        flags |= StackingContext;
                    if (style.OverflowX.Keyword != CssKeywords.Visible)
                        flags |= Clipping;
                }
                if (box.Kind == BoxKind.InlineBlock || flexItem)
                    flags |= Atomic;
                if (style.Visibility.Keyword != CssKeywords.Hidden
                    && ((ColorOf(style, style.BackgroundColor) & 0xFF) != 0 || style.BackgroundImage.Kind == CssValueKind.LinearGradient
                        || style.BorderTopWidth.Number + style.BorderRightWidth.Number
                           + style.BorderBottomWidth.Number + style.BorderLeftWidth.Number > 0))
                    flags |= Decorated;
            }
            else if (box.Kind == BoxKind.InlineBlock || (box.Parent?.Element != null && box.Parent.Style.Display.Keyword is CssKeywords.Flex or CssKeywords.InlineFlex))
                flags |= Atomic;
            box.PaintFlags = flags;
            foreach (LayoutBox child in box.Children)
                Classify(child);
        }

        /// <summary>Where <paramref name="box"/>'s content goes, the box being at (<paramref name="x"/>, <paramref name="y"/>): moved back by its scroll offset.</summary>
        private (int X, int Y) Content(LayoutBox box, int x, int y)
        {
            if (box.Control == ControlKind.TextField && box.Element.Control is { } field)
            {
                Reveal(box, field);
                return (x - field.ScrollX * LayoutUnits.PerPixel, y);
            }
            if (scroll == null || box.Element == null || box == layout.Root || (box.PaintFlags & Clipping) == 0)
                return (x, y);
            (int sx, int sy) = scroll.Offset(box.Element);
            return (x - sx * LayoutUnits.PerPixel, y - sy * LayoutUnits.PerPixel);
        }

        private static int? ZIndex(LayoutBox box)
        {
            CompactValue z = box.Style.ZIndex;
            return z.Kind == CssValueKind.Number ? (int)z.Number : null;
        }

        private static float Opacity(LayoutBox box) => (box.PaintFlags & Translucent) != 0 ? box.Style.Opacity.Number : 1;

        private static bool IsPositioned(LayoutBox box) => (box.PaintFlags & Positioned) != 0;

        private static bool IsStackingContext(LayoutBox box) => (box.PaintFlags & StackingContext) != 0;

        /// <summary>A box painted out of flow by the stacking context it belongs to.</summary>
        private static bool IsLayer(LayoutBox box) => (box.PaintFlags & (Positioned | StackingContext)) != 0;

        /// <summary>A box painted atomically in its parent's foreground, as an inline-block is (flex items are, by CSS Flexbox §4.3).</summary>
        private static bool IsAtomic(LayoutBox box) => (box.PaintFlags & Atomic) != 0;

        private void PaintContext(LayoutBox box, int x, int y, int partition, bool stackingContext)
        {
            if (stackingContext)
                partition = _list.BeginPartition(box.Element, partition);
            bool transformed = (box.PaintFlags & Transformed) != 0;
            if (transformed)
            {
                Affine own = Affine.Of((TransformList)box.Style.Transform.Data, ((ValueList)box.Style.TransformOrigin.Data).Items,
                    Snap(x), Snap(y), Snap(x + box.Width) - Snap(x), Snap(y + box.Height) - Snap(y));
                _list.PushTransform(_list.CurrentTransform.Then(own));
            }
            float opacity = Opacity(box);
            if (opacity < 1)
                _list.PushLayer(opacity);

            int outlines = _outlines.Count, thumbs = _thumbs.Count;
            int first = _layers.Count;
            (int contentX, int contentY) = Content(box, x, y);
            CollectLayers(box, contentX, contentY, contentX, contentY, first);
            int count = _layers.Count - first;
            SortByZ(first, count);

            Decorate(box, x, y);
            for (int i = first; i < first + count; i++)
            {
                if (_layers[i].Z < 0)
                    PaintLayer(_layers[i], box, partition);
            }
            bool clipped = PushOverflowClip(box, x, y);
            PaintBlockBackgrounds(box, contentX, contentY);
            PaintForeground(box, contentX, contentY);
            if (clipped)
                _list.PopClip();
            for (int i = first; i < first + count; i++)
            {
                if (_layers[i].Z >= 0)
                    PaintLayer(_layers[i], box, partition);
            }
            _layers.RemoveRange(first, count);
            if (stackingContext || box == layout.Root)
            {
                PaintOutlines(outlines);
                PaintThumbs(thumbs);
            }

            if (opacity < 1)
                _list.PopLayer();
            if (transformed)
                _list.PopTransform();
            if (stackingContext)
                _list.EndPartition(partition);
        }

        /// <summary>
        /// The descendants the context paints as layers: positioned boxes and stacking contexts, not looking inside them or
        /// inside atomic boxes. Z orders them by z-index (auto as 0), then tree order.
        /// </summary>
        private void CollectLayers(LayoutBox box, int x, int y, int containerX, int containerY, int first)
        {
            foreach (LayoutBox child in box.Children)
            {
                if (child.Kind is BoxKind.Inline or BoxKind.Text)
                {
                    // Inline boxes have no position of their own: what is inside them is placed relative to the container.
                    CollectLayers(child, containerX, containerY, containerX, containerY, first);
                    continue;
                }
                int cx = (box.Kind == BoxKind.Inline ? containerX : x) + child.X + child.RelativeX;
                int cy = (box.Kind == BoxKind.Inline ? containerY : y) + child.Y + child.RelativeY;
                if (IsLayer(child))
                {
                    if (scroll != null && child.Style.Position.Keyword == CssKeywords.Fixed)
                    {
                        // Fixed boxes stay where layout put them in the viewport, whatever scrolls around them.
                        LayoutRect placed = layout.BoxOf(child.Element);
                        (cx, cy) = (placed.X, placed.Y);
                    }
                    int z = Math.Clamp(ZIndex(child) ?? 0, -(1 << 15), (1 << 15) - 1);
                    _layers.Add(new Layer(child, cx, cy, z * (1 << 16) + _layers.Count - first));
                    continue;
                }
                if (!IsAtomic(child))
                {
                    (int contentX, int contentY) = Content(child, cx, cy);
                    CollectLayers(child, contentX, contentY, contentX, contentY, first);
                }
            }
        }

        /// <summary>Paints a layer inside the overflow clips that apply to it between it and its stacking context.</summary>
        private void PaintLayer(Layer layer, LayoutBox context, int partition)
        {
            int first = _clips.Count;
            int position = layer.Box.Style.Position.Keyword;
            if (position != CssKeywords.Fixed)
            {
                // An absolute box escapes the clips of the boxes outside its containing block (the nearest positioned ancestor).
                bool contained = position != CssKeywords.Absolute;
                // (x, y): where the parent's content goes; each ancestor's own position is that moved by its scroll offset.
                int x = layer.X - layer.Box.X - layer.Box.RelativeX, y = layer.Y - layer.Box.Y - layer.Box.RelativeY;
                for (LayoutBox a = layer.Box.Parent; a != null; a = a.Parent)
                {
                    if (a.Kind == BoxKind.Inline)
                        continue;
                    (int contentX, int contentY) = Content(a, 0, 0);
                    int ax = x - contentX, ay = y - contentY;
                    contained |= IsPositioned(a);
                    if (contained && Clips(a))
                        _clips.Add((a, ax, ay));
                    if (a == context)
                        break;
                    x = ax - a.X - a.RelativeX;
                    y = ay - a.Y - a.RelativeY;
                }
            }
            int count = _clips.Count - first;
            for (int i = _clips.Count - 1; i >= first; i--)
                PushOverflowClip(_clips[i].Box, _clips[i].X, _clips[i].Y);
            _clips.RemoveRange(first, count);
            PaintContext(layer.Box, layer.X, layer.Y, partition, IsStackingContext(layer.Box));
            for (int i = 0; i < count; i++)
                _list.PopClip();
        }

        // ---- flow phases ----

        /// <summary>Step 4: the backgrounds and borders of the in-flow, non-atomic block descendants, in tree order.</summary>
        private void PaintBlockBackgrounds(LayoutBox box, int x, int y)
        {
            if (box.Kind == BoxKind.InlineContainer || box.InlineContent)
                return;
            foreach (LayoutBox child in box.Children)
            {
                if (child.Kind is BoxKind.Inline or BoxKind.Text || IsLayer(child) || IsAtomic(child))
                    continue;
                int cx = x + child.X + child.RelativeX, cy = y + child.Y + child.RelativeY;
                Decorate(child, cx, cy);
                bool clipped = PushOverflowClip(child, cx, cy);
                (int contentX, int contentY) = Content(child, cx, cy);
                PaintBlockBackgrounds(child, contentX, contentY);
                if (clipped)
                    _list.PopClip();
            }
        }

        /// <summary>Step 7: inline content, with atomic boxes painted whole where they occur.</summary>
        private void PaintForeground(LayoutBox box, int x, int y)
        {
            if (box.Replaced)
            {
                // The image fills the content box (object-fit: fill).
                if (box.ImageId >= 0 && Visible(box.Style))
                    _list.DrawImage(Snap(x + box.ContentLeft, y + box.ContentTop, box.ContentWidth, box.ContentHeight), box.ImageId);
                return;
            }
            if (box.Kind == BoxKind.InlineContainer || box.InlineContent)
            {
                PaintInlineContent(box, x, y);
                return;
            }
            foreach (LayoutBox child in box.Children)
            {
                if (IsLayer(child))
                    continue;
                int cx = x + child.X + child.RelativeX, cy = y + child.Y + child.RelativeY;
                if (IsAtomic(child))
                {
                    PaintAtomic(child, cx, cy);
                    continue;
                }
                bool clipped = PushOverflowClip(child, cx, cy);
                (int contentX, int contentY) = Content(child, cx, cy);
                PaintForeground(child, contentX, contentY);
                if (clipped)
                    _list.PopClip();
            }
        }

        private void PaintAtomic(LayoutBox box, int x, int y) => PaintContext(box, x, y, partition: -1, stackingContext: false);

        /// <summary>Inline content in tree order: each inline box's pieces, then what is inside it (in a layer when translucent); text; atomic inlines whole.</summary>
        private void PaintInlineContent(LayoutBox parent, int x, int y)
        {
            foreach (LayoutBox child in parent.Children)
            {
                switch (child.Kind)
                {
                    case BoxKind.Text:
                        if (Visible(child.Style))
                        {
                            bool hittable = Hittable(child.Style);
                            FormControl editing = parent.Control is ControlKind.TextField or ControlKind.TextArea
                                && parent.Element.Control is { } control && (parent.Element.State & ElementState.Focus) != 0 ? control : null;
                            int caret = editing != null && editing.CaretVisible ? CaretFragment(child.Fragments, editing.Focus) : -1;
                            for (int f = 0; f < child.Fragments.Count; f++)
                            {
                                TextFragment fragment = child.Fragments[f];
                                if (editing is { HasSelection: true } && !child.Placeholder)
                                    Highlight(fragment, editing.SelectionStart, editing.SelectionEnd, x, y);
                                PaintText(child.Style, fragment, x, y, child.Placeholder);
                                if (f == caret)
                                {
                                    // The caret: a pixel wide, the line's height, in the text's colour (no caret-color yet).
                                    int at = Round(LayoutUnits.ToPixels(x + CaretX(fragment, child.Placeholder ? fragment.Start : editing.Focus)));
                                    PixelRect line = Snap(x + fragment.Rect.X, y + fragment.Rect.Y, fragment.Rect.Width, fragment.Rect.Height);
                                    _list.FillRect(new PixelRect(at, line.Y, 1, line.Height), default, ColorOf(child.Style, child.Style.Color));
                                }
                                if (hittable)
                                    _list.AddHitRegion(Snap(x + fragment.Rect.X, y + fragment.Rect.Y, fragment.Rect.Width, fragment.Rect.Height), child.Text.Parent as Element, HitPart.Text);
                            }
                        }
                        break;
                    case BoxKind.Inline:
                    {
                        float opacity = Opacity(child);
                        if (opacity < 1)
                            _list.PushLayer(opacity);
                        bool hittable = Hittable(child.Style);
                        foreach (LayoutRect rect in child.Pieces)
                        {
                            if (hittable)
                                _list.AddHitRegion(Snap(x + rect.X, y + rect.Y, rect.Width, rect.Height), child.Element);
                            Outline(child.Style, Snap(x + rect.X, y + rect.Y, rect.Width, rect.Height));
                            if ((child.PaintFlags & Decorated) != 0)
                                Decorate(child.Style, x + rect.X, y + rect.Y, rect.Width, rect.Height, background: true);
                        }
                        PaintInlineContent(child, x, y);
                        if (opacity < 1)
                            _list.PopLayer();
                        break;
                    }
                    default:
                        if (!IsLayer(child))
                            PaintAtomic(child, x + child.X + child.RelativeX, y + child.Y + child.RelativeY);
                        break;
                }
            }
        }

        /// <summary>The colour of a control's placeholder (Chromium's <c>::placeholder</c>).</summary>
        private const uint PlaceholderColor = 0x757575FF;

        private void PaintText(ComputedStyle style, TextFragment fragment, int containerX, int containerY, bool placeholder = false)
        {
            if (fragment.Glyphs.Count == 0)
                return;
            int left = containerX + fragment.Rect.X;
            int baseline = Round(LayoutUnits.ToPixels(containerY + fragment.Rect.Y + fragment.Ascent));
            float pen = LayoutUnits.ToPixels(left);
            List<PlacedGlyph> placed = _list.Glyphs;
            int first = placed.Count;
            ReadOnlySpan<TextGlyph> glyphs = fragment.Glyphs;
            CollectionsMarshal.SetCount(placed, first + glyphs.Length);
            Span<PlacedGlyph> target = CollectionsMarshal.AsSpan(placed).Slice(first);
            for (int i = 0; i < glyphs.Length; i++)
            {
                // x to the nearest quarter pixel, as Skia's subpixel positioning places glyphs (the references show it), y on whole pixels.
                int quarters = (int)MathF.Floor(pen * PlacedGlyph.SubpixelSteps + 0.5f);
                target[i] = new PlacedGlyph(glyphs[i].Glyph, quarters >> 2, baseline, quarters & 3);
                pen += glyphs[i].Advance;
            }
            uint color = placeholder ? PlaceholderColor : ColorOf(style, style.Color);
            _list.DrawGlyphs(Snap(left, containerY + fragment.Rect.Y, fragment.Rect.Width, fragment.Rect.Height),
                new GlyphRun(fragment.Font, fragment.Size, color, first, fragment.Glyphs.Count));
        }

        // ---- editing: the caret and the selection (Interaction-Plan.md §4.7) ----

        /// <summary>The colour behind selected text (Chromium's focused selection).</summary>
        private const uint SelectionColor = 0xB4D5FEFF;

        /// <summary>The fragment the caret at <paramref name="index"/> is drawn in: the one holding it, else the last one ending there; -1 when none.</summary>
        private static int CaretFragment(List<TextFragment> fragments, int index)
        {
            int ending = -1;
            for (int i = 0; i < fragments.Count; i++)
            {
                if (index >= fragments[i].Start && index < fragments[i].End)
                    return i;
                if (index == fragments[i].End)
                    ending = i;
            }
            return fragments.Count == 0 ? -1 : ending >= 0 ? ending : index <= fragments[0].Start ? 0 : -1;
        }

        /// <summary>Where the caret before character <paramref name="index"/> of a fragment goes, in layout units in the fragment's container.</summary>
        private static int CaretX(TextFragment fragment, int index)
        {
            ReadOnlySpan<TextGlyph> glyphs = fragment.Glyphs;
            int first = glyphs.Length > 0 ? glyphs[0].Cluster : 0, target = index - fragment.Start;
            float advance = 0;
            foreach (TextGlyph glyph in glyphs)
            {
                if (glyph.Cluster - first < target)
                    advance += glyph.Advance;
            }
            return fragment.Rect.X + LayoutUnits.FromPixels(advance);
        }

        /// <summary>The selected part of a fragment, as a rectangle behind its glyphs.</summary>
        private void Highlight(TextFragment fragment, int start, int end, int x, int y)
        {
            int from = Math.Max(start, fragment.Start), to = Math.Min(end, fragment.End);
            if (from >= to)
                return;
            int left = CaretX(fragment, from), right = CaretX(fragment, to);
            _list.FillRect(Snap(x + left, y + fragment.Rect.Y, right - left, fragment.Rect.Height), default, SelectionColor);
        }

        /// <summary>
        /// Moves a field's text (its <see cref="FormControl.ScrollX"/>) by the least that shows the caret, after an edit or a
        /// caret move, and never further left than its end allows.
        /// </summary>
        private static void Reveal(LayoutBox box, FormControl field)
        {
            if (!field.RevealCaret)
                return;
            field.RevealCaret = false;
            LayoutBox text = box.Children.Count > 0 ? box.Children[0] : null;
            if (text == null || text.Kind != BoxKind.Text || text.Fragments.Count == 0 || text.Placeholder)
            {
                field.ScrollX = 0;
                return;
            }
            TextFragment fragment = text.Fragments[0];
            int caret = CaretX(fragment, field.Focus) / LayoutUnits.PerPixel, end = (fragment.Rect.X + fragment.Rect.Width) / LayoutUnits.PerPixel;
            int left = box.ContentLeft / LayoutUnits.PerPixel, right = (box.ContentLeft + box.ContentWidth) / LayoutUnits.PerPixel - 1;
            int scroll = field.ScrollX;
            if (caret - scroll < left)
                scroll = caret - left;
            else if (caret - scroll > right)
                scroll = caret - right;
            scroll = Math.Min(scroll, Math.Max(0, end - right));
            field.ScrollX = Math.Max(0, scroll);
        }

        // ---- backgrounds, borders and clips ----

        private static bool Visible(ComputedStyle style) => style.Visibility.Keyword != CssKeywords.Hidden;

        /// <summary>Whether the pointer can hit what the style paints (CSS UI 4 §5.1: hidden boxes and pointer-events: none cannot).</summary>
        private static bool Hittable(ComputedStyle style) => Visible(style) && style.PointerEvents.Keyword != CssKeywords.None;

        /// <summary>The box's hit region, and its background and border where it has any.</summary>
        private void Decorate(LayoutBox box, int x, int y)
        {
            if (box.Element != null && Hittable(box.Style))
                _list.AddHitRegion(Snap(x, y, box.Width, box.Height), box.Element);
            if (box.Element != null)
                Outline(box.Style, Snap(x, y, box.Width, box.Height));
            if (scroll != null && box.Element != null && (box.Element.State & ElementState.Hover) != 0 && scroll.IsScroller(box.Element))
            {
                PixelRect padding = box == layout.Root
                    ? new PixelRect(0, 0, Snap(layout.ViewportWidth), Snap(layout.ViewportHeight))
                    : Snap(x + box.BorderLeft, y + box.BorderTop, box.Width - box.BorderLeft - box.BorderRight, box.Height - box.BorderTop - box.BorderBottom);
                _thumbs.Add((box, padding));
            }
            if ((box.PaintFlags & Decorated) == 0)
                return;
            bool canvas = box == layout.Root || box == _canvasSource;
            Decorate(box.Style, x, y, box.Width, box.Height, background: !canvas);
            if (box.Control is ControlKind.Checkbox or ControlKind.Radio && (box.Element.State & ElementState.Checked) != 0
                && box.Style.Appearance.Keyword == CssKeywords.Auto && Visible(box.Style))
                Mark(box, Snap(x, y, box.Width, box.Height));
        }

        /// <summary>A box's background (colour, then gradient) and border over its border box, rounded by its radii.</summary>
        private void Decorate(ComputedStyle style, int x, int y, int width, int height, bool background)
        {
            if (!Visible(style))
                return;
            PixelRect rect = Snap(x, y, width, height);
            CornerRadii radii = Radii(style, rect.Width, rect.Height);
            if (background)
            {
                uint color = ColorOf(style, style.BackgroundColor);
                if (Alpha(color) != 0)
                    _list.FillRect(rect, radii, color);
                CssValue image = style.BackgroundImage;
                if (image.Kind == CssValueKind.LinearGradient)
                    _list.FillGradient(rect, radii, Gradient(style, (LinearGradient)image.Data, rect));
            }
            var sides = new BorderSides(
                (int)style.BorderTopWidth.Number, (int)style.BorderRightWidth.Number,
                (int)style.BorderBottomWidth.Number, (int)style.BorderLeftWidth.Number,
                ColorOf(style, style.BorderTopColor), ColorOf(style, style.BorderRightColor),
                ColorOf(style, style.BorderBottomColor), ColorOf(style, style.BorderLeftColor),
                style.BorderTopStyle.Keyword, style.BorderRightStyle.Keyword,
                style.BorderBottomStyle.Keyword, style.BorderLeftStyle.Keyword);
            if (sides.Top + sides.Right + sides.Bottom + sides.Left > 0)
                _list.Border(rect, radii, sides);
        }

        /// <summary>The colour of a checked control's mark: Chromium's default accent.</summary>
        private const uint AccentColor = 0x0075FFFF;

        /// <summary>
        /// A checked checkbox's or radio button's mark, for <c>appearance: auto</c>: a filled square, or a dot, inside its
        /// border. Chromium draws its native control there; the engine's is plainer by design.
        /// </summary>
        private void Mark(LayoutBox box, PixelRect border)
        {
            bool radio = box.Control == ControlKind.Radio;
            int inset = radio ? 3 : 2;
            var rect = new PixelRect(border.X + inset, border.Y + inset, border.Width - 2 * inset, border.Height - 2 * inset);
            if (rect.Width <= 0 || rect.Height <= 0)
                return;
            float r = radio ? Math.Min(rect.Width, rect.Height) / 2f : 1;
            var radius = new CornerRadius(r, r);
            _list.FillRect(rect, new CornerRadii(radius, radius, radius, radius), AccentColor);
        }

        /// <summary>Notes a box's outline, if it has one, for its stacking context to paint last.</summary>
        private void Outline(ComputedStyle style, PixelRect border)
        {
            if (style.OutlineStyle.Keyword != CssKeywords.None && style.OutlineWidth.Number > 0 && Visible(style))
                _outlines.Add((style, border));
        }

        /// <summary>
        /// The outlines noted since <paramref name="first"/>: rings outside the border box at outline-offset, following its
        /// radii grown by as much (CSS UI 4 §4.4). <c>auto</c> is drawn as <c>solid</c>.
        /// </summary>
        private void PaintOutlines(int first)
        {
            for (int i = first; i < _outlines.Count; i++)
            {
                (ComputedStyle style, PixelRect border) = _outlines[i];
                int width = (int)style.OutlineWidth.Number, grow = width + (int)style.OutlineOffset.Number;
                var rect = new PixelRect(border.X - grow, border.Y - grow, border.Width + 2 * grow, border.Height + 2 * grow);
                if (rect.Width <= 0 || rect.Height <= 0)
                    continue;
                CornerRadii radii = Radii(style, border.Width, border.Height);
                radii = new CornerRadii(Grow(radii.TopLeft, grow), Grow(radii.TopRight, grow), Grow(radii.BottomRight, grow), Grow(radii.BottomLeft, grow));
                uint color = ColorOf(style, style.OutlineColor);
                int line = style.OutlineStyle.Keyword == CssKeywords.Auto ? CssKeywords.Solid : style.OutlineStyle.Keyword;
                _list.Border(rect, radii, new BorderSides(width, width, width, width, color, color, color, color, line, line, line, line));
            }
            _outlines.RemoveRange(first, _outlines.Count - first);

            static CornerRadius Grow(CornerRadius r, int by) => r.X > 0 || r.Y > 0 ? new CornerRadius(Math.Max(0, r.X + by), Math.Max(0, r.Y + by)) : r;
        }

        /// <summary>
        /// The overlay scrollbars of the hovered scrollers noted since <paramref name="first"/> (Interaction-Plan.md §4.6): a
        /// rounded thumb inside the padding edge for each direction the content overflows, with a hit region to drag it.
        /// </summary>
        private void PaintThumbs(int first)
        {
            for (int i = first; i < _thumbs.Count; i++)
            {
                (LayoutBox box, PixelRect padding) = _thumbs[i];
                (int rangeX, int rangeY) = scroll.Range(box.Element);
                (int offsetX, int offsetY) = scroll.Offset(box.Element);
                const int size = ScrollState.ThumbSize, inset = ScrollState.ThumbInset;
                var radii = new CornerRadii(new CornerRadius(size / 2f, size / 2f), new CornerRadius(size / 2f, size / 2f),
                    new CornerRadius(size / 2f, size / 2f), new CornerRadius(size / 2f, size / 2f));
                if (rangeY > 0)
                {
                    (int start, int length) = ScrollState.Thumb(padding.Height - 2 * inset, padding.Height, rangeY, offsetY);
                    var thumb = new PixelRect(padding.X + padding.Width - inset - size, padding.Y + inset + start, size, length);
                    _list.FillRect(thumb, radii, ScrollState.ThumbColor);
                    _list.AddHitRegion(thumb, box.Element, HitPart.VerticalThumb);
                }
                if (rangeX > 0)
                {
                    (int start, int length) = ScrollState.Thumb(padding.Width - 2 * inset, padding.Width, rangeX, offsetX);
                    var thumb = new PixelRect(padding.X + inset + start, padding.Y + padding.Height - inset - size, length, size);
                    _list.FillRect(thumb, radii, ScrollState.ThumbColor);
                    _list.AddHitRegion(thumb, box.Element, HitPart.HorizontalThumb);
                }
            }
            _thumbs.RemoveRange(first, _thumbs.Count - first);
        }

        private static bool Clips(LayoutBox box) => (box.PaintFlags & Clipping) != 0;

        /// <summary>overflow other than visible clips the box's content to its padding box, whose radii are the border's inner edge (CSS Backgrounds 3 §5.2).</summary>
        private bool PushOverflowClip(LayoutBox box, int x, int y)
        {
            if (!Clips(box))
                return false;
            PixelRect border = Snap(x, y, box.Width, box.Height);
            PixelRect padding = Snap(x + box.BorderLeft, y + box.BorderTop, box.Width - box.BorderLeft - box.BorderRight, box.Height - box.BorderTop - box.BorderBottom);
            CornerRadii outer = Radii(box.Style, border.Width, border.Height);
            float top = LayoutUnits.ToPixels(box.BorderTop), right = LayoutUnits.ToPixels(box.BorderRight);
            float bottom = LayoutUnits.ToPixels(box.BorderBottom), left = LayoutUnits.ToPixels(box.BorderLeft);
            var inner = new CornerRadii(
                Shrink(outer.TopLeft, left, top), Shrink(outer.TopRight, right, top),
                Shrink(outer.BottomRight, right, bottom), Shrink(outer.BottomLeft, left, bottom));
            _list.PushClip(padding, inner);
            return true;

            static CornerRadius Shrink(CornerRadius r, float x, float y) => new CornerRadius(Math.Max(0, r.X - x), Math.Max(0, r.Y - y));
        }

        /// <summary>The border radii for a box <paramref name="width"/> × <paramref name="height"/> px, scaled down together where adjacent ones would overlap (§5.5).</summary>
        private static CornerRadii Radii(ComputedStyle style, int width, int height)
        {
            CornerRadius Corner(CompactValue value)
            {
                return value.Kind == CssValueKind.Percentage
                    ? new CornerRadius(width * value.Number / 100, height * value.Number / 100)
                    : new CornerRadius(value.Number, value.Number);
            }
            CornerRadius tl = Corner(style.BorderTopLeftRadius), tr = Corner(style.BorderTopRightRadius);
            CornerRadius br = Corner(style.BorderBottomRightRadius), bl = Corner(style.BorderBottomLeftRadius);
            float f = 1;
            f = Fit(f, width, tl.X + tr.X);
            f = Fit(f, width, bl.X + br.X);
            f = Fit(f, height, tl.Y + bl.Y);
            f = Fit(f, height, tr.Y + br.Y);
            if (f < 1)
            {
                tl = new CornerRadius(tl.X * f, tl.Y * f);
                tr = new CornerRadius(tr.X * f, tr.Y * f);
                br = new CornerRadius(br.X * f, br.Y * f);
                bl = new CornerRadius(bl.X * f, bl.Y * f);
            }
            return new CornerRadii(tl, tr, br, bl);

            static float Fit(float f, float side, float sum) => sum > 0 ? Math.Min(f, side / sum) : f;
        }

        /// <summary>The gradient line through the box's centre (CSS Images 3 §3.1.1) and its stops, positions resolved and fixed up.</summary>
        private GradientFill Gradient(ComputedStyle style, LinearGradient gradient, PixelRect rect)
        {
            float w = rect.Width, h = rect.Height;
            double corner = Math.Atan2(h, w) * 180 / Math.PI;
            double degrees = gradient.Corner switch
            {
                GradientCorner.TopRight => corner,
                GradientCorner.BottomRight => 180 - corner,
                GradientCorner.BottomLeft => 180 + corner,
                GradientCorner.TopLeft => -corner,
                _ => gradient.AngleDegrees,
            };
            double radians = degrees * Math.PI / 180;
            float dx = (float)Math.Sin(radians), dy = (float)-Math.Cos(radians);
            float length = Math.Abs(w * dx) + Math.Abs(h * dy);
            float cx = rect.X + w / 2, cy = rect.Y + h / 2;

            ColorStop[] stops = gradient.Stops;
            var offsets = new float[stops.Length];
            for (int i = 0; i < stops.Length; i++)
            {
                CssValue position = stops[i].Position;
                offsets[i] = position.Kind switch
                {
                    CssValueKind.Percentage => position.Number / 100,
                    CssValueKind.Length => length > 0 ? position.Number / length : 0,
                    _ => float.NaN,
                };
            }
            if (float.IsNaN(offsets[0]))
                offsets[0] = 0;
            if (float.IsNaN(offsets[^1]))
                offsets[^1] = 1;
            for (int i = 1; i < offsets.Length; i++)
            {
                if (!float.IsNaN(offsets[i]))
                    offsets[i] = Math.Max(offsets[i], offsets[i - 1]);
            }
            for (int i = 1; i < offsets.Length; i++)
            {
                if (!float.IsNaN(offsets[i]))
                    continue;
                int next = i;
                while (float.IsNaN(offsets[next]))
                    next++;
                float from = offsets[i - 1], step = (offsets[next] - from) / (next - i + 1);
                for (int j = i; j < next; j++)
                    offsets[j] = from + step * (j - i + 1);
            }
            int first = _list.Stops.Count;
            for (int i = 0; i < stops.Length; i++)
                _list.Stops.Add(new GradientStop(offsets[i], ColorOf(style, stops[i].Color)));
            return new GradientFill(cx - dx * length / 2, cy - dy * length / 2, cx + dx * length / 2, cy + dy * length / 2, first, stops.Length);
        }

        // ---- values and snapping ----

        private static uint ColorOf(ComputedStyle style, CompactValue value)
            => value.Kind == CssValueKind.Color ? value.Rgba : value.IsKeyword(CssKeywords.Currentcolor) ? style.Color.Rgba : 0;

        private static uint ColorOf(ComputedStyle style, CssValue value)
            => value.Kind == CssValueKind.Color ? value.Rgba : value.IsKeyword(CssKeywords.Currentcolor) ? style.Color.Rgba : 0;

        private static uint Alpha(uint rgba) => rgba & 0xFF;

        /// <summary>Layout units to the nearest pixel, halves up (LayoutUnit::Round).</summary>
        private static int Snap(int units) => (units + LayoutUnits.PerPixel / 2) >> 6;

        private static PixelRect Snap(int x, int y, int width, int height)
        {
            int left = Snap(x), top = Snap(y);
            return new PixelRect(left, top, Snap(x + width) - left, Snap(y + height) - top);
        }

        private static int Round(float pixels) => (int)MathF.Floor(pixels + 0.5f);
    }
}
