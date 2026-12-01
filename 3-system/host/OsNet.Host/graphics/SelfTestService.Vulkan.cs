using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OsNet.Apps;
using OsNet.Drivers.Virtio;
using OsNet.Vulkan;
using OsNet.Vulkan.Abi;
using OsNet.Vulkan.FrontEnd;
using OsNet.Vulkan.Venus;

namespace OsNet.Host
{
    /// <summary>The Vulkan front end's checks (GPU-Plan.md V3), run when it has the Venus backend (<c>dotnet build -t:VenusTest</c>).</summary>
    internal sealed partial class SelfTestService
    {
        private static VulkanDriver Vulkan => VulkanDriver.Current;

        /// <summary>4-apps/graphics/compute/VulkanCompute's samples (vector add, a reduction, a Mandelbrot image) match the CPU through Vortice.Vulkan.</summary>
        private Task<bool> VulkanComputeSamples()
        {
            int before = Gpu.LiveContexts;
            int exitCode = AppManager.Run("vkcompute all");
            logger.LogInformation("vkcompute all exited with {ExitCode}; contexts {Contexts} (before {Before})", exitCode, Gpu.LiveContexts, before);
            return Task.FromResult(exitCode == 0 && Gpu.LiveContexts == before);
        }

        /// <summary>
        /// 4-apps/graphics/compute/VulkanCompute keeps long dispatches in flight and ignores the stop request: stopping it releases its instance,
        /// and with it the Venus context, its blobs and every front-end object, while its GPU work is still running; the
        /// app's waiting thread gets VK_ERROR_DEVICE_LOST and returns, and the app unloads.
        /// </summary>
        private async Task<bool> VulkanAppStopReleases()
        {
            VirtioGpu gpu = Gpu;
            int contexts = gpu.LiveContexts, blobs = gpu.LiveBlobs, objects = Vulkan.LiveObjects;
            ulong free = gpu.HostVisibleFree;
            IRunningApp app = AppManager.Start("vkcompute loop");
            long submissions = gpu.Submissions;
            for (int i = 0; i < 300 && (Vulkan.CountOwnedBy(app.Id) == 0 || gpu.Submissions < submissions + 40); i++)
                await Task.Delay(100);
            int owned = Vulkan.CountOwnedBy(app.Id);
            int heldContexts = gpu.LiveContexts, heldBlobs = gpu.LiveBlobs;
            long released = Vulkan.ReleasedInstances;
            var watch = Stopwatch.StartNew();
            int exitCode = await app.StopAsync();
            bool unloaded = await Unloaded(app);
            logger.LogInformation("vkcompute loop held {Owned} instance, {Contexts} contexts, {Blobs} blobs; stopped with {ExitCode} in {Ms} ms; " +
                "after: instances {Left}, contexts {AfterContexts} (before {BeforeContexts}), blobs {AfterBlobs} (before {BeforeBlobs}), objects {Objects} (before {BeforeObjects}), " +
                "host-visible free {Free} (before {BeforeFree}); unloaded {Unloaded}",
                owned, heldContexts, heldBlobs, exitCode, watch.ElapsedMilliseconds, Vulkan.CountOwnedBy(app.Id), gpu.LiveContexts, contexts, gpu.LiveBlobs, blobs,
                Vulkan.LiveObjects, objects, gpu.HostVisibleFree, free, unloaded);
            return owned == 1 && heldContexts == contexts + 1 && Vulkan.ReleasedInstances == released + 1 && Vulkan.CountOwnedBy(app.Id) == 0
                   && gpu.LiveContexts == contexts && gpu.LiveBlobs == blobs && Vulkan.LiveObjects == objects && gpu.HostVisibleFree == free && unloaded;
        }

        /// <summary>
        /// 4-apps/graphics/raster/Triangle presents through a swapchain and ignores the stop request: stopping it releases its instance under
        /// the live swapchain. The presenter stops, the console is shown again before the swapchain's images go with the
        /// context, every object and blob is released, the app gets VK_ERROR_DEVICE_LOST and unloads.
        /// </summary>
        private async Task<bool> VulkanSwapchainAppStop()
        {
            VirtioGpu gpu = Gpu;
            int contexts = gpu.LiveContexts, blobs = gpu.LiveBlobs, objects = Vulkan.LiveObjects;
            ulong free = gpu.HostVisibleFree;
            IRunningApp app = AppManager.Start("triangle 0 --hold");
            for (int i = 0; i < 300 && (Vulkan.CountOwnedBy(app.Id) == 0 || gpu.Scanout?.IsLent != true || gpu.LiveBlobs < blobs + 3); i++)
                await Task.Delay(100);
            await Task.Delay(1000);                                 // presenting for a while
            bool lent = gpu.Scanout?.IsLent == true;
            int heldBlobs = gpu.LiveBlobs;
            var watch = Stopwatch.StartNew();
            int exitCode = await app.StopAsync();
            bool unloaded = await Unloaded(app);
            logger.LogInformation("triangle --hold: screen lent {Lent}, {Blobs} blobs; stopped with {ExitCode} in {Ms} ms; after: screen lent {LentAfter}, contexts {Contexts} " +
                "(before {BeforeContexts}), blobs {AfterBlobs} (before {BeforeBlobs}), objects {Objects} (before {BeforeObjects}), host-visible free {Free} (before {BeforeFree}); " +
                "unloaded {Unloaded}", lent, heldBlobs, exitCode, watch.ElapsedMilliseconds, gpu.Scanout?.IsLent, gpu.LiveContexts, contexts, gpu.LiveBlobs, blobs,
                Vulkan.LiveObjects, objects, gpu.HostVisibleFree, free, unloaded);
            return lent && heldBlobs > blobs && gpu.Scanout?.IsLent == false && gpu.LiveContexts == contexts && gpu.LiveBlobs == blobs
                   && Vulkan.LiveObjects == objects && gpu.HostVisibleFree == free && unloaded;
        }

        /// <summary>
        /// A context the renderer stopped running (a malformed command, Tech-Debt S36) is device loss for the app: the next
        /// call that needs the renderer fails with VK_ERROR_DEVICE_LOST at once, and so do submissions and fence waits after it.
        /// </summary>
        private Task<bool> VulkanMalformedStreamIsDeviceLoss() => Task.FromResult(DeviceLoss("malformed", connection => connection.InjectMalformedCommand()));

        /// <summary>
        /// A context the render server ended (a fence on a ring no queue serves, Tech-Debt S36): the next queue submission's
        /// fence never retires, and the wait returns VK_ERROR_DEVICE_LOST once the driver's timeout expires, instead of hanging.
        /// </summary>
        private Task<bool> VulkanEndedContextIsDeviceLoss() => Task.FromResult(DeviceLoss("ended", connection => connection.InjectUnboundRingFence()));

        private unsafe bool DeviceLoss(string kind, Action<VenusConnection> breakIt)
        {
            int contexts = Gpu.LiveContexts;
            using var vulkan = new HostVulkan();
            vulkan.SubmitAndWait(out VkResult healthy);
            var session = (VenusSession)Vulkan.Get<Instance>((ulong)vulkan.Instance).Session;
            breakIt(session.Connection);
            var watch = Stopwatch.StartNew();
            VkResult first = vulkan.CreateFence(out ulong fence);
            vulkan.SubmitAndWait(out VkResult submitted, out VkResult waited);
            long ms = watch.ElapsedMilliseconds;
            vulkan.Dispose();
            logger.LogInformation("vulkan ({Kind} context): before {Healthy}; then vkCreateFence {First}, vkQueueSubmit {Submitted}, vkWaitForFences {Waited} in {Ms} ms; " +
                "contexts after destroying the instance {Contexts} (before {Before})", kind, healthy, first, submitted, waited, ms, Gpu.LiveContexts, contexts);
            bool lostEverywhere = (first == VkResult.VK_ERROR_DEVICE_LOST || first == VkResult.VK_SUCCESS)
                                  && (submitted == VkResult.VK_ERROR_DEVICE_LOST || waited == VkResult.VK_ERROR_DEVICE_LOST)
                                  && (first == VkResult.VK_ERROR_DEVICE_LOST || waited == VkResult.VK_ERROR_DEVICE_LOST);
            return healthy == VkResult.VK_SUCCESS && lostEverywhere && Gpu.LiveContexts == contexts && ms < 3 * VirtioGpu.CommandTimeoutMilliseconds;
        }

        /// <summary>The host's own Vulkan, through the C entry points as an app reaches them: an instance, device, queue, command buffer and fence.</summary>
        private sealed unsafe class HostVulkan : IDisposable
        {
            public readonly nint Instance;
            private readonly nint _device, _queue, _commandBuffer;
            private readonly ulong _pool, _fence;
            private bool _disposed;

            public HostVulkan()
            {
                var info = new VkInstanceCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO };
                nint instance, physical, device, queue, buffer;
                Require(VulkanAbi.vkCreateInstance(&info, null, &instance));
                Instance = instance;
                uint count = 1;
                VulkanAbi.vkEnumeratePhysicalDevices(instance, &count, &physical);
                float priority = 1;
                var queueInfo = new VkDeviceQueueCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO, queueCount = 1, pQueuePriorities = &priority };
                var deviceInfo = new VkDeviceCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO, queueCreateInfoCount = 1, pQueueCreateInfos = &queueInfo };
                Require(VulkanAbi.vkCreateDevice(physical, &deviceInfo, null, &device));
                _device = device;
                VulkanAbi.vkGetDeviceQueue(device, 0, 0, &queue);
                _queue = queue;
                var poolInfo = new VkCommandPoolCreateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO,
                    flags = (uint)VkCommandPoolCreateFlagBits.VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT,
                };
                ulong pool;
                Require(VulkanAbi.vkCreateCommandPool(device, &poolInfo, null, &pool));
                _pool = pool;
                var allocate = new VkCommandBufferAllocateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, commandPool = pool, commandBufferCount = 1 };
                Require(VulkanAbi.vkAllocateCommandBuffers(device, &allocate, &buffer));
                _commandBuffer = buffer;
                Require(CreateFence(out _fence));
            }

            private static void Require(VkResult result)
            {
                if (result != VkResult.VK_SUCCESS)
                    throw new VulkanException(result, "vulkan self-test: setup failed: " + result);
            }

            public VkResult CreateFence(out ulong fence)
            {
                var info = new VkFenceCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_FENCE_CREATE_INFO };
                ulong created = 0;
                VkResult result = VulkanAbi.vkCreateFence(_device, &info, null, &created);
                fence = created;
                return result;
            }

            public void SubmitAndWait(out VkResult result) => SubmitAndWait(out VkResult submitted, out VkResult waited, out result);

            public void SubmitAndWait(out VkResult submitted, out VkResult waited) => SubmitAndWait(out submitted, out waited, out _);

            private void SubmitAndWait(out VkResult submitted, out VkResult waited, out VkResult both)
            {
                var begin = new VkCommandBufferBeginInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO };
                VulkanAbi.vkBeginCommandBuffer(_commandBuffer, &begin);
                VulkanAbi.vkEndCommandBuffer(_commandBuffer);
                ulong buffer = (ulong)_commandBuffer, fence = _fence;
                var submit = new VkSubmitInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_SUBMIT_INFO, commandBufferCount = 1, pCommandBuffers = &buffer };
                submitted = VulkanAbi.vkQueueSubmit(_queue, 1, &submit, fence);
                waited = VulkanAbi.vkWaitForFences(_device, 1, &fence, 1, ulong.MaxValue);
                VulkanAbi.vkResetFences(_device, 1, &fence);
                both = submitted != VkResult.VK_SUCCESS ? submitted : waited;
            }

            public void Dispose()
            {
                if (_disposed)
                    return;
                _disposed = true;
                VulkanAbi.vkDestroyInstance(Instance, null);
            }
        }
    }
}
