using System.Runtime.InteropServices;
using OsNet.Samples.Vulkan;
using Vortice.Vulkan;

// vkcompute [all|info|add|reduce|mandelbrot|bench [N]|memory [N]|loop]: Vulkan compute through Vortice.Vulkan.
string command = args.Length > 0 ? args[0] : "all";
try
{
    using var gpu = new Gpu("vkcompute");
    Console.WriteLine($"vkcompute: {gpu.Name}");
    switch (command)
    {
        case "info":
            return Info(gpu);
        case "add":
            return Samples.VectorAdd(gpu) ? 0 : 1;
        case "reduce":
            return Samples.Reduction(gpu) ? 0 : 1;
        case "mandelbrot":
            return Samples.Mandelbrot(gpu) ? 0 : 1;
        case "bench":
            return Samples.Bench(gpu, args.Length > 1 && int.TryParse(args[1], out int n) ? n : 1000) ? 0 : 1;
        case "memory":
            return Samples.MemoryBench(gpu, args.Length > 1 && int.TryParse(args[1], out int m) ? m : 200) ? 0 : 1;
        case "loop":
            return Samples.Loop(gpu);
        default:
            bool ok = Samples.VectorAdd(gpu) & Samples.Reduction(gpu) & Samples.Mandelbrot(gpu);
            Console.WriteLine(ok ? "vkcompute: all samples match the CPU" : "vkcompute: FAILED");
            return ok ? 0 : 1;
    }
}
catch (VulkanFailure e)
{
    Console.WriteLine("vkcompute: " + e.Message);
    return e.Result == VkResult.ErrorDeviceLost ? 3 : 2;
}
catch (InvalidOperationException e)
{
    Console.WriteLine("vkcompute: " + e.Message);
    return 2;
}

static unsafe int Info(Gpu gpu)
{
    VkPhysicalDeviceProperties properties;
    gpu.InstanceApi.vkGetPhysicalDeviceProperties(gpu.PhysicalDevice, &properties);
    var version = new VkVersion(properties.apiVersion);
    Console.WriteLine($"vkcompute: Vulkan {version.Major}.{version.Minor}.{version.Patch}, {properties.deviceType}, vendor 0x{properties.vendorID:x4} device 0x{properties.deviceID:x4}, " +
        $"max workgroup {properties.limits.maxComputeWorkGroupInvocations} invocations, queue family {gpu.QueueFamily}");
    VkPhysicalDeviceMemoryProperties memory;
    gpu.InstanceApi.vkGetPhysicalDeviceMemoryProperties(gpu.PhysicalDevice, &memory);
    for (int i = 0; i < memory.memoryTypeCount; i++)
        Console.WriteLine($"vkcompute: memory type {i}: heap {memory.memoryTypes[i].heapIndex}, {memory.memoryTypes[i].propertyFlags}");
    for (int i = 0; i < memory.memoryHeapCount; i++)
        Console.WriteLine($"vkcompute: memory heap {i}: {memory.memoryHeaps[i].size >> 20} MiB, {memory.memoryHeaps[i].flags}");
    return 0;
}
