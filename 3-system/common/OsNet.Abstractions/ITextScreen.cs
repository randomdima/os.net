using System;

namespace OsNet.Devices
{
    /// <summary>A screen of character cells the terminal writes to: text with <c>\n</c>, <c>\r</c>, <c>\b</c> and <c>\t</c>.</summary>
    public interface ITextScreen
    {
        int Columns { get; }
        int Rows { get; }

        /// <summary>Writes <paramref name="text"/> at the cursor, scrolling as needed, and shows the result.</summary>
        void Write(ReadOnlySpan<char> text);
    }
}
