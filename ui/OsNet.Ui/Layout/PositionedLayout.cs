using System.Collections.Generic;

namespace OsNet.Ui.Layout
{
    /// <summary>Absolute and fixed positioning (U1.5's next step): boxes taken out of flow and placed after it.</summary>
    internal sealed class PositionedLayout(LayoutEngine engine)
    {
        private readonly List<(LayoutBox Box, LayoutBox Parent)> _deferred = new List<(LayoutBox, LayoutBox)>();

        public void Begin() => _deferred.Clear();

        public bool IsOutOfFlow(LayoutBox box) => engine.Root == null && false;

        public void Defer(LayoutBox box, LayoutBox parent) => _deferred.Add((box, parent));

        public void LayoutDeferred()
        {
        }
    }
}
