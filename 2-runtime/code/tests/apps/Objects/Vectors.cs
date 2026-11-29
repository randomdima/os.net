using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text;

namespace OsNet.Apps.Objects
{
    /// <summary>
    /// The vector ISA JIT-compiled code is given (Runtime-Perf-Plan.md S3): what it reports, and vectorised BCL paths
    /// checked against scalar loops at every length and position around the 16-, 32- and 64-byte widths.
    /// </summary>
    public static class Vectors
    {
        private const MethodImplOptions Optimized = MethodImplOptions.AggressiveOptimization;

        /// <summary>One bit each: Vector128, Vector256 and Vector512 accelerated; AVX2, AVX-512F; Vector&lt;T&gt; 16 bytes.</summary>
        [MethodImpl(Optimized)]
        public static int Widths() =>
            (Vector128.IsHardwareAccelerated ? 1 : 0)
            | (Vector256.IsHardwareAccelerated ? 2 : 0)
            | (Vector512.IsHardwareAccelerated ? 4 : 0)
            | (Avx2.IsSupported ? 8 : 0)
            | (Avx512F.IsSupported ? 16 : 0)
            | (Vector.IsHardwareAccelerated && Vector<byte>.Count == 16 ? 32 : 0);

        /// <summary>Explicit 256- and 512-bit arithmetic, accelerated or not: 0 when every lane is right.</summary>
        [MethodImpl(Optimized)]
        public static int ExplicitArithmetic()
        {
            int wrong = 0;
            Vector256<int> a256 = Vector256.Create(0, 1, 2, 3, 4, 5, 6, 7);
            Vector256<int> sum256 = a256 * 3 + Vector256.Create(5);
            for (int i = 0; i < Vector256<int>.Count; i++)
                wrong += sum256[i] == i * 3 + 5 ? 0 : 1;
            Vector512<long> a512 = Vector512.Create(1L, 2, 3, 4, 5, 6, 7, 8);
            Vector512<long> shifted = Vector512.ShiftLeft(a512, 40) ^ Vector512.Create(-1L);
            for (int i = 0; i < Vector512<long>.Count; i++)
                wrong += shifted[i] == (((long)(i + 1) << 40) ^ -1L) ? 0 : 1;
            wrong += Vector512.Sum(Vector512.Create(3)) == 48 ? 0 : 1;
            wrong += Vector256.ExtractMostSignificantBits(Vector256.Create((sbyte)-1)) == uint.MaxValue ? 0 : 1;
            return wrong;
        }

        /// <summary>
        /// Span search, comparison, counting and ASCII transcoding over lengths 0 to 200, with the sought value at every
        /// position and in none: the number of answers that differ from a scalar loop's.
        /// </summary>
        [MethodImpl(Optimized)]
        public static int BclAgreesWithScalar()
        {
            int wrong = 0;
            for (int length = 0; length <= 200; length++)
            {
                byte[] bytes = new byte[length];
                char[] chars = new char[length];
                long[] longs = new long[length];
                for (int i = 0; i < length; i++)
                {
                    bytes[i] = (byte)('a' + i % 23);
                    chars[i] = (char)('a' + i % 23);
                    longs[i] = 1000 + i;
                }
                for (int at = -1; at < length; at++)
                {
                    if (at >= 0)
                    {
                        bytes[at] = (byte)'!';
                        chars[at] = '#';
                        longs[at] = -7;
                    }
                    wrong += bytes.AsSpan().IndexOf((byte)'!') == at ? 0 : 1;
                    wrong += bytes.AsSpan().LastIndexOf((byte)'!') == at ? 0 : 1;
                    wrong += chars.AsSpan().IndexOfAny('#', '%', '&') == at ? 0 : 1;
                    wrong += chars.AsSpan().IndexOfAnyExcept('#') == (length == 0 || (length == 1 && at == 0) ? -1 : at == 0 ? 1 : 0) ? 0 : 1;
                    wrong += Array.IndexOf(longs, -7L) == at ? 0 : 1;
                    wrong += bytes.AsSpan().Count((byte)'!') == (at >= 0 ? 1 : 0) ? 0 : 1;
                    wrong += new string(chars).IndexOf("#a", StringComparison.Ordinal) == ScalarIndexOf(chars, '#', 'a') ? 0 : 1;
                    if (at >= 0)
                    {
                        bytes[at] = (byte)('a' + at % 23);
                        chars[at] = (char)('a' + at % 23);
                        longs[at] = 1000 + at;
                    }
                }

                byte[] copy = (byte[])bytes.Clone();
                wrong += bytes.AsSpan().SequenceEqual(copy) ? 0 : 1;
                if (length > 0)
                {
                    copy[length - 1] ^= 1;
                    wrong += bytes.AsSpan().SequenceEqual(copy) ? 1 : 0;
                    wrong += Math.Sign(bytes.AsSpan().SequenceCompareTo(copy)) == ScalarCompare(bytes, copy) ? 0 : 1;
                }

                string text = new string(chars);
                byte[] utf8 = Encoding.UTF8.GetBytes(text);
                wrong += utf8.AsSpan().SequenceEqual(bytes) ? 0 : 1;
                wrong += Encoding.UTF8.GetString(bytes) == text ? 0 : 1;
                wrong += text.ToUpperInvariant() == ScalarUpper(chars) ? 0 : 1;
                wrong += Ascii.IsValid(bytes) ? 0 : 1;
            }
            return wrong;
        }

        private static int ScalarIndexOf(char[] chars, char first, char second)
        {
            for (int i = 0; i + 1 < chars.Length; i++)
            {
                if (chars[i] == first && chars[i + 1] == second)
                    return i;
            }
            return -1;
        }

        private static int ScalarCompare(byte[] a, byte[] b)
        {
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i])
                    return a[i] < b[i] ? -1 : 1;
            }
            return 0;
        }

        private static string ScalarUpper(char[] chars)
        {
            var upper = new char[chars.Length];
            for (int i = 0; i < chars.Length; i++)
                upper[i] = chars[i] >= 'a' && chars[i] <= 'z' ? (char)(chars[i] - 32) : chars[i];
            return new string(upper);
        }
    }
}
