using System.Runtime.CompilerServices;

namespace System
{
    /// <summary>Block copy/fill targets for ILC's MemCpy/MemSet/MemZero helpers; ILC binds them by name.</summary>
    internal static unsafe class SpanHelpers
    {
        [Intrinsic]
        internal static void Memmove(ref byte dest, ref byte src, nuint len)
        {
            fixed (byte* d = &dest)
            fixed (byte* s = &src)
            {
                if (d <= s || d >= s + len)
                {
                    for (nuint i = 0; i < len; i++)
                        d[i] = s[i];
                }
                else
                {
                    for (nuint i = len; i > 0; i--)
                        d[i - 1] = s[i - 1];
                }
            }
        }

        internal static void Fill(ref byte dest, byte value, nuint len)
        {
            fixed (byte* d = &dest)
            {
                for (nuint i = 0; i < len; i++)
                    d[i] = value;
            }
        }

        [Intrinsic]
        internal static void ClearWithoutReferences(ref byte dest, nuint len) => Fill(ref dest, 0, len);
    }

    public static class Buffer
    {
        /// <remarks>No GC exists in the kernel world yet, so no write barrier is needed (M2 changes this).</remarks>
        internal static void BulkMoveWithWriteBarrier(ref byte destination, ref byte source, nuint byteCount) =>
            SpanHelpers.Memmove(ref destination, ref source, byteCount);
    }
}
