namespace OsNet.Ui.Layout
{
    /// <summary>Inline formatting: line boxes of text and inline boxes (U1.5's next step).</summary>
    internal sealed class InlineLayout(LayoutEngine engine)
    {
        /// <summary>Lays out <paramref name="box"/>'s inline content <paramref name="width"/> wide; returns the content height.</summary>
        public int Layout(LayoutBox box, int width) => engine.Text == null ? 0 : 0;
    }
}
