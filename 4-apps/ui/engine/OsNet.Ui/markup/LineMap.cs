using System;
using System.Collections.Generic;

namespace OsNet.Ui
{
    /// <summary>Offsets of a source text as lines and columns (from 1), its line starts found on first use: only diagnostics need them.</summary>
    public sealed class LineMap(string source, string text)
    {
        private int[] _starts;

        public SourceLocation Locate(int offset)
        {
            _starts ??= Starts(text);
            int line = Array.BinarySearch(_starts, offset);
            if (line < 0)
                line = ~line - 1;
            return new SourceLocation(source, line + 1, offset - _starts[line] + 1);
        }

        /// <summary>Where each line starts; a line break is LF, CR LF or a lone CR.</summary>
        private static int[] Starts(string text)
        {
            var starts = new List<int> { 0 };
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '\n' || (text[i] == '\r' && (i + 1 == text.Length || text[i + 1] != '\n')))
                    starts.Add(i + 1);
            }
            return starts.ToArray();
        }
    }
}
