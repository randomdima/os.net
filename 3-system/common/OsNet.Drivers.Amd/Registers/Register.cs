using System;
using OsNet.Drivers.Amd.Discovery;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Amd.Registers
{
    /// <summary>
    /// A register as the kernel's <c>asic_reg</c> headers define it on SOC15 and later: an offset in dwords from one of its
    /// block's register bases, which only the discovery table knows (<c>soc15_common.h</c> <c>SOC15_REG_OFFSET</c>).
    /// </summary>
    public readonly record struct Register(string Name, HardwareId Block, int BaseIndex, uint Offset)
    {
        /// <summary>
        /// Unit 0's register (<c>HUBP0_…</c>, <c>OTG0_…</c>) for unit <paramref name="index"/>, whose copy lies
        /// <paramref name="stride"/> dwords on per unit.
        /// </summary>
        public Register ForUnit(string unit, int index, uint stride)
            => this with { Name = Name.Replace(unit + "0", unit + index), Offset = Offset + (uint)index * stride };
    }

    /// <summary>
    /// Reads registers through the MMIO BAR (BAR 5) at the addresses the discovery table gives. Only reads: nothing here
    /// can write the GPU.
    /// </summary>
    public sealed class RegisterReader(MmioRegion mmio, IpDiscoveryTable discovery)
    {
        public IpDiscoveryTable Discovery => discovery;

        /// <summary>
        /// The register's byte offset into a BAR of <paramref name="mmioLength"/> bytes, or null with <paramref name="why"/>
        /// when the table gives its block no such base or it lies beyond the BAR.
        /// </summary>
        public static uint? Locate(Register register, int instance, IpDiscoveryTable discovery, uint mmioLength, out string why)
        {
            why = null;
            IpBlock block = discovery?.Find(register.Block, instance);
            if (block == null || register.BaseIndex >= block.Bases.Count)
            {
                why = $"{register.Name}: no {register.Block} {instance} base {register.BaseIndex} in the discovery table";
                return null;
            }
            ulong address = ((ulong)block.Bases[register.BaseIndex] + register.Offset) * 4;
            if (address + 4 > mmioLength)
            {
                why = $"{register.Name}: at 0x{address:x}, beyond the {mmioLength >> 10} KiB MMIO BAR (only an index register would reach it)";
                return null;
            }
            return (uint)address;
        }

        /// <summary>The register's value, or null with <paramref name="why"/> when it cannot be reached by a plain read.</summary>
        public uint? Read(Register register, out string why, int instance = 0)
        {
            uint? address = Locate(register, instance, discovery, mmio.Length, out why);
            return address is { } at ? mmio.Read32(at) : null;
        }

        /// <summary>A register amdgpu reads at a fixed offset before the bases are known (<see cref="FixedRegisters"/>).</summary>
        public uint ReadFixed(uint dwordOffset)
            => (ulong)dwordOffset * 4 + 4 <= mmio.Length ? mmio.Read32(dwordOffset * 4) : throw new ArgumentOutOfRangeException(nameof(dwordOffset));
    }
}
