using System;
using System.Collections.Generic;
using OsNet.Drivers.Amd.Gfx;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Packets;
using OsNet.Drivers.Amd.Shaders;
using OsNet.Vulkan.Backend;

namespace OsNet.Vulkan.Amd
{
    internal sealed unsafe partial class AmdDevice
    {
        /// <summary>
        /// A compute pipeline from the bundle (route B, OS-Plan.md D71): the create-info described as
        /// GPU-Pipeline-Format.md §3 says, looked up by its key; its code uploaded to the pinned block, 256-byte aligned; its
        /// registers written once into SET_SH_REG packets with the code's address. A key the bundle does not hold fails
        /// with the key and Tech-Debt S105, never with another pipeline's code.
        /// </summary>
        public IGpuObject CreateComputePipeline(VkComputePipelineCreateInfo* info, ulong handle)
        {
            ThrowIfLost();
            var layout = Find<AmdPipelineLayout>(info->layout);
            PipelineDescription description = Describe(info, layout);
            PipelineKey key = description.Key;
            AmdPipeline record = Backend.Bundle.Find(key)
                ?? throw Refused(
                    $"amd: no compute pipeline {key} in {PipelineBundle.SystemPath(Backend.Bundle.Target)} (Tech-Debt S105: route B runs only the pipelines " +
                    "compiled at build time; add this one to pipelines.txt and run dotnet build -t:AmdPipelines)");
            if (record.Kind != PipelineKind.Compute || record.Shaders.Count != 1 || record.WorkOpcode != Pm4.Opcode.DISPATCH_DIRECT)
                throw new VulkanException(VkResult.VK_ERROR_INITIALIZATION_FAILED, $"amd: {record.Name} is not one compute shader dispatched directly");
            AmdShader shader = record.Shaders[0];
            if (shader.EntryOffset != 0 || shader.ScratchBytesPerWave != 0)
                throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, $"amd: {record.Name}: an entry offset or scratch (GPU-Pipeline-Format.md §6)");
            int userSgprs = 0;
            foreach (UserDataSlot slot in shader.UserData)
            {
                if (slot.Kind is not (UserDataKind.DescriptorSet or UserDataKind.PushConstants or UserDataKind.GridSize))
                    throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, $"amd: {record.Name}: user data {slot.Kind} in a compute pipeline");
                userSgprs = Math.Max(userSgprs, slot.FirstSgpr + slot.Count);
            }

            GpuMemory code = AllocateSystem((ulong)shader.Code.Length, $"vulkan pipeline 0x{handle:x}'s code ({record.Name})");
            try
            {
                shader.Code.CopyTo(code.Span(0, shader.Code.Length));
                return new AmdComputePipeline(handle, record, code, Registers(record, code.GpuAddress)) { UserSgprs = userSgprs };
            }
            catch
            {
                Release(code);
                throw;
            }
        }

        /// <summary>
        /// A refusal route B makes (Tech-Debt S105), logged too: the front end returns only the result to the app, and the
        /// key is what someone needs to add the pipeline.
        /// </summary>
        private VulkanException Refused(string message)
        {
            Backend.Options.Log?.Invoke(message);
            return new VulkanException(VkResult.VK_ERROR_INITIALIZATION_FAILED, message);
        }

        private PipelineDescription Describe(VkComputePipelineCreateInfo* info, AmdPipelineLayout layout)
        {
            var sets = new DescriptorSetLayoutDescription[layout.Sets.Length];
            for (int i = 0; i < sets.Length; i++)
                sets[i] = layout.Sets[i].Description;
            return new PipelineDescription
            {
                Kind = PipelineKind.Compute,
                Stages = [Stage(&info->stage)],
                SetLayouts = sets,
                PushConstantRanges = layout.Push,
            };
        }

        /// <summary>A stage as the key names it: the module's SPIR-V hash and size, the entry point, the specialization constants.</summary>
        private ShaderStageDescription Stage(VkPipelineShaderStageCreateInfo* stage)
        {
            var module = Find<AmdShaderModule>(stage->module);
            var specialization = new List<SpecializationConstant>();
            VkSpecializationInfo* spec = stage->pSpecializationInfo;
            if (spec != null)
            {
                for (uint i = 0; i < spec->mapEntryCount; i++)
                {
                    VkSpecializationMapEntry* entry = &spec->pMapEntries[i];
                    specialization.Add(new SpecializationConstant(entry->constantID,
                        new ReadOnlySpan<byte>((byte*)spec->pData + entry->offset, (int)entry->size).ToArray()));
                }
            }
            return new ShaderStageDescription
            {
                Stage = (uint)stage->stage,
                SpirvSha256 = module.Sha256,
                SpirvWords = module.Words,
                EntryPoint = AmdBackend.Utf8(stage->pName),
                Specialization = specialization,
            };
        }

        /// <summary>The pipeline's registers as SET_SH_REG packets: static values, and the code's address in PGM_LO/HI.</summary>
        private static uint[] Registers(AmdPipeline record, ulong codeAddress)
        {
            Span<uint> scratch = stackalloc uint[3 * record.Registers.Count];
            var w = new Pm4Writer(scratch);
            foreach (RegisterEntry r in record.Registers)
            {
                if (r.Space != RegisterSpace.Sh)
                    throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, $"amd: {record.Name} writes a {r.Space} register in a compute pipeline");
                uint value = r.Use switch
                {
                    RegisterUse.Static => r.Value,
                    RegisterUse.CodeAddressLo => (uint)(codeAddress >> 8),
                    RegisterUse.CodeAddressHi => (uint)(codeAddress >> 40) & 0xFF,
                    _ => throw new VulkanException(VkResult.VK_ERROR_FEATURE_NOT_PRESENT, $"amd: {record.Name}'s register at SH+0x{r.Offset:x} is set at run time"),
                };
                if (!w.SetShRegister(r.Offset, value))
                    throw new InvalidOperationException("amd: a pipeline's registers did not fit");
            }
            return scratch[..w.Position].ToArray();
        }
    }
}
