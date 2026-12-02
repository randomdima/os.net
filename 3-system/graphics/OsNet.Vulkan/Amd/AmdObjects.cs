using System;
using System.Collections.Generic;
using OsNet.Drivers.Amd.Gfx;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Shaders;
using OsNet.Drivers.Hardware;
using OsNet.Vulkan.Backend;

namespace OsNet.Vulkan.Amd
{
    internal abstract class AmdObject(ulong handle) : IGpuObject
    {
        public ulong Handle => handle;
    }

    /// <summary>Device memory: a block of the carve-out (type 0) or of the driver's pinned block (type 1).</summary>
    internal sealed unsafe class AmdMemory(ulong handle, GpuMemory block, ulong size) : AmdObject(handle), IGpuMemory
    {
        public GpuMemory Block => block;
        public ulong Size => size;

        /// <summary>
        /// The GPU address the display pipe flips to (GPU-Device-Plan.md R11): carve-out memory only, which the pipe reaches
        /// through DCHUBBUB's system aperture; the pinned block's would need the display's own page tables (S/G display,
        /// <c>AmdDisplay</c>'s remarks), so 0.
        /// </summary>
        public ulong ScanoutResource => block.Kind == GpuMemoryKind.CarveOut ? block.GpuAddress : 0;

        public byte* Map() => block.At(0, block.Length);
    }

    internal sealed class AmdBuffer(ulong handle, ulong size) : AmdObject(handle)
    {
        public ulong Size => size;
        public AmdMemory Memory { get; set; }
        public ulong Offset { get; set; }

        /// <summary>The buffer's first byte in VMID 0.</summary>
        public ulong Address => Memory?.Block.GpuAddress + Offset ?? throw new VulkanException(VkResult.VK_ERROR_UNKNOWN, "amd: a buffer without memory");
    }

    /// <summary>A SPIR-V module, as a pipeline's key names it: its words' SHA-256 and count (GPU-Pipeline-Format.md §3).</summary>
    internal sealed class AmdShaderModule(ulong handle, byte[] sha256, uint words) : AmdObject(handle)
    {
        public byte[] Sha256 => sha256;
        public uint Words => words;
    }

    /// <summary>A set layout: its description (for keys) and RADV's memory layout for it, from a pipeline of the bundle that uses it.</summary>
    internal sealed class AmdSetLayout(ulong handle, DescriptorSetLayoutDescription description, DescriptorSetLayout layout) : AmdObject(handle)
    {
        public DescriptorSetLayoutDescription Description => description;
        public DescriptorSetLayout Layout => layout;

        public DescriptorBindingLayout Binding(uint binding)
        {
            foreach (DescriptorBindingLayout b in layout.Bindings)
            {
                if (b.Binding == binding)
                    return b;
            }
            throw new VulkanException(VkResult.VK_ERROR_UNKNOWN, $"amd: binding {binding} is not in the set layout");
        }
    }

    internal sealed class AmdPipelineLayout(ulong handle, AmdSetLayout[] sets, PushConstantRangeDescription[] push) : AmdObject(handle)
    {
        public AmdSetLayout[] Sets => sets;
        public PushConstantRangeDescription[] Push => push;
    }

    /// <summary>
    /// A compute pipeline from the bundle: its code uploaded to the pinned block, the PM4 that sets its registers (with
    /// the code's address), and what its user SGPRs take.
    /// </summary>
    internal sealed class AmdComputePipeline(ulong handle, AmdPipeline record, GpuMemory code, uint[] registers) : AmdObject(handle)
    {
        public AmdPipeline Record => record;
        public GpuMemory Code => code;

        /// <summary>SET_SH_REG packets for every register the bundle lists, written when the pipeline is bound.</summary>
        public uint[] Registers => registers;

        public AmdShader Shader => record.Shaders[0];

        /// <summary>User SGPRs the shader takes: RSRC2's USER_SGPR, the highest slot's end.</summary>
        public int UserSgprs { get; init; }
    }

    /// <summary>A descriptor pool: one block of the pinned block (so its sets are in the 32-bit window), sub-allocated.</summary>
    internal sealed class AmdDescriptorPool(ulong handle, GpuMemory block, bool freeIndividually) : AmdObject(handle)
    {
        /// <summary>A set's alignment in the pool (RADV aligns sets to 32 bytes; 64 keeps every set in its own cache lines).</summary>
        public const ulong SetAlignment = 64;

        public GpuMemory Block => block;
        public bool FreeIndividually => freeIndividually;
        public RangeAllocator Ranges { get; set; } = new RangeAllocator(block.Length, SetAlignment);
        public List<AmdDescriptorSet> Sets { get; } = [];
    }

    internal sealed unsafe class AmdDescriptorSet(ulong handle, AmdDescriptorPool pool, AmdSetLayout layout, ulong offset, ulong bytes) : AmdObject(handle)
    {
        public AmdDescriptorPool Pool => pool;
        public AmdSetLayout Layout => layout;
        public ulong Offset => offset;
        public ulong Bytes => bytes;

        /// <summary>The user SGPR value a shader makes the set's address from (with <see cref="SystemMemoryHeap.Address32High"/>).</summary>
        public uint Address32 => pool.Block.Address32 + (uint)offset;

        public uint* At(ulong byteOffset) => (uint*)pool.Block.At(offset + byteOffset, 4);
    }

    /// <summary>A binary semaphore: the submission that last signalled it, which a submission on the other ring waits for.</summary>
    internal sealed class AmdSemaphore(ulong handle) : AmdObject(handle)
    {
        public FenceTimeline Timeline { get; private set; }
        public uint Sequence { get; private set; }
        public long Submitted { get; private set; }
        public bool Graphics { get; private set; }

        internal void Signalled(FenceTimeline timeline, uint sequence, long submitted, bool graphics)
        {
            Timeline = timeline;
            Sequence = sequence;
            Submitted = submitted;
            Graphics = graphics;
        }
    }

    /// <summary>Timestamps, 64 bits each, in host-cached memory; all ones until written (RADV's <c>TIMESTAMP_NOT_READY</c>).</summary>
    internal sealed class AmdQueryPool(ulong handle, GpuMemory block, uint count) : AmdObject(handle)
    {
        public const ulong NotReady = ulong.MaxValue;

        public GpuMemory Block => block;
        public uint Count => count;
    }
}
