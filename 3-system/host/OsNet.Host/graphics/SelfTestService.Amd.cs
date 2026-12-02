using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using OsNet.Drivers.Amd.Discovery;
using OsNet.Drivers.Amd.Packets;
using OsNet.Drivers.Amd.Queues;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Amd.Shaders;

namespace OsNet.Host
{
    internal sealed partial class SelfTestService
    {
        /// <summary>
        /// The AMD driver's generated definitions (GPU-Device-Plan.md R5) under the kernel's JIT, which no QEMU machine
        /// otherwise reaches (there is no AMD GPU): a block's layout chosen by version and resolved against its bases, a
        /// family, a packet field and a queue descriptor's size. The values are the unit tests' (AmdDefinitionTests).
        /// </summary>
        private static Task<bool> AmdDefinitions()
        {
            IpBlock gc = new(0, HardwareId.Gc, 0, new IpVersion(11, 0, 4), 0, [0x1260, 0xA000]);
            IpBlock dcn = new(0, HardwareId.Dmu, 0, new IpVersion(3, 1, 4), 0, [0x12, 0xC0, 0x34C0]);
            GcRegisters g = GcRegisters.For(gc);
            DcnRegisters d = DcnRegisters.For(dcn);
            return Task.FromResult(
                g.RLC_RLCS_BOOTLOAD_STATUS.Address == 0xA000 + 0x4e7e
                && g.SDMA_F32_CNTL(1).Address == 0xA000 + 0x58ba
                && d.OTG_OTG_CONTROL(1).Address == 0x34C0 + 0x1bc1
                && !d.DOMAIN_PG_STATUS(4).IsPresent
                && GcRegisters.For(gc with { Version = new IpVersion(11, 0, 0) }) == null
                && Field.Get(0x80000000, GcRegisters.RLC_RLCS_BOOTLOAD_STATUS__BOOTLOAD_COMPLETE_MASK, GcRegisters.RLC_RLCS_BOOTLOAD_STATUS__BOOTLOAD_COMPLETE__SHIFT) == 1
                && Pm4.Mec.RELEASE_MEM.data_sel_Shift == 29
                && Unsafe.SizeOf<V11ComputeMqd>() == V11ComputeMqd.Dwords * 4);
        }

        /// <summary>
        /// The AMD backend's pipeline bundle where the image carries it (GPU-Device-Plan.md R8), read under the kernel's
        /// JIT: every pipeline's description hashes to its key (the reader checks), each is found by its key, and
        /// vector_add's shader is what the unit tests decode (AmdPipelineBundleTests).
        /// </summary>
        private static Task<bool> AmdPipelines()
        {
            PipelineBundle bundle = PipelineBundle.Read(File.ReadAllBytes(PipelineBundle.SystemPath("gfx1103")));
            AmdPipeline vectorAdd = bundle.Pipelines.Single(p => p.Name == "vkcompute/vector_add");
            AmdShader shader = vectorAdd.Shaders.Single();
            return Task.FromResult(
                bundle.Target == "gfx1103"
                && bundle.Pipelines.Count == 21
                && bundle.Pipelines.All(p => bundle.Find(p.Key) == p)
                && shader.HardwareStage == HardwareStage.Compute
                && shader.WaveSize == 64
                && shader.ExecutableBytes == 88
                && vectorAdd.DescribedAs().PushConstantRanges.Single().Size == 4);
        }
    }
}
