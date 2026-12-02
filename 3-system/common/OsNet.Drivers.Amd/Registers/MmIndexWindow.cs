using System;
using System.Threading;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Amd.Registers
{
    /// <summary>
    /// The GPU's own window onto its memory ("VRAM", on an APU the carve-out): <c>MM_INDEX</c> and <c>MM_INDEX_HI</c>
    /// select an address, <c>MM_DATA</c> reads or writes the dword there, as amdgpu's <c>amdgpu_device_mm_access()</c>
    /// does. It reaches what no CPU mapping does before GMC is set up, such as the 780M's discovery table, which BAR 0 does
    /// not cover and the CPU reads as all-ones (GPU-Device-Bringup.md step 3).
    /// </summary>
    /// <remarks>
    /// <para>One window per GPU, shared by everything that uses it: the index registers are one piece of state, so each
    /// access holds the window's lock from the first index write to the last data access, as amdgpu's
    /// <c>mmio_idx_lock</c> does. Nothing may write <c>MM_INDEX</c> outside this class.</para>
    /// <para>Each read saves both index registers first and puts them back after, so whatever selected an address before
    /// (the firmware, a previous instance) finds it unchanged. Selecting an address changes no engine's state; only
    /// <c>MM_DATA</c> touches memory, and this class only reads it.</para>
    /// </remarks>
    public sealed class MmIndexWindow(IRegisterSpace mmio)
    {
        /// <summary><c>MM_INDEX</c>'s bit 31: the index is a memory address, not a register's.</summary>
        private const uint MemorySpace = 0x80000000;
        /// <summary><c>MM_INDEX</c> holds an address's low 31 bits, <c>MM_INDEX_HI</c> the rest.</summary>
        private const int LowBits = 31;

        private readonly Lock _lock = new Lock();

        /// <summary>
        /// Reads <paramref name="destination"/>'s length in dwords from GPU memory offset <paramref name="offset"/> (the
        /// offset within the frame buffer, as amdgpu's <c>pos</c>).
        /// </summary>
        /// <exception cref="ArgumentException"><paramref name="offset"/> is not dword-aligned.</exception>
        public void Read(ulong offset, Span<uint> destination)
        {
            if (offset % 4 != 0)
                throw new ArgumentException("the window reads whole dwords", nameof(offset));
            const uint index = FixedRegisters.MM_INDEX * 4, indexHigh = FixedRegisters.MM_INDEX_HI * 4, data = FixedRegisters.MM_DATA * 4;
            lock (_lock)
            {
                uint savedIndex = mmio.Read32(index), savedHigh = mmio.Read32(indexHigh);
                uint high = uint.MaxValue;
                for (int i = 0; i < destination.Length; i++, offset += 4)
                {
                    mmio.Write32(index, (uint)offset | MemorySpace);
                    if ((uint)(offset >> LowBits) != high)
                    {
                        high = (uint)(offset >> LowBits);
                        mmio.Write32(indexHigh, high);
                    }
                    destination[i] = mmio.Read32(data);
                }
                mmio.Write32(indexHigh, savedHigh);
                mmio.Write32(index, savedIndex);
            }
        }

        /// <summary>Reads <paramref name="bytes"/> (a multiple of 4) from GPU memory offset <paramref name="offset"/>.</summary>
        public byte[] Read(ulong offset, int bytes)
        {
            if (bytes % 4 != 0)
                throw new ArgumentException("the window reads whole dwords", nameof(bytes));
            byte[] result = new byte[bytes];
            Read(offset, System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(result.AsSpan()));
            return result;
        }
    }
}
