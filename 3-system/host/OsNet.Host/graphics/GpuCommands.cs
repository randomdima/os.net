using System;
using System.Diagnostics;
using System.Threading;
using System.Linq;
using System.Threading.Tasks;
using OsNet.Drivers.Amd.Discovery;
using OsNet.Drivers.Amd.Firmware;
using OsNet.Drivers.Amd.Probe;
using OsNet.Drivers.Display;
using OsNet.Drivers.Hardware;
using OsNet.Drivers.Virtio;

namespace OsNet.Host
{
    /// <summary>
    /// The shell's <c>gpu</c> command: the virtio-gpu's state, a test image, the cursor, waiting for a mode change, and
    /// presentation measurements (GPU-Plan.md V1); with 3D, the capsets, a Venus round trip, a blob check and
    /// submission measurements (V2).
    /// </summary>
    internal sealed partial class GpuCommands(IServiceProvider services)
    {
        /// <summary>Colour bars, left to right (SMPTE order, full intensity).</summary>
        private static readonly uint[] Bars = [0xFFFFFF, 0xFFFF00, 0x00FFFF, 0x00FF00, 0xFF00FF, 0xFF0000, 0x0000FF, 0x000000];

        private readonly Lock _lock = new Lock();
        private VirtioGpuResource _cursor;
        private VirtioGpu _cursorOwner;

        /// <summary>The session the command runs for (<see cref="Run"/>): its writer, the console's otherwise.</summary>
        [ThreadStatic]
        private static System.IO.TextWriter t_out;

        private static System.IO.TextWriter Out => t_out ?? Console.Out;

        public static void Help(System.IO.TextWriter output)
        {
            t_out = output;
            Out.WriteLine("  gpu [CMD]   the virtio-gpu: info; pattern [S]: colour bars for S s; cursor [hide];");
            Out.WriteLine("              wait-mode [S]: wait for the window to change size; bench: present timings;");
            Out.WriteLine("              3D: caps; venus: a Venus round trip; blob: map, write, read back; bench3d;");
            Out.WriteLine("              present [blob|copy]: how new swapchains present (scan out in place, or copy)");
            Out.WriteLine("              probe [--gc] [--save=PATH]: an AMD GPU's state as the firmware left it, read only");
            Out.WriteLine("              firmware: the image's AMD GPU firmware, each file checked and read");
            Out.WriteLine("              flip [--rounds=N] [--frames=N] [--hold=S] | status | restore: an AMD GPU's scanout flipped");
            Out.WriteLine("              to a second buffer and back, the vertical blank timed; status: what it shows; restore: the console again");
            Out.WriteLine("              amd [status|start|stop|irq [MS]|bench]: the AMD driver (GPU-Device-Plan R5): its state; bring-up");
            Out.WriteLine("              with each register exchange printed; stop, everything put back; the IH proven by the display's");
            Out.WriteLine("              line interrupt for MS ms; memory and register timings");
            t_out = null;
        }

        public void Run(string argument, System.IO.TextWriter output)
        {
            t_out = output;
            try
            {
                Run(argument);
            }
            finally
            {
                t_out = null;
            }
        }

        private void Run(string argument)
        {
            if (argument == "probe" || argument.StartsWith("probe ", StringComparison.Ordinal))
            {
                Probe(argument.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1..]);
                return;
            }
            if (argument.Trim() == "firmware")
            {
                Firmware();
                return;
            }
            if (argument == "amd" || argument.StartsWith("amd ", StringComparison.Ordinal))
            {
                Amd(argument.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1..]);
                return;
            }
            if (argument == "flip" || argument.StartsWith("flip ", StringComparison.Ordinal))
            {
                Flip(argument.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1..]);
                return;
            }
            var gpu = (VirtioGpu)services.GetService(typeof(VirtioGpu));
            if (gpu == null)
            {
                Out.WriteLine(AmdGpuProbe.Find() != null
                    ? "gpu: no virtio-gpu; an AMD GPU: gpu amd status"
                    : "gpu: no virtio-gpu (boot with dotnet run --project common/tools/qemu -- --gpu=2d)");
                return;
            }
            string[] words = argument.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string command = words.Length > 0 ? words[0] : "info";
            int seconds = words.Length > 1 && int.TryParse(words[1], out int s) ? s : 3;
            try
            {
                lock (_lock)
                {
                    switch (command)
                    {
                        case "info":
                            Info(gpu);
                            break;
                        case "pattern":
                            Pattern(gpu, seconds);
                            break;
                        case "cursor":
                            Cursor(gpu, hide: words.Length > 1 && words[1] == "hide");
                            break;
                        case "wait-mode":
                            WaitMode(gpu, words.Length > 1 ? seconds : 30);
                            break;
                        case "bench":
                            Bench(gpu);
                            break;
                        case "caps":
                            Capsets(gpu);
                            break;
                        case "venus":
                            Venus(gpu);
                            break;
                        case "blob":
                            Blob(gpu);
                            break;
                        case "bench3d":
                            Bench3D(gpu);
                            break;
                        case "present":
                            Present(words.Length > 1 ? words[1] : null);
                            break;
                        default:
                            Out.WriteLine($"gpu: unknown command {command}");
                            break;
                    }
                }
            }
            catch (Exception e) when (e is VirtioGpuException or NotSupportedException or OutOfMemoryException or TimeoutException)
            {
                Out.WriteLine($"gpu: {e.Message}");
            }
        }

        /// <summary>
        /// <c>gpu probe [--gc] [--save=PATH]</c>: GPU-Device-Plan.md R1's read-only probe of an AMD GPU, with the discovery
        /// table saved to PATH (under <c>/disk</c>) to fetch with <c>osnet-remote get</c>.
        /// </summary>
        private void Probe(string[] options)
        {
            bool readGc = Array.IndexOf(options, "--gc") >= 0;
            string save = Array.Find(options, o => o.StartsWith("--save=", StringComparison.Ordinal))?["--save=".Length..];
            if (Array.Exists(options, o => o != "--gc" && !o.StartsWith("--save=", StringComparison.Ordinal)))
            {
                Out.WriteLine("usage: gpu probe [--gc] [--save=PATH]");
                return;
            }
            OsNet.Drivers.Pci.PciFunctionInfo function = AmdGpuProbe.Find();
            if (function == null)
            {
                Out.WriteLine("gpu: no AMD display controller");
                return;
            }
            FirmwareFramebuffer framebuffer = ((TerminalService)services.GetService(typeof(TerminalService)))?.Framebuffer;
            FramebufferPlacement? placement = framebuffer == null ? null
                : new FramebufferPlacement(framebuffer.PhysicalAddress, framebuffer.Width, framebuffer.Height, framebuffer.Pitch, framebuffer);
            try
            {
                ProbeResult result = AmdGpuProbe.Run(function, placement, readGc, Out);
                if (save != null && result.DiscoveryTable != null)
                {
                    System.IO.File.WriteAllBytes(save, result.DiscoveryTable);
                    Out.WriteLine($"gpu: the discovery table's {result.DiscoveryTable.Length} bytes saved to {save}");
                }
            }
            catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
            {
                Out.WriteLine($"gpu: probe: {e.Message}");
            }
        }

        /// <summary>
        /// <c>gpu firmware</c>: the image's AMD GPU firmware (OS-Plan.md D70, GPU-Device-Plan.md R6), every file its
        /// manifest lists, checked against its SHA-256 and read as the driver reads it, with the images the PSP is sent.
        /// </summary>
        private static void Firmware()
        {
            FirmwareStore store;
            try
            {
                store = FirmwareStore.Open();
            }
            catch (System.IO.InvalidDataException e)
            {
                Out.WriteLine($"gpu: firmware: {e.Message}");
                return;
            }
            if (store == null)
            {
                Out.WriteLine($"gpu: firmware: none here (no {FirmwareStore.ImagePath}); device images carry it");
                return;
            }
            int refused = 0;
            long bytes = 0;
            foreach (string name in store.Names)
            {
                if (!FirmwareNames.TryParse(name, out FirmwareKind kind, out IpVersion version))
                {
                    Out.WriteLine($"  {name}: not a file the driver loads");
                    refused++;
                    continue;
                }
                try
                {
                    FirmwareImage image = store.Load(name, kind);
                    bytes += image.Bytes.Length;
                    string images = image.Regions.Count == 0
                        ? $"payload {image.Header.ucode_size_bytes} at {image.Header.ucode_array_offset_bytes}"
                        : string.Join(", ", image.Regions.Select(r => $"{r.Type} {r.Length} at {r.Offset}"));
                    Out.WriteLine($"  {name}: {kind} for {FirmwareNames.Block(kind)} {version}, header {image.HeaderVersion}, " +
                                  $"ucode {image.Header.ucode_version}, feature {image.FeatureVersion}: {images}");
                }
                catch (Exception e) when (e is System.IO.InvalidDataException or System.IO.IOException)
                {
                    Out.WriteLine($"  {name}: {e.Message}");
                    refused++;
                }
            }
            Out.WriteLine(refused == 0
                ? $"gpu: firmware: {store.Names.Count} files, {bytes} bytes, each as its manifest says"
                : $"gpu: firmware: {refused} of {store.Names.Count} files refused");
        }

        /// <summary>
        /// <c>gpu flip [--rounds=N] [--frames=N] [--hold=S] | status | restore</c>: GPU-Device-Plan.md R4 on an AMD GPU whose firmware
        /// lit the display (<see cref="FlipProbe"/>): the carve-out's census, the vertical blank, N flips to a second
        /// buffer and back per flip type, then the second buffer held S seconds; <c>restore</c> shows the console's
        /// framebuffer again if the pipe was left on another.
        /// </summary>
        private void Flip(string[] options)
        {
            int rounds = 10, frames = 300, holdSeconds = 0;
            FlipProbeMode mode = FlipProbeMode.Measure;
            foreach (string option in options)
            {
                bool ok = true;
                if (option == "restore")
                    mode = FlipProbeMode.Restore;
                else if (option == "status")
                    mode = FlipProbeMode.Status;
                else if (option.StartsWith("--rounds=", StringComparison.Ordinal))
                    ok = int.TryParse(option.AsSpan(9), out rounds) && rounds is > 0 and <= 1000;
                else if (option.StartsWith("--frames=", StringComparison.Ordinal))
                    ok = int.TryParse(option.AsSpan(9), out frames) && frames is > 1 and <= 100_000;
                else
                    ok = option.StartsWith("--hold=", StringComparison.Ordinal) && int.TryParse(option.AsSpan(7), out holdSeconds) && holdSeconds is >= 0 and <= 600;
                if (!ok)
                {
                    Out.WriteLine("usage: gpu flip [--rounds=N] [--frames=N] [--hold=S] | gpu flip status | gpu flip restore");
                    return;
                }
            }
            OsNet.Drivers.Pci.PciFunctionInfo function = AmdGpuProbe.Find();
            FirmwareFramebuffer framebuffer = ((TerminalService)services.GetService(typeof(TerminalService)))?.Framebuffer;
            if (function == null || framebuffer == null)
            {
                Out.WriteLine(function == null ? "gpu: no AMD display controller" : "gpu: no firmware framebuffer: the console is not on the GPU's scanout");
                return;
            }
            var lifetime = (Microsoft.Extensions.Hosting.IHostApplicationLifetime)services.GetService(typeof(Microsoft.Extensions.Hosting.IHostApplicationLifetime));
            var placement = new FramebufferPlacement(framebuffer.PhysicalAddress, framebuffer.Width, framebuffer.Height, framebuffer.Pitch, framebuffer);
            try
            {
                FlipProbe.Run(function, placement, mode, rounds, frames, TimeSpan.FromSeconds(holdSeconds),
                              lifetime?.ApplicationStopping ?? CancellationToken.None, Out);
            }
            catch (Exception e) when (e is TimeoutException or ArgumentException or System.IO.IOException)
            {
                Out.WriteLine($"gpu: flip: {e.Message}");
            }
        }

        private static void Info(VirtioGpu gpu)
        {
            Out.WriteLine($"  gpu0 at {gpu.Address}: {gpu.Scanouts} scanout(s), EDID {(gpu.HasEdid ? "yes" : "no")}, " +
                              $"{(gpu.UsesInterrupts ? "interrupts" : "polling")}");
            DisplayMode mode = gpu.Mode(0);
            Out.WriteLine($"  display 0 asks for {mode.Width}x{mode.Height}{(mode.Enabled ? "" : " (disabled)")}");
            byte[] edid = gpu.GetEdid(0);
            if (Edid.TryPreferredMode(edid, out int width, out int height))
                Out.WriteLine($"  edid: preferred {width}x{height}" + (Edid.TryRefreshMillihertz(edid, out int rate) ? $" at {rate / 1000.0:F2} Hz" : ""));
            VirtioGpuScanout scanout = gpu.Scanout;
            if (scanout != null)
                Out.WriteLine($"  scanout 0: {scanout.Width}x{scanout.Height}, {scanout.Presents} presents ({scanout.PresentedBytes >> 10} KiB), " +
                                  $"{scanout.ModeChanges} mode changes, {scanout.Errors} errors{(scanout.LastError != null ? " (last: " + scanout.LastError + ")" : "")}");
            Out.WriteLine($"  commands {gpu.Commands}, errors {gpu.Errors}, fences {gpu.CompletedFence}/{gpu.LastFence}, " +
                              $"cursor commands {gpu.CursorCommands} ({gpu.CursorDropped} dropped), display events {gpu.DisplayEvents}");
            if (!gpu.Has3D)
                return;
            Out.WriteLine($"  3D: context-init {(gpu.HasContextInit ? "yes" : "no")}, blobs {(gpu.HasBlobs ? "yes" : "no")}, capsets {string.Join(", ", gpu.Capsets.Select(c => c.Name))}");
            if (gpu.HostVisibleBar is { } bar)
                Out.WriteLine($"  host-visible: {gpu.HostVisibleBytes >> 20} MiB ({gpu.HostVisibleFree >> 20} MiB free) in BAR {bar.Index}: " +
                                  $"{bar.Size >> 20} MiB at 0x{bar.Address:x}{(bar.Is64Bit ? ", 64-bit" : "")}{(bar.Prefetchable ? ", prefetchable" : "")}");
            Out.WriteLine($"  contexts {gpu.LiveContexts}, blobs {gpu.LiveBlobs}, submissions {gpu.Submissions}");
            if (OsNet.Vulkan.FrontEnd.VulkanDriver.Current is { Backend: { } backend } vulkan)
                Out.WriteLine($"  vulkan on {backend.Name}: instances {vulkan.LiveInstances}, objects {vulkan.LiveObjects}, " +
                                  $"released with their apps {vulkan.ReleasedInstances}, invalid calls {vulkan.InvalidCalls}; swapchains {(vulkan.BlobScanout ? "scan out in place" : "copy")}");
        }

        private static void Present(string how)
        {
            if (OsNet.Vulkan.FrontEnd.VulkanDriver.Current is not { } vulkan)
            {
                Out.WriteLine("gpu: no Vulkan");
                return;
            }
            if (how is "blob" or "copy")
                vulkan.BlobScanout = how == "blob";
            Out.WriteLine($"gpu: new swapchains {(vulkan.BlobScanout ? "scan their images out in place (blob scanout)" : "copy their images into the screen's surface")}");
        }

        private static void Capsets(VirtioGpu gpu)
        {
            if (gpu.Capsets.Count == 0)
                Out.WriteLine("gpu: no capsets (a 2D device)");
            foreach (VirtioGpuCapset capset in gpu.Capsets)
            {
                Out.WriteLine($"  capset {capset.Id} {capset.Name}: version {capset.MaxVersion}, {capset.MaxSize} bytes");
                if (capset.Id == VirtioGpuCapset.Venus && VenusCapset.TryParse(gpu.GetCapset(capset.Id), out VenusCapset venus))
                    Out.WriteLine($"    venus: wire format {venus.WireFormatVersion}, vk.xml {VenusCapset.VulkanVersion(venus.VkXmlVersion)}, " +
                                      $"command serialization {venus.CommandSerializationSpecVersion}, venus protocol {venus.VenusProtocolSpecVersion}, " +
                                      $"blob id 0 {(venus.SupportsBlobId0 ? "yes" : "no")}, wait syncs {(venus.AllowVkWaitSyncs ? "yes" : "no")}, " +
                                      $"timelines {(venus.SupportsMultipleTimelines ? "yes" : "no")}, guest vram {(venus.UseGuestVram ? "yes" : "no")}");
            }
        }

        /// <summary>vkEnumerateInstanceVersion with its reply in a mapped host blob, sent directly and from the blob (<see cref="VenusProbe"/>).</summary>
        private static void Venus(VirtioGpu gpu)
        {
            using var probe = new VenusProbe(gpu);
            uint direct = probe.EnumerateDirect();
            uint indirect = probe.EnumerateThroughBlob();
            Out.WriteLine($"gpu: venus context {probe.Context.Id}: vkEnumerateInstanceVersion {VenusCapset.VulkanVersion(direct)} (submitted), " +
                              $"{VenusCapset.VulkanVersion(indirect)} (from the blob); reply blob {probe.Blob.Id} at 0x{probe.Blob.Offset:x} ({probe.Blob.Caching})");
        }

        /// <summary>A host blob written and read back through its mapping, unmapped, mapped again elsewhere: its contents are the host's.</summary>
        private static void Blob(VirtioGpu gpu)
        {
            using VirtioGpuContext context = gpu.CreateContext(VirtioGpuCapset.Venus, "shell blob");
            VirtioGpuBlob blob = gpu.CreateBlob(context, VirtioGpuBlobMemory.Host3D, VirtioGpuBlobFlags.Mappable, 4 << 20);
            VirtioGpuBlob spacer = gpu.CreateBlob(context, VirtioGpuBlobMemory.Host3D, VirtioGpuBlobFlags.Mappable, 4096);
            blob.Map();
            ulong first = blob.Offset;
            Span<byte> bytes = blob.Span(0, 4 << 20);
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = (byte)(i * 7 + (i >> 12));
            blob.Unmap();
            spacer.Map();
            blob.Map();
            bytes = blob.Span(0, 4 << 20);
            int wrong = 0;
            for (int i = 0; i < bytes.Length; i++)
                wrong += bytes[i] == (byte)(i * 7 + (i >> 12)) ? 0 : 1;
            Out.WriteLine($"gpu: blob {blob.Id} (4096 KiB, {blob.Caching}) written at 0x{first:x}, read back at 0x{blob.Offset:x}: " +
                              $"{(wrong == 0 ? "all bytes match" : wrong + " bytes differ")}");
        }

        /// <summary>Colour bars in a resource of their own, set on the scanout for a while, then the console again.</summary>
        private static void Pattern(VirtioGpu gpu, int seconds)
        {
            VirtioGpuScanout scanout = gpu.Scanout ?? throw new VirtioGpuException(0, "no scanout is open");
            VirtioGpuResource image = gpu.CreateResource(scanout.Width, scanout.Height);
            try
            {
                DrawBars(image);
                scanout.Show(image);
                Out.WriteLine($"gpu: pattern on screen {image.Width}x{image.Height}");
                Thread.Sleep(seconds * 1000);
            }
            finally
            {
                scanout.Show(null);
                gpu.Destroy(image);
            }
            Out.WriteLine("gpu: pattern done");
        }

        private static void DrawBars(VirtioGpuResource image)
        {
            for (int y = 0; y < image.Height; y++)
            {
                Span<uint> row = image.Row(y);
                for (int x = 0; x < row.Length; x++)
                    row[x] = Bars[x * Bars.Length / row.Length];
            }
        }

        /// <summary>Defines an arrow cursor and moves it to the middle of the screen; or hides it.</summary>
        private void Cursor(VirtioGpu gpu, bool hide)
        {
            if (_cursorOwner != gpu)
            {
                _cursor = null;                 // the host restarted: the old resource went with the old driver
                _cursorOwner = gpu;
            }
            if (hide)
            {
                gpu.UpdateCursor(0, null, 0, 0, 0, 0);
                WaitForCursor(gpu);
                Out.WriteLine("gpu: cursor hidden");
                return;
            }
            if (_cursor == null)
            {
                _cursor = gpu.CreateResource(VirtioGpu.CursorSize, VirtioGpu.CursorSize, VirtioGpuFormat.B8G8R8A8);
                PointerCursorService.Draw(PointerCursorService.Arrow, _cursor);
                gpu.Transfer(_cursor.Id, 0, 0, _cursor.Width, _cursor.Height, _cursor.Stride);
            }
            DisplayMode mode = gpu.Mode(0);
            int moves = 0;
            gpu.UpdateCursor(0, _cursor, 0, 0, 0, 0);
            for (int step = 1; step <= 20; step++)
            {
                if (gpu.MoveCursor(0, mode.Width / 2 * step / 20, mode.Height / 2 * step / 20))
                    moves++;
                Thread.Sleep(10);
            }
            bool consumed = WaitForCursor(gpu);
            Out.WriteLine($"gpu: cursor defined and moved {moves} times; {(consumed ? "all consumed" : "commands still pending")}, " +
                              $"{gpu.CursorDropped} dropped");
        }

        private static bool WaitForCursor(VirtioGpu gpu)
        {
            for (int i = 0; i < 200 && gpu.CursorPending > 0; i++)
                Thread.Sleep(10);
            return gpu.CursorPending == 0;
        }

        private static void WaitMode(VirtioGpu gpu, int seconds)
        {
            VirtioGpuScanout scanout = gpu.Scanout ?? throw new VirtioGpuException(0, "no scanout is open");
            int changes = scanout.ModeChanges;
            Out.WriteLine("gpu: waiting for a mode change");
            var clock = Stopwatch.StartNew();
            while (scanout.ModeChanges == changes && clock.ElapsedMilliseconds < seconds * 1000L)
                Thread.Sleep(20);
            Out.WriteLine(scanout.ModeChanges != changes
                ? $"gpu: mode {scanout.Width}x{scanout.Height} after {clock.ElapsedMilliseconds} ms"
                : $"gpu: no mode change within {seconds} s");
        }

        /// <summary>
        /// Present timings on a resource of the scanout's size, shown instead of the console meanwhile: the whole screen,
        /// one text row (16 lines), and drawing the whole screen then presenting it; with the bytes the presenting
        /// thread allocated, which must be none.
        /// </summary>
        private static void Bench(VirtioGpu gpu)
        {
            VirtioGpuScanout scanout = gpu.Scanout ?? throw new VirtioGpuException(0, "no scanout is open");
            VirtioGpuResource image = gpu.CreateResource(scanout.Width, scanout.Height);
            var times = new double[200];
            string[] results = new string[3];
            try
            {
                DrawBars(image);
                scanout.Show(image);
                int width = image.Width, height = image.Height, stride = image.Stride;
                results[0] = Measure("full-screen present", times.AsSpan(0, 100), width * height * 4,
                    () => gpu.TransferAndFlush(image.Id, 0, 0, width, height, stride));
                int y = height / 2;
                results[1] = Measure("one text row present", times.AsSpan(0, 200), width * 16 * 4,
                    () => gpu.TransferAndFlush(image.Id, 0, y, width, 16, stride));
                uint colour = 0;
                results[2] = Measure("draw and present full screen", times.AsSpan(0, 50), width * height * 4, () =>
                {
                    colour += 0x010101;
                    for (int row = 0; row < height; row++)
                        image.Row(row).Fill(colour);
                    gpu.TransferAndFlush(image.Id, 0, 0, width, height, stride);
                });
            }
            finally
            {
                scanout.Show(null);
                gpu.Destroy(image);
            }
            foreach (string result in results)
                Out.WriteLine(result);
        }

        /// <summary>
        /// Submission timings on a Venus context's ring 0 (GPU-Plan.md §4.5a baselines): a fenced submission waited for by
        /// blocking, through its awaitable polled, and awaited; a Venus command with its reply read from the mapped reply
        /// blob; mapping and unmapping a blob. With the bytes allocated, which must be none.
        /// </summary>
        private static void Bench3D(VirtioGpu gpu)
        {
            using var probe = new VenusProbe(gpu);
            VirtioGpuContext context = probe.Context;
            byte[] command = new byte[VenusCommands.EnumerateInstanceVersionBytes];
            VenusCommands.WriteEnumerateInstanceVersion(command, reply: false);
            VirtioGpuBlob blob = gpu.CreateBlob(context, VirtioGpuBlobMemory.Host3D, VirtioGpuBlobFlags.Mappable, 64 << 10);
            var times = new double[1000];
            string[] results =
            [
                Measure("submit and fence, blocking", times.AsSpan(0, 500), 0, () => context.SubmitAndWait(command)),
                Measure("submit and fence, awaitable polled", times.AsSpan(0, 400), 0, () =>
                {
                    ValueTask completion = context.SubmitAsync(command);
                    while (!completion.IsCompleted)
                        Thread.SpinWait(20);
                    completion.GetAwaiter().GetResult();
                }),
                Task.Run(() => MeasureAwaited(context, command, times)).GetAwaiter().GetResult(),
                Measure("venus command and reply", times.AsSpan(0, 300), 0, () => probe.EnumerateDirect()),
                Measure("blob map and unmap", times.AsSpan(0, 200), 0, () =>
                {
                    blob.Map();
                    blob.Unmap();
                }),
            ];
            foreach (string result in results)
                Out.WriteLine(result);
        }

        /// <summary>
        /// The awaited submission: its continuation resumes on a pool thread, so the bytes are the whole system's, and
        /// imprecise (a thread's allocation context counts whole when handed out). The polled measurement above takes
        /// the same pooled waiter path on one thread, where the count is exact; the thread hop itself is checked on stock
        /// .NET (VirtioGpuTests).
        /// </summary>
        private static async Task<string> MeasureAwaited(VirtioGpuContext context, byte[] command, double[] times)
        {
            long allocated = 0;
            for (int pass = 0; pass < 2; pass++)
            {
                allocated = GC.GetTotalAllocatedBytes();
                for (int i = 0; i < times.Length; i++)
                {
                    long started = Stopwatch.GetTimestamp();
                    await context.SubmitAsync(command);
                    times[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                }
                allocated = GC.GetTotalAllocatedBytes() - allocated;
            }
            Array.Sort(times);
            return $"gpu: bench: submit and fence, awaited: median {times[times.Length / 2]:F3} ms, p90 {times[times.Length * 9 / 10]:F3} ms " +
                   $"over {times.Length}; {allocated} B allocated by all threads";
        }

        private static string Measure(string what, Span<double> times, int bytes, Action present)
        {
            long allocated = 0;
            for (int pass = 0; pass < 2; pass++)            // the first warms up: tier-up, lazily made objects
            {
                allocated = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < times.Length; i++)
                {
                    long started = Stopwatch.GetTimestamp();
                    present();
                    times[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                }
                allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
            }
            times.Sort();
            double median = times[times.Length / 2];
            string rate = bytes == 0 ? "" : $"{bytes / 1048576.0 / (median / 1000):F0} MiB/s ";
            string size = bytes == 0 ? "" : $" ({bytes >> 10} KiB)";
            return $"gpu: bench: {what}{size}: median {median:F3} ms, p90 {times[times.Length * 9 / 10]:F3} ms, " +
                   $"{rate}over {times.Length}; {allocated} B allocated";
        }
    }
}
