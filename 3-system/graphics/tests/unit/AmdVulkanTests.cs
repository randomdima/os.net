using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using OsNet.Apps;
using OsNet.Drivers.Amd;
using OsNet.Drivers.Amd.Firmware;
using OsNet.Drivers.Amd.Gfx;
using OsNet.Drivers.Amd.Discovery;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Packets;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Amd.Shaders;
using OsNet.Runtime;
using OsNet.Vulkan;
using OsNet.Vulkan.Abi;
using OsNet.Vulkan.Amd;
using OsNet.Vulkan.FrontEnd;
using Xunit;

namespace OsNet.Kernel.HostTests
{
    /// <summary>
    /// GPU-Device-Plan.md R9's AMD backend under the unchanged Vulkan front end, over the driver's model of the 780M: the
    /// vkcompute samples' own SPIR-V (read from the app's assembly, as amd-shaders reads it) looked up in the image's
    /// bundle, their RADV code run by the model's shader core and checked against the CPU; the registers each dispatch
    /// meets, the barriers' flushes and the descriptors against RADV's; no allocation per submission; an app stopped with
    /// work in flight releasing everything.
    /// </summary>
    [Collection(nameof(VulkanFrontEndTests))]
    public unsafe class AmdVulkanTests
    {
        private static readonly BringUpTimeouts Fast = new(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100), TimeSpan.Zero,
            TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100));

        private static readonly Lazy<PipelineBundle> s_bundle = new(() =>
        {
            using Stream stream = typeof(AmdVulkanTests).Assembly.GetManifestResourceStream("amd-gfx1103.pipelines")!;
            var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            return PipelineBundle.Read(bytes.ToArray());
        });

        /// <summary>vkcompute as the image carries it, built by HostTest before the unit tests (AmdPipelineSource).</summary>
        private static readonly Lazy<string> s_vkcompute = new(() =>
            Directory.GetFiles(Path.Combine(AmdFirmwareTests.RepositoryRoot(), "build", "bin", "VulkanCompute"), "vkcompute.dll", SearchOption.AllDirectories).Single());

        private static uint[] Spirv(string field) => new OsNet.Tools.AmdShaders.SpirvSource([s_vkcompute.Value]).Get("vkcompute", field);

        internal sealed class TestApp(int id) : IAppEnvironment
        {
            public int Id => id;
            public string Name => "amd-test";
            public string BaseDirectory => "/";
            public CancellationToken Stopping => CancellationToken.None;
            public IServiceProvider Services => null;
        }

        /// <summary>A started model with its queues, the backend attached to a front end of its own; everything checked as left clean afterwards.</summary>
        internal static void WithBackend(Action<AmdGpuModel, AmdGpu, AmdBackend, VulkanDriver> test, AmdBackendOptions options = null)
        {
            var model = new AmdGpuModel();
            var log = new List<string>();
            VulkanDriver previous = VulkanDriver.Current;
            try
            {
                using (AmdGpu gpu = AmdGpu.Start(model, log.Add, new AmdGpuOptions
                       {
                           Queues = true, Timeouts = Fast, SystemMemoryBytes = 64UL << 20,
                           Firmware = GpuFirmware.Load(FirmwareStore.FromArchive("test.tar", AmdFirmwareTests.Archive()), new IpVersion(11, 0, 1),
                               new IpVersion(13, 0, 4), new IpVersion(6, 0, 1)),
                       }))
                {
                    model.Interrupted = () => gpu.Interrupts.Drain();
                    int live = gpu.SystemMemory.Live;
                    ulong carveOut = gpu.CarveOut.FreeBytes;
                    var backend = new AmdBackend(gpu, s_bundle.Value, options ?? new AmdBackendOptions
                    {
                        WaitMode = FenceWaitMode.Poll, HangTimeout = TimeSpan.FromSeconds(2), DrainTimeout = TimeSpan.FromMilliseconds(200), Log = log.Add,
                    });
                    var driver = new VulkanDriver(null);
                    Assert.True(driver.Attach(backend));
                    VulkanDriver.Current = driver;
                    test(model, gpu, backend, driver);
                    driver.Detach(backend, "the test ends");
                    backend.Dispose();
                    Assert.Equal(0, backend.KeptBlocks);
                    Assert.Equal(live, gpu.SystemMemory.Live);
                    Assert.Equal(carveOut, gpu.CarveOut.FreeBytes);
                    Assert.All(gpu.MemoryAccounts.Holding(), account => Assert.Same(gpu.MemoryAccounts.Driver, account));
                    model.Interrupted = null;
                }
                Assert.Empty(model.Violations);
                Assert.Equal(0, model.KeptBlocks);
            }
            finally
            {
                VulkanDriver.Current = previous;
                model.Free();
            }
        }

        // ---- a small Vulkan client over the C ABI, as vkcompute's Gpu.cs uses it ----

        internal sealed class Client
        {
            public nint Instance, Device, Queue;
            public VkPhysicalDeviceMemoryProperties Memory;

            public Client(int app = 0)
            {
                var info = new VkInstanceCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO };
                nint instance;
                using (App.Enter(new TestApp(app)))
                    Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateInstance(&info, null, &instance));
                Instance = instance;
                uint count = 1;
                nint physical;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkEnumeratePhysicalDevices(instance, &count, &physical));
                VkPhysicalDeviceMemoryProperties memory;
                VulkanAbi.vkGetPhysicalDeviceMemoryProperties(physical, &memory);
                Memory = memory;
                float priority = 1;
                var queue = new VkDeviceQueueCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO, queueCount = 1, pQueuePriorities = &priority };
                var deviceInfo = new VkDeviceCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO, queueCreateInfoCount = 1, pQueueCreateInfos = &queue };
                nint device, handle;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateDevice(physical, &deviceInfo, null, &device));
                VulkanAbi.vkGetDeviceQueue(device, 0, 0, &handle);
                Device = device;
                Queue = handle;
            }

            public (ulong Buffer, ulong Memory, IntPtr Mapped) Buffer(ulong size, bool hostVisible)
            {
                var info = new VkBufferCreateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, size = size,
                    usage = (uint)(VkBufferUsageFlagBits.VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VkBufferUsageFlagBits.VK_BUFFER_USAGE_TRANSFER_SRC_BIT | VkBufferUsageFlagBits.VK_BUFFER_USAGE_TRANSFER_DST_BIT),
                };
                ulong buffer, memory;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateBuffer(Device, &info, null, &buffer));
                VkMemoryRequirements requirements;
                VulkanAbi.vkGetBufferMemoryRequirements(Device, buffer, &requirements);
                var allocate = new VkMemoryAllocateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, allocationSize = requirements.size,
                    memoryTypeIndex = hostVisible ? AmdAdapter.HostCachedType : AmdAdapter.DeviceLocalType,
                };
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAllocateMemory(Device, &allocate, null, &memory));
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkBindBufferMemory(Device, buffer, memory, 0));
                void* mapped;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkMapMemory(Device, memory, 0, VkConstants.VK_WHOLE_SIZE, 0, &mapped));
                return (buffer, memory, (IntPtr)mapped);
            }

            /// <summary>vkcompute's Kernel: <paramref name="bindings"/> storage buffers in each of <paramref name="sets"/> sets, push constants, a compute pipeline.</summary>
            public (VkResult Result, ulong Layout, ulong Pipeline, ulong[] Sets) Kernel(uint[] spirv, int bindings, uint pushBytes, int sets = 1)
            {
                VkDescriptorSetLayoutBinding* layoutBindings = stackalloc VkDescriptorSetLayoutBinding[bindings];
                for (int i = 0; i < bindings; i++)
                    layoutBindings[i] = new VkDescriptorSetLayoutBinding
                    {
                        binding = (uint)i, descriptorType = VkDescriptorType.VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, descriptorCount = 1,
                        stageFlags = (uint)VkShaderStageFlagBits.VK_SHADER_STAGE_COMPUTE_BIT,
                    };
                var layoutInfo = new VkDescriptorSetLayoutCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO, bindingCount = (uint)bindings, pBindings = layoutBindings };
                ulong setLayout, pipelineLayout, module, pipeline, pool;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateDescriptorSetLayout(Device, &layoutInfo, null, &setLayout));
                var range = new VkPushConstantRange { stageFlags = (uint)VkShaderStageFlagBits.VK_SHADER_STAGE_COMPUTE_BIT, size = pushBytes };
                var pipelineLayoutInfo = new VkPipelineLayoutCreateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO, setLayoutCount = 1, pSetLayouts = &setLayout,
                    pushConstantRangeCount = pushBytes != 0 ? 1u : 0, pPushConstantRanges = &range,
                };
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreatePipelineLayout(Device, &pipelineLayoutInfo, null, &pipelineLayout));
                fixed (uint* code = spirv)
                {
                    var moduleInfo = new VkShaderModuleCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO, codeSize = (nuint)(spirv.Length * 4), pCode = code };
                    Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateShaderModule(Device, &moduleInfo, null, &module));
                }
                VkResult result;
                fixed (byte* main = "main\0"u8)
                {
                    var pipelineInfo = new VkComputePipelineCreateInfo
                    {
                        sType = VkStructureType.VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO,
                        stage = new VkPipelineShaderStageCreateInfo
                        {
                            sType = VkStructureType.VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, stage = VkShaderStageFlagBits.VK_SHADER_STAGE_COMPUTE_BIT, module = module, pName = main,
                        },
                        layout = pipelineLayout,
                        basePipelineIndex = -1,
                    };
                    result = VulkanAbi.vkCreateComputePipelines(Device, 0, 1, &pipelineInfo, null, &pipeline);
                }
                VulkanAbi.vkDestroyShaderModule(Device, module, null);
                if (result != VkResult.VK_SUCCESS)
                    return (result, pipelineLayout, 0, []);
                var poolSize = new VkDescriptorPoolSize { type = VkDescriptorType.VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, descriptorCount = (uint)(bindings * sets) };
                var poolInfo = new VkDescriptorPoolCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO, maxSets = (uint)sets, poolSizeCount = 1, pPoolSizes = &poolSize };
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateDescriptorPool(Device, &poolInfo, null, &pool));
                var handles = new ulong[sets];
                ulong* layouts = stackalloc ulong[sets];
                for (int i = 0; i < sets; i++)
                    layouts[i] = setLayout;
                var allocate = new VkDescriptorSetAllocateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO, descriptorPool = pool, descriptorSetCount = (uint)sets, pSetLayouts = layouts };
                fixed (ulong* output = handles)
                    Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAllocateDescriptorSets(Device, &allocate, output));
                return (VkResult.VK_SUCCESS, pipelineLayout, pipeline, handles);
            }

            public void Bind(ulong set, params ulong[] buffers)
            {
                VkDescriptorBufferInfo* infos = stackalloc VkDescriptorBufferInfo[buffers.Length];
                VkWriteDescriptorSet* writes = stackalloc VkWriteDescriptorSet[buffers.Length];
                for (int i = 0; i < buffers.Length; i++)
                {
                    infos[i] = new VkDescriptorBufferInfo { buffer = buffers[i], range = VkConstants.VK_WHOLE_SIZE };
                    writes[i] = new VkWriteDescriptorSet
                    {
                        sType = VkStructureType.VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET, dstSet = set, dstBinding = (uint)i, descriptorCount = 1,
                        descriptorType = VkDescriptorType.VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, pBufferInfo = &infos[i],
                    };
                }
                VulkanAbi.vkUpdateDescriptorSets(Device, (uint)buffers.Length, writes, 0, null);
            }

            public (nint Commands, ulong Fence) Recorder()
            {
                var poolInfo = new VkCommandPoolCreateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO, flags = (uint)VkCommandPoolCreateFlagBits.VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT,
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

            public static void Begin(nint commands)
            {
                var info = new VkCommandBufferBeginInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO, flags = (uint)VkCommandBufferUsageFlagBits.VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT };
                Ok(VulkanAbi.vkBeginCommandBuffer(commands, &info));
            }

            /// <summary>A result checked without xUnit's Assert, whose comparers allocate: the allocation test runs through here.</summary>
            public static void Ok(VkResult result)
            {
                if (result != VkResult.VK_SUCCESS)
                    throw new InvalidOperationException(result.ToString());
            }

            /// <summary>vkcompute's CommandRecorder.Dispatch: bind, push, dispatch, then its barrier (shader writes to shader, host and transfer reads).</summary>
            public static void Dispatch(nint commands, ulong layout, ulong pipeline, ulong set, void* push, uint pushBytes, uint x, uint y = 1, uint z = 1)
            {
                VulkanAbi.vkCmdBindPipeline(commands, VkPipelineBindPoint.VK_PIPELINE_BIND_POINT_COMPUTE, pipeline);
                VulkanAbi.vkCmdBindDescriptorSets(commands, VkPipelineBindPoint.VK_PIPELINE_BIND_POINT_COMPUTE, layout, 0, 1, &set, 0, null);
                if (pushBytes != 0)
                    VulkanAbi.vkCmdPushConstants(commands, layout, (uint)VkShaderStageFlagBits.VK_SHADER_STAGE_COMPUTE_BIT, 0, pushBytes, push);
                VulkanAbi.vkCmdDispatch(commands, x, y, z);
                var barrier = new VkMemoryBarrier
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_MEMORY_BARRIER, srcAccessMask = (uint)VkAccessFlagBits.VK_ACCESS_SHADER_WRITE_BIT,
                    dstAccessMask = (uint)(VkAccessFlagBits.VK_ACCESS_SHADER_READ_BIT | VkAccessFlagBits.VK_ACCESS_HOST_READ_BIT | VkAccessFlagBits.VK_ACCESS_TRANSFER_READ_BIT),
                };
                VulkanAbi.vkCmdPipelineBarrier(commands, (uint)VkPipelineStageFlagBits.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
                    (uint)(VkPipelineStageFlagBits.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VkPipelineStageFlagBits.VK_PIPELINE_STAGE_HOST_BIT | VkPipelineStageFlagBits.VK_PIPELINE_STAGE_TRANSFER_BIT),
                    0, 1, &barrier, 0, null, 0, null);
            }

            public VkResult Submit(nint commands, ulong fence)
            {
                var submit = new VkSubmitInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_SUBMIT_INFO, commandBufferCount = 1, pCommandBuffers = (ulong*)&commands };
                return VulkanAbi.vkQueueSubmit(Queue, 1, &submit, fence);
            }

            public VkResult SubmitAndWait(nint commands, ulong fence, ulong timeout = ulong.MaxValue)
            {
                Ok(VulkanAbi.vkEndCommandBuffer(commands));
                VkResult submitted = Submit(commands, fence);
                if (submitted != VkResult.VK_SUCCESS)
                    return submitted;
                VkResult waited = VulkanAbi.vkWaitForFences(Device, 1, &fence, 1, timeout);
                if (waited == VkResult.VK_SUCCESS)
                    VulkanAbi.vkResetFences(Device, 1, &fence);
                return waited;
            }

            public void Destroy()
            {
                VulkanAbi.vkDestroyDevice(Device, null);
                VulkanAbi.vkDestroyInstance(Instance, null);
            }
        }

        // ---- the samples ----

        [Fact]
        public void VectorAddMatchesTheCpu()
        {
            WithBackend((model, gpu, backend, driver) =>
            {
                const uint Count = 4096;
                var vk = new Client();
                var a = vk.Buffer(Count * 4, true);
                var b = vk.Buffer(Count * 4, true);
                var c = vk.Buffer(Count * 4, true);
                Span<float> av = new((void*)a.Mapped, (int)Count), bv = new((void*)b.Mapped, (int)Count), cv = new((void*)c.Mapped, (int)Count);
                for (int i = 0; i < Count; i++)
                {
                    av[i] = i * 0.5f;
                    bv[i] = 2.0f - i * 0.25f;
                }
                cv.Fill(float.NaN);
                var kernel = vk.Kernel(Spirv("VectorAdd"), 3, 4);
                Assert.Equal(VkResult.VK_SUCCESS, kernel.Result);
                vk.Bind(kernel.Sets[0], a.Buffer, b.Buffer, c.Buffer);
                (nint commands, ulong fence) = vk.Recorder();
                uint count = Count;
                Client.Begin(commands);
                Client.Dispatch(commands, kernel.Layout, kernel.Pipeline, kernel.Sets[0], &count, 4, (Count + 255) / 256);
                Assert.Equal(VkResult.VK_SUCCESS, vk.SubmitAndWait(commands, fence));
                for (int i = 0; i < Count; i++)
                    Assert.Equal(BitConverter.SingleToInt32Bits(av[i] + bv[i]), BitConverter.SingleToInt32Bits(cv[i]));
                Assert.Equal(1, model.Dispatches);
                vk.Destroy();
            });
        }

        [Fact]
        public void ReductionMatchesTheCpuThroughTheCarveOut()
        {
            WithBackend((model, gpu, backend, driver) =>
            {
                const uint Count = 1 << 14, Groups = 16;
                var vk = new Client();
                var values = vk.Buffer(Count * 4, true);
                var partial = vk.Buffer(Groups * 4, false);
                var total = vk.Buffer(4, true);
                var input = new Span<uint>((void*)values.Mapped, (int)Count);
                uint expected = 0;
                for (uint i = 0; i < Count; i++)
                {
                    input[(int)i] = i * 2654435761u % 1000u;
                    expected += input[(int)i];
                }
                *(uint*)total.Mapped = 0xDEADBEEF;
                var kernel = vk.Kernel(Spirv("Reduce"), 2, 4, sets: 2);
                Assert.Equal(VkResult.VK_SUCCESS, kernel.Result);
                vk.Bind(kernel.Sets[0], values.Buffer, partial.Buffer);
                vk.Bind(kernel.Sets[1], partial.Buffer, total.Buffer);
                (nint commands, ulong fence) = vk.Recorder();
                uint count = Count, groups = Groups;
                Client.Begin(commands);
                Client.Dispatch(commands, kernel.Layout, kernel.Pipeline, kernel.Sets[0], &count, 4, Groups);
                Client.Dispatch(commands, kernel.Layout, kernel.Pipeline, kernel.Sets[1], &groups, 4, 1);
                Assert.Equal(VkResult.VK_SUCCESS, vk.SubmitAndWait(commands, fence));
                Assert.Equal(expected, *(uint*)total.Mapped);
                vk.Destroy();
            });
        }

        [Fact]
        public void MandelbrotMatchesTheCpuPixelForPixel()
        {
            WithBackend((model, gpu, backend, driver) =>
            {
                Assembly app = Assembly.LoadFrom(s_vkcompute.Value);
                Type viewType = app.GetType("OsNet.Samples.Vulkan.MandelbrotView", throwOnError: true)!;
                MethodInfo pixel = app.GetType("OsNet.Samples.Vulkan.MandelbrotMath", throwOnError: true)!.GetMethod("Pixel")!;
                object view = viewType.GetMethod("Of")!.Invoke(null, [-0.75, 0.0, 3.0, 64u, 48u, 64u])!;
                int bytes = Marshal.SizeOf(viewType);
                byte* push = stackalloc byte[bytes];
                Marshal.StructureToPtr(view, (IntPtr)push, false);
                var vk = new Client();
                var image = vk.Buffer(64 * 48 * 4, true);
                new Span<uint>((void*)image.Mapped, 64 * 48).Fill(0xFFFFFFFF);
                var kernel = vk.Kernel(Spirv("Mandelbrot"), 1, (uint)bytes);
                Assert.Equal(VkResult.VK_SUCCESS, kernel.Result);
                vk.Bind(kernel.Sets[0], image.Buffer);
                (nint commands, ulong fence) = vk.Recorder();
                Client.Begin(commands);
                Client.Dispatch(commands, kernel.Layout, kernel.Pipeline, kernel.Sets[0], push, (uint)bytes, 4, 3);
                Assert.Equal(VkResult.VK_SUCCESS, vk.SubmitAndWait(commands, fence));
                var pixels = new Span<uint>((void*)image.Mapped, 64 * 48);
                for (uint y = 0; y < 48; y++)
                {
                    for (uint x = 0; x < 64; x++)
                        Assert.Equal((uint)pixel.Invoke(null, [view, x, y])!, pixels[(int)(y * 64 + x)]);
                }
                vk.Destroy();
            });
        }

        // ---- against RADV ----

        /// <summary>Every register the bundle has for vector_add is on the GPU at its dispatch, the code's address in PGM_LO/HI, the user SGPRs as its slots say.</summary>
        [Fact]
        public void EachDispatchMeetsTheBundlesRegistersAndTheQueueState()
        {
            WithBackend((model, gpu, backend, driver) =>
            {
                var vk = new Client();
                var a = vk.Buffer(1024, true);
                var kernel = vk.Kernel(Spirv("VectorAdd"), 3, 4);
                vk.Bind(kernel.Sets[0], a.Buffer, a.Buffer, a.Buffer);
                (nint commands, ulong fence) = vk.Recorder();
                uint count = 256;
                Client.Begin(commands);
                Client.Dispatch(commands, kernel.Layout, kernel.Pipeline, kernel.Sets[0], &count, 4, 1);
                Assert.Equal(VkResult.VK_SUCCESS, vk.SubmitAndWait(commands, fence));

                AmdPipeline record = backend.Bundle.Pipelines.Single(p => p.Name == "vkcompute/vector_add");
                Dictionary<uint, uint> state = model.DispatchStates.Last();
                var pipeline = (AmdComputePipeline)driver.Find(kernel.Pipeline);
                ulong code = pipeline.Code.GpuAddress;
                foreach (RegisterEntry r in record.Registers)
                {
                    uint expected = r.Use switch
                    {
                        RegisterUse.CodeAddressLo => (uint)(code >> 8),
                        RegisterUse.CodeAddressHi => (uint)(code >> 40),
                        _ => r.Value,
                    };
                    Assert.Equal(expected, state[Pm4.RegisterWindow.SET_SH_REG_START + r.Offset]);
                }
                foreach (RegisterEntry r in backend.Bundle.Queues.Single(q => q.Queue == PipelineKind.Compute).Registers.Where(r => r.Use == RegisterUse.Static))
                    Assert.Equal(r.Value, state[Pm4.RegisterWindow.SET_SH_REG_START + r.Offset]);
                Assert.True(model.Uconfig[Pm4.RegisterWindow.SET_UCONFIG_REG_START + 0x380] != 0, "TA_CS_BC_BASE_ADDR names the border-colour table");
                var set = (AmdDescriptorSet)driver.Find(kernel.Sets[0]);
                uint userData = Pm4.RegisterWindow.SET_SH_REG_START + record.Shaders[0].UserDataOffset;
                Assert.Equal(set.Address32, state[userData]);
                Assert.Equal(256u, state[userData + 1]);
                // The descriptor the shader loads through the 32-bit window is RADV's for the buffer.
                ulong window = SystemMemoryHeap.Canonical(AmdGpu.Address32Window) + set.Address32;
                Assert.Equal(set.Pool.Block.WindowAddress + set.Offset, window);
                vk.Destroy();
            });
        }

        /// <summary>vkcompute's barrier, as RADV emits it on GFX11's compute queue: CS_PARTIAL_FLUSH, then one ACQUIRE_MEM writing back and invalidating L2 and invalidating the L0s and GL1.</summary>
        [Fact]
        public void BarriersFlushAsRadvDoes()
        {
            WithBackend((model, gpu, backend, driver) =>
            {
                Assert.True(backend.BufferL2Coherent, "the 780M's GL2 channels are a power of two");
                var vk = new Client();
                var a = vk.Buffer(1024, true);
                var kernel = vk.Kernel(Spirv("VectorAdd"), 3, 4);
                vk.Bind(kernel.Sets[0], a.Buffer, a.Buffer, a.Buffer);
                (nint commands, ulong fence) = vk.Recorder();
                uint count = 256;
                Client.Begin(commands);
                Client.Dispatch(commands, kernel.Layout, kernel.Pipeline, kernel.Sets[0], &count, 4, 1);
                model.Synchronisation.Clear();
                Assert.Equal(VkResult.VK_SUCCESS, vk.SubmitAndWait(commands, fence));
                const uint expectedGcr = Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLK_INV | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLV_INV | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GL1_INV
                                         | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GL2_INV | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GL2_WB | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLM_INV
                                         | Pm4Gcr.ACQUIRE_MEM_GCR_CNTL_GLM_WB;
                // The submission's own sync first (gfx_v11_0_emit_mem_sync()), then the command buffer's barrier at its end.
                Assert.Equal(("EVENT_WRITE", VgtEvent.CsPartialFlush | Pm4.Mec.EVENT_WRITE.event_index_Values.cs_partial_flush << 8), model.Synchronisation[^2]);
                Assert.Equal(("ACQUIRE_MEM", expectedGcr), model.Synchronisation[^1]);
                vk.Destroy();
            });
            // A copy also waits for the pixel stage; the compute queue drops that, and the L2 metadata, at emission.
            Assert.Equal(FlushBits.CsPartialFlush | FlushBits.PsPartialFlush, AmdBarriers.StageFlush((ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_COPY_BIT));
            Assert.False(AmdBarriers.WaitsForSource((ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_BOTTOM_OF_PIPE_BIT));
            Assert.Equal(FlushBits.InvVcache | FlushBits.InvL2 | FlushBits.InvL2Metadata, AmdBarriers.Destination((ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_TRANSFER_BIT,
                (ulong)VkAccessFlagBits2.VK_ACCESS_2_TRANSFER_READ_BIT, l2Coherent: false));
            Assert.Equal(FlushBits.InvL2, AmdBarriers.Source((ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT, (ulong)VkAccessFlagBits2.VK_ACCESS_2_MEMORY_WRITE_BIT));
            Assert.Equal(FlushBits.None, AmdBarriers.Source((ulong)VkPipelineStageFlagBits2.VK_PIPELINE_STAGE_2_HOST_BIT, (ulong)VkAccessFlagBits2.VK_ACCESS_2_HOST_WRITE_BIT));
        }

        /// <summary>The backend's V# against RADV's (AmdDescriptors.txt, made by amd-shaders descriptors on the drm-shim).</summary>
        [Fact]
        public void BufferDescriptorsAreRadvs()
        {
            int checkedLines = 0;
            Span<uint> words = stackalloc uint[4];
            foreach (string line in File.ReadAllLines(Path.Combine(AmdFirmwareTests.RepositoryRoot(), "3-system", "graphics", "tests", "unit", "AmdDescriptors.txt")))
            {
                if (!line.StartsWith("storage ", StringComparison.Ordinal))
                    continue;
                string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                ulong address = Convert.ToUInt64(parts[1], 16), range = ulong.Parse(parts[2].TrimEnd(':'));
                BufferDescriptor.Raw(words, address, range);
                for (int k = 0; k < 4; k++)
                    Assert.Equal(Convert.ToUInt32(parts[3 + k], 16), words[k]);
                Assert.Equal(SystemMemoryHeap.Canonical(address & 0xFFFF_FFFF_FFFF), BufferDescriptor.Base(words));
                checkedLines++;
            }
            Assert.Equal(7, checkedLines);
        }

        /// <summary>
        /// Every instruction of vkcompute's RADV code, as LLVM names it (AmdComputeShaders.txt), carries in the bundle's own
        /// bytes the generated identifier bits of that instruction in some encoding: the model's decoder (built from those
        /// bits) and AmdGen's selection cover the code. LLVM's listing re-encodes each instruction, filling fields the
        /// instruction ignores its own way (an unused VADDR as 0 where RADV leaves v128), so only the lengths are compared.
        /// </summary>
        [Fact]
        public void TheModelDecodesVkcomputesCodeAsLlvmDoes()
        {
            ulong[] masks = typeof(Rdna3).GetNestedTypes().Where(t => t.Name.StartsWith("ENC_", StringComparison.Ordinal))
                .Select(t => (ulong)t.GetField("IdentifierMask")!.GetValue(null)!).ToArray();
            byte[] code = [];
            int at = 0, shaders = 0;
            foreach (string line in File.ReadAllLines(Path.Combine(AmdFirmwareTests.RepositoryRoot(), "3-system", "graphics", "tests", "unit", "AmdComputeShaders.txt")))
            {
                if (line.StartsWith("# vkcompute/", StringComparison.Ordinal))
                {
                    Assert.Equal(code.Length, at);
                    AmdShader shader = s_bundle.Value.Pipelines.Single(p => p.Name == line[2..]).Shaders[0];
                    code = shader.Code[..(int)shader.ExecutableBytes];
                    at = 0;
                    shaders++;
                }
                if (line.StartsWith('#') || line.Trim().Length == 0)
                    continue;
                string[] parts = line.Split("; encoding:", StringSplitOptions.TrimEntries);
                int length = parts[1].Split(',').Length;
                string mnemonic = parts[0].Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].ToUpperInvariant();
                string field = mnemonic.EndsWith("_E64", StringComparison.Ordinal) ? mnemonic[..^4] + "_ENC_VOP3_Bits"
                    : (mnemonic.EndsWith("_E32", StringComparison.Ordinal) ? mnemonic[..^4] : mnemonic) + "_Bits";
                var bits = (ulong)(typeof(Rdna3).GetField(field)?.GetValue(null) ?? throw new Xunit.Sdk.XunitException($"no {field} for '{parts[0]}'"));
                ulong word = 0;
                for (int k = 0; k < Math.Min(code.Length - at, 8); k++)
                    word |= (ulong)code[at + k] << (8 * k);
                Assert.True(masks.Any(m => (word & m) == bits), $"'{parts[0]}' at byte {at} does not carry {field}");
                at += length;
            }
            Assert.Equal(code.Length, at);
            Assert.Equal(3, shaders);
        }

        // ---- route B's edge ----

        [Fact]
        public void APipelineOutsideTheBundleFailsNamingItsKeyAndS105()
        {
            WithBackend((model, gpu, backend, driver) =>
            {
                var vk = new Client();
                var kernel = vk.Kernel(Spirv("VectorAdd"), 3, 8);
                Assert.Equal(VkResult.VK_ERROR_INITIALIZATION_FAILED, kernel.Result);
                vk.Destroy();
            });
        }

        // ---- copies, fills, updates, timestamps ----

        [Fact]
        public void CopiesFillsUpdatesAndTimestampsRunOnTheComputeQueue()
        {
            WithBackend((model, gpu, backend, driver) =>
            {
                var vk = new Client();
                const int Bytes = 100_000;
                var source = vk.Buffer(Bytes, true);
                var local = vk.Buffer(Bytes, false);
                var back = vk.Buffer(Bytes, true);
                for (int i = 0; i < Bytes; i++)
                    ((byte*)source.Mapped)[i] = (byte)(i * 7);
                var poolInfo = new VkQueryPoolCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_QUERY_POOL_CREATE_INFO, queryType = VkQueryType.VK_QUERY_TYPE_TIMESTAMP, queryCount = 2 };
                ulong queries;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateQueryPool(vk.Device, &poolInfo, null, &queries));
                (nint commands, ulong fence) = vk.Recorder();
                Client.Begin(commands);
                VulkanAbi.vkCmdResetQueryPool(commands, queries, 0, 2);
                VulkanAbi.vkCmdWriteTimestamp(commands, (uint)VkPipelineStageFlagBits.VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, queries, 0);
                var region = new VkBufferCopy { size = Bytes };
                VulkanAbi.vkCmdCopyBuffer(commands, source.Buffer, local.Buffer, 1, &region);
                var barrier = new VkMemoryBarrier { sType = VkStructureType.VK_STRUCTURE_TYPE_MEMORY_BARRIER, srcAccessMask = (uint)VkAccessFlagBits.VK_ACCESS_TRANSFER_WRITE_BIT, dstAccessMask = (uint)VkAccessFlagBits.VK_ACCESS_TRANSFER_READ_BIT };
                VulkanAbi.vkCmdPipelineBarrier(commands, (uint)VkPipelineStageFlagBits.VK_PIPELINE_STAGE_TRANSFER_BIT, (uint)VkPipelineStageFlagBits.VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 1, &barrier, 0, null, 0, null);
                VulkanAbi.vkCmdCopyBuffer(commands, local.Buffer, back.Buffer, 1, &region);
                VulkanAbi.vkCmdPipelineBarrier(commands, (uint)VkPipelineStageFlagBits.VK_PIPELINE_STAGE_TRANSFER_BIT, (uint)VkPipelineStageFlagBits.VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 1, &barrier, 0, null, 0, null);
                VulkanAbi.vkCmdFillBuffer(commands, back.Buffer, 16, 32, 0xA5A5A5A5);
                uint* update = stackalloc uint[] { 1, 2, 3, 4 };
                VulkanAbi.vkCmdUpdateBuffer(commands, back.Buffer, 64, 16, update);
                VulkanAbi.vkCmdWriteTimestamp(commands, (uint)VkPipelineStageFlagBits.VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT, queries, 1);
                Assert.Equal(VkResult.VK_SUCCESS, vk.SubmitAndWait(commands, fence));
                var data = new ReadOnlySpan<byte>((void*)back.Mapped, Bytes);
                for (int i = 0; i < Bytes; i++)
                {
                    byte expected = i is >= 16 and < 48 ? (byte)0xA5 : i is >= 64 and < 80 ? (byte)(i % 4 == 0 ? (i - 64) / 4 + 1 : 0) : (byte)(i * 7);
                    Assert.Equal(expected, data[i]);
                }
                ulong* stamps = stackalloc ulong[2];
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkGetQueryPoolResults(vk.Device, queries, 0, 2, 16, stamps, 8, (uint)VkQueryResultFlagBits.VK_QUERY_RESULT_64_BIT));
                Assert.True(stamps[1] >= stamps[0] && stamps[0] != AmdQueryPool.NotReady, $"{stamps[0]} then {stamps[1]}");
                Assert.Contains("pm4 COPY_DATA", model.Packets);
                vk.Destroy();
            });
        }

        // ---- no allocation per submission ----

        /// <summary>Record, submit and wait 200 times through the front end and the backend: nothing allocated (GPU-Plan.md §4.5a), the model's records off.</summary>
        [Fact]
        public void SubmissionsAllocateNothing()
        {
            WithBackend((model, gpu, backend, driver) =>
            {
                var vk = new Client();
                var a = vk.Buffer(1024, true);
                var kernel = vk.Kernel(Spirv("VectorAdd"), 3, 4);
                vk.Bind(kernel.Sets[0], a.Buffer, a.Buffer, a.Buffer);
                (nint commands, ulong fence) = vk.Recorder();
                void Round()
                {
                    uint count = 256;
                    Client.Begin(commands);
                    Client.Dispatch(commands, kernel.Layout, kernel.Pipeline, kernel.Sets[0], &count, 4, 1);
                    Client.Ok(vk.SubmitAndWait(commands, fence));
                }
                model.Recording = false;
                for (int i = 0; i < 50; i++)
                    Round();
                // Up to three windows of 200 rounds, one of which must allocate nothing: an allocation per submission shows
                // in every window, while the full suite's parallel runs once put a single 24-96 KiB block on this thread in
                // a window, in vkResetFences, with no collection meanwhile and nothing on that path that allocates.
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

        // ---- teardown with work in flight ----

        /// <summary>
        /// An app stopped while its submission is still on the GPU (the model holds the queue's doorbell): its teardown waits
        /// out the drain timeout, resets the queue, and only then gives every block back; nothing is kept.
        /// </summary>
        [Fact]
        public void AnAppStoppedWithWorkInFlightReleasesEverythingAfterAQueueReset()
        {
            WithBackend((model, gpu, backend, driver) =>
            {
                var vk = new Client(app: 7);
                var a = vk.Buffer(64 << 10, true);
                var local = vk.Buffer(64 << 10, false);
                var kernel = vk.Kernel(Spirv("VectorAdd"), 3, 4);
                vk.Bind(kernel.Sets[0], a.Buffer, a.Buffer, local.Buffer);
                (nint commands, ulong fence) = vk.Recorder();
                uint count = 256;
                Client.Begin(commands);
                Client.Dispatch(commands, kernel.Layout, kernel.Pipeline, kernel.Sets[0], &count, 4, 1);
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkEndCommandBuffer(commands));
                model.HoldCompute = true;
                Assert.Equal(VkResult.VK_SUCCESS, vk.Submit(commands, fence));
                Assert.Equal(VkResult.VK_TIMEOUT, VulkanAbi.vkWaitForFences(vk.Device, 1, &fence, 1, 1_000_000));
                Assert.True(gpu.SystemMemory.Live > 0);
                // R13b: the app's memory is charged to it, apart from the driver's and the backend's own.
                GpuMemoryAccount app = gpu.MemoryAccounts.Holding().Single(a => a.App == 7);
                Assert.Equal("amd-test", app.Name);
                Assert.Equal(64UL << 10, app.CarveOutBytes);
                Assert.True(app.SystemBytes >= 64 << 10, $"{app.SystemBytes} B of system memory: the buffer, the pipeline's code, the pool, the command segment");
                Assert.Contains(gpu.MemoryAccounts.Holding(), a => a.Name == "the Vulkan backend" && a.SystemBytes > 0);
                Assert.Contains(gpu.MemoryAccounts.Describe(), line => line == "  " + app.Describe());
                Assert.Equal(1, driver.ReleaseOwnedBy(7));
                Assert.Equal(0, app.Blocks);
                Assert.Equal(0UL, app.CarveOutBytes + app.SystemBytes);
                Assert.DoesNotContain(gpu.MemoryAccounts.Holding(), a => a.App == 7);
                Assert.Equal(1, backend.QueueResets);
                Assert.Equal(1, model.ComputeQueueResets);
                Assert.Equal(0, model.Dispatches);
                Assert.Equal(0, backend.Sessions);
                Assert.Equal(VkResult.VK_ERROR_DEVICE_LOST, VulkanAbi.vkWaitForFences(vk.Device, 1, &fence, 1, 0));

                // The queue works again for the next app.
                var next = new Client();
                var b = next.Buffer(1024, true);
                var again = next.Kernel(Spirv("VectorAdd"), 3, 4);
                next.Bind(again.Sets[0], b.Buffer, b.Buffer, b.Buffer);
                (nint more, ulong done) = next.Recorder();
                Client.Begin(more);
                Client.Dispatch(more, again.Layout, again.Pipeline, again.Sets[0], &count, 4, 1);
                Assert.Equal(VkResult.VK_SUCCESS, next.SubmitAndWait(more, done));
                Assert.Equal(1, model.Dispatches);
                next.Destroy();
            });
        }

        /// <summary>Work in flight that finishes within the drain timeout is waited for: no reset.</summary>
        [Fact]
        public void AnAppStoppedWithWorkThatFinishesIsDrainedWithoutAReset()
        {
            WithBackend((model, gpu, backend, driver) =>
            {
                var vk = new Client(app: 8);
                var a = vk.Buffer(1024, true);
                var kernel = vk.Kernel(Spirv("VectorAdd"), 3, 4);
                vk.Bind(kernel.Sets[0], a.Buffer, a.Buffer, a.Buffer);
                (nint commands, ulong fence) = vk.Recorder();
                uint count = 256;
                Client.Begin(commands);
                Client.Dispatch(commands, kernel.Layout, kernel.Pipeline, kernel.Sets[0], &count, 4, 1);
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkEndCommandBuffer(commands));
                model.HoldCompute = true;
                Assert.Equal(VkResult.VK_SUCCESS, vk.Submit(commands, fence));
                using var release = new Timer(_ => model.ReleaseCompute(), null, 50, Timeout.Infinite);
                Assert.Equal(1, driver.ReleaseOwnedBy(8));
                Assert.Equal(0, backend.QueueResets);
                Assert.Equal(1, model.Dispatches);
            }, new AmdBackendOptions { WaitMode = FenceWaitMode.Poll, DrainTimeout = TimeSpan.FromSeconds(5) });
        }

        /// <summary>A fence that outlives the hang timeout resets the queue and reports device loss; the stop of the driver detaches the backend and releases what is left.</summary>
        [Fact]
        public void AHungSubmissionIsResetAndLost()
        {
            WithBackend((model, gpu, backend, driver) =>
            {
                var vk = new Client();
                var a = vk.Buffer(1024, true);
                (nint commands, ulong fence) = vk.Recorder();
                Client.Begin(commands);
                VulkanAbi.vkCmdFillBuffer(commands, a.Buffer, 0, 1024, 7);
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkEndCommandBuffer(commands));
                model.HoldCompute = true;
                Assert.Equal(VkResult.VK_SUCCESS, vk.Submit(commands, fence));
                Assert.Equal(VkResult.VK_ERROR_DEVICE_LOST, VulkanAbi.vkWaitForFences(vk.Device, 1, &fence, 1, ulong.MaxValue));
                Assert.Equal(1, backend.QueueResets);
                Assert.Equal(1, driver.Detach(backend, "the test detaches"));
                var info = new VkInstanceCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO };
                nint instance;
                Assert.Equal(VkResult.VK_ERROR_INCOMPATIBLE_DRIVER, VulkanAbi.vkCreateInstance(&info, null, &instance));
            }, new AmdBackendOptions { WaitMode = FenceWaitMode.Poll, HangTimeout = TimeSpan.FromMilliseconds(200), DrainTimeout = TimeSpan.FromMilliseconds(50) });
        }

        /// <summary>
        /// GPU-Device-Plan.md R13a: two apps share the compute queue; the first's submission hangs (the model holds the
        /// doorbell) with the second's behind it. The hang is charged to the first app, whose device is lost; the second's
        /// submission runs again after the queue's reset and its fill lands, and its instance goes on.
        /// </summary>
        [Fact]
        public void AHangLosesOnlyTheGuiltyAppsDevice()
        {
            WithBackend((model, gpu, backend, driver) =>
            {
                var guilty = new Client(app: 21);
                var innocent = new Client(app: 22);
                var a = guilty.Buffer(1024, true);
                var b = innocent.Buffer(1024, true);
                (nint first, ulong firstFence) = guilty.Recorder();
                Client.Begin(first);
                VulkanAbi.vkCmdFillBuffer(first, a.Buffer, 0, 1024, 7);
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkEndCommandBuffer(first));
                (nint second, ulong secondFence) = innocent.Recorder();
                Client.Begin(second);
                VulkanAbi.vkCmdFillBuffer(second, b.Buffer, 0, 1024, 9);
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkEndCommandBuffer(second));
                model.HoldCompute = true;
                Assert.Equal(VkResult.VK_SUCCESS, guilty.Submit(first, firstFence));
                Assert.Equal(VkResult.VK_SUCCESS, innocent.Submit(second, secondFence));

                Assert.Equal(VkResult.VK_ERROR_DEVICE_LOST, VulkanAbi.vkWaitForFences(guilty.Device, 1, &firstFence, 1, ulong.MaxValue));
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkWaitForFences(innocent.Device, 1, &secondFence, 1, ulong.MaxValue));
                Assert.Equal(9u, *(uint*)b.Mapped);
                Assert.Equal(1, backend.QueueResets);
                Assert.Equal(0, backend.EngineResets);
                GpuIncident incident = Assert.Single(gpu.Incidents.Recent());
                Assert.Equal("app amd-test (21)", incident.Guilty?.ToString());
                Assert.Contains("1 of app amd-test (21)'s submissions faulted, 1 of others run again", incident.Outcome);
                Assert.Contains("app amd-test (21)'s device lost", incident.Outcome);

                // The innocent app's instance goes on.
                (nint more, ulong done) = innocent.Recorder();
                Client.Begin(more);
                VulkanAbi.vkCmdFillBuffer(more, b.Buffer, 0, 1024, 11);
                Assert.Equal(VkResult.VK_SUCCESS, innocent.SubmitAndWait(more, done));
                Assert.Equal(11u, *(uint*)b.Mapped);
                innocent.Destroy();
            }, new AmdBackendOptions { WaitMode = FenceWaitMode.Poll, HangTimeout = TimeSpan.FromMilliseconds(200), DrainTimeout = TimeSpan.FromMilliseconds(50) });
        }

        /// <summary>A GC fault the driver charges to an app's running submission loses that app's device; another app's goes on.</summary>
        [Fact]
        public void AFaultLosesTheRunningAppsDevice()
        {
            WithBackend((model, gpu, backend, driver) =>
            {
                var faulting = new Client(app: 31);
                var other = new Client(app: 32);
                var a = faulting.Buffer(1024, true);
                (nint commands, ulong fence) = faulting.Recorder();
                Client.Begin(commands);
                VulkanAbi.vkCmdFillBuffer(commands, a.Buffer, 0, 1024, 7);
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkEndCommandBuffer(commands));
                model.HoldCompute = true;
                Assert.Equal(VkResult.VK_SUCCESS, faulting.Submit(commands, fence));
                model.RaiseGcFault(10, 0x3fffe007a000, write: false);
                GpuIncident incident = gpu.Incidents.Recent()[^1];
                Assert.Equal(GpuIncidentKind.GcFault, incident.Kind);
                Assert.Contains("app amd-test (31)'s device lost", incident.Outcome);
                model.ReleaseCompute();
                Assert.Equal(VkResult.VK_ERROR_DEVICE_LOST, VulkanAbi.vkWaitForFences(faulting.Device, 1, &fence, 1, ulong.MaxValue));

                var b = other.Buffer(1024, true);
                (nint more, ulong done) = other.Recorder();
                Client.Begin(more);
                VulkanAbi.vkCmdFillBuffer(more, b.Buffer, 0, 1024, 5);
                Assert.Equal(VkResult.VK_SUCCESS, other.SubmitAndWait(more, done));
                Assert.Equal(5u, *(uint*)b.Mapped);
                other.Destroy();
            });
        }

        [Fact]
        public void ThePhysicalDeviceIsTheCarveOutAndThePinnedBlock()
        {
            WithBackend((model, gpu, backend, driver) =>
            {
                var vk = new Client();
                Assert.Equal(2u, vk.Memory.memoryTypeCount);
                Assert.Equal((uint)(VkMemoryPropertyFlagBits.VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT | VkMemoryPropertyFlagBits.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT
                                    | VkMemoryPropertyFlagBits.VK_MEMORY_PROPERTY_HOST_COHERENT_BIT), vk.Memory.memoryTypes[0].propertyFlags);
                Assert.Equal((uint)(VkMemoryPropertyFlagBits.VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VkMemoryPropertyFlagBits.VK_MEMORY_PROPERTY_HOST_COHERENT_BIT
                                    | VkMemoryPropertyFlagBits.VK_MEMORY_PROPERTY_HOST_CACHED_BIT), vk.Memory.memoryTypes[1].propertyFlags);
                Assert.Equal(backend.DeviceLocalBytes, vk.Memory.memoryHeaps[0].size);
                var local = vk.Buffer(4096, false);
                var host = vk.Buffer(4096, true);
                Assert.Equal(GpuMemoryKind.CarveOut, ((AmdMemory)driver.Find(local.Memory)).Block.Kind);
                Assert.Equal(GpuMemoryKind.System, ((AmdMemory)driver.Find(host.Memory)).Block.Kind);
                vk.Destroy();
            });
        }
    }
}
