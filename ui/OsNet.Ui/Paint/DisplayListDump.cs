using System.Linq;
using System.Globalization;
using System.Text;

namespace OsNet.Ui.Paint
{
    /// <summary>
    /// The display list as text (UI-Engine-Plan.md §4.8): one command a line, indented inside clips and layers, then the
    /// partitions. The second consumer of the list, after the renderer; tests keep these as snapshots.
    /// </summary>
    /// <example>
    /// <code>
    /// size 640x400
    /// rect 0,0 640x400 #ffffffff
    /// rect 12,8 129x24 #2e6da4ff radii 4
    /// border 0,0 100x40 6 #e03c31ff solid radii 26
    /// glyphs 22,12 31x16 font Liberation Sans 400 14px #ffffffff baseline 25: 40@22 68@31
    /// clip 10,10 100x40
    ///   ...
    /// end clip
    /// partition 0 html [0,57)
    /// </code>
    /// </example>
    public static class DisplayListDump
    {
        /// <summary>The dump of <paramref name="list"/>, its fonts named by <paramref name="text"/>.</summary>
        public static string Write(DisplayList list, Layout.ITextPort text)
        {
            var dump = new StringBuilder();
            dump.Append("size ").Append(list.Width).Append('x').Append(list.Height).Append('\n');
            int depth = 0;
            foreach (DisplayCommand command in list.Commands)
            {
                if (command.Kind is DisplayCommandKind.PopClip or DisplayCommandKind.PopLayer or DisplayCommandKind.PopTransform)
                    depth--;
                dump.Append(' ', 2 * depth);
                switch (command.Kind)
                {
                    case DisplayCommandKind.Rect:
                        dump.Append("rect ").Append(Rect(command.Rect)).Append(' ').Append(Color(command.Color)).Append(Radii(command.Radii));
                        break;
                    case DisplayCommandKind.Gradient:
                    {
                        GradientFill g = list.Gradients[command.Index];
                        dump.Append("gradient ").Append(Rect(command.Rect)).Append(" line ").Append(Number(g.StartX)).Append(',').Append(Number(g.StartY))
                            .Append(" to ").Append(Number(g.EndX)).Append(',').Append(Number(g.EndY)).Append(" stops");
                        for (int i = 0; i < g.StopCount; i++)
                        {
                            GradientStop stop = list.Stops[g.FirstStop + i];
                            dump.Append(i == 0 ? " " : ", ").Append(Color(stop.Color)).Append(' ').Append(Number(stop.Offset));
                        }
                        dump.Append(Radii(command.Radii));
                        break;
                    }
                    case DisplayCommandKind.Border:
                    {
                        BorderSides b = list.Borders[command.Index];
                        dump.Append("border ").Append(Rect(command.Rect)).Append(' ');
                        dump.Append(b.Top == b.Right && b.Right == b.Bottom && b.Bottom == b.Left ? $"{b.Top}" : $"{b.Top}/{b.Right}/{b.Bottom}/{b.Left}").Append(' ');
                        dump.Append(b.TopColor == b.RightColor && b.RightColor == b.BottomColor && b.BottomColor == b.LeftColor
                            ? Color(b.TopColor) : $"{Color(b.TopColor)}/{Color(b.RightColor)}/{Color(b.BottomColor)}/{Color(b.LeftColor)}").Append(' ');
                        dump.Append(b.TopStyle == b.RightStyle && b.RightStyle == b.BottomStyle && b.BottomStyle == b.LeftStyle
                            ? Keyword(b.TopStyle) : $"{Keyword(b.TopStyle)}/{Keyword(b.RightStyle)}/{Keyword(b.BottomStyle)}/{Keyword(b.LeftStyle)}");
                        dump.Append(Radii(command.Radii));
                        break;
                    }
                    case DisplayCommandKind.Glyphs:
                    {
                        GlyphRun run = list.Runs[command.Index];
                        System.ReadOnlySpan<PlacedGlyph> glyphs = list.GlyphsOf(run);
                        dump.Append("glyphs ").Append(Rect(command.Rect)).Append(" font ").Append(text.FontName(run.Font)).Append(' ').Append(Number(run.Size)).Append("px ")
                            .Append(Color(run.Color)).Append(" baseline ").Append(glyphs.Length > 0 ? glyphs[0].Y : 0).Append(':');
                        foreach (PlacedGlyph glyph in glyphs)
                        {
                            dump.Append(' ').Append(glyph.Glyph).Append('@').Append(glyph.X);
                            if (glyph.Subpixel != 0)
                                dump.Append('.').Append(glyph.Subpixel * 25);
                            if (glyph.Y != glyphs[0].Y)
                                dump.Append(',').Append(glyph.Y);
                        }
                        break;
                    }
                    case DisplayCommandKind.Image:
                        dump.Append("image ").Append(Rect(command.Rect)).Append(" #").Append(command.Index);
                        break;
                    case DisplayCommandKind.PushClip:
                        dump.Append("clip ").Append(Rect(command.Rect)).Append(Radii(command.Radii));
                        depth++;
                        break;
                    case DisplayCommandKind.PushLayer:
                        dump.Append("layer ").Append(Number(command.Opacity));
                        depth++;
                        break;
                    case DisplayCommandKind.PopClip:
                        dump.Append("end clip");
                        break;
                    case DisplayCommandKind.PopLayer:
                        dump.Append("end layer");
                        break;
                    case DisplayCommandKind.PushTransform:
                    {
                        Affine m = list.Transforms[command.Index].Matrix;
                        dump.Append("transform matrix(").Append(string.Join(", ", new[] { m.A, m.B, m.C, m.D, m.E, m.F }.Select(Number))).Append(')');
                        depth++;
                        break;
                    }
                    case DisplayCommandKind.PopTransform:
                        dump.Append("end transform");
                        break;
                }
                dump.Append('\n');
            }
            for (int i = 0; i < list.Partitions.Count; i++)
            {
                DisplayPartition p = list.Partitions[i];
                string name = p.Element != null ? p.Element.Document.Atoms.Name(p.Element.Tag) : "(anonymous)";
                dump.Append("partition ").Append(i).Append(' ').Append(name).Append(" [").Append(p.Start).Append(',').Append(p.End).Append(')');
                if (p.Parent >= 0)
                    dump.Append(" in ").Append(p.Parent);
                dump.Append('\n');
            }
            return dump.ToString();
        }

        private static string Rect(PixelRect r) => $"{r.X},{r.Y} {r.Width}x{r.Height}";

        private static string Color(uint rgba) => "#" + rgba.ToString("x8", CultureInfo.InvariantCulture);

        private static string Number(float value) => value.ToString("0.###", CultureInfo.InvariantCulture);

        private static string Keyword(int atom) => atom switch
        {
            Css.CssKeywords.Solid => "solid",
            Css.CssKeywords.Dashed => "dashed",
            Css.CssKeywords.Dotted => "dotted",
            Css.CssKeywords.Double => "double",
            Css.CssKeywords.None => "none",
            _ => "style" + atom.ToString(CultureInfo.InvariantCulture),
        };

        private static string Radii(CornerRadii r)
        {
            if (r.IsZero && r.TopLeft.X + r.TopRight.X + r.BottomRight.X + r.BottomLeft.X == 0)
                return "";
            CornerRadius tl = r.TopLeft;
            bool uniform = r.TopRight == tl && r.BottomRight == tl && r.BottomLeft == tl;
            if (uniform && tl.X == tl.Y)
                return " radii " + Number(tl.X);
            return $" radii {Corner(r.TopLeft)} {Corner(r.TopRight)} {Corner(r.BottomRight)} {Corner(r.BottomLeft)}";

            static string Corner(CornerRadius c) => c.X == c.Y ? Number(c.X) : $"{Number(c.X)}/{Number(c.Y)}";
        }
    }
}
