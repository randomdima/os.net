using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Hardware;

namespace OsNet.Kernel.HostTests
{
    /// <summary>The AMD driver's <c>MM_INDEX</c>/<c>MM_DATA</c> window (GPU-Device-Plan.md R1), over a model of the GPU's registers.</summary>
    public class AmdMmIndexWindowTests
    {
        /// <summary>
        /// BAR 5's first dwords as the hardware decodes them: <c>MM_DATA</c> reads the memory dword <c>MM_INDEX</c> and
        /// <c>MM_INDEX_HI</c> select when <c>MM_INDEX</c>'s bit 31 is set. Memory is sparse: an unwritten dword reads
        /// as its own address's low half, so a wrong address shows.
        /// </summary>
        private sealed class GpuModel : IRegisterSpace
        {
            public readonly Dictionary<ulong, uint> Memory = [];
            public readonly List<(uint Offset, uint Value)> Writes = [];
            public uint Index = 0x1234, IndexHigh = 0x5;
            /// <summary>Set while a reader is between the index write and the data read: two at once is the race the lock prevents.</summary>
            private int _inside;
            public bool Overlapped;

            public uint Read32(uint offset)
            {
                switch (offset / 4)
                {
                    case FixedRegisters.MM_INDEX:
                        return Index;
                    case FixedRegisters.MM_INDEX_HI:
                        return IndexHigh;
                    case FixedRegisters.MM_DATA:
                        Assert.True((Index & 0x80000000) != 0, "MM_DATA read with MM_INDEX selecting a register");
                        ulong address = (ulong)IndexHigh << 31 | (Index & 0x7FFFFFFF);
                        Interlocked.Exchange(ref _inside, 0);
                        return Memory.TryGetValue(address, out uint value) ? value : (uint)address;
                    default:
                        throw new InvalidOperationException($"read at 0x{offset:x}");
                }
            }

            public void Write32(uint offset, uint value)
            {
                lock (Writes)
                    Writes.Add((offset, value));
                if (offset / 4 == FixedRegisters.MM_INDEX)
                {
                    if ((value & 0x80000000) != 0 && Interlocked.Exchange(ref _inside, 1) != 0)
                        Overlapped = true;
                    Index = value;
                }
                else if (offset / 4 == FixedRegisters.MM_INDEX_HI)
                {
                    IndexHigh = value;
                }
                else
                {
                    throw new InvalidOperationException($"write at 0x{offset:x}");
                }
            }

            public byte Read8(uint offset) => throw new InvalidOperationException();
            public ushort Read16(uint offset) => throw new InvalidOperationException();
            public void Write8(uint offset, byte value) => throw new InvalidOperationException();
            public void Write16(uint offset, ushort value) => throw new InvalidOperationException();
        }

        [Fact]
        public void ReadsTheCarveOutsTopAndPutsTheIndexBack()
        {
            var gpu = new GpuModel();
            const ulong table = (512UL << 20) - (64 << 10);
            gpu.Memory[table] = 0x28211407;
            gpu.Memory[table + 4] = 0xCAFE0001;

            byte[] bytes = new MmIndexWindow(gpu).Read(table, 12);

            Assert.Equal(0x28211407u, BitConverter.ToUInt32(bytes, 0));
            Assert.Equal(0xCAFE0001u, BitConverter.ToUInt32(bytes, 4));
            Assert.Equal((uint)(table + 8), BitConverter.ToUInt32(bytes, 8));
            Assert.Equal(0x1234u, gpu.Index);
            Assert.Equal(0x5u, gpu.IndexHigh);
            // As amdgpu_device_mm_access(): MM_INDEX per dword with bit 31, MM_INDEX_HI once; then both put back.
            Assert.Equal([(0u, (uint)table | 0x80000000), (0x18u, 0u), (0u, (uint)(table + 4) | 0x80000000), (0u, (uint)(table + 8) | 0x80000000), (0x18u, 0x5u), (0u, 0x1234u)],
                         gpu.Writes);
        }

        [Fact]
        public void CrossesTwoGiBWithTheHighIndex()
        {
            var gpu = new GpuModel();
            const ulong below = (2UL << 30) - 4;
            gpu.Memory[below] = 1;
            gpu.Memory[below + 4] = 2;

            uint[] values = new uint[2];
            new MmIndexWindow(gpu).Read(below, values);

            Assert.Equal([1u, 2u], values);
            Assert.Contains((0x18u, 1u), gpu.Writes);
        }

        [Fact]
        public void RefusesUnalignedReads()
        {
            var window = new MmIndexWindow(new GpuModel());
            Assert.Throws<ArgumentException>(() => window.Read(2, 4));
            Assert.Throws<ArgumentException>(() => window.Read(0, 6));
        }

        [Fact]
        public void SerialisesItsUsers()
        {
            var gpu = new GpuModel();
            for (ulong i = 0; i < 4096; i += 4)
                gpu.Memory[i] = (uint)i ^ 0xA5A5A5A5;
            var window = new MmIndexWindow(gpu);

            Parallel.For(0, 8, _ =>
            {
                for (int round = 0; round < 50; round++)
                {
                    uint[] values = new uint[1024];
                    window.Read(0, values);
                    for (int i = 0; i < values.Length; i++)
                        Assert.Equal((uint)(i * 4) ^ 0xA5A5A5A5, values[i]);
                }
            });

            Assert.False(gpu.Overlapped);
            Assert.Equal(0x1234u, gpu.Index);
        }
    }
}
