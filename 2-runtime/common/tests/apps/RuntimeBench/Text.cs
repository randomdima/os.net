using System;
using System.Text;

namespace OsNet.Apps.RuntimeBench
{
    /// <summary>
    /// The BCL's vectorized paths: on os.net 128-bit only (x86-64-v2, OS-Plan.md D10), on stock .NET up to what the CPU
    /// has. Each search finds its target at the end of 4 KiB.
    /// </summary>
    public static class Text
    {
        private const int Size = 4096;

        private static byte[] s_bytes = Array.Empty<byte>();
        private static byte[] s_bytesCopy = Array.Empty<byte>();
        private static string s_haystack = "";
        private static string s_ascii = "";
        private static string s_mixed = "";
        private static byte[] s_asciiBytes = Array.Empty<byte>();
        private static byte[] s_encoded = Array.Empty<byte>();
        private static char[] s_decoded = Array.Empty<char>();
        private static string s_hashed = "";

        public static void Prepare()
        {
            s_bytes = new byte[Size];
            for (int i = 0; i < Size - 1; i++)
                s_bytes[i] = (byte)(i % 100 + 1);
            s_bytes[Size - 1] = 0x7F;
            s_bytesCopy = (byte[])s_bytes.Clone();

            var haystack = new StringBuilder(Size);
            while (haystack.Length < Size - 8)
                haystack.Append("abcdefghijklmnopqrstuvw");
            haystack.Length = Size - 8;
            haystack.Append("needle!z");
            s_haystack = haystack.ToString();

            var ascii = new StringBuilder(Size);
            while (ascii.Length < Size)
                ascii.Append("The quick brown fox jumps over the lazy dog. ");
            ascii.Length = Size;
            s_ascii = ascii.ToString();
            s_asciiBytes = Encoding.UTF8.GetBytes(s_ascii);

            var mixed = new StringBuilder(Size);
            while (mixed.Length < Size)
                mixed.Append("Grüße, café, naïve — 東京 and Zürich. ");
            mixed.Length = Size;
            s_mixed = mixed.ToString();

            s_encoded = new byte[Encoding.UTF8.GetMaxByteCount(Size)];
            s_decoded = new char[Size];
            s_hashed = s_ascii.Substring(0, 64);
        }

        public static long IndexOfByte(int n)
        {
            ReadOnlySpan<byte> bytes = s_bytes;
            long sum = 0;
            for (int i = 0; i < n; i++)
                sum += bytes.IndexOf((byte)0x7F);
            return sum;
        }

        public static long IndexOfAnyChar(int n)
        {
            string haystack = s_haystack;
            long sum = 0;
            for (int i = 0; i < n; i++)
                sum += haystack.AsSpan().IndexOfAny('x', 'y', 'z');
            return sum;
        }

        public static long SequenceEqual(int n)
        {
            byte[] a = s_bytes, b = s_bytesCopy;
            long sum = 0;
            for (int i = 0; i < n; i++)
            {
                if (a.AsSpan().SequenceEqual(b))
                    sum += i;
            }
            return sum;
        }

        public static long IndexOfOrdinal(int n)
        {
            string haystack = s_haystack;
            long sum = 0;
            for (int i = 0; i < n; i++)
                sum += haystack.IndexOf("needle!", StringComparison.Ordinal);
            return sum;
        }

        /// <remarks>The hash is randomized per process: only whether it was computed enters the checksum.</remarks>
        public static long HashCode(int n)
        {
            string text = s_hashed;
            long sum = 0;
            for (int i = 0; i < n; i++)
                sum += text.GetHashCode() == 0 ? 0 : 1;
            return sum;
        }

        public static long EncodeAscii(int n)
        {
            string text = s_ascii;
            byte[] buffer = s_encoded;
            long sum = 0;
            for (int i = 0; i < n; i++)
                sum += Encoding.UTF8.GetBytes(text.AsSpan(), buffer.AsSpan());
            return sum;
        }

        public static long EncodeMixed(int n)
        {
            string text = s_mixed;
            byte[] buffer = s_encoded;
            long sum = 0;
            for (int i = 0; i < n; i++)
                sum += Encoding.UTF8.GetBytes(text.AsSpan(), buffer.AsSpan());
            return sum;
        }

        public static long DecodeAscii(int n)
        {
            byte[] bytes = s_asciiBytes;
            char[] buffer = s_decoded;
            long sum = 0;
            for (int i = 0; i < n; i++)
                sum += Encoding.UTF8.GetChars(bytes.AsSpan(), buffer.AsSpan());
            return sum;
        }
    }
}
