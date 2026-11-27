using System.Diagnostics;
using Vortice.Vulkan;

namespace OsNet.Samples.Vulkan;

/// <summary>Each sample computes on the GPU and checks every result against the same computation on the CPU.</summary>
internal static unsafe class Samples
{
    public static bool VectorAdd(Gpu gpu)
    {
        const uint Count = 1 << 20;
        using GpuBuffer a = gpu.CreateBuffer(Count * 4, hostVisible: true);
        using GpuBuffer b = gpu.CreateBuffer(Count * 4, hostVisible: true);
        using GpuBuffer c = gpu.CreateBuffer(Count * 4, hostVisible: true);
        Span<float> av = a.As<float>(), bv = b.As<float>(), cv = c.As<float>();
        for (int i = 0; i < Count; i++)
        {
            av[i] = i * 0.5f;
            bv[i] = 2.0f - i * 0.25f;
        }
        cv.Fill(float.NaN);
        using Kernel kernel = gpu.CreateKernel(Shaders.VectorAdd, bindings: 3, pushConstantBytes: 4);
        kernel.Bind(0, a, b, c);
        using CommandRecorder recorder = gpu.CreateRecorder();
        uint count = Count;
        long start = Stopwatch.GetTimestamp();
        recorder.Begin();
        recorder.Dispatch(kernel, 0, &count, 4, (Count + 255) / 256);
        recorder.End();
        recorder.SubmitAndWait();
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        int wrong = 0;
        for (int i = 0; i < Count; i++)
        {
            if (BitConverter.SingleToInt32Bits(cv[i]) != BitConverter.SingleToInt32Bits(av[i] + bv[i]))
                wrong++;
        }
        Console.WriteLine($"vkcompute: add {Count} floats: {(wrong == 0 ? "matches the CPU" : wrong + " wrong")} ({ms:F2} ms on the GPU)");
        return wrong == 0;
    }

    public static bool Reduction(Gpu gpu)
    {
        const uint Count = 1 << 20;
        const uint Groups = 256;
        using GpuBuffer values = gpu.CreateBuffer(Count * 4, hostVisible: true);
        using GpuBuffer partial = gpu.CreateBuffer(Groups * 4, hostVisible: false);
        using GpuBuffer total = gpu.CreateBuffer(4, hostVisible: true);
        Span<uint> input = values.As<uint>();
        uint expected = 0;
        for (uint i = 0; i < Count; i++)
        {
            input[(int)i] = i * 2654435761u % 1000u;
            expected += input[(int)i];
        }
        total.As<uint>()[0] = 0xDEADBEEF;
        using Kernel kernel = gpu.CreateKernel(Shaders.Reduce, bindings: 2, pushConstantBytes: 4, sets: 2);
        kernel.Bind(0, values, partial);
        kernel.Bind(1, partial, total);
        using CommandRecorder recorder = gpu.CreateRecorder();
        uint count = Count, groups = Groups;
        long start = Stopwatch.GetTimestamp();
        recorder.Begin();
        recorder.Dispatch(kernel, 0, &count, 4, Groups);
        recorder.Dispatch(kernel, 1, &groups, 4, 1);
        recorder.End();
        recorder.SubmitAndWait();
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        uint sum = total.As<uint>()[0];
        Console.WriteLine($"vkcompute: reduce {Count} uints: sum {sum}, CPU {expected}: {(sum == expected ? "matches" : "differs")} ({ms:F2} ms on the GPU)");
        return sum == expected;
    }

    public static bool Mandelbrot(Gpu gpu)
    {
        MandelbrotView view = MandelbrotView.Of(-0.75, 0.0, 3.0, 640, 480, 256);
        using GpuBuffer image = gpu.CreateBuffer(view.Width * view.Height * 4, hostVisible: true);
        image.As<uint>().Fill(0xFFFFFFFF);
        using Kernel kernel = gpu.CreateKernel(Shaders.Mandelbrot, bindings: 1, pushConstantBytes: (uint)sizeof(MandelbrotView));
        kernel.Bind(0, image);
        using CommandRecorder recorder = gpu.CreateRecorder();
        long start = Stopwatch.GetTimestamp();
        recorder.Begin();
        recorder.Dispatch(kernel, 0, &view, (uint)sizeof(MandelbrotView), (view.Width + 15) / 16, (view.Height + 15) / 16);
        recorder.End();
        recorder.SubmitAndWait();
        double gpuMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var reference = new uint[view.Width * view.Height];
        start = Stopwatch.GetTimestamp();
        MandelbrotMath.Render(view, reference);
        double cpuMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Span<uint> pixels = image.As<uint>();
        int wrong = 0;
        for (int i = 0; i < reference.Length; i++)
            wrong += pixels[i] != reference[i] ? 1 : 0;
        Console.WriteLine($"vkcompute: mandelbrot {view.Width}x{view.Height}, {view.MaxIterations} iterations: {(wrong == 0 ? "every pixel matches the CPU" : wrong + " pixels differ")} " +
            $"(GPU {gpuMs:F2} ms, CPU {cpuMs:F0} ms)");
        return wrong == 0;
    }

    /// <summary>
    /// Baselines (GPU-Plan.md §4.5a): an empty submission and its fence through the whole stack, and a recorded dispatch
    /// submitted and waited for; median and p90, and what each iteration allocated on this thread (front end included,
    /// which runs on the caller's thread). Fails when steady-state iterations allocate.
    /// </summary>
    public static bool Bench(Gpu gpu, int iterations)
    {
        using CommandRecorder recorder = gpu.CreateRecorder();
        using GpuBuffer data = gpu.CreateBuffer(256 * 4, hostVisible: true);
        using Kernel kernel = gpu.CreateKernel(Shaders.VectorAdd, bindings: 3, pushConstantBytes: 4);
        kernel.Bind(0, data, data, data);
        uint* count = stackalloc uint[] { 256 };
        var times = new double[iterations];

        bool ok = true;
        ok &= Measure("vkQueueSubmit + fence (empty command buffer)", times, () =>
        {
            recorder.Begin();
            recorder.End();
            recorder.SubmitAndWait();
        });
        ok &= Measure("record + submit + fence (one dispatch)", times, () =>
        {
            recorder.Begin();
            recorder.Dispatch(kernel, 0, count, 4, 1);
            recorder.End();
            recorder.SubmitAndWait();
        });
        return ok;
    }

    private static bool Measure(string name, double[] times, Action iteration)
    {
        for (int i = 0; i < 50; i++)
            iteration();
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < times.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            iteration();
            times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Array.Sort(times);
        Console.WriteLine($"vkcompute bench: {name}: median {times[times.Length / 2]:F3} ms, p90 {times[times.Length * 9 / 10]:F3} ms, " +
            $"{allocated} B allocated over {times.Length}");
        return allocated == 0;
    }

    /// <summary>Keeps long dispatches in flight until a call fails: the app is stopped from outside (P6), its GPU work with it.</summary>
    public static int Loop(Gpu gpu)
    {
        MandelbrotView view = MandelbrotView.Of(-0.75, 0.0, 3.0, 1024, 1024, 20000);
        using GpuBuffer image = gpu.CreateBuffer(view.Width * view.Height * 4, hostVisible: false);
        using Kernel kernel = gpu.CreateKernel(Shaders.Mandelbrot, bindings: 1, pushConstantBytes: (uint)sizeof(MandelbrotView));
        kernel.Bind(0, image);
        using CommandRecorder recorder = gpu.CreateRecorder();
        Console.WriteLine("vkcompute: looping with GPU work in flight");
        for (long rounds = 0; ; rounds++)
        {
            try
            {
                recorder.Begin();
                for (int i = 0; i < 8; i++)
                    recorder.Dispatch(kernel, 0, &view, (uint)sizeof(MandelbrotView), (view.Width + 15) / 16, (view.Height + 15) / 16);
                recorder.End();
                recorder.SubmitAndWait();
            }
            catch (VulkanFailure e)
            {
                Console.WriteLine($"vkcompute: stopped after {rounds} rounds: {e.Message}");
                return e.Result == VkResult.ErrorDeviceLost ? 3 : 1;
            }
        }
    }
}
