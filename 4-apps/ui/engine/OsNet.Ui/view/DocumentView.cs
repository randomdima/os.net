using System.Diagnostics;
using OsNet.Ui.Dom;
using OsNet.Ui.Layout;
using OsNet.Ui.Paint;
using OsNet.Ui.Style;

namespace OsNet.Ui
{
    /// <summary>What <see cref="DocumentView.Update"/> redid.</summary>
    public enum ViewChange : byte
    {
        /// <summary>Nothing was dirty: the display list is as it was.</summary>
        None,

        /// <summary>Restyled and painted again, layout kept: only paint-only properties changed.</summary>
        Repainted,

        LaidOut,
    }

    /// <summary>
    /// A document's stages for one viewport (Interaction-Plan.md §3.1, U3.0): style what is dirty, lay out only when a
    /// layout-affecting change or a new size asks for it, and paint when anything changed. A frame with nothing dirty
    /// costs a look at the document's flags.
    /// </summary>
    /// <remarks>Painting is whole: measurements decide whether partitions are repainted and spliced instead (§8).</remarks>
    public sealed class DocumentView
    {
        private readonly Document document;
        private readonly StyleEngine style;
        private readonly LayoutEngine layout;
        private readonly Painter _painter;
        private float _width = -1, _height = -1;

        public DocumentView(Document document, StyleEngine style, LayoutEngine layout)
        {
            (this.document, this.style, this.layout) = (document, style, layout);
            document.StateObserver = style.StateChanged;
            Scroll = new ScrollState(document, layout);
            Animations = new Animation.Animations(style);
            _painter = new Painter(layout, Scroll);
        }

        /// <summary>The view's transitions and animations (Interaction-Plan.md §4.8): while <see cref="Animation.Animations.NeedsFrames"/>, call <see cref="Update"/> every frame.</summary>
        public Animation.Animations Animations { get; }

        /// <summary>Something moves: the viewer should draw again at the display's rate rather than wait for input.</summary>
        public bool NeedsFrames => Animations.NeedsFrames;

        /// <summary>The scroll offsets this view paints with (Interaction-Plan.md §4.6).</summary>
        public ScrollState Scroll { get; }

        public Document Document => document;
        public StyleEngine Style => style;
        public LayoutEngine Layout => layout;
        public DisplayList List { get; } = new DisplayList();

        /// <summary>The canvas stays transparent where the document has no background (<see cref="Painter.TransparentCanvas"/>).</summary>
        public bool TransparentCanvas
        {
            get => _painter.TransparentCanvas;
            set => _painter.TransparentCanvas = value;
        }

        /// <summary>The last <see cref="Update"/>'s stage times, in milliseconds (0 for a stage that did not run).</summary>
        public double StyleMilliseconds { get; private set; }
        public double LayoutMilliseconds { get; private set; }
        public double PaintMilliseconds { get; private set; }

        /// <summary>Brings <see cref="List"/> up to date with the document at this viewport size.</summary>
        public ViewChange Update(float width, float height)
        {
            StyleMilliseconds = LayoutMilliseconds = PaintMilliseconds = 0;
            bool resized = width != _width || height != _height;
            if (resized)
            {
                style.SetViewport(width, height, document);
                (_width, _height) = (width, height);
            }
            if (Animations.Count > 0)
                Animations.Apply();                     // this frame's values, marking what they change
            if ((document.Flags & NodeFlags.AnyDirty) == 0)
                return ViewChange.None;
            long start = Stopwatch.GetTimestamp();
            style.Style(document);
            if ((document.Flags & (NodeFlags.StyleDirty | NodeFlags.ChildStyleDirty)) != 0)
                style.Style(document);                  // descendants of an element whose inherited values animate
            long styled = Stopwatch.GetTimestamp();
            StyleMilliseconds = Milliseconds(start, styled);
            ViewChange change;
            if (resized || (document.Flags & (NodeFlags.LayoutDirty | NodeFlags.ChildLayoutDirty)) != 0)
            {
                layout.Layout(document, width, height);
                Scroll.Clamp();
                change = ViewChange.LaidOut;
            }
            else if ((document.Flags & (NodeFlags.PaintDirty | NodeFlags.ChildPaintDirty)) != 0)
            {
                layout.RefreshStyles();
                change = ViewChange.Repainted;
            }
            else
                return ViewChange.None;                 // restyled to the same values
            long laidOut = Stopwatch.GetTimestamp();
            LayoutMilliseconds = change == ViewChange.LaidOut ? Milliseconds(styled, laidOut) : 0;
            _painter.Paint(List);
            document.ClearFlags(NodeFlags.PaintDirty | NodeFlags.ChildPaintDirty);
            PaintMilliseconds = Milliseconds(laidOut, Stopwatch.GetTimestamp());
            return change;
        }

        /// <summary>
        /// Styles and lays out what changed since the last frame, at the last frame's size, leaving the painting to the next
        /// <see cref="Update"/>: what needs boxes between frames (Tab looking for the next rendered element) sees them.
        /// </summary>
        public void EnsureLayout()
        {
            if (_width < 0 || (document.Flags & (NodeFlags.StyleDirty | NodeFlags.ChildStyleDirty | NodeFlags.LayoutDirty | NodeFlags.ChildLayoutDirty)) == 0)
                return;
            style.Style(document);
            if ((document.Flags & (NodeFlags.LayoutDirty | NodeFlags.ChildLayoutDirty)) == 0)
                return;
            layout.Layout(document, _width, _height);
            Scroll.Clamp();
            document.DocumentElement?.MarkDirty(NodeFlags.PaintDirty);     // the next frame paints what was laid out here
        }

        private static double Milliseconds(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;
    }
}
