using System;

namespace OsNet.Kernel.Execution
{
    /// <summary>Text the engine's exports hand app code through the caller's buffer.</summary>
    internal static unsafe class TextBuffer
    {
        /// <summary>Writes as much of <paramref name="text"/> as fits in <paramref name="capacity"/> characters; returns how many it wrote.</summary>
        public static int Write(ReadOnlySpan<char> text, char* buffer, int capacity)
        {
            int length = Math.Min(text.Length, capacity);
            text.Slice(0, length).CopyTo(new Span<char>(buffer, length));
            return length;
        }
    }
}
