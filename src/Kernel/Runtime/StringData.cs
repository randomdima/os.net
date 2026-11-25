namespace OsNet.Kernel.Runtime
{
    /// <summary>Character access for the kernel world, whose minimal String type (Runtime.Base) has no indexer.</summary>
    internal static unsafe class StringData
    {
        /// <summary>Pointer to the first UTF-16 code unit; valid for the object's lifetime (the heap never moves objects).</summary>
        public static char* Chars(string text)
        {
            // Raw data of a string starts with its int length, followed by the characters.
            fixed (byte* raw = &text.GetRawData())
                return (char*)(raw + sizeof(int));
        }

        public static char At(string text, int index)
        {
            if ((uint)index >= (uint)text.Length)
                Diagnostics.Panic.Halt("string index out of range");
            return Chars(text)[index];
        }
    }
}
