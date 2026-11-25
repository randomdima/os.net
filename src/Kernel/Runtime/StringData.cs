namespace OsNet.Kernel.Runtime
{
    /// <summary>Allocation-free string helpers for code that runs where allocation is forbidden (interrupts, panics).</summary>
    internal static unsafe class StringData
    {
        /// <summary>Pointer to the first UTF-16 code unit; valid for the object's lifetime (the heap never moves objects).</summary>
        public static char* Chars(string text)
        {
            fixed (char* chars = text)
                return chars;
        }

        public static char At(string text, int index)
        {
            if ((uint)index >= (uint)text.Length)
                Diagnostics.Panic.Halt("string index out of range");
            return Chars(text)[index];
        }

        public static string Create(char* chars, int length) => new string(chars, 0, length);
    }
}
