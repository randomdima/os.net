using System.Buffers.Binary;
using System.Reflection;
using OsNet.Drivers.Amd.Packets;
using OsNet.Drivers.Amd.Shaders;

namespace OsNet.Kernel.HostTests
{
    /// <summary>
    /// The AMD backend's pipeline format (GPU-Pipeline-Format.md): pipeline keys and their canonical form, the bundle's
    /// round trip and versioning, and the bundle the image carries, decoded and held against GFX11's register fields
    /// (GPU-Device-Plan.md R8).
    /// </summary>
    public class AmdPipelineBundleTests
    {
        private const uint Vertex = 0x1, Fragment = 0x10, Compute = 0x20;
        private const uint StorageBuffer = 7, CombinedImageSampler = 1;

        private static PipelineDescription ComputeDescription(uint pushBytes = 4, IReadOnlyList<SpecializationConstant> constants = null) => new()
        {
            Kind = PipelineKind.Compute,
            Stages = [Stage(Compute, 1, constants)],
            SetLayouts = [new DescriptorSetLayoutDescription { Bindings = [Binding(0, StorageBuffer, Compute), Binding(1, StorageBuffer, Compute)] }],
            PushConstantRanges = [new PushConstantRangeDescription { Stages = Compute, Size = pushBytes }],
        };

        private static PipelineDescription GraphicsDescription(Func<GraphicsStateDescription, GraphicsStateDescription> change = null)
        {
            var state = new GraphicsStateDescription
            {
                VertexBindings = [new VertexBindingDescription(0, 20, 0), new VertexBindingDescription(1, 28, 1)],
                VertexAttributes = [new VertexAttributeDescription(0, 0, 103, 0), new VertexAttributeDescription(1, 0, 106, 8), new VertexAttributeDescription(2, 1, 109, 0)],
                Topology = 3,
                Attachments = [new BlendAttachmentDescription(true, 6, 7, 0, 1, 7, 0, 0xF)],
                DynamicStates = [0, 1],
                ColorFormats = [44],
            };
            return new PipelineDescription
            {
                Kind = PipelineKind.Graphics,
                Stages = [Stage(Vertex, 2), Stage(Fragment, 3)],
                SetLayouts = [new DescriptorSetLayoutDescription { Bindings = [Binding(0, CombinedImageSampler, Fragment, new SamplerDescription { MagFilter = 1, MaxLod = 0 })] }],
                PushConstantRanges = [new PushConstantRangeDescription { Stages = Vertex | Fragment, Size = 16 }],
                Graphics = change == null ? state : change(state),
            };
        }

        private static ShaderStageDescription Stage(uint stage, uint seed, IReadOnlyList<SpecializationConstant> constants = null) => new()
        {
            Stage = stage,
            SpirvSha256 = ShaderStageDescription.HashSpirv([0x07230203, 0x10000, seed, 1, 0]),
            SpirvWords = 5,
            Specialization = constants ?? [],
        };

        private static DescriptorBindingDescription Binding(uint binding, uint type, uint stages, SamplerDescription immutable = null) => new()
        {
            Binding = binding, Type = type, Count = 1, Stages = stages, ImmutableSamplers = immutable == null ? [] : [immutable],
        };

        [Fact]
        public void KeysIgnoreOrderButNothingElse()
        {
            PipelineDescription a = GraphicsDescription();
            PipelineDescription reordered = GraphicsDescription(s => new GraphicsStateDescription
            {
                VertexBindings = s.VertexBindings.Reverse().ToArray(),
                VertexAttributes = s.VertexAttributes.Reverse().ToArray(),
                Topology = s.Topology,
                Attachments = s.Attachments,
                DynamicStates = [1, 0, 1],
                ColorFormats = s.ColorFormats,
            });
            Assert.Equal(a.Key, reordered.Key);
            Assert.Equal(a.Key, new PipelineDescription
            {
                Kind = a.Kind, Stages = a.Stages.Reverse().ToArray(), SetLayouts = a.SetLayouts, PushConstantRanges = a.PushConstantRanges, Graphics = a.Graphics,
            }.Key);

            Assert.NotEqual(a.Key, GraphicsDescription(s => new GraphicsStateDescription
            {
                VertexBindings = s.VertexBindings, VertexAttributes = s.VertexAttributes, Topology = s.Topology, DynamicStates = s.DynamicStates, ColorFormats = s.ColorFormats,
                Attachments = [s.Attachments[0] with { SrcColorFactor = 1 }],
            }).Key);
            Assert.NotEqual(ComputeDescription().Key, ComputeDescription(pushBytes: 8).Key);
            // No specialization and a constant of 0 are different create-infos.
            Assert.NotEqual(ComputeDescription().Key, ComputeDescription(constants: [new SpecializationConstant(0, [0, 0, 0, 0])]).Key);
            Assert.Equal(
                ComputeDescription(constants: [new SpecializationConstant(1, [1, 0, 0, 0]), new SpecializationConstant(0, [2, 0, 0, 0])]).Key,
                ComputeDescription(constants: [new SpecializationConstant(0, [2, 0, 0, 0]), new SpecializationConstant(1, [1, 0, 0, 0])]).Key);
        }

        [Fact]
        public void DepthStencilStateCountsOnlyWithADepthOrStencilFormat()
        {
            var depth = new DepthStencilDescription { DepthTest = true, DepthWrite = true, DepthCompareOp = 1, MaxDepthBounds = 1 };
            PipelineDescription without = GraphicsDescription();
            PipelineDescription ignored = GraphicsDescription(s => Copy(s, depthStencil: depth, depthFormat: 0));
            PipelineDescription used = GraphicsDescription(s => Copy(s, depthStencil: depth, depthFormat: 126));
            Assert.Equal(without.Key, ignored.Key);
            Assert.NotEqual(used.Key, GraphicsDescription(s => Copy(s, depthStencil: depth with { DepthTest = false }, depthFormat: 126)).Key);
            Assert.Null(PipelineDescription.FromCanonical(ignored.Canonical()).Graphics.DepthStencil);
            Assert.Equal(126u, PipelineDescription.FromCanonical(used.Canonical()).Graphics.DepthFormat);
        }

        private static GraphicsStateDescription Copy(GraphicsStateDescription s, DepthStencilDescription depthStencil, uint depthFormat) => new()
        {
            VertexBindings = s.VertexBindings, VertexAttributes = s.VertexAttributes, Topology = s.Topology, Attachments = s.Attachments,
            DynamicStates = s.DynamicStates, ColorFormats = s.ColorFormats, DepthStencil = depthStencil, DepthFormat = depthFormat,
        };

        [Fact]
        public void DescriptionsSurviveTheirCanonicalBytes()
        {
            foreach (PipelineDescription description in new[] { ComputeDescription(constants: [new SpecializationConstant(3, [9, 0, 0, 0])]), GraphicsDescription() })
            {
                byte[] canonical = description.Canonical();
                PipelineDescription back = PipelineDescription.FromCanonical(canonical);
                Assert.Equal(canonical, back.Canonical());
                Assert.Equal(description.Key, back.Key);
            }
            Assert.Throws<FormatException>(() => PipelineDescription.FromCanonical(GraphicsDescription().Canonical().Concat(new byte[] { 0 }).ToArray()));
            Assert.Throws<FormatException>(() => PipelineDescription.FromCanonical(GraphicsDescription().Canonical()[..^3]));
        }

        private static PipelineBundle SmallBundle()
        {
            PipelineDescription compute = ComputeDescription(), graphics = GraphicsDescription();
            var shader = new AmdShader
            {
                ApiStage = Compute, HardwareStage = HardwareStage.Compute, WaveSize = 64, Sgprs = 108, Vgprs = 8, LdsBytes = 1024,
                Code = [1, 2, 3, 4, 0, 0, 0xB0, 0xBF], ExecutableBytes = 8, UserDataOffset = 0x240,
                UserData = [new UserDataSlot(0, 1, UserDataKind.DescriptorSet, 0), new UserDataSlot(1, 1, UserDataKind.PushConstants, 0)],
            };
            return new PipelineBundle
            {
                Target = "gfx1103",
                Producer = "a test",
                Address32High = 0xFFFF8000,
                Queues = [new QueueState(PipelineKind.Compute, [new RegisterEntry(RegisterSpace.Sh, 0x22f, 0x40, RegisterUse.Static)])],
                RegisterNames = new Dictionary<(RegisterSpace, ushort), string> { [(RegisterSpace.Sh, 0x212)] = "COMPUTE_PGM_RSRC1" },
                Pipelines =
                [
                    new AmdPipeline
                    {
                        Key = compute.Key, Name = "test/compute", Kind = PipelineKind.Compute, Description = compute.Canonical(), Shaders = [shader],
                        Registers =
                        [
                            new RegisterEntry(RegisterSpace.Sh, 0x20c, 0, RegisterUse.CodeAddressLo, 0),
                            new RegisterEntry(RegisterSpace.Sh, 0x212, 0x602c0001, RegisterUse.Static),
                        ],
                        SetLayouts = [new DescriptorSetLayout(32, [new DescriptorBindingLayout { Binding = 0, Type = StorageBuffer, Count = 1, Stride = 16 }])],
                        WorkOpcode = Pm4.Opcode.DISPATCH_DIRECT, WorkInitiator = 0x2045,
                    },
                    new AmdPipeline
                    {
                        Key = graphics.Key, Name = "test/graphics", Kind = PipelineKind.Graphics, Description = graphics.Canonical(),
                        Shaders = [shader, shader], SetLayouts = [], WorkOpcode = Pm4.Opcode.DRAW_INDEX_AUTO, WorkInitiator = 2,
                        Registers = [new RegisterEntry(RegisterSpace.Context, 0x1e0, 0x20010001, RegisterUse.Static)],
                    },
                ],
            };
        }

        [Fact]
        public void ABundleSurvivesItsBytes()
        {
            PipelineBundle bundle = SmallBundle();
            byte[] bytes = bundle.Write();
            Assert.Equal(bytes, bundle.Write());
            PipelineBundle back = PipelineBundle.Read(bytes);
            Assert.Equal(bytes, back.Write());
            Assert.Equal("gfx1103", back.Target);
            Assert.Equal(0xFFFF8000u, back.Address32High);
            Assert.Equal("COMPUTE_PGM_RSRC1", back.NameOf(new RegisterEntry(RegisterSpace.Sh, 0x212, 0, RegisterUse.Static)));
            Assert.Equal("Context+0x1e0", back.NameOf(new RegisterEntry(RegisterSpace.Context, 0x1e0, 0, RegisterUse.Static)));
            AmdPipeline compute = back.Find(ComputeDescription().Key);
            Assert.Equal("test/compute", compute.Name);
            Assert.Equal(bundle.Pipelines[0].Shaders[0].Code, compute.Shaders[0].Code);
            Assert.Equal(bundle.Pipelines[0].Shaders[0].UserData, compute.Shaders[0].UserData);
            Assert.Equal(bundle.Pipelines[0].Registers, compute.Registers);
            Assert.Equal(16u, compute.SetLayouts[0].Bindings[0].Stride);
            Assert.Equal(DescriptorBindingLayout.None, compute.SetLayouts[0].Bindings[0].SamplerOffset);
            Assert.Equal("test/graphics", back.Find(GraphicsDescription().Key).Name);
            Assert.Null(back.Find(ComputeDescription(pushBytes: 8).Key));
        }

        [Fact]
        public void AnotherMajorVersionOrAMalformedBundleIsRefused()
        {
            byte[] bytes = SmallBundle().Write();
            byte[] major = (byte[])bytes.Clone();
            BinaryPrimitives.WriteUInt16LittleEndian(major.AsSpan(8), PipelineBundle.MajorVersion + 1);
            Assert.Contains("version 2.0", Assert.Throws<FormatException>(() => PipelineBundle.Read(major)).Message);

            byte[] magic = (byte[])bytes.Clone();
            magic[0] = (byte)'X';
            Assert.Throws<FormatException>(() => PipelineBundle.Read(magic));
            for (int length = 0; length < bytes.Length; length += 97)
                Assert.Throws<FormatException>(() => PipelineBundle.Read(bytes.AsSpan(0, length)));

            // A description edited after the fact no longer hashes to its key.
            PipelineBundle bundle = SmallBundle();
            AmdPipeline first = bundle.Pipelines[0];
            var tampered = new PipelineBundle
            {
                Target = bundle.Target, Producer = bundle.Producer,
                Pipelines = [new AmdPipeline { Key = first.Key, Name = first.Name, Kind = first.Kind, Description = ComputeDescription(pushBytes: 8).Canonical() }],
            };
            Assert.Contains("does not hash to its key", Assert.Throws<FormatException>(() => PipelineBundle.Read(tampered.Write())).Message);
        }

        [Fact]
        public void ANewerMinorVersionsAdditionsAreSkipped()
        {
            byte[] bytes = SmallBundle().Write();
            // The first pipeline's record, grown by four bytes a later minor version appended, with its length patched.
            PipelineBundle read = PipelineBundle.Read(bytes);
            int directory = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12));
            int count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(directory));
            int[] offsets = Enumerable.Range(0, count).Select(i => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(directory + 4 + i * 36 + 32))).ToArray();
            int record = offsets.Min();
            int length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(record));
            var grown = new List<byte>(bytes);
            grown.InsertRange(record + length, new byte[] { 0xAA, 0xBB, 0xCC, 0xDD });
            byte[] patched = grown.ToArray();
            BinaryPrimitives.WriteInt32LittleEndian(patched.AsSpan(record), length + 4);
            BinaryPrimitives.WriteInt32LittleEndian(patched.AsSpan(12), directory + 4);
            for (int i = 0; i < count; i++)
            {
                if (offsets[i] > record)
                    BinaryPrimitives.WriteInt32LittleEndian(patched.AsSpan(directory + 4 + 4 + i * 36 + 32), offsets[i] + 4);
            }
            Assert.Throws<FormatException>(() => PipelineBundle.Read(patched));
            BinaryPrimitives.WriteUInt16LittleEndian(patched.AsSpan(10), PipelineBundle.MinorVersion + 1);
            PipelineBundle newer = PipelineBundle.Read(patched);
            Assert.Equal(PipelineBundle.MinorVersion + 1, newer.Minor);
            Assert.Equal(read.Pipelines.Select(p => p.Name), newer.Pipelines.Select(p => p.Name));
        }

        private static PipelineBundle ImageBundle()
        {
            using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("amd-gfx1103.pipelines");
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            return PipelineBundle.Read(memory.ToArray());
        }

        /// <summary>The 21 pipelines of GPU-Shader-Census.md §2, as RADV compiled them for gfx1103 (the counts are its §3's).</summary>
        [Fact]
        public void TheImagesBundleHoldsTheCensus()
        {
            PipelineBundle bundle = ImageBundle();
            Assert.Equal("gfx1103", bundle.Target);
            Assert.Contains("Mesa 26.2.6", bundle.Producer);
            Assert.Equal(0xFFFF8000u, bundle.Address32High);
            Assert.Equal(21, bundle.Pipelines.Count);
            Assert.Equal(5, bundle.Pipelines.Count(p => p.Kind == PipelineKind.Compute));
            Assert.Equal(37, bundle.Pipelines.Sum(p => p.Shaders.Count));
            Assert.All(bundle.Pipelines, p => Assert.Same(p, bundle.Find(p.Key)));
            Assert.Equal([PipelineKind.Compute, PipelineKind.Graphics], bundle.Queues.Select(q => q.Queue));

            var executable = bundle.Pipelines.ToDictionary(p => p.Name, p => p.Shaders.Select(s => s.ExecutableBytes).ToArray());
            Assert.Equal([88u], executable["vkcompute/vector_add"]);
            Assert.Equal([540u], executable["vkcompute/reduce"]);
            Assert.Equal([572u], executable["vkcompute/mandelbrot"]);
            Assert.Equal([26540u], executable["text3d/text3d"]);
            Assert.Equal([188u], executable["textures/pattern"]);
            Assert.Equal([308u, 100u], executable["triangle/triangle"]);
            Assert.Equal([15840u, 17112u, 16452u, 17696u],
                new[] { "ui/quad", "ui/quad-tests1", "ui/quad-tests2", "ui/quad-tests3" }.Select(n => executable[n][1]));
        }

        [Fact]
        public void VectorAddDecodesAsGfx11ComputeState()
        {
            AmdPipeline p = ImageBundle().Pipelines.Single(p => p.Name == "vkcompute/vector_add");
            PipelineDescription described = p.DescribedAs();
            Assert.Equal(Compute, described.Stages.Single().Stage);
            Assert.Equal(3, described.SetLayouts.Single().Bindings.Count);
            Assert.Equal(4u, described.PushConstantRanges.Single().Size);

            AmdShader s = p.Shaders.Single();
            Assert.Equal(HardwareStage.Compute, s.HardwareStage);
            Assert.Equal(64, s.WaveSize);
            Assert.Equal(0u, s.EntryOffset);
            Assert.Equal(0, s.Code.Length % 4);
            Assert.True(s.Code.Length >= s.ExecutableBytes);
            // The last instruction is s_endpgm (SOPP opcode 48 on GFX11).
            Assert.Equal(0xBFB00000u, BinaryPrimitives.ReadUInt32LittleEndian(s.Code.AsSpan((int)s.ExecutableBytes - 4)));
            Assert.Equal([new UserDataSlot(0, 1, UserDataKind.DescriptorSet, 0), new UserDataSlot(1, 1, UserDataKind.PushConstants, 0)], s.UserData);

            Assert.Equal(256u, Register(p, RegisterSpace.Sh, 0x207).Value);   // COMPUTE_NUM_THREAD_X: local_size_x
            Assert.Equal(RegisterUse.CodeAddressLo, Register(p, RegisterSpace.Sh, 0x20c).Use);
            Assert.Equal(RegisterUse.CodeAddressHi, Register(p, RegisterSpace.Sh, 0x20d).Use);
            Assert.Equal(1u, p.WorkInitiator & 1);                                 // COMPUTE_SHADER_EN
            Assert.Equal(0u, p.WorkInitiator >> 15 & 1);                           // CS_W32_EN: wave64
            DescriptorSetLayout set = p.SetLayouts.Single();
            Assert.Equal(48u, set.Size);
            Assert.Equal([0u, 16u, 32u], set.Bindings.Select(b => b.Offset));
        }

        /// <summary>
        /// Every shader's RSRC1 and RSRC2, which RADV computed, against what the bundle says of the shader: the VGPR
        /// count (wave64 allocates in fours), the user SGPRs its slots use, and the LDS (in 512-byte units for compute).
        /// </summary>
        [Fact]
        public void EveryShadersRegistersAgreeWithItsDescription()
        {
            foreach (AmdPipeline p in ImageBundle().Pipelines)
            {
                foreach (AmdShader s in p.Shaders)
                {
                    (ushort rsrc1, ushort rsrc2) = s.HardwareStage switch
                    {
                        HardwareStage.Compute => ((ushort)0x212, (ushort)0x213),
                        HardwareStage.Gs => ((ushort)0x08a, (ushort)0x08b),
                        _ => ((ushort)0x00a, (ushort)0x00b),
                    };
                    uint one = Register(p, RegisterSpace.Sh, rsrc1).Value, two = Register(p, RegisterSpace.Sh, rsrc2).Value;
                    Assert.Equal(64, s.WaveSize);
                    Assert.Equal(s.Vgprs, (int)((one & 0x3F) + 1) * 4);
                    int userSgprs = (int)(two >> 1 & 0x1F) | (s.HardwareStage == HardwareStage.Compute ? 0 : (int)(two >> 27 & 1) << 5);
                    Assert.Equal(userSgprs, s.UserData.Select(u => u.FirstSgpr + u.Count).DefaultIfEmpty(0).Max());
                    if (s.HardwareStage == HardwareStage.Compute)
                        Assert.Equal(s.LdsBytes, (two >> 15 & 0x1FF) * 512);
                    Assert.Equal(0u, s.ScratchBytesPerWave);
                }
            }
        }

        [Fact]
        public void TheTexturesLayoutIsRadvsNotBindingOrder()
        {
            AmdPipeline p = ImageBundle().Pipelines.Single(p => p.Name == "textures/quad");
            DescriptorSetLayout set = p.SetLayouts.Single();
            // RADV places the 16-byte sampler first, then the 32-byte-aligned images (two passes by alignment).
            Assert.Equal([32u, 96u, 0u, 128u], set.Bindings.Select(b => b.Offset));
            Assert.Equal(48u, set.Bindings[0].SamplerOffset);
            Assert.Equal(0u, set.Bindings[0].ImageOffset);
            Assert.Equal(64u, set.Bindings[3].Stride);
            Assert.Equal(4, set.Bindings[3].ImmutableSamplerWords.Length);
            Assert.Empty(set.Bindings[0].ImmutableSamplerWords);

            AmdShader vertex = p.Shaders.Single(s => s.ApiStage == Vertex);
            Assert.Equal(HardwareStage.Gs, vertex.HardwareStage);
            AmdShader fragment = p.Shaders.Single(s => s.ApiStage == Fragment);
            Assert.Contains(new UserDataSlot(0, 2, UserDataKind.RingTableAddress, 0), fragment.UserData);
            Assert.Contains(new UserDataSlot(2, 1, UserDataKind.DescriptorSet, 0), fragment.UserData);
        }

        private static RegisterEntry Register(AmdPipeline p, RegisterSpace space, ushort offset) =>
            p.Registers.Single(r => r.Space == space && r.Offset == offset);
    }
}
