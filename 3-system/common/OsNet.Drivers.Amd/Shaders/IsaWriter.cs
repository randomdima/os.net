using System;
using System.Collections.Generic;

namespace OsNet.Drivers.Amd.Shaders
{
    /// <summary>
    /// Machine code as the generated encoders (<see cref="Rdna3"/>) write it: dwords in order, a 64-bit encoding's low
    /// dword first, as the shader's instruction fetch reads them.
    /// </summary>
    public sealed class IsaWriter
    {
        private readonly List<uint> _dwords = [];

        public int Dwords => _dwords.Count;

        /// <summary>One instruction: <paramref name="dwords"/> (1 or 2) dwords of <paramref name="bits"/>.</summary>
        public void Emit(ulong bits, int dwords)
        {
            if (dwords is not (1 or 2) || (dwords == 1 && bits > uint.MaxValue))
                throw new ArgumentOutOfRangeException(nameof(dwords), $"0x{bits:x} as {dwords} dwords");
            _dwords.Add((uint)bits);
            if (dwords == 2)
                _dwords.Add((uint)(bits >> 32));
        }

        public uint[] ToArray() => [.. _dwords];

        /// <summary>The code's bytes, little-endian, as they are uploaded.</summary>
        public byte[] ToBytes()
        {
            byte[] bytes = new byte[_dwords.Count * 4];
            for (int i = 0; i < _dwords.Count; i++)
                BitConverter.TryWriteBytes(bytes.AsSpan(i * 4), _dwords[i]);
            return bytes;
        }

        /// <summary><paramref name="value"/> placed at <paramref name="shift"/>, refused if it needs more than <paramref name="bits"/> bits.</summary>
        public static ulong Field(uint value, int shift, int bits, string name)
        {
            Fits(value, bits, name);
            return (ulong)value << shift;
        }

        /// <summary>Refuses <paramref name="value"/> if it needs more than <paramref name="bits"/> bits; else 0, which ORs as nothing.</summary>
        public static ulong Fits(uint value, int bits, string name)
        {
            if (bits < 32 && value >> bits != 0)
                throw new ArgumentOutOfRangeException(name, $"{name} = 0x{value:x} does not fit {bits} bits");
            return 0;
        }
    }
}
