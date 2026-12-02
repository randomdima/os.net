using System.Buffers.Binary;
using OsNet.Drivers.Amd.Shaders;
using OsNet.Tools.AmdShaders;

namespace OsNet.Kernel.HostTests
{
    /// <summary>SPIR-V the manifest test reads through <see cref="SpirvSource"/>, as an app's Shaders class holds it.</summary>
    internal static class Shaders
    {
        public static readonly uint[] TestComp = [0x07230203, 0x00010500, 0, 1, 0];
    }

    /// <summary>
    /// The pipeline compiler's readers (3-system/graphics/tools/AmdShaders) on inputs of their own: RADV's IB dump, the
    /// PM4 replay to a dispatch's register state, RADV's serialized shader through a layout, pipelines.txt, and meson's
    /// quoting.
    /// </summary>
    public class AmdShadersTests
    {
        private const string Esc = "\u001b";

        /// <summary>What RADV_DEBUG=dumpibs prints, in colour, for a preamble that calls an IB and a command buffer that dispatches twice.</summary>
        private static readonly string Dump = string.Join("\n",
            "unrelated output",
            "amd-shaders: capture 0 1 test/compute",
            "------------------ Preamble IB begin - GFX ------------------",
            $"c0023f00 {Esc}[1;32mINDIRECT_BUFFER{Esc}[0m:",
            $"00015000         {Esc}[1;33mIB_BASE_LO{Esc}[0m <- 0x00015000",
            "ffff8001         IB_BASE_HI <- 0xffff8001",
            "00000003         IB_CONTROL <- 3",
            "                               CHAIN = 0",
            "         ------------------ nested begin ------------------",
            "    c0017600 SET_SH_REG:",
            "    0000020d ",
            "    00000080         COMPUTE_PGM_HI <- 128 (0x0080)",
            "         ------------------- nested end -------------------",
            "------------------- Preamble IB end - GFX -------------------",
            "",
            "------------------ Main IB begin - COMPUTE ------------------",
            "c0027600 SET_SH_REG:",
            "00000212 ",
            "602c0001         COMPUTE_PGM_RSRC1 <- 0x602c0001",
            "                                      VGPRS = 1",
            "00000084         COMPUTE_PGM_RSRC2 <- 132 (0x00000084)",
            "c0031502 DISPATCH_DIRECT(shader_type=compute):",
            "00000001         DIM_X <- 1",
            "00000001         DIM_Y <- 1",
            "00000001         DIM_Z <- 1",
            "00000041         COMPUTE_DISPATCH_INITIATOR <- 65",
            "c0017600 SET_SH_REG:",
            "00000212 ",
            "002c0001         COMPUTE_PGM_RSRC1 <- 0x002c0001",
            "c0031502 DISPATCH_DIRECT(shader_type=compute):",
            "00000002         DIM_X <- 2",
            "00000001         DIM_Y <- 1",
            "00000001         DIM_Z <- 1",
            "00002045         COMPUTE_DISPATCH_INITIATOR <- 8261",
            "ffff1000 NOP",
            "------------------- Main IB end - COMPUTE -------------------",
            "amd-shaders: capture end",
            "");

        private static string WriteTemporary(string text)
        {
            string path = Path.GetTempFileName();
            File.WriteAllText(path, text);
            return path;
        }

        [Fact]
        public void TheDumpReadsAsIbsAndReplaysToTheRegisterState()
        {
            string path = WriteTemporary(Dump);
            try
            {
                Submission submission = IbDump.Read(path).Single();
                Assert.Equal(0, submission.Index);
                Assert.Equal(1, submission.Variant);
                Assert.Equal(["Preamble IB", "Main IB"], submission.Buffers.Select(b => b.Title));
                IndirectBuffer preamble = submission.Buffers[0];
                Assert.Equal(4, preamble.Dwords.Count);
                Assert.Equal(3, preamble.Calls.Single().Buffer.Dwords.Count);
                Assert.Equal("COMPUTE_PGM_HI", preamble.Calls.Single().Buffer.Names[2]);

                // Two dispatches of the expected kind are refused; as another kind, they are RADV's own and counted.
                Assert.Throws<FormatException>(() => Pm4Replay.Run(submission, 0x15));
                Assert.Throws<FormatException>(() => Pm4Replay.Run(submission, 0x2D));
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Fact]
        public void TheReplayKeepsTheLastWriteAndWhoMadeIt()
        {
            string path = WriteTemporary(Dump.Replace("c0017600 SET_SH_REG:\n00000212 \n002c0001         COMPUTE_PGM_RSRC1 <- 0x002c0001\nc0031502 DISPATCH_DIRECT(shader_type=compute):\n00000002         DIM_X <- 2\n00000001         DIM_Y <- 1\n00000001         DIM_Z <- 1\n00002045         COMPUTE_DISPATCH_INITIATOR <- 8261\n", ""));
            try
            {
                CapturedWork work = Pm4Replay.Run(IbDump.Read(path).Single(), 0x15);
                Assert.Equal([1u, 1u, 1u, 0x41u], work.Body);
                Assert.Equal(0, work.OtherWork);
                CapturedRegister hi = work.Registers[(RegisterSpace.Sh, 0x20d)];
                Assert.True(hi.FromPreamble);
                Assert.Equal(0x80u, hi.Value);
                CapturedRegister rsrc1 = work.Registers[(RegisterSpace.Sh, 0x212)];
                Assert.False(rsrc1.FromPreamble);
                Assert.Equal("COMPUTE_PGM_RSRC1", rsrc1.Name);
                Assert.Equal(0x602c0001u, rsrc1.Value);
                Assert.Equal(0x84u, work.Registers[(RegisterSpace.Sh, 0x213)].Value);
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Fact]
        public void ADumpCutShortOrAtTheWrongDepthIsRefused()
        {
            foreach (string broken in new[]
            {
                Dump.Replace("amd-shaders: capture end\n", ""),
                Dump.Replace("    00000080         COMPUTE_PGM_HI", "00000080         COMPUTE_PGM_HI"),
                Dump.Replace("00000041         COMPUTE_DISPATCH_INITIATOR", "????????         COMPUTE_DISPATCH_INITIATOR"),
            })
            {
                string path = WriteTemporary(broken);
                try
                {
                    Assert.Throws<FormatException>(() => IbDump.Read(path));
                }
                finally
                {
                    File.Delete(path);
                }
            }
        }

        [Fact]
        public void RadvsBinaryIsReadThroughTheProbedLayout()
        {
            // A made-up layout: a 64-byte header with the members where the probe says, statistics, then the code.
            var layout = new RadvLayout([
                "mesa_version 26.2.6", "binary_size 64", "binary_type_legacy 0", "type 0", "total_size 4", "code_size 8", "exec_size 12",
                "ir_size 16", "disasm_size 20", "stats_size 24", "debug_info_size 28", "config.num_sgprs 32", "config.num_vgprs 34",
                "config.num_shared_vgprs 36", "config.spilled_sgprs 36", "config.spilled_vgprs 36", "config.lds_size 40",
                "config.scratch_bytes_per_wave 36", "info.wave_size 48", "info.inline_push_constant_mask 52", "info.stage 49 255", "info.is_ngg 50 4",
                "info.vs.has_prolog 50 1", "info.ps.has_epilog 50 2", "info.vs.needs_draw_id 50 8", "info.vs.needs_base_instance 50 16",
                "user_sgprs.descriptor_sets 60", "user_sgprs.shader_data 62", "user_sgprs.max_sets 1", "user_sgprs.max_ud 1",
                "user_sgprs.info_size 2", "user_sgprs.info.sgpr_idx 0", "user_sgprs.info.num_sgprs 1",
            ]);
            var blob = new byte[64 + 4 + 8];
            BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(4), (uint)blob.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(8), 8);
            BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(12), 4);
            BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(24), 4);
            blob[34] = 24;
            BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(40), 512);
            blob[48] = 64;
            blob[49] = 5;
            blob[50] = 4 | 16;
            BinaryPrimitives.WriteUInt64LittleEndian(blob.AsSpan(52), 0b1011);
            blob[60] = 0;
            blob[61] = 1;
            blob[62] = 0xFF;
            BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(72), 0xBFB00000);
            RadvBinary binary = RadvBinary.Parse(layout, blob, "test");
            Assert.Equal(5, binary.Stage);
            Assert.True(binary.IsNgg);
            Assert.False(binary.NeedsDrawId);
            Assert.True(binary.NeedsBaseInstance);
            Assert.Equal(64, binary.WaveSize);
            Assert.Equal(24, binary.Vgprs);
            Assert.Equal(512, binary.LdsBytes);
            Assert.Equal(0b1011ul, binary.InlinePushConstantMask);
            Assert.Equal(new byte[] { 0, 0, 0, 0, 0x00, 0x00, 0xB0, 0xBF }, binary.Code);
            Assert.Equal(4, binary.ExecutableBytes);
            Assert.Equal([new RadvUserData(0, 0, 1)], binary.DescriptorSets);
            Assert.Empty(binary.ShaderData);

            BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(8), 12);
            Assert.Contains("do not add up", Assert.Throws<FormatException>(() => RadvBinary.Parse(layout, blob, "test")).Message);
        }

        [Fact]
        public void TheManifestDescribesPipelinesFromTheAssemblysSpirv()
        {
            string manifest = WriteTemporary("""
                # a comment
                pipeline test/one compute
                shader Compute OsNet.System.Tests:TestComp 0=7
                set 0:StorageBuffer:Compute 1:StorageBuffer:Compute
                push Compute 0 8

                pipeline test/two compute
                from test/one
                shader Compute OsNet.System.Tests:TestComp
                """);
            try
            {
                var source = new SpirvSource([typeof(AmdShadersTests).Assembly.Location]);
                List<ManifestPipeline> pipelines = Manifest.Read(manifest, source);
                Assert.Equal(["test/one", "test/two"], pipelines.Select(p => p.Name));
                PipelineDescription one = pipelines[0].Description, two = pipelines[1].Description;
                Assert.Equal(ShaderStageDescription.HashSpirv(Shaders.TestComp), one.Stages.Single().SpirvSha256);
                Assert.Equal(new SpecializationConstant(0, [7, 0, 0, 0]).ConstantId, one.Stages.Single().Specialization.Single().ConstantId);
                Assert.Equal(2, two.SetLayouts.Single().Bindings.Count);
                Assert.Equal(8u, two.PushConstantRanges.Single().Size);
                Assert.Empty(two.Stages.Single().Specialization);
                Assert.NotEqual(one.Key, two.Key);
            }
            finally
            {
                File.Delete(manifest);
            }

            foreach (string broken in new[] { "shader Compute x:y", "pipeline a compute\nset 0:Storage:Compute", "pipeline a compute\nshader Compute OsNet.System.Tests:Missing" })
            {
                string path = WriteTemporary(broken);
                try
                {
                    Assert.Throws<FormatException>(() => Manifest.Read(path, new SpirvSource([typeof(AmdShadersTests).Assembly.Location])));
                }
                finally
                {
                    File.Delete(path);
                }
            }
        }

        [Fact]
        public void CompileCommandsSplitAsAShellSplitsThem()
        {
            Assert.Equal(["cc", "-DPACKAGE_VERSION=\"26.2.6\"", "-Ia b", "x\\y", "-c"],
                Compiler.ShellWords("cc '-DPACKAGE_VERSION=\"26.2.6\"' \"-Ia b\" x\\\\y   -c"));
            Assert.Throws<FormatException>(() => Compiler.ShellWords("cc 'open"));
        }
    }
}
