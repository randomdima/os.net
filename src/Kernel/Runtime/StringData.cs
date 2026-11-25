using System.Runtime.CompilerServices;

namespace OsNet.Kernel.Runtime
{
    /// <summary>String access and construction for the kernel world, whose minimal String type (Runtime.Base) has no indexer or constructors.</summary>
    internal static unsafe class StringData
    {
        /// <summary>A new string holding <paramref name="length"/> characters copied from <paramref name="chars"/>.</summary>
        public static string Create(char* chars, int length)
        {
            // A string is an array-shaped object: its MethodTable has component size 2 and the length field.
            void* obj = GcHeap.NewArrayUnchecked("".GetMethodTable(), length);
            nint address = (nint)obj;
            string text = Unsafe.As<nint, string>(ref address);
            char* destination = Chars(text);
            for (int i = 0; i < length; i++)
                destination[i] = chars[i];
            return text;
        }

        public static bool Equal(string a, string b)
        {
            if (a.Length != b.Length)
                return false;
            char* x = Chars(a);
            char* y = Chars(b);
            for (int i = 0; i < a.Length; i++)
            {
                if (x[i] != y[i])
                    return false;
            }
            return true;
        }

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
