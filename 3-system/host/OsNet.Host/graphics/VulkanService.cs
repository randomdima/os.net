using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OsNet.Apps;
using OsNet.Drivers.Virtio;
using OsNet.Platform;
using OsNet.Vulkan;
using OsNet.Vulkan.Abi;
using OsNet.Vulkan.Backend;
using OsNet.Vulkan.FrontEnd;
using OsNet.Vulkan.Venus;

namespace OsNet.Host
{
    /// <summary>
    /// Puts the Vulkan front end in place (GPU-Plan.md V3, V4): the Venus backend when the GPU offers Venus (the AMD
    /// backend attaches itself when its driver's queues run, GPU-Device-Plan.md R9), the screen its
    /// swapchains present to, the loader library apps load by name, and release of an app's Vulkan objects when its scope
    /// ends. Without a GPU the library still loads, and vkCreateInstance answers VK_ERROR_INCOMPATIBLE_DRIVER, as a loader
    /// without drivers does. <c>Vulkan:BlobScanout=false</c> makes swapchains copy their frames instead of scanning them
    /// out in place, to compare the two.
    /// </summary>
    internal sealed class VulkanService(IServiceProvider services, ILogger<VulkanService> logger) : IHostedService, IAppResources
    {
        public string Kind => "Vulkan instances";

        public Task StartAsync(CancellationToken cancellationToken)
        {
            IGpuBackend backend = null;
            if (services.GetService(typeof(VirtioGpu)) is VirtioGpu gpu && gpu.FindCapset(VirtioGpuCapset.Venus) != null)
            {
                try
                {
                    var venus = new VenusBackend(gpu);
                    backend = venus;
                    logger.LogInformation("Vulkan on Venus (wire format {Wire}, vk.xml {Xml}), up to Vulkan {Version}", venus.Capset.WireFormatVersion,
                        VenusCapset.VulkanVersion(venus.Capset.VkXmlVersion), VenusCapset.VulkanVersion(VulkanAbi.ApiVersion));
                }
                catch (Exception e) when (e is NotSupportedException or VirtioGpuException)
                {
                    logger.LogWarning("No Vulkan backend: {Message}", e.Message);
                }
            }
            var configuration = (IConfiguration)services.GetService(typeof(IConfiguration));
            VulkanDriver.Current = new VulkanDriver(backend)
            {
                Screen = (ScreenService)services.GetService(typeof(ScreenService)),
                BlobScanout = configuration?.GetValue("Vulkan:BlobScanout", true) ?? true,
            };
            NativeLibraries.Register(VulkanLibrary.Names, VulkanLibrary.GetExport);
            // An AMD driver already running its queues (Gpu.Amd=queues at boot) gives its backend now (GPU-Device-Plan.md R9).
            ((AmdGpuService)services.GetService(typeof(AmdGpuService)))?.AttachVulkan(null);
            return Task.CompletedTask;
        }

        /// <summary>Instances left when the host stops go with the device reset.</summary>
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public int CountOwnedBy(int app) => VulkanDriver.Current?.CountOwnedBy(app) ?? 0;

        public int ReleaseOwnedBy(int app) => VulkanDriver.Current?.ReleaseOwnedBy(app) ?? 0;
    }
}
