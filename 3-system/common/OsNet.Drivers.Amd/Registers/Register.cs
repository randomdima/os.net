using System;
using System.Collections.Generic;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Amd.Registers
{
    /// <summary>
    /// A register's place in the MMIO space, in dwords: its block's base from the discovery table plus the offset the
    /// kernel's <c>asic_reg</c> headers give (<c>soc15_common.h</c> <c>SOC15_REG_OFFSET</c>), resolved once by a generated
    /// register class (<c>Generated/</c>, GPU-Device-Plan.md §4.1).
    /// </summary>
    public readonly struct Register(uint address)
    {
        /// <summary>A generated layout's entry for a register its version's headers lack.</summary>
        public const uint AbsentEntry = uint.MaxValue;

        public static readonly Register Absent = new(uint.MaxValue);

        /// <summary>The dword address; amdgpu's <c>RREG32</c> argument.</summary>
        public uint Address { get; } = address;

        /// <summary>False for a register the block's version lacks, or whose base the discovery table does not give.</summary>
        public bool IsPresent => Address != uint.MaxValue;

        /// <summary>The byte offset into BAR 5, which covers it only when it is below the BAR's size.</summary>
        public ulong ByteOffset => (ulong)Address * 4;

        /// <summary>A layout entry (base index &lt;&lt; 24 | dword offset) against a block's bases.</summary>
        public static Register Resolve(uint entry, IReadOnlyList<uint> bases)
        {
            int baseIndex = (int)(entry >> 24);
            return entry == AbsentEntry || baseIndex >= bases.Count ? Absent : new Register(bases[baseIndex] + (entry & 0xFFFFFF));
        }

        /// <summary>A family's <paramref name="count"/> units from <paramref name="start"/> in a layout.</summary>
        public static Register[] Resolve(uint[] layout, int start, int count, IReadOnlyList<uint> bases)
        {
            var units = new Register[count];
            for (int i = 0; i < count; i++)
                units[i] = Resolve(layout[start + i], bases);
            return units;
        }

        public override string ToString() => IsPresent ? $"0x{Address:x}" : "absent";
    }

    /// <summary>One extent of a generated clear-state table: consecutive context registers from <see cref="Register"/> (a dword address).</summary>
    public sealed record ClearStateExtent(uint Register, uint[] Values);

    /// <summary>One entry of a generated golden table (<c>SOC15_REG_GOLDEN_VALUE</c>): the bits of <see cref="AndMask"/> take <see cref="OrMask"/>'s.</summary>
    public readonly record struct GoldenSetting(Register Register, uint AndMask, uint OrMask, string Name)
    {
        /// <summary>Whether the register must be read first: a full mask replaces the value outright.</summary>
        public bool ReadsFirst => AndMask != uint.MaxValue;

        /// <summary><c>soc15_program_register_sequence()</c>'s value for a register that holds <paramref name="current"/>.</summary>
        public uint Apply(uint current) => ReadsFirst ? (current & ~AndMask) | (OrMask & AndMask) : OrMask;
    }

    /// <summary>A field of a register value by the generated <c>X__F_MASK</c> (in place) and <c>X__F__SHIFT</c> (amdgpu's <c>REG_GET_FIELD</c>, <c>REG_SET_FIELD</c>).</summary>
    public static class Field
    {
        public static uint Get(uint value, uint mask, int shift) => (value & mask) >> shift;

        public static uint Set(uint value, uint mask, int shift, uint field) => (value & ~mask) | ((field << shift) & mask);
    }

    /// <summary>
    /// Reads registers through the MMIO BAR (BAR 5). Only reads: nothing here can write the GPU.
    /// </summary>
    public sealed class RegisterReader(MmioRegion mmio)
    {
        /// <summary>The register's value, or null with <paramref name="why"/> when it is absent or beyond the BAR.</summary>
        public uint? Read(Register register, out string why)
        {
            why = Unreachable(register, mmio.Length);
            return why == null ? mmio.Read32((uint)register.ByteOffset) : null;
        }

        /// <summary>Why a plain read cannot reach the register in a BAR of <paramref name="mmioLength"/> bytes, or null.</summary>
        public static string Unreachable(Register register, uint mmioLength)
            => !register.IsPresent ? "absent in this version, or its base is not in the discovery table"
             : register.ByteOffset + 4 > mmioLength ? $"at 0x{register.ByteOffset:x}, beyond the {mmioLength >> 10} KiB MMIO BAR (only an index register would reach it)"
             : null;

        /// <summary>A register amdgpu reads at a fixed offset before the bases are known (<see cref="FixedRegisters"/>).</summary>
        public uint ReadFixed(uint dwordOffset)
            => (ulong)dwordOffset * 4 + 4 <= mmio.Length ? mmio.Read32(dwordOffset * 4) : throw new ArgumentOutOfRangeException(nameof(dwordOffset));
    }
}
