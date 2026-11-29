using System.Runtime;
using System.Runtime.CompilerServices;
using OsNet.Kernel.Arch.X64;

namespace OsNet.Kernel.Testing
{
    /// <summary>
    /// Every vector and opmask register the enabled extended state has (<see cref="ExtendedState.VectorBytes"/>), as
    /// 1-boot/machine/boot/entry.S's test routines lay them out: xmm0-15, ymm0-15, or zmm0-31 followed by k0-7.
    /// </summary>
    internal static unsafe class VectorRegisters
    {
        public const int MaxBytes = 32 * 64 + 8 * 8;

        /// <summary>Loads the registers from <paramref name="values"/>, takes a breakpoint (<paramref name="spins"/> = 0) or spins, and stores them to <paramref name="observed"/>.</summary>
        [RuntimeImport("osnet_test_hold_vectors"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void Hold(byte* values, byte* observed, ulong width, ulong spins);

        /// <summary>Sets every register of the width to all ones, upper halves left dirty.</summary>
        [RuntimeImport("osnet_test_clobber_vectors"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void Clobber(ulong width);

        public static int Bytes(uint width) => width == 64 ? MaxBytes : 16 * (int)width;

        /// <summary>A distinct value in every 8 bytes (splitmix64 of the seed and position).</summary>
        public static void Fill(byte* values, int bytes, ulong seed)
        {
            for (int i = 0; i < bytes / 8; i++)
            {
                ulong z = seed + (ulong)(i + 1) * 0x9E37_79B9_7F4A_7C15;
                z = (z ^ (z >> 30)) * 0xBF58_476D_1CE4_E5B9;
                z = (z ^ (z >> 27)) * 0x94D0_49BB_1331_11EB;
                ((ulong*)values)[i] = z ^ (z >> 31);
            }
        }

        /// <returns>The number of 8-byte words that differ.</returns>
        public static int CountDifferences(byte* expected, byte* observed, int bytes)
        {
            int differences = 0;
            for (int i = 0; i < bytes / 8; i++)
            {
                if (((ulong*)expected)[i] != ((ulong*)observed)[i])
                    differences++;
            }
            return differences;
        }
    }
}
