using System.IO;
using System.Linq;
using OsNet.Tools.AmdGen;

namespace OsNet.Kernel.HostTests
{
    /// <summary>
    /// The AMD definitions' generator (3-system/graphics/tools/AmdGen) on small inputs of its own: which file wins, units,
    /// absent registers, the checks it refuses on, and that the same inputs give the same bytes.
    /// </summary>
    public class AmdGenTests
    {
        private const string Notice = """
            /*
             * Copyright 2026 Example Corp.
             *
             * Permission is hereby granted, free of charge, to any person obtaining a copy of this software.
             */

            """;

        private const string Upstream = """
            repo up https://example.invalid/{commit}/{path} 0123456789abcdef0123 v1
            file up a/x_1_0_offset.h -
            file up a/x_1_0_sh_mask.h -
            file up a/x_2_0_offset.h -
            file up a/x_2_0_sh_mask.h -
            file up a/x_v1.c -
            block XRegisters Gc
              layout 1.0.0 1.0.1
                offsets a/x_v1.c suffix=_x_1_0
                offsets a/x_1_0_offset.h
                fields a/x_1_0_sh_mask.h
              layout 2.0.0
                offsets a/x_2_0_offset.h
                fields a/x_2_0_sh_mask.h
            """;

        private static readonly Dictionary<string, string> Files = new()
        {
            ["a/x_1_0_offset.h"] = Notice + """
                #define regSTATUS                0x0010
                #define regSTATUS_BASE_IDX       0
                #define regBOOT                  0x0020
                #define regBOOT_BASE_IDX         1
                #define regPIPE0_CNTL            0x0100
                #define regPIPE0_CNTL_BASE_IDX   2
                #define regPIPE1_CNTL            0x0180
                #define regPIPE1_CNTL_BASE_IDX   2
                #define regOLD                   0x0030
                #define regOLD_BASE_IDX          0
                """,
            ["a/x_1_0_sh_mask.h"] = Notice + """
                #define STATUS__BUSY__SHIFT 0x1f
                #define STATUS__COUNT__SHIFT 0x0
                #define STATUS__BUSY_MASK 0x80000000L
                #define STATUS__COUNT_MASK 0x0000FFFFL
                #define PIPE0_CNTL__EN__SHIFT 0x0
                #define PIPE0_CNTL__EN_MASK 0x00000001L
                #define PIPE1_CNTL__EN__SHIFT 0x0
                #define PIPE1_CNTL__EN_MASK 0x00000001L
                """,
            ["a/x_v1.c"] = Notice + """
                #define regBOOT_x_1_0            0x0024
                #define regBOOT_x_1_0_BASE_IDX   1
                #define regBOOT_x_9_9            0x0099
                #define regBOOT_x_9_9_BASE_IDX   1
                """,
            ["a/x_2_0_offset.h"] = Notice + """
                #define regSTATUS                0x0011
                #define regSTATUS_BASE_IDX       0
                #define regBOOT                  0x0028
                #define regBOOT_BASE_IDX         1
                #define regPIPE0_CNTL            0x0200
                #define regPIPE0_CNTL_BASE_IDX   2
                #define regPIPE2_CNTL            0x0300
                #define regPIPE2_CNTL_BASE_IDX   2
                """,
            ["a/x_2_0_sh_mask.h"] = Notice + """
                #define STATUS__COUNT__SHIFT 0x0
                #define STATUS__COUNT_MASK 0x0000FFFFL
                """,
        };

        private const string Selected = """
            [XRegisters]
            STATUS *
            BOOT
            PIPE#_CNTL EN   # a family
            OLD
            """;

        private static SortedDictionary<string, string> Generate(string selection = Selected, Dictionary<string, string> files = null)
        {
            files ??= Files;
            return Generator.Generate(OsNet.Tools.AmdGen.Upstream.Parse(Upstream), Selection.Parse(selection), f => files[f.Path]);
        }

        private static string Registers(string selection = Selected, Dictionary<string, string> files = null)
            => Generate(selection, files)["XRegisters.g.cs"];

        [Fact]
        public void TheFirstFileDefiningANameWinsAndSuffixesSelectVersions()
        {
            string text = Registers();
            // BOOT: x_v1.c's _x_1_0 override (base 1, 0x24) for 1.0.x, the 2.0 header's 0x28; x_9_9 is another version's.
            Assert.Contains("0x01000024", text);
            Assert.Contains("0x01000028", text);
            Assert.DoesNotContain("0x01000099", text);
            Assert.Contains("(1, 0, 0) or (1, 0, 1) => Layout0,", text);
            Assert.Contains("(2, 0, 0) => Layout1,", text);
        }

        [Fact]
        public void FamiliesAndAbsentRegisters()
        {
            string text = Registers();
            Assert.Contains("public Register PIPE_CNTL(int unit) => _PIPE_CNTL[unit];", text);
            Assert.Contains("_PIPE_CNTL = Register.Resolve(layout, 2, 3, bases);", text);
            // 1.0: units 0 and 1, 2 absent; 2.0: units 0 and 2. OLD is only in 1.0.
            string layout0 = text[text.IndexOf("Layout0 = ", StringComparison.Ordinal)..];
            Assert.Contains("0x00000010, 0x01000024, 0x02000100, 0x02000180, 0xFFFFFFFF, 0x00000030,", layout0);
            string layout1 = text[text.IndexOf("Layout1 = ", StringComparison.Ordinal)..];
            Assert.Contains("0x00000011, 0x01000028, 0x02000200, 0xFFFFFFFF, 0x02000300, 0xFFFFFFFF,", layout1);
            Assert.Contains("public const uint PIPE_CNTL__EN_MASK = 0x00000001;", text);
            // Fields from every layout, ordered by shift.
            Assert.True(text.IndexOf("STATUS__COUNT_MASK", StringComparison.Ordinal) < text.IndexOf("STATUS__BUSY_MASK", StringComparison.Ordinal));
        }

        [Fact]
        public void TheSameInputsGiveTheSameBytes()
        {
            var first = Generate();
            var again = Generate();
            Assert.Equal(first.Keys, again.Keys);
            foreach (string name in first.Keys)
                Assert.Equal(first[name], again[name]);
            // The order of the headers' defines does not matter either.
            var shuffled = new Dictionary<string, string>(Files)
            {
                ["a/x_1_0_sh_mask.h"] = Notice + string.Join("\n", Files["a/x_1_0_sh_mask.h"][Notice.Length..].Split('\n').Reverse()),
            };
            Assert.Equal(first["XRegisters.g.cs"], Registers(files: shuffled));
            Assert.DoesNotContain("\r", first["XRegisters.g.cs"]);
        }

        [Fact]
        public void RefusesWhatItCannotStandBehind()
        {
            // A name in no layout, a field the register lacks, a field that differs between versions.
            Assert.Contains("in none of", Assert.Throws<FormatException>(() => Registers("[XRegisters]\nMISSING\n")).Message);
            Assert.Contains("no field NOPE", Assert.Throws<FormatException>(() => Registers("[XRegisters]\nSTATUS NOPE\n")).Message);
            var differing = new Dictionary<string, string>(Files)
            {
                ["a/x_2_0_sh_mask.h"] = Notice + "#define STATUS__COUNT__SHIFT 0x0\n#define STATUS__COUNT_MASK 0x000000FFL\n",
            };
            Assert.Contains("differs", Assert.Throws<FormatException>(() => Registers(files: differing)).Message);
            // A file without the MIT permission notice is not read.
            var unlicensed = new Dictionary<string, string>(Files) { ["a/x_v1.c"] = "/* Copyright 2026 Example Corp. */\n#define regBOOT_x_1_0 0x24\n" };
            Assert.Throws<InvalidDataException>(() => Registers(files: unlicensed));
            // A section naming nothing upstream.txt generates.
            Assert.Contains("[Nothing]", Assert.Throws<FormatException>(() => Generate(Selected + "[Nothing]\nX\n")).Message);
        }

        /// <summary>
        /// <c>golden</c>: a file's soc15_reg_golden tables as methods over a block's registers, each register one the
        /// block selects, its masks as written; a table or register that is not there is refused.
        /// </summary>
        [Fact]
        public void GoldenTablesBecomeMethodsOverTheBlocksRegisters()
        {
            string upstream = Upstream + "\nfile up a/golden.c -\ngolden XGolden XRegisters a/golden.c\n";
            var files = new Dictionary<string, string>(Files)
            {
                ["a/golden.c"] = Notice + """
                    #include "x.h"
                    static const struct soc15_reg_golden golden_x[] =
                    {
                        SOC15_REG_GOLDEN_VALUE(GC, 0, regSTATUS, 0xffff0000, 0x00120000),
                        SOC15_REG_GOLDEN_VALUE(GC, 0, regBOOT, 0xffffffff, 0x00000001)
                    };
                    static const struct soc15_reg_golden golden_y[] = {
                        SOC15_REG_GOLDEN_VALUE(GC, 0, regMISSING, 0x1, 0x1)
                    };
                    """,
            };
            SortedDictionary<string, string> Run(string selection)
                => Generator.Generate(OsNet.Tools.AmdGen.Upstream.Parse(upstream), Selection.Parse(selection), f => files[f.Path]);

            string text = Run(Selected + "\n[XGolden]\ngolden_x\n")["GoldenSettings.g.cs"];
            Assert.Contains("public static GoldenSetting[] golden_x(XRegisters gc) =>", text);
            Assert.Contains("new(gc.STATUS, 0xFFFF0000, 0x00120000, \"STATUS\"),", text);
            Assert.Contains("new(gc.BOOT, 0xFFFFFFFF, 0x00000001, \"BOOT\"),", text);
            Assert.Contains("(a/golden.c:7)", text);
            Assert.Contains("does not select", Assert.Throws<FormatException>(() => Run(Selected + "\n[XGolden]\ngolden_y\n")).Message);
            Assert.Contains("no golden table", Assert.Throws<FormatException>(() => Run(Selected + "\n[XGolden]\ngolden_z\n")).Message);
        }

        [Fact]
        public void DefinesAreNumbersAndOnlyNumbers()
        {
            var defines = CDefines.Parse("#define A 0x10U\n#define B(x) ((x) << 2)\n#define C (1 << 3)\n# define D 7 /* seven */\n#define A 0x10\n", "t.h");
            Assert.Equal(new[] { ("A", 0x10UL), ("D", 7UL) }, defines.Select(d => (d.Name, d.Value)));
            Assert.Throws<FormatException>(() => CDefines.Parse("#define A 1\n#define A 2\n", "t.h"));
        }

        /// <summary>With <c>bits</c> (nvd.h's GCR controls), a single bit and a field macro at x = 1 are numbers too; other expressions are not.</summary>
        [Fact]
        public void BitsAreNumbersWhenAsked()
        {
            var defines = CDefines.Parse("#define B(x) ((x) << 2)\n#define C (1 << 3)\n#define\t\tE\t\t(1 << 22)\n#define F(x) ((x) << 2 | 1)\n#define G (2 << 3)\n", "t.h", bits: true);
            Assert.Equal(new[] { ("B", 4UL), ("C", 8UL), ("E", 1UL << 22) }, defines.Select(d => (d.Name, d.Value)));
            Upstream upstream = OsNet.Tools.AmdGen.Upstream.Parse("repo r https://example.org/{path}?id={commit} 0123456789abcdef0123456789abcdef01234567\nfile r t.h 00\nconstants X t.h strip=P_ bits\n");
            Assert.True(upstream.Constants.Single().Bits);
            Assert.Equal("P_", upstream.Constants.Single().Strip);
        }
    }
}
