using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using OsNet.Apps;
using OsNet.Drivers.Amd;
using OsNet.Drivers.Amd.Gfx;
using OsNet.Drivers.Amd.Packets;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Amd.Shaders;
using OsNet.Runtime;
using OsNet.Tools.AmdShaders;
using OsNet.Vulkan;
using OsNet.Vulkan.Abi;
using OsNet.Vulkan.Amd;
using OsNet.Vulkan.FrontEnd;
using Xunit;

namespace OsNet.Kernel.HostTests
{
    /// <summary>
    /// GPU-Device-Plan.md R10's graphics on the AMD backend, over the driver's model of the 780M: the graphics ring as
    /// amdgpu binds it, and the samples' frames (<c>triangle</c>, <c>cubes</c>, <c>textures</c>) through the unchanged front
    /// end, their pipelines looked up in the bundle by the samples' own SPIR-V, every draw's registers compared with the
    /// register state RADV had at the same draw of the same frame (<c>AmdDraws.txt</c>); clears, copies and barriers.
    /// The model has no rasteriser: what a frame looks like is the device run's (Tech-Debt S125).
    /// </summary>
    [Collection(nameof(VulkanFrontEndTests))]
    public unsafe class AmdGraphicsTests
    {
        private static readonly string[] Apps = ["triangle", "cubes", "textures"];

        /// <summary>The R10 samples' pipelines from pipelines.txt, over the assemblies the image carries (built by HostTest).</summary>
        private static readonly Lazy<Dictionary<string, ManifestPipeline>> s_pipelines = new(() =>
        {
            string root = AmdFirmwareTests.RepositoryRoot();
            string[] lines = File.ReadAllLines(Path.Combine(root, "3-system", "graphics", "tools", "AmdShaders", "pipelines.txt"));
            var kept = new List<string>();
            bool keep = false;
            foreach (string line in lines)
            {
                if (line.StartsWith("pipeline ", StringComparison.Ordinal))
                    keep = Apps.Any(a => line.StartsWith($"pipeline {a}/", StringComparison.Ordinal));
                else if (line.StartsWith("sampler ", StringComparison.Ordinal))
                    keep = true;
                if (keep)
                    kept.Add(line);
            }
            string manifest = Path.Combine(Path.GetTempPath(), $"amd-graphics-tests-{Environment.ProcessId}.txt");
            File.WriteAllLines(manifest, kept);
            try
            {
                string[] assemblies = Apps.Select(a => Directory.GetFiles(Path.Combine(root, "build", "bin", char.ToUpperInvariant(a[0]) + a[1..]), a + ".dll",
                    SearchOption.AllDirectories).Single()).ToArray();
                return Manifest.Read(manifest, new SpirvSource(assemblies)).ToDictionary(p => p.Name);
            }
            finally
            {
                File.Delete(manifest);
            }
        });

        // ---- the graphics ring ----

        [Fact]
        public void TheGraphicsRingIsBoundAsAmdgpuBindsTheLegacyRing()
        {
            AmdVulkanTests.WithBackend((model, gpu, backend, driver) =>
            {
                GcRegisters gc = model.Regs.Gc;
                GraphicsQueue ring = gpu.Engines.Queues.Graphics;
                // gfx_v11_0_cp_gfx_resume(): a 64 KiB ring (RB_BUFSZ order_base_2(bytes / 8)), a kernel queue, VMID 0, active.
                uint control = model.Get(gc.CP_RB0_CNTL);
                Assert.Equal(13u, Field.Get(control, GcRegisters.CP_RB0_CNTL__RB_BUFSZ_MASK, GcRegisters.CP_RB0_CNTL__RB_BUFSZ__SHIFT));
                Assert.Equal(11u, Field.Get(control, GcRegisters.CP_RB0_CNTL__RB_BLKSZ_MASK, GcRegisters.CP_RB0_CNTL__RB_BLKSZ__SHIFT));
                Assert.NotEqual(0u, control & GcRegisters.CP_RB0_CNTL__KMD_QUEUE_MASK);
                Assert.Equal((uint)(ring.Ring.GpuAddress >> 8), model.Get(gc.CP_RB0_BASE));
                Assert.Equal((uint)ring.ReadPointerGpu, model.Get(gc.CP_RB0_RPTR_ADDR));
                Assert.Equal((uint)ring.WritePointerGpu, model.Get(gc.CP_RB_WPTR_POLL_ADDR_LO));
                Assert.Equal(1u, model.Get(gc.CP_RB_ACTIVE));
                Assert.Equal(0u, model.Get(gc.CP_RB_VMID));
                // gfx_v11_0_cp_gfx_set_doorbell(): GFX_RING0's dword doorbell, enabled.
                uint doorbell = model.Get(gc.CP_RB_DOORBELL_CONTROL);
                Assert.Equal(0x8Bu * 2, Field.Get(doorbell, GcRegisters.CP_RB_DOORBELL_CONTROL__DOORBELL_OFFSET_MASK, GcRegisters.CP_RB_DOORBELL_CONTROL__DOORBELL_OFFSET__SHIFT));
                Assert.NotEqual(0u, doorbell & GcRegisters.CP_RB_DOORBELL_CONTROL__DOORBELL_EN_MASK);
                Assert.Equal(7u, model.Get(gc.CP_MAX_CONTEXT));
                Assert.NotEqual(0u, model.Get(gc.CP_INT_CNTL_RING0) & GcRegisters.CP_INT_CNTL_RING0__TIME_STAMP_INT_ENABLE_MASK);
                // gfx_v11_0_init_csb(): the RLC's clear-state buffer; gfx_v11_0_cp_gfx_start(): the same state through the ring.
                Assert.NotEqual(0u, model.Get(gc.RLC_CSIB_ADDR_LO));
                Assert.Equal((uint)ClearStateBuffer.Dwords * 4, model.Get(gc.RLC_CSIB_LENGTH));
                Assert.Equal(GcClearState.Context.Sum(e => e.Values.Length) + 1, model.ClearStateRegisters);
                Assert.True(model.ClearStateLoaded);
                Assert.Equal(0x40004000u, model.GraphicsContext[Pm4.RegisterWindow.SET_CONTEXT_REG_START + 0xd]);
            });
        }

        [Fact]
        public void AGraphicsSubmissionFencesAndInterruptsAsAComputeOneDoes()
        {
            AmdVulkanTests.WithBackend((model, gpu, backend, driver) =>
            {
                GraphicsQueue ring = gpu.Engines.Queues.Graphics;
                uint sequence;
                using (GraphicsSubmission s = ring.Begin())
                {
                    s.AcquireMemory();
                    s.ContextControl(contextSwitch: true);
                    s.FrameControl(start: true);
                    s.FrameControl(start: false);
                    sequence = s.Commit();
                }
                Assert.Equal(FenceResult.Signaled, ring.Timeline.Wait(sequence, TimeSpan.FromSeconds(1), FenceWaitMode.Poll));
                Assert.Equal(1, ring.Timeline.Signals);
                Assert.Contains("gfx RELEASE_MEM 1", model.Packets);
                Assert.Equal(["gfx ACQUIRE_MEM", "gfx CONTEXT_CONTROL", "gfx FRAME_CONTROL", "gfx FRAME_CONTROL"],
                    model.Packets.Where(p => p.StartsWith("gfx ", StringComparison.Ordinal)).TakeLast(5).Take(4));
            });
        }

        // ---- the samples' frames against RADV's ----

        [Fact]
        public void TheSamplesDrawsMeetRadvsRegisters()
        {
            List<OracleDraw> oracle = OracleDraw.Read();
            Assert.Equal(5, oracle.Count);
            AmdVulkanTests.WithBackend((model, gpu, backend, driver) =>
            {
                var vk = new Graphics();
                foreach (FrameScenario frame in FrameScenario.Samples)
                {
                    int before = model.GraphicsWork.Count;
                    Frame recorded = vk.Record(frame, s_pipelines.Value, clear: false);
                    Assert.Equal(VkResult.VK_SUCCESS, vk.SubmitAndWait(recorded.Commands, recorded.Fence));
                    List<OracleDraw> expected = oracle.Where(o => o.Frame == frame.Name).ToList();
                    List<GraphicsWork> draws = model.GraphicsWork.Skip(before).ToList();
                    Assert.Equal(expected.Count, draws.Count);
                    for (int i = 0; i < draws.Count; i++)
                        Compare(expected[i], draws[i], recorded, backend, model);
                    recorded.Release(vk);
                }
                vk.Destroy();
            });
        }

        /// <summary>
        /// One draw against RADV's: every register RADV had set must hold the same value, but addresses, which are each
        /// side's own, and are checked as what they point at instead.
        /// </summary>
        private static void Compare(OracleDraw expected, GraphicsWork actual, Frame frame, AmdBackend backend, AmdGpuModel model)
        {
            Assert.Equal(expected.Packet, actual.Packet);
            Assert.Equal(expected.Count, actual.Count);
            Assert.Equal(expected.Instances, actual.Instances);
            Assert.Equal(expected.Initiator, actual.Initiator);
            Assert.True(expected.Registers.Count > 200, $"{expected.Frame} draw {expected.Index}: only {expected.Registers.Count} registers in the oracle");
            AmdPipeline pipeline = backend.Bundle.Find(s_pipelines.Value[frame.PipelineOf[expected.Index]].Description.Key);
            var mismatches = new List<string>();
            foreach ((RegisterSpace space, uint offset, string name, uint value) in expected.Registers)
            {
                IReadOnlyDictionary<uint, uint> file = space switch
                {
                    RegisterSpace.Sh => actual.Sh,
                    RegisterSpace.Context => actual.Context,
                    _ => actual.Uconfig,
                };
                uint window = space switch
                {
                    RegisterSpace.Sh => Pm4.RegisterWindow.SET_SH_REG_START,
                    RegisterSpace.Context => Pm4.RegisterWindow.SET_CONTEXT_REG_START,
                    _ => Pm4.RegisterWindow.SET_UCONFIG_REG_START,
                };
                uint ours = file.TryGetValue(window + offset, out uint v) ? v : 0;
                string address = AddressOf(name, space, offset, pipeline);
                if (address == null)
                {
                    if (ours != value)
                        mismatches.Add($"{expected.Frame} draw {expected.Index}: {name} is 0x{ours:x8}, RADV's 0x{value:x8}");
                    continue;
                }
                string wrong = CheckAddress(address, name, ours, frame, backend, model, actual);
                if (wrong != null)
                    mismatches.Add($"{expected.Frame} draw {expected.Index}: {name}: {wrong}");
            }
            Assert.True(mismatches.Count == 0, string.Join("\n", mismatches));
        }

        // ---- clears, copies, barriers, images, descriptors ----

        /// <summary>
        /// A cleared frame (the triangle's background, depth 1) read back through a copy: the fill reaches every texel of the
        /// linear colour target and the tiled depth target, and the copy brings the rows out at the image's pitch.
        /// </summary>
        [Fact]
        public void ClearsFillTheTargetsAndCopiesReadThemBack()
        {
            AmdVulkanTests.WithBackend((model, gpu, backend, driver) =>
            {
                var vk = new Graphics();
                Frame frame = vk.Record(FrameScenario.Samples[1], s_pipelines.Value, clear: true);
                var pixels = vk.Buffer(FrameScenario.Width * FrameScenario.Height * 4,
                    (uint)(VkBufferUsageFlagBits.VK_BUFFER_USAGE_TRANSFER_DST_BIT | VkBufferUsageFlagBits.VK_BUFFER_USAGE_TRANSFER_SRC_BIT));
                Graphics.ReadBack(frame.Commands, frame.Colour, pixels.Buffer);
                Assert.Equal(VkResult.VK_SUCCESS, vk.SubmitAndWait(frame.Commands, frame.Fence));
                var read = new ReadOnlySpan<uint>((void*)pixels.Mapped, (int)(FrameScenario.Width * FrameScenario.Height));
                Assert.True(read.IndexOfAnyExcept(0xFF0D0D1Au) < 0, "the background is not everywhere");
                var depth = (AmdImage)driver.Find(frame.Depth);
                Assert.Equal(AddrSwizzleMode.ADDR_SW_64KB_Z_X, depth.Layout.Mode);
                var depthWords = new ReadOnlySpan<uint>(model.Translate(depth.Address), (int)(depth.Layout.SliceBytes / 4));
                Assert.True(depthWords.IndexOfAnyExcept(BitConverter.SingleToUInt32Bits(1.0f)) < 0, "depth is not 1 everywhere");
                // The clears are fills ending in CP_SYNC on the graphics ring, then the readback's rows: one DMA, the pitch is the row.
                Assert.Contains("gfx DMA_DATA", model.Packets);
                frame.Release(vk);
                VulkanAbi.vkDestroyBuffer(vk.Device, pixels.Buffer, null);
                VulkanAbi.vkFreeMemory(vk.Device, pixels.Memory, null);
                vk.Destroy();
            });
        }

        /// <summary>A buffer copied into a linear image whose rows are padded (333 texels, 1,332 bytes in 1,536), and out again.</summary>
        [Fact]
        public void CopiesFollowALinearImagesPitch()
        {
            AmdVulkanTests.WithBackend((model, gpu, backend, driver) =>
            {
                var vk = new Graphics();
                const uint Width = 333, Height = 77;
                (ulong image, ulong memory, ulong view) = vk.Image(VkFormat.VK_FORMAT_R8G8B8A8_UNORM, Width, Height, VkImageTiling.VK_IMAGE_TILING_OPTIMAL,
                    (uint)(VkImageUsageFlagBits.VK_IMAGE_USAGE_SAMPLED_BIT | VkImageUsageFlagBits.VK_IMAGE_USAGE_TRANSFER_DST_BIT | VkImageUsageFlagBits.VK_IMAGE_USAGE_TRANSFER_SRC_BIT));
                var amd = (AmdImage)driver.Find(image);
                Assert.True(amd.Layout.IsLinear, "a copied image is laid out linearly");
                Assert.Equal(1536UL, amd.RowPitch);
                var source = vk.Buffer(Width * Height * 4, (uint)VkBufferUsageFlagBits.VK_BUFFER_USAGE_TRANSFER_SRC_BIT);
                var back = vk.Buffer(Width * Height * 4, (uint)VkBufferUsageFlagBits.VK_BUFFER_USAGE_TRANSFER_DST_BIT);
                var texels = new Span<uint>((void*)source.Mapped, (int)(Width * Height));
                for (int i = 0; i < texels.Length; i++)
                    texels[i] = (uint)i * 2654435761u;
                (nint commands, ulong fence) = vk.Recorder();
                var begin = new VkCommandBufferBeginInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO };
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkBeginCommandBuffer(commands, &begin));
                Graphics.Layout(commands, image, VkImageLayout.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)VkImageAspectFlagBits.VK_IMAGE_ASPECT_COLOR_BIT);
                var region = new VkBufferImageCopy
                {
                    imageSubresource = new VkImageSubresourceLayers { aspectMask = (uint)VkImageAspectFlagBits.VK_IMAGE_ASPECT_COLOR_BIT, layerCount = 1 },
                    imageExtent = new VkExtent3D { width = Width, height = Height, depth = 1 },
                };
                VulkanAbi.vkCmdCopyBufferToImage(commands, source.Buffer, image, VkImageLayout.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &region);
                Graphics.Barrier(commands, VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_COPY_BIT, VkAccessFlagBits2.VK_ACCESS_2_TRANSFER_WRITE_BIT,
                    VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_COPY_BIT, VkAccessFlagBits2.VK_ACCESS_2_TRANSFER_READ_BIT, image,
                    VkImageLayout.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, VkImageLayout.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL);
                VulkanAbi.vkCmdCopyImageToBuffer(commands, image, VkImageLayout.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, back.Buffer, 1, &region);
                Assert.Equal(VkResult.VK_SUCCESS, vk.SubmitAndWait(commands, fence));
                var rows = new ReadOnlySpan<byte>(model.Translate(amd.Address), (int)amd.Layout.SizeBytes);
                for (int y = 0; y < Height; y++)
                    Assert.True(MemoryMarshal.Cast<byte, uint>(rows.Slice((int)((ulong)y * amd.RowPitch), (int)(Width * 4))).SequenceEqual(texels.Slice((int)(y * Width), (int)Width)), $"row {y}");
                Assert.True(new ReadOnlySpan<uint>((void*)back.Mapped, texels.Length).SequenceEqual(texels));
                // A row a packet each way: the rows are shorter than the pitch.
                Assert.Equal(2 * (int)Height, model.Packets.Count(p => p == "gfx DMA_DATA"));
                vk.Destroy();
            });
        }

        /// <summary>
        /// Barriers as RADV emits them on GFX11's graphics ring (gfx10_cs_emit_cache_flush()): a colour target's writes read by
        /// shaders flush the CB with an end-of-pipe event the PFP waits for (pixel wait sync), the vector caches after it;
        /// a pixel stage's work waited for with PS_PARTIAL_FLUSH and the PFP synchronised with the ME.
        /// </summary>
        [Fact]
        public void GraphicsBarriersFlushAsRadvDoes()
        {
            var image = new AmdImage(1, ImageFormats.Get(ImageFormats.VkFormatB8G8R8A8Unorm), 64, 64, 1, (uint)VkImageUsageFlagBits.VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT,
                new Gfx11Surfaces(0x242).Layout(AddrSwizzleMode.ADDR_SW_LINEAR, 4, 64, 64, 1));
            const ulong ColourOut = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT;
            const ulong Fragment = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT;
            FlushBits bits = AmdBarriers.Source(ColourOut, (ulong)VkAccessFlagBits2.VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT, image)
                             | AmdBarriers.Destination(Fragment, (ulong)VkAccessFlagBits2.VK_ACCESS_2_SHADER_SAMPLED_READ_BIT, l2Coherent: true, image)
                             | AmdBarriers.StageFlush(ColourOut);
            // An image without metadata is coherent with L2: no L2 flush, no metadata invalidation.
            Assert.Equal(FlushBits.FlushAndInvCb | FlushBits.InvVcache | FlushBits.PsPartialFlush, bits);
            Span<uint> dwords = stackalloc uint[64];
            var w = new Pm4Writer(dwords);
            Assert.True(AmdBarriers.Emit(ref w, bits, graphics: true));
            ReadOnlySpan<uint> packets = dwords[..w.Position];
            // EVENT_WRITE FLUSH_AND_INV_CB_META, RELEASE_MEM FLUSH_AND_INV_CB_DATA_TS with PWS, ACQUIRE_MEM PWS at the PFP.
            Assert.Equal(Pm4.Opcode.EVENT_WRITE, (byte)(packets[0] >> 8));
            Assert.Equal(VgtEvent.FlushAndInvCbMeta, packets[1] & 0x3F);
            Assert.Equal(Pm4.Opcode.RELEASE_MEM, (byte)(packets[2] >> 8));
            Assert.Equal(VgtEvent.FlushAndInvCbDataTs, packets[3] & 0x3F);
            Assert.NotEqual(0u, packets[3] & Pm4.Pfp.RELEASE_MEM.pws_enable_Mask);
            Assert.NotEqual(0u, packets[3] & Pm4Gcr.RELEASE_MEM_GCR_GLV_INV);
            Assert.Equal(Pm4.Opcode.ACQUIRE_MEM, (byte)(packets[10] >> 8));
            Assert.Equal(Pm4.Pfp.ACQUIRE_MEM.pws_stage_sel_Values.cp_pfp, (packets[11] & Pm4.Pfp.ACQUIRE_MEM.pws_stage_sel_Mask) >> Pm4.Pfp.ACQUIRE_MEM.pws_stage_sel_Shift);
            Assert.Equal(Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_SEQ, packets[17]);
            // Every cache was handled around the event, so the PFP is synchronised with the ME instead of another ACQUIRE_MEM.
            Assert.Equal(Pm4.Opcode.PFP_SYNC_ME, (byte)(packets[18] >> 8));
            Assert.Equal(20, packets.Length);
            // A vertex-side source on its own: VS_PARTIAL_FLUSH and PFP_SYNC_ME; the compute queue drops both.
            w = new Pm4Writer(dwords);
            Assert.True(AmdBarriers.Emit(ref w, AmdBarriers.StageFlush((ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_VERTEX_SHADER_BIT), graphics: true));
            Assert.Equal([ComputeQueue.Header(Pm4.Opcode.EVENT_WRITE, 0), VgtEvent.VsPartialFlush | 4u << 8, ComputeQueue.Header(Pm4.Opcode.PFP_SYNC_ME, 0), 0u],
                dwords[..w.Position].ToArray());
            w = new Pm4Writer(dwords);
            Assert.True(AmdBarriers.Emit(ref w, FlushBits.VsPartialFlush | FlushBits.FlushAndInvCb, graphics: false));
            Assert.Equal(0, w.Position);
        }

        /// <summary>
        /// Images laid out as the backend decides: copied ones linear, a depth target 64KB_Z_X, others as RADV would
        /// (Gfx11Surfaces.Preferred); views' T# and samplers' S# written at RADV's offsets, an immutable sampler left as
        /// allocation wrote it.
        /// </summary>
        [Fact]
        public void ImagesViewsAndSamplersReachTheirDescriptors()
        {
            AmdVulkanTests.WithBackend((model, gpu, backend, driver) =>
            {
                var vk = new Graphics();
                (ulong pattern, ulong patternMemory, ulong patternView) = vk.Image(VkFormat.VK_FORMAT_R8G8B8A8_UNORM, 256, 256, VkImageTiling.VK_IMAGE_TILING_OPTIMAL,
                    (uint)(VkImageUsageFlagBits.VK_IMAGE_USAGE_STORAGE_BIT | VkImageUsageFlagBits.VK_IMAGE_USAGE_SAMPLED_BIT));
                Assert.Equal(AddrSwizzleMode.ADDR_SW_64KB_R_X, ((AmdImage)driver.Find(pattern)).Layout.Mode);
                (ulong palette, ulong paletteMemory, ulong paletteView) = vk.Image(VkFormat.VK_FORMAT_R8G8B8A8_UNORM, 64, 64, VkImageTiling.VK_IMAGE_TILING_OPTIMAL,
                    (uint)(VkImageUsageFlagBits.VK_IMAGE_USAGE_SAMPLED_BIT | VkImageUsageFlagBits.VK_IMAGE_USAGE_TRANSFER_DST_BIT));
                Assert.True(((AmdImage)driver.Find(palette)).Layout.IsLinear);

                ManifestPipeline quad = s_pipelines.Value["textures/quad"];
                (ulong _, ulong _, ulong[] sets) = vk.Pipeline(quad);
                var set = (AmdDescriptorSet)driver.Find(sets[0]);
                OsNet.Drivers.Amd.Shaders.DescriptorSetLayout layout = backend.Bundle.Find(quad.Description.Key).SetLayouts[0];
                DescriptorBindingLayout Binding(uint b) => layout.Bindings.Single(x => x.Binding == b);
                uint[] immutable = Binding(3).ImmutableSamplerWords;
                Assert.Equal(immutable, new ReadOnlySpan<uint>(set.At(Binding(3).Offset + Binding(3).SamplerOffset), 4).ToArray());

                ulong sampler = vk.LinearSampler();
                var images = stackalloc VkDescriptorImageInfo[4];
                images[0] = new VkDescriptorImageInfo { sampler = sampler, imageView = paletteView, imageLayout = VkImageLayout.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL };
                images[1] = new VkDescriptorImageInfo { imageView = paletteView, imageLayout = VkImageLayout.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL };
                images[2] = new VkDescriptorImageInfo { sampler = sampler };
                images[3] = new VkDescriptorImageInfo { imageView = patternView, imageLayout = VkImageLayout.VK_IMAGE_LAYOUT_GENERAL };
                VkDescriptorType[] types = [VkDescriptorType.VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, VkDescriptorType.VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,
                    VkDescriptorType.VK_DESCRIPTOR_TYPE_SAMPLER, VkDescriptorType.VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER];
                var writes = stackalloc VkWriteDescriptorSet[4];
                for (int i = 0; i < 4; i++)
                    writes[i] = new VkWriteDescriptorSet
                    {
                        sType = VkStructureType.VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET, dstSet = sets[0], dstBinding = (uint)i, descriptorCount = 1, descriptorType = types[i],
                        pImageInfo = &images[i],
                    };
                VulkanAbi.vkUpdateDescriptorSets(vk.Device, 4, writes, 0, null);
                uint[] Words(ulong at, int count) => new ReadOnlySpan<uint>(set.At(at), count).ToArray();
                var paletteT = ((AmdImageView)driver.Find(paletteView)).Descriptor;
                var patternT = ((AmdImageView)driver.Find(patternView)).Descriptor;
                var linearS = ((AmdSampler)driver.Find(sampler)).Descriptor;
                Assert.Equal(paletteT, Words(Binding(0).Offset + Binding(0).ImageOffset, 8));
                Assert.Equal(linearS, Words(Binding(0).Offset + 48, 4));
                Assert.Equal(paletteT, Words(Binding(1).Offset, 8));
                Assert.Equal(linearS, Words(Binding(2).Offset, 4));
                Assert.Equal(patternT, Words(Binding(3).Offset, 8));
                Assert.Equal(immutable, Words(Binding(3).Offset + Binding(3).SamplerOffset, 4));
                // The immutable sampler's words are what this sampler's description gives: RADV made them from the same.
                Assert.Equal(immutable, linearS);
                vk.Destroy();
            });
        }

        /// <summary>200 frames of the triangle, each recorded, submitted and waited for, allocating nothing (one clean window of three).</summary>
        [Fact]
        public void FramesAllocateNothing()
        {
            AmdVulkanTests.WithBackend((model, gpu, backend, driver) =>
            {
                var vk = new Graphics();
                (ulong pipeline, ulong layout, ulong[] _) = vk.Pipeline(s_pipelines.Value["triangle/triangle"]);
                (ulong target, ulong targetMemory, ulong view) = vk.Image(VkFormat.VK_FORMAT_B8G8R8A8_UNORM, 640, 400, VkImageTiling.VK_IMAGE_TILING_OPTIMAL,
                    (uint)(VkImageUsageFlagBits.VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VkImageUsageFlagBits.VK_IMAGE_USAGE_TRANSFER_SRC_BIT));
                var vertices = vk.Buffer(4096, (uint)VkBufferUsageFlagBits.VK_BUFFER_USAGE_VERTEX_BUFFER_BIT);
                (nint commands, ulong fence) = vk.Recorder();
                void Round()
                {
                    var begin = new VkCommandBufferBeginInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO };
                    AmdVulkanTests.Client.Ok(VulkanAbi.vkBeginCommandBuffer(commands, &begin));
                    Graphics.Layout(commands, target, VkImageLayout.VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, (uint)VkImageAspectFlagBits.VK_IMAGE_ASPECT_COLOR_BIT);
                    var colour = new VkRenderingAttachmentInfo
                    {
                        sType = VkStructureType.VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO, imageView = view, imageLayout = VkImageLayout.VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                        loadOp = VkAttachmentLoadOp.VK_ATTACHMENT_LOAD_OP_CLEAR, storeOp = VkAttachmentStoreOp.VK_ATTACHMENT_STORE_OP_STORE,
                    };
                    var rendering = new VkRenderingInfo
                    {
                        sType = VkStructureType.VK_STRUCTURE_TYPE_RENDERING_INFO, renderArea = new VkRect2D { extent = new VkExtent2D { width = 640, height = 400 } },
                        layerCount = 1, colorAttachmentCount = 1, pColorAttachments = &colour,
                    };
                    VulkanAbi.vkCmdBeginRendering(commands, &rendering);
                    var viewport = new VkViewport { width = 640, height = 400, maxDepth = 1 };
                    VulkanAbi.vkCmdSetViewport(commands, 0, 1, &viewport);
                    var scissor = new VkRect2D { extent = new VkExtent2D { width = 640, height = 400 } };
                    VulkanAbi.vkCmdSetScissor(commands, 0, 1, &scissor);
                    VulkanAbi.vkCmdBindPipeline(commands, VkPipelineBindPoint.VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline);
                    ulong buffer = vertices.Buffer, offset = 0;
                    VulkanAbi.vkCmdBindVertexBuffers(commands, 0, 1, &buffer, &offset);
                    float* push = stackalloc float[3] { 0.5f, 1.6f, 1 };
                    VulkanAbi.vkCmdPushConstants(commands, layout, (uint)VkShaderStageFlagBits.VK_SHADER_STAGE_VERTEX_BIT, 0, 12, push);
                    VulkanAbi.vkCmdDraw(commands, 3, 1, 0, 0);
                    VulkanAbi.vkCmdEndRendering(commands);
                    AmdVulkanTests.Client.Ok(vk.SubmitAndWait(commands, fence));
                }
                model.Recording = false;
                for (int i = 0; i < 50; i++)
                    Round();
                var windows = new long[3];
                for (int w = 0; w < windows.Length; w++)
                {
                    long before = GC.GetAllocatedBytesForCurrentThread();
                    for (int i = 0; i < 200; i++)
                        Round();
                    windows[w] = GC.GetAllocatedBytesForCurrentThread() - before;
                    if (windows[w] == 0)
                        break;
                }
                model.Recording = true;
                Assert.True(windows.Contains(0), $"every window allocated: {string.Join(", ", windows)} B");
                vk.Destroy();
            });
        }

        /// <summary>The legacy ring has no queue reset of its own: its recovery is the graphics core's (amdgpu resets a graphics queue through MES or its HQD).</summary>
        [Fact]
        public void AHungGraphicsRingIsLeftToTheCoresReset()
        {
            AmdVulkanTests.WithBackend((model, gpu, backend, driver) =>
            {
                AmdQueues queues = gpu.Engines.Queues;
                Assert.False(queues.Recover(queues.Graphics, TimeSpan.FromMilliseconds(50)).Back);
                Assert.True(backend.Recover("a test's hang", queues.Graphics.Timeline));
                Assert.Equal(1, backend.EngineResets);
                Assert.NotNull(gpu.Engines.Queues.Graphics);
                Assert.NotSame(queues, gpu.Engines.Queues);
            });
        }

        /// <summary>What an address register points at, or null when the register is not one.</summary>
        private static string AddressOf(string name, RegisterSpace space, uint offset, AmdPipeline pipeline)
        {
            if (name.StartsWith("CB_COLOR0_BASE", StringComparison.Ordinal))
                return "colour";
            if (name.StartsWith("DB_Z_", StringComparison.Ordinal) && name.Contains("_BASE", StringComparison.Ordinal)
                || name.StartsWith("DB_STENCIL_", StringComparison.Ordinal) && name.Contains("_BASE", StringComparison.Ordinal))
                return "depth";
            if (name.StartsWith("SPI_SHADER_PGM_LO_", StringComparison.Ordinal) || name.StartsWith("SPI_SHADER_PGM_HI_", StringComparison.Ordinal)
                || name is "COMPUTE_PGM_LO" or "COMPUTE_PGM_HI")
                return name.EndsWith("_GS", StringComparison.Ordinal) || name.EndsWith("_HS", StringComparison.Ordinal) ? "rings" : "code";
            if (name.StartsWith("TA_BC_BASE_ADDR", StringComparison.Ordinal) || name.StartsWith("TA_CS_BC_BASE_ADDR", StringComparison.Ordinal))
                return "border colours";
            if (name == "SPI_ATTRIBUTE_RING_BASE")
                return "attribute ring";
            if (space == RegisterSpace.Sh)
            {
                foreach (AmdShader shader in pipeline.Shaders)
                {
                    foreach (UserDataSlot slot in shader.UserData)
                    {
                        if (offset < shader.UserDataOffset + slot.FirstSgpr || offset >= shader.UserDataOffset + slot.FirstSgpr + slot.Count)
                            continue;
                        return slot.Kind switch
                        {
                            UserDataKind.DescriptorSet or UserDataKind.VertexBufferTable => "window",
                            UserDataKind.RingTableAddress => "rings",
                            _ => null,
                        };
                    }
                }
                if (name is "SPI_SHADER_USER_DATA_PS_0" or "SPI_SHADER_USER_DATA_PS_1")
                    return "rings";
            }
            return null;
        }

        private static string CheckAddress(string kind, string name, uint ours, Frame frame, AmdBackend backend, AmdGpuModel model, GraphicsWork work)
        {
            ulong Expected(ulong address) => name.EndsWith("_HI", StringComparison.Ordinal) || name.EndsWith("_EXT", StringComparison.Ordinal)
                ? (address >> 40) & 0xFF : (uint)(address >> 8);
            switch (kind)
            {
                case "colour":
                    return ours == Expected(frame.ColourAddress) ? null : $"0x{ours:x8}, not the colour target's";
                case "depth":
                    return ours == Expected(frame.DepthAddress) ? null : $"0x{ours:x8}, not the depth target's";
                case "border colours":
                    return ours == Expected(backend.BorderColorsAddress) ? null : $"0x{ours:x8}, not the border colours'";
                case "attribute ring":
                    return ours == (uint)(backend.AttributeRingWindowAddress >> 16) ? null : $"0x{ours:x8}, not the attribute ring's";
                case "rings":
                    ulong rings = backend.RingTableAddress;
                    // RADV's NGG code clears bit 46 before loading through it (s_bitset0_b32 s1, 14); the 780M faulted when it was set.
                    if ((rings & (1UL << 46)) != 0 || model.Translate(rings & 0x0000_FFFF_FFFF_FFFFUL) == null)
                        return $"the ring table's address 0x{rings:x} has bit 46 set or is nothing the GPU reaches";
                    return ours == (uint)rings || ours == (uint)(rings >> 32) ? null : $"0x{ours:x8}, not the ring table's";
                case "window":
                    return model.Translate(0xFFFF_8000_0000_0000UL & 0x0000_FFFF_FFFF_FFFFUL | ours) != null ? null : $"0x{ours:x8} is nothing in the 32-bit window";
                default:
                    return null;
            }
        }

        /// <summary>One draw of AmdDraws.txt: its frame, index, packet, counts, initiator, and RADV's registers then.</summary>
        private sealed record OracleDraw(string Frame, int Index, string Packet, uint Count, uint Instances, uint Initiator,
            List<(RegisterSpace Space, uint Offset, string Name, uint Value)> Registers)
        {
            public static List<OracleDraw> Read()
            {
                string path = Path.Combine(AmdFirmwareTests.RepositoryRoot(), "3-system", "graphics", "tests", "unit", "AmdDraws.txt");
                var draws = new List<OracleDraw>();
                foreach (string line in File.ReadLines(path))
                {
                    if (line.StartsWith('#') || line.Length == 0)
                        continue;
                    string[] w = line.Split(' ');
                    if (w[0] == "draw")
                    {
                        draws.Add(new OracleDraw(w[1], int.Parse(w[2], CultureInfo.InvariantCulture), w[3], uint.Parse(w[4], CultureInfo.InvariantCulture),
                            uint.Parse(w[5], CultureInfo.InvariantCulture), Hex(w[6]), []));
                        continue;
                    }
                    draws[^1].Registers.Add((Enum.Parse<RegisterSpace>(w[0]), Hex(w[1]), w[2], Hex(w[3])));
                }
                return draws;
            }

            private static uint Hex(string text) => uint.Parse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }

        /// <summary>A recorded frame: its command buffer, fence, targets and what it made.</summary>
        private sealed class Frame
        {
            public nint Commands;
            public ulong Fence, CommandPool, Colour, ColourMemory, Depth, DepthMemory;
            public ulong ColourAddress, DepthAddress;
            public readonly List<string> PipelineOf = [];
            public readonly List<(ulong Handle, Action<ulong> Destroy)> Made = [];

            public void Release(Graphics vk)
            {
                for (int i = Made.Count - 1; i >= 0; i--)
                    Made[i].Destroy(Made[i].Handle);
            }
        }

        /// <summary>A Vulkan client over the C ABI on the graphics queue family, as the samples' Gpu.cs uses it.</summary>
        private sealed class Graphics
        {
            public nint Instance, Device, Queue;
            private readonly Dictionary<string, (ulong Pipeline, ulong Layout, ulong[] Sets)> _pipelines = [];
            private readonly List<nint> _native = [];

            public Graphics()
            {
                var info = new VkInstanceCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO };
                nint instance;
                using (App.Enter(new AmdVulkanTests.TestApp(0)))
                    Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateInstance(&info, null, &instance));
                Instance = instance;
                uint count = 1;
                nint physical;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkEnumeratePhysicalDevices(instance, &count, &physical));
                float priority = 1;
                var queue = new VkDeviceQueueCreateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO, queueFamilyIndex = AmdAdapter.GraphicsFamily, queueCount = 1, pQueuePriorities = &priority,
                };
                var deviceInfo = new VkDeviceCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO, queueCreateInfoCount = 1, pQueueCreateInfos = &queue };
                nint device, handle;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateDevice(physical, &deviceInfo, null, &device));
                VulkanAbi.vkGetDeviceQueue(device, AmdAdapter.GraphicsFamily, 0, &handle);
                Device = device;
                Queue = handle;
            }

            private T* Native<T>(int count = 1) where T : unmanaged
            {
                var p = (T*)NativeMemory.AllocZeroed((nuint)(sizeof(T) * Math.Max(count, 1)));
                _native.Add((nint)p);
                return p;
            }

            public (ulong Buffer, ulong Memory, IntPtr Mapped) Buffer(ulong size, uint usage)
            {
                var info = new VkBufferCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, size = size, usage = usage };
                ulong buffer, memory;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateBuffer(Device, &info, null, &buffer));
                VkMemoryRequirements requirements;
                VulkanAbi.vkGetBufferMemoryRequirements(Device, buffer, &requirements);
                var allocate = new VkMemoryAllocateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, allocationSize = requirements.size, memoryTypeIndex = AmdAdapter.HostCachedType,
                };
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAllocateMemory(Device, &allocate, null, &memory));
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkBindBufferMemory(Device, buffer, memory, 0));
                void* mapped;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkMapMemory(Device, memory, 0, VkConstants.VK_WHOLE_SIZE, 0, &mapped));
                return (buffer, memory, (IntPtr)mapped);
            }

            /// <summary>A 640x400 frame target in device-local memory with a view; its GPU address through the backend's image.</summary>
            public (ulong Image, ulong Memory, ulong View) Target(VkFormat format, VkImageTiling tiling, uint usage, uint aspect)
            {
                var info = new VkImageCreateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO, imageType = VkImageType.VK_IMAGE_TYPE_2D, format = format,
                    extent = new VkExtent3D { width = FrameScenario.Width, height = FrameScenario.Height, depth = 1 }, mipLevels = 1, arrayLayers = 1,
                    samples = VkSampleCountFlagBits.VK_SAMPLE_COUNT_1_BIT, tiling = tiling, usage = usage, initialLayout = VkImageLayout.VK_IMAGE_LAYOUT_UNDEFINED,
                };
                ulong image, memory, view;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateImage(Device, &info, null, &image));
                VkMemoryRequirements requirements;
                VulkanAbi.vkGetImageMemoryRequirements(Device, image, &requirements);
                var allocate = new VkMemoryAllocateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, allocationSize = requirements.size, memoryTypeIndex = AmdAdapter.DeviceLocalType,
                };
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAllocateMemory(Device, &allocate, null, &memory));
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkBindImageMemory(Device, image, memory, 0));
                var viewInfo = new VkImageViewCreateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO, image = image, viewType = VkImageViewType.VK_IMAGE_VIEW_TYPE_2D, format = format,
                    subresourceRange = new VkImageSubresourceRange { aspectMask = aspect, levelCount = 1, layerCount = 1 },
                };
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateImageView(Device, &viewInfo, null, &view));
                return (image, memory, view);
            }

            /// <summary>An image of the size and usage given, bound to device-local memory, with a 2D view.</summary>
            public (ulong Image, ulong Memory, ulong View) Image(VkFormat format, uint width, uint height, VkImageTiling tiling, uint usage)
            {
                var info = new VkImageCreateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO, imageType = VkImageType.VK_IMAGE_TYPE_2D, format = format,
                    extent = new VkExtent3D { width = width, height = height, depth = 1 }, mipLevels = 1, arrayLayers = 1,
                    samples = VkSampleCountFlagBits.VK_SAMPLE_COUNT_1_BIT, tiling = tiling, usage = usage, initialLayout = VkImageLayout.VK_IMAGE_LAYOUT_UNDEFINED,
                };
                ulong image, memory, view;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateImage(Device, &info, null, &image));
                VkMemoryRequirements requirements;
                VulkanAbi.vkGetImageMemoryRequirements(Device, image, &requirements);
                var allocate = new VkMemoryAllocateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, allocationSize = requirements.size, memoryTypeIndex = AmdAdapter.DeviceLocalType,
                };
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAllocateMemory(Device, &allocate, null, &memory));
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkBindImageMemory(Device, image, memory, 0));
                var viewInfo = new VkImageViewCreateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO, image = image, viewType = VkImageViewType.VK_IMAGE_VIEW_TYPE_2D, format = format,
                    subresourceRange = new VkImageSubresourceRange { aspectMask = (uint)VkImageAspectFlagBits.VK_IMAGE_ASPECT_COLOR_BIT, levelCount = 1, layerCount = 1 },
                };
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateImageView(Device, &viewInfo, null, &view));
                return (image, memory, view);
            }

            /// <summary>The textures sample's linear clamp-to-edge sampler (pipelines.txt's linear-clamp).</summary>
            public ulong LinearSampler() => Sampler(s_pipelines.Value["textures/quad"].Description.SetLayouts[0].Bindings.Single(b => b.Binding == 3).ImmutableSamplers[0]);

            public (nint Commands, ulong Fence) Recorder()
            {
                var poolInfo = new VkCommandPoolCreateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO, queueFamilyIndex = AmdAdapter.GraphicsFamily,
                    flags = (uint)VkCommandPoolCreateFlagBits.VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT,
                };
                ulong pool, fence;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateCommandPool(Device, &poolInfo, null, &pool));
                var allocate = new VkCommandBufferAllocateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, commandPool = pool, commandBufferCount = 1 };
                nint commands;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAllocateCommandBuffers(Device, &allocate, &commands));
                var fenceInfo = new VkFenceCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_FENCE_CREATE_INFO };
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateFence(Device, &fenceInfo, null, &fence));
                return (commands, fence);
            }

            /// <summary>The samples' Barriers.ReadBack: the colour target to a copy's source, copied into <paramref name="buffer"/>, made visible to the host.</summary>
            public static void ReadBack(nint commands, ulong image, ulong buffer)
            {
                Barrier(commands, VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT, VkAccessFlagBits2.VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT,
                    VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_COPY_BIT, VkAccessFlagBits2.VK_ACCESS_2_TRANSFER_READ_BIT, image,
                    VkImageLayout.VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, VkImageLayout.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL);
                var region = new VkBufferImageCopy
                {
                    imageSubresource = new VkImageSubresourceLayers { aspectMask = (uint)VkImageAspectFlagBits.VK_IMAGE_ASPECT_COLOR_BIT, layerCount = 1 },
                    imageExtent = new VkExtent3D { width = FrameScenario.Width, height = FrameScenario.Height, depth = 1 },
                };
                VulkanAbi.vkCmdCopyImageToBuffer(commands, image, VkImageLayout.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, buffer, 1, &region);
                var memory = new VkMemoryBarrier2
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_MEMORY_BARRIER_2, srcStageMask = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_COPY_BIT,
                    srcAccessMask = (ulong)VkAccessFlagBits2.VK_ACCESS_2_TRANSFER_WRITE_BIT, dstStageMask = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_HOST_BIT,
                    dstAccessMask = (ulong)VkAccessFlagBits2.VK_ACCESS_2_HOST_READ_BIT,
                };
                var dependency = new VkDependencyInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DEPENDENCY_INFO, memoryBarrierCount = 1, pMemoryBarriers = &memory };
                VulkanAbi.vkCmdPipelineBarrier2(commands, &dependency);
            }

            public static void Barrier(nint commands, VkPipelineStageFlagBits2 sourceStage, VkAccessFlagBits2 sourceAccess, VkPipelineStageFlagBits2 destinationStage,
                VkAccessFlagBits2 destinationAccess, ulong image, VkImageLayout from, VkImageLayout to)
            {
                var barrier = new VkImageMemoryBarrier2
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2, srcStageMask = (ulong)sourceStage, srcAccessMask = (ulong)sourceAccess,
                    dstStageMask = (ulong)destinationStage, dstAccessMask = (ulong)destinationAccess, oldLayout = from, newLayout = to,
                    srcQueueFamilyIndex = VkConstants.VK_QUEUE_FAMILY_IGNORED, dstQueueFamilyIndex = VkConstants.VK_QUEUE_FAMILY_IGNORED, image = image,
                    subresourceRange = new VkImageSubresourceRange { aspectMask = (uint)VkImageAspectFlagBits.VK_IMAGE_ASPECT_COLOR_BIT, levelCount = 1, layerCount = 1 },
                };
                var dependency = new VkDependencyInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DEPENDENCY_INFO, imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
                VulkanAbi.vkCmdPipelineBarrier2(commands, &dependency);
            }

            public static ulong AddressOf(ulong image) => ((AmdImage)VulkanDriver.Current.Find(image)).Address;

            /// <summary>A pipeline of the list made as its line describes it, its sets allocated (unwritten: RADV's frame writes none either).</summary>
            public (ulong Pipeline, ulong Layout, ulong[] Sets) Pipeline(ManifestPipeline p)
            {
                if (_pipelines.TryGetValue(p.Name, out var made))
                    return made;
                PipelineDescription d = p.Description;
                GraphicsStateDescription g = d.Graphics;
                var setLayouts = new ulong[d.SetLayouts.Count];
                for (int s = 0; s < setLayouts.Length; s++)
                {
                    DescriptorSetLayoutDescription set = d.SetLayouts[s];
                    VkDescriptorSetLayoutBinding* bindings = Native<VkDescriptorSetLayoutBinding>(set.Bindings.Count);
                    for (int b = 0; b < set.Bindings.Count; b++)
                    {
                        DescriptorBindingDescription binding = set.Bindings[b];
                        ulong* immutable = null;
                        if (binding.ImmutableSamplers.Count != 0)
                        {
                            immutable = Native<ulong>(binding.ImmutableSamplers.Count);
                            for (int k = 0; k < binding.ImmutableSamplers.Count; k++)
                                immutable[k] = Sampler(binding.ImmutableSamplers[k]);
                        }
                        bindings[b] = new VkDescriptorSetLayoutBinding
                        {
                            binding = binding.Binding, descriptorType = (VkDescriptorType)binding.Type, descriptorCount = binding.Count, stageFlags = binding.Stages,
                            pImmutableSamplers = immutable,
                        };
                    }
                    var info = new VkDescriptorSetLayoutCreateInfo
                    {
                        sType = VkStructureType.VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO, flags = set.Flags, bindingCount = (uint)set.Bindings.Count, pBindings = bindings,
                    };
                    ulong layout;
                    Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateDescriptorSetLayout(Device, &info, null, &layout));
                    setLayouts[s] = layout;
                }
                VkPushConstantRange* ranges = Native<VkPushConstantRange>(d.PushConstantRanges.Count);
                for (int r = 0; r < d.PushConstantRanges.Count; r++)
                    ranges[r] = new VkPushConstantRange { stageFlags = d.PushConstantRanges[r].Stages, offset = d.PushConstantRanges[r].Offset, size = d.PushConstantRanges[r].Size };
                ulong pipelineLayout;
                fixed (ulong* sets = setLayouts)
                {
                    var info = new VkPipelineLayoutCreateInfo
                    {
                        sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO, setLayoutCount = (uint)setLayouts.Length, pSetLayouts = sets,
                        pushConstantRangeCount = (uint)d.PushConstantRanges.Count, pPushConstantRanges = ranges,
                    };
                    Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreatePipelineLayout(Device, &info, null, &pipelineLayout));
                }

                VkPipelineShaderStageCreateInfo* stages = Native<VkPipelineShaderStageCreateInfo>(d.Stages.Count);
                byte* main = Native<byte>(5);
                "main\0"u8.CopyTo(new Span<byte>(main, 5));
                for (int s = 0; s < d.Stages.Count; s++)
                {
                    uint[] spirv = p.Spirv[d.Stages[s].Stage];
                    ulong module;
                    fixed (uint* code = spirv)
                    {
                        var info = new VkShaderModuleCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO, codeSize = (nuint)(spirv.Length * 4), pCode = code };
                        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateShaderModule(Device, &info, null, &module));
                    }
                    stages[s] = new VkPipelineShaderStageCreateInfo
                    {
                        sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, stage = (VkShaderStageFlagBits)d.Stages[s].Stage, module = module, pName = main,
                    };
                }
                VkVertexInputBindingDescription* vb = Native<VkVertexInputBindingDescription>(g.VertexBindings.Count);
                for (int i = 0; i < g.VertexBindings.Count; i++)
                    vb[i] = new VkVertexInputBindingDescription { binding = g.VertexBindings[i].Binding, stride = g.VertexBindings[i].Stride, inputRate = (VkVertexInputRate)g.VertexBindings[i].InputRate };
                VkVertexInputAttributeDescription* va = Native<VkVertexInputAttributeDescription>(g.VertexAttributes.Count);
                for (int i = 0; i < g.VertexAttributes.Count; i++)
                {
                    VertexAttributeDescription a = g.VertexAttributes[i];
                    va[i] = new VkVertexInputAttributeDescription { location = a.Location, binding = a.Binding, format = (VkFormat)a.Format, offset = a.Offset };
                }
                VkPipelineVertexInputStateCreateInfo* vertexInput = Native<VkPipelineVertexInputStateCreateInfo>();
                *vertexInput = new VkPipelineVertexInputStateCreateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO, vertexBindingDescriptionCount = (uint)g.VertexBindings.Count,
                    pVertexBindingDescriptions = vb, vertexAttributeDescriptionCount = (uint)g.VertexAttributes.Count, pVertexAttributeDescriptions = va,
                };
                VkPipelineInputAssemblyStateCreateInfo* assembly = Native<VkPipelineInputAssemblyStateCreateInfo>();
                *assembly = new VkPipelineInputAssemblyStateCreateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO, topology = (VkPrimitiveTopology)g.Topology,
                };
                VkPipelineViewportStateCreateInfo* viewport = Native<VkPipelineViewportStateCreateInfo>();
                *viewport = new VkPipelineViewportStateCreateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO, viewportCount = g.ViewportCount, scissorCount = g.ScissorCount,
                };
                VkPipelineRasterizationStateCreateInfo* raster = Native<VkPipelineRasterizationStateCreateInfo>();
                *raster = new VkPipelineRasterizationStateCreateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO, polygonMode = (VkPolygonMode)g.PolygonMode, cullMode = g.CullMode,
                    frontFace = (VkFrontFace)g.FrontFace, lineWidth = g.LineWidth,
                };
                VkPipelineMultisampleStateCreateInfo* multisample = Native<VkPipelineMultisampleStateCreateInfo>();
                *multisample = new VkPipelineMultisampleStateCreateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO, rasterizationSamples = (VkSampleCountFlagBits)g.Samples,
                };
                VkPipelineDepthStencilStateCreateInfo* depth = null;
                if (g.DepthStencil != null)
                {
                    depth = Native<VkPipelineDepthStencilStateCreateInfo>();
                    *depth = new VkPipelineDepthStencilStateCreateInfo
                    {
                        sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_DEPTH_STENCIL_STATE_CREATE_INFO, depthTestEnable = g.DepthStencil.DepthTest ? 1u : 0,
                        depthWriteEnable = g.DepthStencil.DepthWrite ? 1u : 0, depthCompareOp = (VkCompareOp)g.DepthStencil.DepthCompareOp, maxDepthBounds = g.DepthStencil.MaxDepthBounds,
                    };
                }
                VkPipelineColorBlendAttachmentState* attachments = Native<VkPipelineColorBlendAttachmentState>(g.Attachments.Count);
                for (int i = 0; i < g.Attachments.Count; i++)
                {
                    BlendAttachmentDescription a = g.Attachments[i];
                    attachments[i] = new VkPipelineColorBlendAttachmentState
                    {
                        blendEnable = a.BlendEnable ? 1u : 0, srcColorBlendFactor = (VkBlendFactor)a.SrcColorFactor, dstColorBlendFactor = (VkBlendFactor)a.DstColorFactor,
                        colorBlendOp = (VkBlendOp)a.ColorOp, srcAlphaBlendFactor = (VkBlendFactor)a.SrcAlphaFactor, dstAlphaBlendFactor = (VkBlendFactor)a.DstAlphaFactor,
                        alphaBlendOp = (VkBlendOp)a.AlphaOp, colorWriteMask = a.WriteMask,
                    };
                }
                VkPipelineColorBlendStateCreateInfo* blend = Native<VkPipelineColorBlendStateCreateInfo>();
                *blend = new VkPipelineColorBlendStateCreateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO, attachmentCount = (uint)g.Attachments.Count, pAttachments = attachments,
                };
                VkDynamicState* states = Native<VkDynamicState>(g.DynamicStates.Count);
                for (int i = 0; i < g.DynamicStates.Count; i++)
                    states[i] = (VkDynamicState)g.DynamicStates[i];
                VkPipelineDynamicStateCreateInfo* dynamic = Native<VkPipelineDynamicStateCreateInfo>();
                *dynamic = new VkPipelineDynamicStateCreateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_DYNAMIC_STATE_CREATE_INFO, dynamicStateCount = (uint)g.DynamicStates.Count, pDynamicStates = states,
                };
                VkFormat* colours = Native<VkFormat>(g.ColorFormats.Count);
                for (int i = 0; i < g.ColorFormats.Count; i++)
                    colours[i] = (VkFormat)g.ColorFormats[i];
                VkPipelineRenderingCreateInfo* rendering = Native<VkPipelineRenderingCreateInfo>();
                *rendering = new VkPipelineRenderingCreateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_RENDERING_CREATE_INFO, colorAttachmentCount = (uint)g.ColorFormats.Count, pColorAttachmentFormats = colours,
                    depthAttachmentFormat = (VkFormat)g.DepthFormat,
                };
                var pipelineInfo = new VkGraphicsPipelineCreateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO, pNext = rendering, stageCount = (uint)d.Stages.Count, pStages = stages,
                    pVertexInputState = vertexInput, pInputAssemblyState = assembly, pViewportState = viewport, pRasterizationState = raster,
                    pMultisampleState = multisample, pDepthStencilState = depth, pColorBlendState = blend, pDynamicState = dynamic, layout = pipelineLayout,
                    basePipelineIndex = -1,
                };
                ulong pipeline;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateGraphicsPipelines(Device, 0, 1, &pipelineInfo, null, &pipeline));
                for (int s = 0; s < d.Stages.Count; s++)
                    VulkanAbi.vkDestroyShaderModule(Device, stages[s].module, null);

                var allocated = new ulong[setLayouts.Length];
                if (setLayouts.Length != 0)
                {
                    VkDescriptorPoolSize* sizes = Native<VkDescriptorPoolSize>(4);
                    uint[] types = [0, 1, 2, 3, 7];
                    int n = 0;
                    foreach (var group in d.SetLayouts.SelectMany(s => s.Bindings).GroupBy(b => b.Type))
                        sizes[n++] = new VkDescriptorPoolSize { type = (VkDescriptorType)group.Key, descriptorCount = (uint)group.Sum(b => b.Count) };
                    var poolInfo = new VkDescriptorPoolCreateInfo
                    {
                        sType = VkStructureType.VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO, maxSets = (uint)setLayouts.Length, poolSizeCount = (uint)n, pPoolSizes = sizes,
                    };
                    ulong pool;
                    Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateDescriptorPool(Device, &poolInfo, null, &pool));
                    fixed (ulong* layouts = setLayouts)
                    fixed (ulong* output = allocated)
                    {
                        var allocate = new VkDescriptorSetAllocateInfo
                        {
                            sType = VkStructureType.VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO, descriptorPool = pool, descriptorSetCount = (uint)setLayouts.Length, pSetLayouts = layouts,
                        };
                        Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAllocateDescriptorSets(Device, &allocate, output));
                    }
                }
                return _pipelines[p.Name] = (pipeline, pipelineLayout, allocated);
            }

            public ulong Sampler(SamplerDescription s)
            {
                var info = new VkSamplerCreateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO, flags = s.Flags, magFilter = (VkFilter)s.MagFilter, minFilter = (VkFilter)s.MinFilter,
                    mipmapMode = (VkSamplerMipmapMode)s.MipmapMode, addressModeU = (VkSamplerAddressMode)s.AddressModeU, addressModeV = (VkSamplerAddressMode)s.AddressModeV,
                    addressModeW = (VkSamplerAddressMode)s.AddressModeW, mipLodBias = s.MipLodBias, anisotropyEnable = s.AnisotropyEnable ? 1u : 0, maxAnisotropy = s.MaxAnisotropy,
                    compareEnable = s.CompareEnable ? 1u : 0, compareOp = (VkCompareOp)s.CompareOp, minLod = s.MinLod, maxLod = s.MaxLod, borderColor = (VkBorderColor)s.BorderColor,
                    unnormalizedCoordinates = s.UnnormalizedCoordinates ? 1u : 0,
                };
                ulong sampler;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateSampler(Device, &info, null, &sampler));
                return sampler;
            }

            /// <summary>
            /// <paramref name="frame"/> as amd-shaders' <c>RadvSession.Frame</c> records it for RADV, call for call: the targets moved
            /// to their layouts, rendering loaded (or, with <paramref name="clear"/>, cleared), viewport and scissor whole, each
            /// draw's pipeline, sets, marker push constants, vertex buffers and a 16-bit index buffer.
            /// </summary>
            public Frame Record(FrameScenario frame, Dictionary<string, ManifestPipeline> pipelines, bool clear)
            {
                var f = new Frame();
                var poolInfo = new VkCommandPoolCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO, queueFamilyIndex = AmdAdapter.GraphicsFamily };
                ulong pool;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateCommandPool(Device, &poolInfo, null, &pool));
                f.CommandPool = pool;
                f.Made.Add((pool, h => VulkanAbi.vkDestroyCommandPool(Device, h, null)));
                var allocate = new VkCommandBufferAllocateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, commandPool = pool, commandBufferCount = 1 };
                nint commands;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAllocateCommandBuffers(Device, &allocate, &commands));
                f.Commands = commands;
                var fenceInfo = new VkFenceCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_FENCE_CREATE_INFO };
                ulong fence;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateFence(Device, &fenceInfo, null, &fence));
                f.Fence = fence;
                f.Made.Add((fence, h => VulkanAbi.vkDestroyFence(Device, h, null)));
                var begin = new VkCommandBufferBeginInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO };
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkBeginCommandBuffer(commands, &begin));

                (ulong colour, ulong colourMemory, ulong colourView) = Target(VkFormat.VK_FORMAT_B8G8R8A8_UNORM, VkImageTiling.VK_IMAGE_TILING_LINEAR,
                    (uint)(VkImageUsageFlagBits.VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VkImageUsageFlagBits.VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VkImageUsageFlagBits.VK_IMAGE_USAGE_TRANSFER_DST_BIT),
                    (uint)VkImageAspectFlagBits.VK_IMAGE_ASPECT_COLOR_BIT);
                f.Colour = colour;
                f.ColourMemory = colourMemory;
                f.ColourAddress = AddressOf(colour);
                f.Made.Add((colourMemory, h => VulkanAbi.vkFreeMemory(Device, h, null)));
                f.Made.Add((colour, h => VulkanAbi.vkDestroyImage(Device, h, null)));
                f.Made.Add((colourView, h => VulkanAbi.vkDestroyImageView(Device, h, null)));
                Layout(commands, colour, VkImageLayout.VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, (uint)VkImageAspectFlagBits.VK_IMAGE_ASPECT_COLOR_BIT);
                ulong depthView = 0;
                if (frame.Depth)
                {
                    (ulong depth, ulong depthMemory, ulong view) = Target(VkFormat.VK_FORMAT_D32_SFLOAT, VkImageTiling.VK_IMAGE_TILING_OPTIMAL,
                        (uint)VkImageUsageFlagBits.VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT, (uint)VkImageAspectFlagBits.VK_IMAGE_ASPECT_DEPTH_BIT);
                    f.Depth = depth;
                    f.DepthMemory = depthMemory;
                    f.DepthAddress = AddressOf(depth);
                    depthView = view;
                    f.Made.Add((depthMemory, h => VulkanAbi.vkFreeMemory(Device, h, null)));
                    f.Made.Add((depth, h => VulkanAbi.vkDestroyImage(Device, h, null)));
                    f.Made.Add((view, h => VulkanAbi.vkDestroyImageView(Device, h, null)));
                    Layout(commands, depth, VkImageLayout.VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL, (uint)VkImageAspectFlagBits.VK_IMAGE_ASPECT_DEPTH_BIT);
                }
                VkAttachmentLoadOp load = clear ? VkAttachmentLoadOp.VK_ATTACHMENT_LOAD_OP_CLEAR : VkAttachmentLoadOp.VK_ATTACHMENT_LOAD_OP_LOAD;
                var colourAttachment = new VkRenderingAttachmentInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO, imageView = colourView, imageLayout = VkImageLayout.VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                    loadOp = load, storeOp = VkAttachmentStoreOp.VK_ATTACHMENT_STORE_OP_STORE,
                };
                colourAttachment.clearValue.color.float32[0] = 0x0D / 255f;
                colourAttachment.clearValue.color.float32[1] = 0x0D / 255f;
                colourAttachment.clearValue.color.float32[2] = 0x1A / 255f;
                colourAttachment.clearValue.color.float32[3] = 1;
                var depthAttachment = new VkRenderingAttachmentInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO, imageView = depthView, imageLayout = VkImageLayout.VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL,
                    loadOp = load, storeOp = VkAttachmentStoreOp.VK_ATTACHMENT_STORE_OP_STORE,
                };
                depthAttachment.clearValue.depthStencil.depth = 1;
                var rendering = new VkRenderingInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_RENDERING_INFO,
                    renderArea = new VkRect2D { extent = new VkExtent2D { width = FrameScenario.Width, height = FrameScenario.Height } },
                    layerCount = 1, colorAttachmentCount = 1, pColorAttachments = &colourAttachment, pDepthAttachment = frame.Depth ? &depthAttachment : null,
                };
                VulkanAbi.vkCmdBeginRendering(commands, &rendering);
                var viewportValue = new VkViewport { width = FrameScenario.Width, height = FrameScenario.Height, maxDepth = 1 };
                VulkanAbi.vkCmdSetViewport(commands, 0, 1, &viewportValue);
                var scissor = new VkRect2D { extent = new VkExtent2D { width = FrameScenario.Width, height = FrameScenario.Height } };
                VulkanAbi.vkCmdSetScissor(commands, 0, 1, &scissor);
                uint* values = stackalloc uint[64];
                foreach (FrameDraw draw in frame.Draws)
                {
                    ManifestPipeline p = pipelines[draw.Pipeline];
                    f.PipelineOf.Add(draw.Pipeline);
                    (ulong pipeline, ulong layout, ulong[] sets) = Pipeline(p);
                    VulkanAbi.vkCmdBindPipeline(commands, VkPipelineBindPoint.VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline);
                    if (sets.Length != 0)
                    {
                        fixed (ulong* list = sets)
                            VulkanAbi.vkCmdBindDescriptorSets(commands, VkPipelineBindPoint.VK_PIPELINE_BIND_POINT_GRAPHICS, layout, 0, (uint)sets.Length, list, 0, null);
                    }
                    foreach (PushConstantRangeDescription range in p.Description.PushConstantRanges)
                    {
                        for (uint i = 0; i < (range.Size + 3) / 4; i++)
                            values[i] = RadvSession.PushMarker + range.Offset / 4 + i;
                        VulkanAbi.vkCmdPushConstants(commands, layout, range.Stages, range.Offset, range.Size, values);
                    }
                    foreach (VertexBindingDescription binding in p.Description.Graphics.VertexBindings)
                    {
                        var vertices = Buffer(4096, (uint)VkBufferUsageFlagBits.VK_BUFFER_USAGE_VERTEX_BUFFER_BIT);
                        f.Made.Add((vertices.Memory, h => VulkanAbi.vkFreeMemory(Device, h, null)));
                        f.Made.Add((vertices.Buffer, h => VulkanAbi.vkDestroyBuffer(Device, h, null)));
                        ulong offset = 0, handle = vertices.Buffer;
                        VulkanAbi.vkCmdBindVertexBuffers(commands, binding.Binding, 1, &handle, &offset);
                    }
                    if (draw.Indexed)
                    {
                        var indices = Buffer(4096, (uint)VkBufferUsageFlagBits.VK_BUFFER_USAGE_INDEX_BUFFER_BIT);
                        f.Made.Add((indices.Memory, h => VulkanAbi.vkFreeMemory(Device, h, null)));
                        f.Made.Add((indices.Buffer, h => VulkanAbi.vkDestroyBuffer(Device, h, null)));
                        VulkanAbi.vkCmdBindIndexBuffer(commands, indices.Buffer, 0, VkIndexType.VK_INDEX_TYPE_UINT16);
                        VulkanAbi.vkCmdDrawIndexed(commands, draw.Count, draw.Instances, 0, 0, 0);
                    }
                    else
                        VulkanAbi.vkCmdDraw(commands, draw.Count, draw.Instances, 0, 0);
                }
                VulkanAbi.vkCmdEndRendering(commands);
                return f;
            }

            /// <summary>RadvSession's barrier: from no layout to <paramref name="layout"/>, for all graphics' memory writes.</summary>
            public static void Layout(nint commands, ulong image, VkImageLayout layout, uint aspect)
            {
                var barrier = new VkImageMemoryBarrier2
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2,
                    dstStageMask = (ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_ALL_GRAPHICS_BIT, dstAccessMask = (ulong)VkAccessFlagBits2.VK_ACCESS_2_MEMORY_WRITE_BIT,
                    oldLayout = VkImageLayout.VK_IMAGE_LAYOUT_UNDEFINED, newLayout = layout, srcQueueFamilyIndex = VkConstants.VK_QUEUE_FAMILY_IGNORED,
                    dstQueueFamilyIndex = VkConstants.VK_QUEUE_FAMILY_IGNORED, image = image,
                    subresourceRange = new VkImageSubresourceRange { aspectMask = aspect, levelCount = 1, layerCount = 1 },
                };
                var dependency = new VkDependencyInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DEPENDENCY_INFO, imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
                VulkanAbi.vkCmdPipelineBarrier2(commands, &dependency);
            }

            public VkResult SubmitAndWait(nint commands, ulong fence)
            {
                AmdVulkanTests.Client.Ok(VulkanAbi.vkEndCommandBuffer(commands));
                var submit = new VkSubmitInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_SUBMIT_INFO, commandBufferCount = 1, pCommandBuffers = (ulong*)&commands };
                VkResult submitted = VulkanAbi.vkQueueSubmit(Queue, 1, &submit, fence);
                if (submitted != VkResult.VK_SUCCESS)
                    return submitted;
                VkResult waited = VulkanAbi.vkWaitForFences(Device, 1, &fence, 1, ulong.MaxValue);
                if (waited == VkResult.VK_SUCCESS)
                    VulkanAbi.vkResetFences(Device, 1, &fence);
                return waited;
            }

            public void Destroy()
            {
                VulkanAbi.vkDestroyDevice(Device, null);
                VulkanAbi.vkDestroyInstance(Instance, null);
                foreach (nint p in _native)
                    NativeMemory.Free((void*)p);
                _native.Clear();
            }
        }
    }
}
