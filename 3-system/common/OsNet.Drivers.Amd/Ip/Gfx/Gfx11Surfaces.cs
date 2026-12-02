// Ported from Mesa 26.2.6's addrlib (src/amd/addrlib/src/gfx11/gfx11addrlib.cpp, core/addrlib2.cpp, core/addrlib.cpp):
// Copyright (C) 2007-2026 Advanced Micro Devices, Inc. All rights reserved. SPDX-License-Identifier: MIT
// (the notice: THIRD_PARTY_NOTICES.md, "Mesa: addrlib").
using System;
using System.Numerics;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd.Gfx
{
    /// <summary>
    /// A 2D image's layout, as <c>Addr2ComputeSurfaceInfo</c> reports it for one mip level and one sample, and the byte
    /// offset of an element within it (<see cref="Offset"/>). Made by <see cref="Gfx11Surfaces.Layout"/>.
    /// </summary>
    public readonly struct SurfaceLayout
    {
        private readonly ulong[] _patterns;
        private readonly int _pattern;
        private readonly int _blockLog2;
        private readonly uint _xorMask;

        internal SurfaceLayout(AddrSwizzleMode mode, uint bytesPerElement, uint width, uint height, uint layers, uint pitch, uint paddedHeight,
            uint blockWidth, uint blockHeight, uint baseAlignment, ulong[] patterns, int pattern, int blockLog2, uint xorMask)
        {
            Mode = mode;
            BytesPerElement = bytesPerElement;
            Width = width;
            Height = height;
            Layers = layers;
            Pitch = pitch;
            PaddedHeight = paddedHeight;
            BlockWidth = blockWidth;
            BlockHeight = blockHeight;
            SliceBytes = (ulong)pitch * paddedHeight * bytesPerElement;
            BaseAlignment = baseAlignment;
            _patterns = patterns;
            _pattern = pattern;
            _blockLog2 = blockLog2;
            _xorMask = xorMask;
        }

        public AddrSwizzleMode Mode { get; }
        public uint BytesPerElement { get; }
        public uint Width { get; }
        public uint Height { get; }
        public uint Layers { get; }

        /// <summary>Elements from one row to the next (<c>pitch</c>).</summary>
        public uint Pitch { get; }

        /// <summary>Rows a layer takes (<c>height</c>).</summary>
        public uint PaddedHeight { get; }

        /// <summary>A swizzle block's size in elements (<c>blockWidth</c>, <c>blockHeight</c>); a linear row's alignment and 1.</summary>
        public uint BlockWidth { get; }

        public uint BlockHeight { get; }

        /// <summary>One layer's bytes (<c>sliceSize</c>), and the distance between layers.</summary>
        public ulong SliceBytes { get; }

        /// <summary>The image's bytes (<c>surfSize</c>).</summary>
        public ulong SizeBytes => SliceBytes * Layers;

        /// <summary>The alignment of the image's base address (<c>baseAlign</c>): the block size, 256 for linear.</summary>
        public uint BaseAlignment { get; }

        public bool IsLinear => _patterns == null;

        /// <summary>
        /// The byte offset of element (<paramref name="x"/>, <paramref name="y"/>) of <paramref name="layer"/> from the
        /// image's base, as <c>Addr2ComputeSurfaceAddrFromCoord</c> gives it; <paramref name="pipeBankXor"/> is the image's
        /// pipe-bank XOR (a descriptor's <c>PIPE_XOR</c>), which only its pipe and bank bits reach.
        /// </summary>
        /// <remarks>Coordinates may reach into the padding (up to <see cref="Pitch"/> and <see cref="PaddedHeight"/>). A
        /// linear image takes no XOR (addrlib refuses one).</remarks>
        public ulong Offset(uint x, uint y, uint layer, uint pipeBankXor = 0)
        {
            if (x >= Pitch || y >= PaddedHeight || layer >= Layers)
                throw new ArgumentOutOfRangeException(nameof(x), $"({x}, {y}) of layer {layer} is outside a {Pitch}x{PaddedHeight} image of {Layers} layers");
            if (_patterns == null)
            {
                if (pipeBankXor != 0)
                    throw new ArgumentException("a linear image has no pipe-bank XOR", nameof(pipeBankXor));
                return SliceBytes * layer + ((ulong)y * Pitch + x) * BytesPerElement;
            }

            // Gfx11Lib::ComputeSurfaceAddrFromCoordMacroTiled(): the block's index in its layer, then the pattern's offset
            // within it, XORed with the image's pipe and bank bits above the 256-byte interleave.
            uint blockMask = (1u << _blockLog2) - 1;
            uint xorBits = ((pipeBankXor & _xorMask) << Gfx11Surfaces.PipeInterleaveLog2) & blockMask;
            ulong block = (ulong)(y / BlockHeight) * (Pitch / BlockWidth) + x / BlockWidth;
            uint inBlock = 0;
            ReadOnlySpan<ulong> pattern = _patterns.AsSpan(_pattern, _blockLog2);
            for (int i = 0; i < pattern.Length; i++)
            {
                ulong bit = pattern[i];
                uint masked = (x & (ushort)bit) ^ (y & (ushort)(bit >> Gfx11Swizzle.YShift)) ^ (layer & (ushort)(bit >> Gfx11Swizzle.ZShift));
                inBlock |= (uint)(BitOperations.PopCount(masked) & 1) << i;
            }
            return SliceBytes * layer + (block << _blockLog2) + (inBlock ^ xorBits);
        }
    }

    /// <summary>
    /// What an optimal-tiling image is for, as RADV turns it into ac_surface.c's surface flags (<see cref="Gfx11Surfaces.Preferred"/>).
    /// </summary>
    [Flags]
    public enum SurfaceUsage
    {
        /// <summary>A colour attachment.</summary>
        Color = 1,

        /// <summary>A depth format without stencil, whatever its usage (RADV's <c>RADEON_SURF_ZBUFFER</c> comes from the format).</summary>
        Depth = 2,

        Sampled = 4,
        Storage = 8,

        /// <summary>
        /// Scanned out: ac_surface.c's display flag, which <c>get_display_flag()</c> sets for a <c>RADEON_SURF_SCANOUT</c>
        /// image of a displayable format (4 or 8 bytes with four channels, 2 with three or more, 1 with one); the caller
        /// decides that.
        /// </summary>
        Display = 16,
    }

    /// <summary>
    /// addrlib's GFX11 surface computation (<c>Gfx11Lib</c>) for os.net's images: 2D, one sample, one mip level, any
    /// number of layers; 1, 2, 4, 8 or 16 bytes per element; <see cref="AddrSwizzleMode"/>'s modes. Made once per GPU
    /// from its <c>GB_ADDR_CONFIG</c>; nothing is allocated per layout or address.
    /// </summary>
    /// <remarks>
    /// <para>The modes are the XOR modes GFX11 has for 2D images but the 256 KiB ones (which ac_surface.c bans for
    /// single-sample images) and linear. addrlib refuses the others for a 2D image on GFX11, as this does: there are no
    /// 4 KiB Z or R modes (<c>Gfx11Lib::SwizzleModeTable</c>), S modes are 3D-only (<c>Gfx11Rsrc2dSwModeMask</c>), and
    /// Z modes take at most 8 bytes per element (<c>ValidateSwModeParams()</c>).</para>
    /// <para>The address within a block comes from addrlib's swizzle patterns (generated, <see cref="Gfx11Swizzle"/>),
    /// evaluated as <c>ComputeOffsetFromSwizzlePattern()</c> does; addrlib turns the same patterns into equations first,
    /// with the same result. Some 2D patterns XOR the layer's low bits in (<c>Z0</c>), so a layer is not always the
    /// previous one moved by <see cref="SurfaceLayout.SliceBytes"/>.</para>
    /// <para>Linear rows are aligned to 256 bytes (<c>HwlComputeSurfaceInfoLinear()</c>): a 640-element row of bytes
    /// takes 768.</para>
    /// </remarks>
    public sealed class Gfx11Surfaces
    {
        /// <summary>The only pipe interleave addrlib's patterns support (256 bytes; <c>HwlInitGlobalParams()</c>).</summary>
        internal const int PipeInterleaveLog2 = 8;

        /// <summary><c>Gfx11Lib::ColumnBits</c> and <c>BankBits</c>, which place the bank XOR above the pipe XOR.</summary>
        private const int ColumnBits = 2, BankBits = 4;

        /// <summary><c>MaxNumOfBpp</c>: element sizes per pattern-table configuration.</summary>
        private const int ElementSizes = 5;

        private const int PatternBits = 20;

        private static readonly AddrSwizzleMode[] TiledModes =
            [AddrSwizzleMode.ADDR_SW_4KB_D_X, AddrSwizzleMode.ADDR_SW_64KB_Z_X, AddrSwizzleMode.ADDR_SW_64KB_D_X, AddrSwizzleMode.ADDR_SW_64KB_R_X];

        /// <summary>Per tiled mode (<see cref="TiledModes"/>' order) and element size, the 20 bits of its pattern.</summary>
        private readonly ulong[] _patterns = new ulong[4 * ElementSizes * PatternBits];

        /// <param name="addressConfig">The GPU's <c>GB_ADDR_CONFIG</c> (the 780M's: 0x242, Mesa's phoenix).</param>
        public Gfx11Surfaces(uint addressConfig)
        {
            AddressConfig = addressConfig;
            // ADDR_CONFIG_1_PIPE (0) to ADDR_CONFIG_64_PIPE (6): the field is the pipes' log2.
            uint pipes = (addressConfig & GcRegisters.GB_ADDR_CONFIG__NUM_PIPES_MASK) >> GcRegisters.GB_ADDR_CONFIG__NUM_PIPES__SHIFT;
            if (pipes > 6)
                throw new ArgumentException($"GB_ADDR_CONFIG 0x{addressConfig:x8} names no pipe count", nameof(addressConfig));
            if ((addressConfig & GcRegisters.GB_ADDR_CONFIG__PIPE_INTERLEAVE_SIZE_MASK) != 0)
                throw new NotSupportedException($"GB_ADDR_CONFIG 0x{addressConfig:x8}: a pipe interleave above 256 bytes, which addrlib's patterns do not cover");
            PipesLog2 = (int)pipes;
            PackersLog2 = (int)((addressConfig & GcRegisters.GB_ADDR_CONFIG__NUM_PKRS_MASK) >> GcRegisters.GB_ADDR_CONFIG__NUM_PKRS__SHIFT);
            // HwlInitGlobalParams() asserts this; out of it, the row below would be another configuration's.
            if (PackersLog2 > PipesLog2 || PipesLog2 - PackersLog2 > 2)
                throw new NotSupportedException($"GB_ADDR_CONFIG 0x{addressConfig:x8}: {1 << PipesLog2} pipes with {1 << PackersLog2} packers, which addrlib has no patterns for");

            // HwlInitGlobalParams()'s m_colorBaseIndex: the pattern tables' rows for this pipe and packer count.
            int row = PipesLog2 * ElementSizes + (PackersLog2 >= 2 ? (2 * PackersLog2 - 2) * ElementSizes : 0);
            for (int m = 0; m < TiledModes.Length; m++)
            {
                byte[] table = PatternTable(TiledModes[m]);
                if ((row + ElementSizes) * 4 > table.Length)
                    throw new NotSupportedException($"GB_ADDR_CONFIG 0x{addressConfig:x8}: addrlib has no swizzle patterns for {1 << PipesLog2} pipes and {1 << PackersLog2} packers");
                for (int e = 0; e < ElementSizes; e++)
                    Expand(table.AsSpan((row + e) * 4, 4), _patterns.AsSpan((m * ElementSizes + e) * PatternBits, PatternBits));
            }
        }

        public uint AddressConfig { get; }
        public int PipesLog2 { get; }
        public int PackersLog2 { get; }

        /// <summary>
        /// The layout <c>Addr2ComputeSurfaceInfo</c> gives a 2D image of <paramref name="layers"/> layers, one sample and
        /// one mip level in <paramref name="mode"/>; refused (<see cref="ArgumentException"/>) where addrlib refuses it.
        /// </summary>
        public SurfaceLayout Layout(AddrSwizzleMode mode, uint bytesPerElement, uint width, uint height, uint layers)
        {
            CheckImage(bytesPerElement, width, height, layers);
            int elementLog2 = BitOperations.Log2(bytesPerElement);

            if (mode == AddrSwizzleMode.ADDR_SW_LINEAR)
            {
                // Gfx11Lib::HwlComputeSurfaceInfoLinear(): rows aligned to 256 bytes.
                uint rowAlignment = 256 / bytesPerElement;
                return new SurfaceLayout(mode, bytesPerElement, width, height, layers, AlignUp(width, rowAlignment), height, rowAlignment, 1, 256,
                    null, 0, 0, 0);
            }

            int m = Array.IndexOf(TiledModes, mode);
            if (m < 0)
                throw new ArgumentException($"swizzle mode {(uint)mode}: GFX11 has no such mode for 2D images, or os.net does not lay it out", nameof(mode));
            if (mode == AddrSwizzleMode.ADDR_SW_64KB_Z_X && bytesPerElement > 8)
                throw new ArgumentException($"{bytesPerElement} bytes per element: addrlib's Z modes take at most 8", nameof(bytesPerElement));

            // Lib::ComputeThinBlockDimension() for one sample: the block's elements split as evenly as they go, the
            // width taking the odd bit.
            int blockLog2 = mode == AddrSwizzleMode.ADDR_SW_4KB_D_X ? 12 : 16;
            int elementsLog2 = blockLog2 - elementLog2;
            int widthLog2 = (elementsLog2 + 1) / 2;
            uint blockWidth = 1u << widthLog2, blockHeight = 1u << (elementsLog2 - widthLog2);

            // Gfx11Lib::GetBankXorBits() and ComputeSurfaceAddrFromCoordMacroTiled()'s masks.
            int bankXorBits = blockLog2 > PipeInterleaveLog2 + PipesLog2 + ColumnBits
                ? Math.Min(blockLog2 - PipeInterleaveLog2 - PipesLog2 - ColumnBits, BankBits) : 0;
            uint xorMask = ((1u << PipesLog2) - 1) | (((1u << bankXorBits) - 1) << (PipesLog2 + ColumnBits));

            // Gfx11Lib::ComputeSurfaceInfoMacroTiled(), one mip level.
            return new SurfaceLayout(mode, bytesPerElement, width, height, layers, AlignUp(width, blockWidth), AlignUp(height, blockHeight),
                blockWidth, blockHeight, 1u << blockLog2, _patterns, (m * ElementSizes + elementLog2) * PatternBits, blockLog2, xorMask);
        }

        /// <summary>
        /// The mode RADV gives an optimal-tiling 2D image of one sample and one mip level on a GFX11 APU:
        /// <c>Gfx11Lib::HwlGetPreferredSurfaceSetting()</c> with the inputs ac_surface.c's <c>gfx9_compute_surface()</c>
        /// and <c>gfx9_get_preferred_swizzle_mode()</c> give it (opt4space; no 256 B blocks; no 256 KiB ones, banned on
        /// APUs and for one sample). Refused (<see cref="ArgumentException"/>) where addrlib refuses, and outside that subset.
        /// </summary>
        /// <remarks>
        /// <para>Only a depth format (always 64KB_Z_X) and <see cref="SurfaceUsage.Display"/> (no 4 KiB blocks, which
        /// DCN cannot scan out; nothing above 8 bytes per element) change the choice: GFX11 does not read the texture
        /// flag the other usages set.</para>
        /// <para>Otherwise the candidate blocks, linear (only for a single row), 4 KiB and 64 KiB, are compared in that
        /// order by the image's padded size: a bigger block replaces the choice when it takes at most 1.5 times the
        /// bytes of the current one (opt4space's ratio, <c>Addr2BlockTypeWithinMemoryBudget()</c>). A 64 KiB block is
        /// 64KB_R_X (R before D before Z), a 4 KiB one 4KB_D_X.</para>
        /// </remarks>
        public AddrSwizzleMode Preferred(SurfaceUsage usage, uint bytesPerElement, uint width, uint height, uint layers)
        {
            const SurfaceUsage all = SurfaceUsage.Color | SurfaceUsage.Depth | SurfaceUsage.Sampled | SurfaceUsage.Storage | SurfaceUsage.Display;
            if (usage == 0 || (usage & ~all) != 0)
                throw new ArgumentException($"usage {(int)usage}", nameof(usage));
            CheckImage(bytesPerElement, width, height, layers);
            bool display = (usage & SurfaceUsage.Display) != 0;
            if ((usage & SurfaceUsage.Depth) != 0)
            {
                if ((usage & (SurfaceUsage.Color | SurfaceUsage.Storage | SurfaceUsage.Display)) != 0)
                    throw new ArgumentException($"usage {usage}: a depth image is no colour, storage or scanout image here", nameof(usage));
                if (bytesPerElement is not (2 or 4))
                    throw new ArgumentException($"{bytesPerElement} bytes per element: depth formats without stencil take 2 or 4", nameof(bytesPerElement));
                return AddrSwizzleMode.ADDR_SW_64KB_Z_X;
            }
            if (display && bytesPerElement > 8)
                throw new ArgumentException($"{bytesPerElement} bytes per element: addrlib has no display mode above 8 (GetValidDisplaySwizzleModes())", nameof(bytesPerElement));

            ulong chosenBytes = 0;
            AddrSwizzleMode chosen = AddrSwizzleMode.ADDR_SW_LINEAR;
            if (height == 1)
                Consider(AddrSwizzleMode.ADDR_SW_LINEAR, AddrSwizzleMode.ADDR_SW_LINEAR);
            if (!display)
                Consider(AddrSwizzleMode.ADDR_SW_4KB_D_X, AddrSwizzleMode.ADDR_SW_4KB_D_X);
            Consider(AddrSwizzleMode.ADDR_SW_64KB_D_X, AddrSwizzleMode.ADDR_SW_64KB_R_X);
            return chosen;

            // The block's size is measured in the mode addrlib measures it in, which lays out as the one chosen.
            void Consider(AddrSwizzleMode measured, AddrSwizzleMode mode)
            {
                ulong bytes = Layout(measured, bytesPerElement, width, height, layers).SizeBytes;
                if (chosenBytes == 0 || bytes * 2 <= chosenBytes * 3)
                {
                    chosenBytes = bytes;
                    chosen = mode;
                }
            }
        }

        private static void CheckImage(uint bytesPerElement, uint width, uint height, uint layers)
        {
            if (bytesPerElement is not (1 or 2 or 4 or 8 or 16))
                throw new ArgumentException($"{bytesPerElement} bytes per element: addrlib lays out 1, 2, 4, 8 or 16", nameof(bytesPerElement));
            if (width == 0 || height == 0 || layers == 0)
                throw new ArgumentException($"an empty image ({width}x{height}, {layers} layers)", nameof(width));
        }

        /// <summary><c>Gfx11Lib::GetSwizzlePatternInfo()</c> for a 2D image and one sample: Z and R share their patterns.</summary>
        private static byte[] PatternTable(AddrSwizzleMode mode) => mode switch
        {
            AddrSwizzleMode.ADDR_SW_4KB_D_X => Gfx11Swizzle.GFX11_SW_4K_D_X_PATINFO,
            AddrSwizzleMode.ADDR_SW_64KB_D_X => Gfx11Swizzle.GFX11_SW_64K_D_X_PATINFO,
            _ => Gfx11Swizzle.GFX11_SW_64K_ZR_X_1xaa_PATINFO,
        };

        /// <summary><c>GetSwizzlePatternFromPatternInfo()</c>: a row's nibbles laid end to end, bits 0-7, 8-11, 12-15, 16-19.</summary>
        private static void Expand(ReadOnlySpan<byte> row, Span<ulong> pattern)
        {
            Gfx11Swizzle.Nibble01.AsSpan(row[0] * 8, 8).CopyTo(pattern);
            Gfx11Swizzle.Nibble2.AsSpan(row[1] * 4, 4).CopyTo(pattern[8..]);
            Gfx11Swizzle.Nibble3.AsSpan(row[2] * 4, 4).CopyTo(pattern[12..]);
            Gfx11Swizzle.Nibble4.AsSpan(row[3] * 4, 4).CopyTo(pattern[16..]);
        }

        private static uint AlignUp(uint value, uint alignment) => (value + alignment - 1) & ~(alignment - 1);
    }
}
