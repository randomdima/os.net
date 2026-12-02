using System;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace OsNet.Drivers.Display
{
    /// <summary>Reads one of a surface's rows as 0x00RRGGBB into <paramref name="destination"/> (Width pixels).</summary>
    public delegate void SurfaceRowReader(int y, Span<uint> destination);

    /// <summary>
    /// Reading scanout memory back (GPU-Device-Plan.md R0). A framebuffer is mapped write-combining, where every ordinary
    /// load is an uncached read of its own; streaming loads (MOVNTDQA) fetch a whole line at a time instead.
    /// </summary>
    public static unsafe class ScanoutRead
    {
        /// <summary>Pixels per staged chunk (<see cref="CopyStreaming"/>): 4 KiB, which stays in the L1 cache.</summary>
        private const int StagingPixels = 1024;

        /// <summary>
        /// Copies <paramref name="destination"/>'s length of pixels from <paramref name="source"/> with streaming loads
        /// where the CPU has them. On write-back memory they are ordinary loads.
        /// </summary>
        /// <remarks>
        /// The loads go into a small buffer first, then to <paramref name="destination"/>: on the device (Ryzen 7 255),
        /// streaming loads from write-combining memory interleaved with stores to a destination not in the cache ran 30
        /// times slower. A 2560×1440 frame read straight into a 14 MiB array took 350–375 ms, through one row's buffer
        /// and a copy 12–13 ms (Tech-Debt S104).
        /// </remarks>
        public static void CopyStreaming(uint* source, Span<uint> destination)
        {
            Span<uint> staging = stackalloc uint[StagingPixels];
            for (int done = 0; done < destination.Length; done += StagingPixels)
            {
                Span<uint> chunk = staging[..Math.Min(StagingPixels, destination.Length - done)];
                CopyStreamingDirect(source + done, chunk);
                chunk.CopyTo(destination[done..]);
            }
        }

        private static void CopyStreamingDirect(uint* source, Span<uint> destination)
        {
            int count = destination.Length, i = 0;
            fixed (uint* target = destination)
            {
                if (Avx2.IsSupported)
                {
                    for (; i < count && ((nuint)(source + i) & 31) != 0; i++)
                        target[i] = source[i];
                    for (; i + 8 <= count; i += 8)
                        Avx.Store(target + i, Avx2.LoadAlignedVector256NonTemporal(source + i));
                }
                else if (Sse41.IsSupported)
                {
                    for (; i < count && ((nuint)(source + i) & 15) != 0; i++)
                        target[i] = source[i];
                    for (; i + 4 <= count; i += 4)
                        Sse2.Store(target + i, Sse41.LoadAlignedVector128NonTemporal(source + i));
                }
                for (; i < count; i++)
                    target[i] = source[i];
            }
        }

        /// <summary>
        /// Orders the streaming loads before and after against the ordinary ones: they are weakly ordered, so a check of
        /// a draw counter after a copy needs this between the two.
        /// </summary>
        public static void Fence()
        {
            if (Sse2.IsSupported)
                Sse2.MemoryFence();
            else
                System.Threading.Interlocked.MemoryBarrier();
        }

        /// <summary>
        /// Pixels of another layout, in place, as 0x00RRGGBB: each channel <c>size</c> bits at <c>shift</c>, widened or
        /// narrowed to 8 bits. The firmware's usual layout (8 bits at 16, 8, 0) is already that, but for the top byte.
        /// </summary>
        public static void ToRgb(Span<uint> pixels, PixelLayout layout)
        {
            if (layout.IsRgb)
            {
                foreach (ref uint pixel in pixels)
                    pixel &= 0xFFFFFF;
                return;
            }
            foreach (ref uint pixel in pixels)
            {
                uint value = pixel;
                pixel = Channel(value, layout.RedShift, layout.RedSize) << 16 | Channel(value, layout.GreenShift, layout.GreenSize) << 8
                    | Channel(value, layout.BlueShift, layout.BlueSize);
            }

            static uint Channel(uint value, byte shift, byte size)
            {
                if (size == 0)
                    return 0;
                uint bits = (value >> shift) & ((1u << size) - 1);
                return size >= 8 ? bits >> (size - 8) : bits * 255 / ((1u << size) - 1);
            }
        }
    }

    /// <summary>Where a 32-bit pixel keeps its channels: each <c>Size</c> bits from bit <c>Shift</c>.</summary>
    public readonly record struct PixelLayout(byte RedShift, byte RedSize, byte GreenShift, byte GreenSize, byte BlueShift, byte BlueSize)
    {
        public static PixelLayout Rgb => new PixelLayout(16, 8, 8, 8, 0, 8);

        /// <summary>0xXXRRGGBB: 8 bits each at 16, 8 and 0.</summary>
        public bool IsRgb => this == Rgb;
    }
}
