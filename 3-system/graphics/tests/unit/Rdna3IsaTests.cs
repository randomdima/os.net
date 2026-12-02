using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using OsNet.Drivers.Amd.Shaders;
using OsNet.Tools.AmdGen;
using Xunit;

namespace OsNet.Kernel.HostTests
{
    /// <summary>
    /// The hand assembler (GPU-Device-Plan.md R7): the encoders AmdGen generates from AMD's machine-readable ISA give
    /// LLVM's bytes for every instruction of Rdna3Encodings.txt, R7's kernel is those bytes, and the generator itself on an
    /// ISA of its own.
    /// </summary>
    public class Rdna3IsaTests
    {
        private const uint V0 = Rdna3.OPR_SRC.v0, S0 = Rdna3.OPR_SRC.s0;

        /// <summary>Each table line's instruction through the generated encoders, by its assembly as LLVM prints it.</summary>
        private static readonly Dictionary<string, Action<IsaWriter>> Encoders = new()
        {
            ["v_bfe_u32 v0, v0, 0, 10"] = c => Rdna3.V_BFE_U32(c, 0, V0, Rdna3.OPR_SRC._0, Rdna3.OPR_SRC._10),
            ["s_lshl_b32 s7, s6, 6"] = c => Rdna3.S_LSHL_B32(c, 7, S0 + 6, Rdna3.OPR_SRC._6),
            ["v_add_nc_u32_e32 v1, s7, v0"] = c => Rdna3.V_ADD_NC_U32(c, 1, S0 + 7, 0),
            ["v_lshlrev_b32_e32 v1, 2, v1"] = c => Rdna3.V_LSHLREV_B32(c, 1, Rdna3.OPR_SRC._2, 1),
            ["global_load_b32 v2, v1, s[0:1]"] = c => Rdna3.GLOBAL_LOAD_B32(c, 2, 1, 0),
            ["global_load_b32 v3, v1, s[2:3]"] = c => Rdna3.GLOBAL_LOAD_B32(c, 3, 1, 2),
            ["s_waitcnt vmcnt(0)"] = c => Rdna3.S_WAITCNT(c, VectorAddKernel.WaitVmcnt0),
            ["v_add_nc_u32_e32 v2, v2, v3"] = c => Rdna3.V_ADD_NC_U32(c, 2, V0 + 2, 3),
            ["global_store_b32 v1, v2, s[4:5]"] = c => Rdna3.GLOBAL_STORE_B32(c, 1, 2, 4),
            ["s_endpgm"] = c => Rdna3.S_ENDPGM(c),
            ["s_mov_b32 s8, -1"] = c => Rdna3.S_MOV_B32(c, 8, Rdna3.OPR_SRC.Neg1),
            ["s_mov_b32 exec_lo, s8"] = c => Rdna3.S_MOV_B32(c, Rdna3.OPR_SRC.EXEC_LO, S0 + 8),
            ["s_load_b64 s[0:1], s[2:3], 0x10"] = c => Rdna3.S_LOAD_B64(c, sdata: 0, sbase: 2 >> 1, soffset: Rdna3.OPR_SRC.NULL, offset: 0x10),
            ["s_waitcnt lgkmcnt(0)"] = c => Rdna3.S_WAITCNT(c, Rdna3.OPR_WAITCNT.VM_Mask | Rdna3.OPR_WAITCNT.EXP_Mask),
            ["v_mov_b32_e32 v4, s8"] = c => Rdna3.V_MOV_B32(c, 4, S0 + 8),
            ["v_mov_b32_e32 v5, 64"] = c => Rdna3.V_MOV_B32(c, 5, Rdna3.OPR_SRC._64),
            ["global_store_b32 v1, v4, s[4:5] offset:16"] = c => Rdna3.GLOBAL_STORE_B32(c, 1, 4, 4, offset: 16),
            ["global_load_b32 v6, v[2:3], off"] = c => Rdna3.GLOBAL_LOAD_B32(c, 6, 2, Rdna3.OPR_SRC.NULL),
            ["s_nop 0"] = c => Rdna3.S_NOP(c, 0),
            ["s_sendmsg sendmsg(MSG_DEALLOC_VGPRS)"] = c => Rdna3.S_SENDMSG(c, 3),
            // LLVM fills the unused third source with the inline 0, not s0.
            ["v_mul_lo_u32 v6, v1, v2"] = c => Rdna3.V_MUL_LO_U32(c, 6, V0 + 1, V0 + 2, src2: Rdna3.OPR_SRC._0),
            ["v_bfe_u32 v7, v1, s8, 1"] = c => Rdna3.V_BFE_U32(c, 7, V0 + 1, S0 + 8, Rdna3.OPR_SRC._1),
        };

        /// <summary>The table: each line's assembly and LLVM's bytes.</summary>
        private static List<(string Assembly, byte[] Bytes)> Table()
        {
            var lines = new List<(string, byte[])>();
            foreach (string raw in File.ReadAllLines(Path.Combine(AmdFirmwareTests.RepositoryRoot(), "3-system", "graphics", "tests", "unit", "Rdna3Encodings.txt")))
            {
                if (raw.StartsWith('#') || raw.Trim().Length == 0)
                    continue;
                string[] parts = raw.Split("; encoding:", StringSplitOptions.TrimEntries);
                byte[] bytes = parts[1].Trim('[', ']').Split(',').Select(b => byte.Parse(b.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToArray();
                lines.Add((string.Join(' ', parts[0].Split((char[])null, StringSplitOptions.RemoveEmptyEntries)), bytes));
            }
            return lines;
        }

        [Fact]
        public void EveryInstructionEncodesAsLlvmEncodesIt()
        {
            List<(string Assembly, byte[] Bytes)> table = Table();
            Assert.Equal(Encoders.Count, table.Count);
            foreach ((string assembly, byte[] bytes) in table)
            {
                Assert.True(Encoders.TryGetValue(assembly, out Action<IsaWriter> encode), $"no encoder for '{assembly}'");
                var code = new IsaWriter();
                encode(code);
                Assert.True(bytes.AsSpan().SequenceEqual(code.ToBytes()),
                    $"{assembly}: LLVM {Convert.ToHexString(bytes)}, ours {Convert.ToHexString(code.ToBytes())}");
            }
        }

        [Fact]
        public void TheVectorAddKernelIsTheTablesFirstTenInstructions()
        {
            byte[] expected = Table().Take(10).SelectMany(l => l.Bytes).ToArray();
            Assert.Equal(Convert.ToHexString(expected), Convert.ToHexString(VectorAddKernel.Assemble().ToBytes()));
        }

        [Fact]
        public void AFieldThatDoesNotFitIsRefused()
        {
            var code = new IsaWriter();
            Assert.Throws<ArgumentOutOfRangeException>(() => Rdna3.S_LSHL_B32(code, 128, 0, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => Rdna3.GLOBAL_STORE_B32(code, 1, 2, 4, offset: 1 << 13));
            Assert.Equal(0, code.Dwords);
        }

        private const string Xml = """
            <Spec>
                <Document><Copyright>Copyright (c) 2026 Example</Copyright><License>MIT</License></Document>
                <ISA>
                    <Architecture><ArchitectureName>Test ISA</ArchitectureName></Architecture>
                    <Encodings>
                        <Encoding>
                            <EncodingName>ENC_T</EncodingName>
                            <BitCount>32</BitCount>
                            <EncodingIdentifierMask Radix="2">11110000000000000000000011110000</EncodingIdentifierMask>
                            <EncodingIdentifiers>
                                <EncodingIdentifier Radix="2">10100000000000000000000000010000</EncodingIdentifier>
                                <EncodingIdentifier Radix="2">10100000000000000000000000100000</EncodingIdentifier>
                            </EncodingIdentifiers>
                            <Description>A test encoding. More words.</Description>
                            <MicrocodeFormat><BitMap>
                                <Field><FieldName>ENCODING</FieldName><BitLayout><Range Order="0"><BitCount>4</BitCount><BitOffset>28</BitOffset></Range></BitLayout></Field>
                                <Field><FieldName>OP</FieldName><BitLayout><Range Order="0"><BitCount>4</BitCount><BitOffset>4</BitOffset></Range></BitLayout></Field>
                                <Field><FieldName>DST</FieldName><BitLayout><Range Order="0"><BitCount>4</BitCount><BitOffset>0</BitOffset></Range></BitLayout></Field>
                                <Field><FieldName>SPLIT</FieldName><BitLayout>
                                    <Range Order="0"><BitCount>4</BitCount><BitOffset>8</BitOffset></Range>
                                    <Range Order="1"><BitCount>4</BitCount><BitOffset>16</BitOffset></Range>
                                </BitLayout></Field>
                            </BitMap></MicrocodeFormat>
                        </Encoding>
                    </Encodings>
                    <Instructions>
                        <Instruction>
                            <InstructionName>T_TWO</InstructionName>
                            <Description>Does two things.</Description>
                            <InstructionEncodings><InstructionEncoding>
                                <EncodingName>ENC_T</EncodingName><Opcode Radix="10">2</Opcode>
                                <Operands>
                                    <Operand IsImplicit="false" Order="2"><FieldName>SPLIT</FieldName></Operand>
                                    <Operand IsImplicit="false" Order="1"><FieldName>DST</FieldName></Operand>
                                </Operands>
                            </InstructionEncoding></InstructionEncodings>
                        </Instruction>
                        <Instruction>
                            <InstructionName>T_NINE</InstructionName>
                            <InstructionEncodings><InstructionEncoding><EncodingName>ENC_T</EncodingName><Opcode Radix="10">9</Opcode></InstructionEncoding></InstructionEncodings>
                        </Instruction>
                    </Instructions>
                    <OperandTypes>
                        <OperandType IsPartitioned="false"><OperandTypeName>OPR_X</OperandTypeName>
                            <OperandPredefinedValues><PredefinedValue><Name>-1</Name><Value>193</Value></PredefinedValue></OperandPredefinedValues>
                        </OperandType>
                    </OperandTypes>
                </ISA>
            </Spec>
            """;

        private static string Isa(string selection)
        {
            var upstream = Upstream.Parse("repo t https://example.org/{commit}.zip REL_2026_01_01\nfile t isa.xml 00\nisa TestIsa isa.xml\n");
            return Generator.Generate(upstream, Selection.Parse(selection), _ => Xml)["TestIsa.g.cs"];
        }

        [Fact]
        public void TheGeneratorFixesTheOpcodesIdentifierAndPacksTheRest()
        {
            string text = Isa("[TestIsa]\nT_TWO ENC_T\nOPR_X -1\n");
            Assert.Contains("public const ulong T_TWO_Bits = 0xA0000020;", text, StringComparison.Ordinal);
            // Operands in the XML's order, split fields packed range by range.
            Assert.Contains("public static void T_TWO(IsaWriter code, uint dst, uint split)", text, StringComparison.Ordinal);
            Assert.Contains("IsaWriter.Fits(value, 8, \"SPLIT\") | IsaWriter.Field((value >> 0) & 0x0000000F, 8, 4, \"SPLIT\") | IsaWriter.Field((value >> 4) & 0x0000000F, 16, 4, \"SPLIT\")", text, StringComparison.Ordinal);
            Assert.Contains("public const uint Neg1 = 193;", text, StringComparison.Ordinal);
            Assert.Contains("Copyright (c) 2026 Example", text, StringComparison.Ordinal);
            Assert.Contains("ENC_T, 32 bits: A test encoding.", text, StringComparison.Ordinal);
        }

        [Fact]
        public void TheGeneratorRefusesWhatTheIsaDoesNotSay()
        {
            Assert.Contains("lists 0 identifiers", Assert.Throws<FormatException>(() => Isa("[TestIsa]\nT_NINE ENC_T\n")).Message);
            Assert.Contains("no instruction T_ONE", Assert.Throws<FormatException>(() => Isa("[TestIsa]\nT_ONE ENC_T\n")).Message);
            Assert.Contains("no encoding ENC_U", Assert.Throws<FormatException>(() => Isa("[TestIsa]\nT_TWO ENC_U\n")).Message);
            Assert.Contains("not partitioned", Assert.Throws<FormatException>(() => Isa("[TestIsa]\nOPR_X *\n")).Message);
            Assert.Contains("no value 7", Assert.Throws<FormatException>(() => Isa("[TestIsa]\nOPR_X 7\n")).Message);
            Assert.Throws<InvalidDataException>(() => Sources.CheckLicence("isa.xml", Xml.Replace("<License>MIT</License>", "<License>Proprietary</License>")));
        }
    }
}
