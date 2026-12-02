using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using OsNet.Drivers.Amd.Gfx;

namespace OsNet.Kernel.HostTests
{
    /// <summary>
    /// The port of addrlib's GFX11 surface computation (<see cref="Gfx11Surfaces"/>) against addrlib itself: every
    /// layout, refusal and address of AmdAddrlib.txt, made by <c>amd-shaders addrlib</c> from the pinned Mesa's addrlib.
    /// </summary>
    public class AmdAddrlibTests
    {
        private static IEnumerable<string[]> Lines(string kind)
        {
            foreach (string line in File.ReadAllLines(Path.Combine(AmdFirmwareTests.RepositoryRoot(), "3-system", "graphics", "tests", "unit", "AmdAddrlib.txt")))
            {
                if (line.StartsWith(kind + " ", StringComparison.Ordinal))
                    yield return line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            }
        }

        private static uint Number(string text) => uint.Parse(text, CultureInfo.InvariantCulture);

        [Fact]
        public void LayoutsAndAddressesAreAddrlibs()
        {
            var surfaces = new Dictionary<uint, Gfx11Surfaces>();
            int layouts = 0, refusals = 0, addresses = 0;
            foreach (string[] w in Lines("surface"))
            {
                uint config = Convert.ToUInt32(w[1], 16);
                if (!surfaces.TryGetValue(config, out Gfx11Surfaces gpu))
                    surfaces.Add(config, gpu = new Gfx11Surfaces(config));
                var mode = (AddrSwizzleMode)Number(w[2]);
                uint bpe = Number(w[3]), xor = Number(w[5]);
                string[] size = w[4].Split('x');
                uint width = Number(size[0]), height = Number(size[1]), layers = Number(size[2]);
                string surface = string.Join(' ', w[1..6]);
                Assert.Equal("=", w[6]);
                if (w[7] == "invalid")
                {
                    Assert.Throws<ArgumentException>(() => gpu.Layout(mode, bpe, width, height, layers));
                    refusals++;
                    continue;
                }

                SurfaceLayout layout = gpu.Layout(mode, bpe, width, height, layers);
                Assert.Equal($"{surface}: {w[7]} {w[8]} {w[9]} {w[10]} {w[11]} {w[12]} {w[13]}",
                    $"{surface}: {layout.Pitch} {layout.PaddedHeight} {layout.BlockWidth} {layout.BlockHeight} {layout.SliceBytes} {layout.SizeBytes} {layout.BaseAlignment}");
                layouts++;
                Assert.Equal(":", w[14]);
                if (w[15] == "invalid")
                {
                    Assert.Throws<ArgumentException>(() => layout.Offset(0, 0, 0, xor));
                    refusals++;
                    continue;
                }
                foreach (string point in w[15..])
                {
                    string[] parts = point.Split('=');
                    string[] at = parts[0].Split(',');
                    ulong offset = layout.Offset(Number(at[0]), Number(at[1]), Number(at[2]), xor);
                    Assert.Equal($"{surface} {parts[0]}={parts[1]}", $"{surface} {parts[0]}={offset:x}");
                    addresses++;
                }
            }
            Assert.Equal((378, 42, 7154), (layouts, refusals, addresses));
        }

        /// <summary>The port's preferred mode is addrlib's, asked as ac_surface.c asks it for RADV's images on a GFX11 APU.</summary>
        [Fact]
        public void PreferredModesAreRadvs()
        {
            var gpu = new Gfx11Surfaces(0x242);
            int modes = 0, refusals = 0;
            foreach (string[] w in Lines("prefer"))
            {
                SurfaceUsage usage = Enum.Parse<SurfaceUsage>(w[1]);
                uint bpe = Number(w[2]);
                Assert.Equal(":", w[3]);
                foreach (string image in w[4..])
                {
                    string[] parts = image.Split('=');
                    string[] size = parts[0].Split('x');
                    uint width = Number(size[0]), height = Number(size[1]), layers = Number(size[2]);
                    if (parts[1] == "invalid")
                    {
                        Assert.Throws<ArgumentException>(() => gpu.Preferred(usage, bpe, width, height, layers));
                        refusals++;
                        continue;
                    }
                    AddrSwizzleMode mode = gpu.Preferred(usage, bpe, width, height, layers);
                    Assert.Equal($"{w[1]} {bpe} {parts[0]}={parts[1]}", $"{w[1]} {bpe} {parts[0]}={(uint)mode}");
                    modes++;
                }
            }
            Assert.Equal((4416, 192), (modes, refusals));
        }

        /// <summary>RADV's colour images on GFX11 get no tile swizzle: addrlib's <c>Gfx11Lib::HwlComputePipeBankXor()</c> answers 0.</summary>
        [Fact]
        public void RadvsPipeBankXorIsZero()
        {
            int count = 0;
            foreach (string[] w in Lines("pipebankxor"))
            {
                Assert.Equal(":", w[3]);
                foreach (string index in w[4..])
                    Assert.EndsWith("=0", index);
                count++;
            }
            Assert.Equal(4, count);
        }

        [Fact]
        public void PreferenceRefusesWhatItDoesNotModel()
        {
            var gpu = new Gfx11Surfaces(0x242);
            Assert.Throws<ArgumentException>(() => gpu.Preferred(0, 4, 64, 64, 1));
            Assert.Throws<ArgumentException>(() => gpu.Preferred(SurfaceUsage.Depth | SurfaceUsage.Color, 4, 64, 64, 1));
            Assert.Throws<ArgumentException>(() => gpu.Preferred(SurfaceUsage.Depth, 8, 64, 64, 1));
            Assert.Throws<ArgumentException>(() => gpu.Preferred(SurfaceUsage.Color, 3, 64, 64, 1));
        }

        private const string Notice = """
            /*
            *  Copyright (C) 2026 Example Corp.
            *  SPDX-License-Identifier: MIT
            */

            """;

        private static readonly Dictionary<string, string> SwizzleFiles = new()
        {
            ["inc/addrtypes.h"] = Notice + """
                typedef enum _AddrSwizzleMode
                {
                    ADDR_SW_LINEAR          = 0,
                    ADDR_SW_4KB_D_X         = 22,
                    ADDR_SW_MISCDEF28       = 28,
                    ADDR_SW_256KB_Z_X       = ADDR_SW_MISCDEF28,
                } AddrSwizzleMode;
                """,
            ["gfx/pattern.h"] = Notice + """
                const ADDR_SW_PATINFO GFX11_SW_A_PATINFO[] =
                {
                    {   1,    1,    2,    0,    0, } , // row a
                    {   3,    1,    4,    0,    0, } , // row b
                };

                const ADDR_SW_PATINFO GFX11_SW_ILL_PATINFO[] =
                {
                    {   4,    0,    0,    0,    0, } , // no equation
                };

                const UINT_64 GFX11_SW_PATTERN_NIBBLE01[][8] =
                {
                    {X0,            X1,            Y0,            X2,            Y1,            Y2,            X3,            Y3,            }, // 0
                    {0,             X0,            Y0,            X1,            Y1,            X2,            Y2,            X3,            }, // 1
                };

                const UINT_64 GFX11_SW_PATTERN_NIBBLE2[][4] =
                {
                    {0,             0,             0,             0,             }, // 0
                    {Y4,            X4,            Y5,            X5,            }, // 1
                    {Y3,            X4,            Y4,            X5,            }, // 2
                    {Y3,            X3,            Y4,            X4,            }, // 3
                    {Z0^X4^Y4,      X4,            Y5,            X5,            }, // 4
                };

                const UINT_64 GFX11_SW_PATTERN_NIBBLE3[][4] =
                {
                    {0,             0,             0,             0,             }, // 0
                };

                const UINT_64 GFX11_SW_PATTERN_NIBBLE4[][4] =
                {
                    {0,             0,             0,             0,             }, // 0
                };
                """,
        };

        private static string GenerateSwizzle(string selection)
        {
            var upstream = OsNet.Tools.AmdGen.Upstream.Parse("""
                repo up https://example.invalid/{commit}/{path} 0123456789abcdef0123 v1
                file up inc/addrtypes.h -
                file up gfx/pattern.h -
                swizzle XSwizzle inc/addrtypes.h gfx/pattern.h
                """);
            return OsNet.Tools.AmdGen.Generator.Generate(upstream, OsNet.Tools.AmdGen.Selection.Parse(selection), f => SwizzleFiles[f.Path])["XSwizzle.g.cs"];
        }

        /// <summary>SwizzleGen: the enum's selected members (aliases resolved), the tables' rows renumbered to the nibble rows they use.</summary>
        [Fact]
        public void TheSwizzleGeneratorKeepsOnlyTheRowsTheTablesUse()
        {
            string text = GenerateSwizzle("""
                [XSwizzle]
                AddrSwizzleMode ADDR_SW_4KB_D_X ADDR_SW_256KB_Z_X
                GFX11_SW_A_PATINFO
                """);
            Assert.Contains("ADDR_SW_4KB_D_X = 22,", text);
            Assert.Contains("ADDR_SW_256KB_Z_X = 28,", text);
            Assert.DoesNotContain("ADDR_SW_LINEAR", text);
            Assert.Contains("0, 0, 0, 0,    // row a", text);
            Assert.Contains("0, 1, 0, 0,    // row b", text);
            Assert.Contains("0, X0, Y0, X1, Y1, X2, Y2, X3,    // 1", text);
            Assert.DoesNotContain("X0, X1, Y0, X2", text);
            Assert.Contains("Y3, X4, Y4, X5,    // 2", text);
            Assert.Contains("Z0^X4^Y4, X4, Y5, X5,    // 4", text);
            Assert.DoesNotContain("// 3", text);
            Assert.Contains("private const ulong Z0 = 1UL << (ZShift + 0);", text);
            Assert.DoesNotContain("const ulong X6 =", text);

            var e = Assert.Throws<FormatException>(() => GenerateSwizzle("[XSwizzle]\nGFX11_SW_ILL_PATINFO\n"));
            Assert.Contains("maxItemCount 4", e.Message);
            Assert.Throws<FormatException>(() => GenerateSwizzle("[XSwizzle]\nAddrSwizzleMode ADDR_SW_NONE\n"));
            Assert.Throws<FormatException>(() => GenerateSwizzle("[XSwizzle]\nGFX11_SW_NONE_PATINFO\n"));
        }

        [Fact]
        public void ConfigurationsWithoutPatternsAreRefused()
        {
            Assert.Throws<NotSupportedException>(() => new Gfx11Surfaces(0x242 | (1 << 3)));
            // 16 pipes, 1 packer: beyond HwlInitGlobalParams()'s assertion.
            Assert.Throws<NotSupportedException>(() => new Gfx11Surfaces(0x44));
            Assert.Throws<ArgumentException>(() => new Gfx11Surfaces(0x7));
        }

        [Fact]
        public void AddressesAllocateNothing()
        {
            var gpu = new Gfx11Surfaces(0x242);
            ulong sum = 0;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (uint round = 0; round < 1000; round++)
            {
                SurfaceLayout layout = gpu.Layout(AddrSwizzleMode.ADDR_SW_64KB_R_X, 4, 640, 400, 2);
                sum += layout.Offset(round % 640, round % 400, round & 1, round);
                sum += (ulong)gpu.Preferred(SurfaceUsage.Color | SurfaceUsage.Sampled, 4, 1 + round % 300, 1 + round % 7, 1);
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(0, allocated);
            Assert.NotEqual(0UL, sum);
        }
    }
}
