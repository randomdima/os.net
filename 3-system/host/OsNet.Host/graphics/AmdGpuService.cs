using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OsNet.Drivers.Amd;
using OsNet.Drivers.Amd.Discovery;
using OsNet.Drivers.Amd.Display;
using OsNet.Drivers.Amd.Firmware;
using OsNet.Drivers.Amd.Gfx;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Probe;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Amd.Shaders;
using OsNet.Drivers.Hardware;
using OsNet.Drivers.Pci;
using OsNet.Vulkan.Amd;
using OsNet.Vulkan.FrontEnd;

namespace OsNet.Host
{
    /// <summary>
    /// The AMD GPU driver's place in the host (GPU-Device-Plan.md R5-R7): it starts the driver on the machine's AMD
    /// display controller when asked (<c>gpu amd start [--engines|--queues]</c>), or at boot with <c>Gpu.Amd=start</c>,
    /// <c>Gpu.Amd=engines</c> or <c>Gpu.Amd=queues</c>, and stops it with the host, which puts back every register it
    /// wrote before a reload or a reboot. It also keeps GPU-Device-Plan.md §4.3's marker: what earlier instances left in the GPU since the platform's
    /// last reset, handed to the next boot on a reload's command line (<see cref="PrepareForReload"/>). Since R9, a driver
    /// running its queues is the Vulkan front end's backend (<see cref="AmdBackend"/>), attached when the queues come up
    /// and detached, its apps' instances released, before the driver stops.
    /// </summary>
    /// <remarks>
    /// Not started by default until the bring-up has been verified on the device: every boot of the device image runs the
    /// device suites, which other work depends on. Without an AMD GPU (QEMU) it does and logs nothing.
    /// </remarks>
    internal sealed class AmdGpuService(IConfiguration configuration, ILoggerFactory loggers) : IHostedService, IReloadParticipant
    {
        /// <summary>The dry run's carve-out: room for the firmware framebuffer's reservation, the top's, the GART's table and a 4 MiB TMR.</summary>
        private const int DryRunCarveOutMiB = 32;

        /// <summary>The dry run's system-memory block: the IH's ring, the PSP's private buffer and the firmware images, with room to spare.</summary>
        private const ulong DryRunSystemMemoryBytes = 16UL << 20;

        private readonly Lock _lock = new Lock();
        private readonly ILogger _log = loggers.CreateLogger("OsNet.Drivers.Amd");
        private AmdGpu _gpu;
        private AmdBackend _vulkan;
        private ushort _deviceId;
        private string _failure;
        private GpuHandOff _handOff = GpuHandOffWord.Parse(configuration["Gpu:Amd:Previous"]);

        public AmdGpu Gpu
        {
            get
            {
                lock (_lock)
                    return _gpu;
            }
        }

        /// <summary>What earlier instances left in the GPU, as the next start and the next boot are told.</summary>
        public GpuHandOff HandOff
        {
            get
            {
                lock (_lock)
                    return _handOff;
            }
        }

        /// <summary>Brings the driver up, printing each exchange to <paramref name="output"/> too; false if it did not come up.</summary>
        /// <param name="queues">R7's kernel queues too, which need the engines.</param>
        /// <param name="afterUnload">Start the engines after an instance that unloaded them (Tech-Debt S114's try, <see cref="AmdGpuOptions.AfterUnload"/>).</param>
        public bool Start(TextWriter output, bool engines = false, bool queues = false, bool afterUnload = false)
        {
            engines |= queues;
            lock (_lock)
            {
                if (_gpu != null)
                {
                    output?.WriteLine("gpu: amd: already running (gpu amd stop first)");
                    return true;
                }
                PciFunctionInfo found = AmdGpuProbe.Find();
                if (found == null)
                {
                    output?.WriteLine("gpu: amd: no AMD display controller");
                    return false;
                }
                GpuFirmware firmware = null;
                if (engines && !LoadFirmware(output, out firmware))
                    return false;
                PciFunction function = PciFunction.Open(found.Address);
                if (function == null)
                {
                    _failure = $"{found.Address} is held by another driver (gpu flip or gpu probe running?)";
                    output?.WriteLine($"gpu: amd: {_failure}");
                    return false;
                }
                PciGpuHardware hardware = PciGpuHardware.Open(function);
                if (hardware == null)
                {
                    function.Dispose();
                    _failure = "no register BAR 5";
                    output?.WriteLine($"gpu: amd: {_failure}");
                    return false;
                }
                var options = new AmdGpuOptions
                {
                    Engines = engines, Queues = queues, Firmware = firmware, Previous = _handOff, SystemMemoryBytes = SystemMemoryBytes(), Present = Present(),
                    MonitorEdid = OsNet.Drivers.Display.FirmwareFramebuffer.ReadEdid(), AfterUnload = afterUnload,
                };
                try
                {
                    _gpu = AmdGpu.Start(hardware, line =>
                    {
                        _log.LogInformation("{Line}", line);
                        output?.WriteLine(line);
                    }, options);
                    // A warning, so the admin service lists it among the errors (GPU-Device-Plan.md R13a).
                    _gpu.Incidents.Raised += incident => _log.LogWarning("amdgpu: {Incident}", incident);
                    _failure = null;
                    _deviceId = found.DeviceId;
                    AttachVulkan(output);
                    return true;
                }
                catch (BringUpStoppedException e)
                {
                    _failure = e.Message;
                    _handOff = GpuHandOffWord.After(_handOff, e.Left);
                    _log.LogError("amdgpu: the bring-up stopped: {Reason}", e.Message);
                    return false;
                }
            }
        }


        /// <summary><c>Gpu.Amd.SystemMemoryMiB=N</c> on the command line, else <see cref="SystemMemoryHeap.DefaultBytes"/>.</summary>
        private ulong SystemMemoryBytes()
            => ulong.TryParse(configuration["Gpu:Amd:SystemMemoryMiB"], out ulong mib) && mib > 0 ? mib << 20 : SystemMemoryHeap.DefaultBytes;

        /// <summary>
        /// <c>Gpu.Amd.Present=copy</c> on the command line: the display's ports copy frames into the console's framebuffer
        /// and write no display register (GPU-Device-Plan.md R11's first step, and its fallback); else they flip.
        /// </summary>
        private PresentPath Present()
            => string.Equals(configuration["Gpu:Amd:Present"], "copy", StringComparison.OrdinalIgnoreCase) ? PresentPath.Copy : PresentPath.Flip;

        /// <summary>
        /// Makes the AMD backend the Vulkan front end's when the queues run and no other backend is (GPU-Device-Plan.md R9,
        /// §4.1: AMD with the 780M, Venus with virtio-gpu-gl). The front end may start after the driver: its service calls
        /// this again then.
        /// </summary>
        internal void AttachVulkan(TextWriter output)
        {
            lock (_lock)
            {
                if (_gpu?.Engines?.Queues == null || _vulkan != null || VulkanDriver.Current is not { } driver)
                    return;
                AmdBackend backend;
                try
                {
                    PipelineBundle bundle = PipelineBundle.Read(File.ReadAllBytes(PipelineBundle.SystemPath("gfx1103")));
                    backend = new AmdBackend(_gpu, bundle, new AmdBackendOptions { DeviceId = _deviceId, Log = line => _log.LogInformation("{Line}", line) });
                }
                catch (Exception e) when (e is IOException or FormatException or NotSupportedException)
                {
                    _log.LogWarning("amdgpu: no Vulkan backend: {Message}", e.Message);
                    output?.WriteLine($"gpu: amd: no Vulkan backend: {e.Message}");
                    return;
                }
                if (!driver.Attach(backend))
                {
                    backend.Dispose();
                    output?.WriteLine($"gpu: amd: Vulkan stays on {driver.Backend?.Name}");
                    return;
                }
                _vulkan = backend;
                _log.LogInformation("Vulkan on the AMD backend: {Pipelines} pipelines in the bundle, heaps {Local} MiB device-local and {Host} MiB host-cached",
                    backend.Bundle.Pipelines.Count, backend.DeviceLocalBytes >> 20, backend.HostBytes >> 20);
                output?.WriteLine($"gpu: amd: Vulkan on the AMD backend ({backend.Bundle.Pipelines.Count} pipelines in the bundle)");
            }
        }

        /// <summary>The backend away from the front end, every instance on it released (their work drained or reset, their memory back), before the driver stops.</summary>
        private void DetachVulkan(string reason)
        {
            AmdBackend backend;
            lock (_lock)
            {
                backend = _vulkan;
                _vulkan = null;
            }
            if (backend == null)
                return;
            int released = VulkanDriver.Current?.Detach(backend, reason) ?? 0;
            backend.Dispose();
            _log.LogInformation("Vulkan: the AMD backend detached ({Reason}), {Released} instances released", reason, released);
        }

        /// <param name="mode">How the engines stop: <see cref="EngineStopMode.Unload"/> is Tech-Debt S114's try (<c>gpu amd stop --unload</c>).</param>
        public void Stop(TextWriter output, EngineStopMode mode = EngineStopMode.Destroy)
        {
            DetachVulkan("the AMD driver stops");
            AmdGpu gpu;
            lock (_lock)
            {
                gpu = _gpu;
                _gpu = null;
            }
            if (gpu == null)
            {
                output?.WriteLine("gpu: amd: not running");
                return;
            }
            gpu.StopMode = mode;
            gpu.Dispose();
            lock (_lock)
                _handOff = GpuHandOffWord.After(_handOff, gpu.LeftBehind);
            output?.WriteLine($"gpu: amd: stopped, its registers put back{(gpu.Engines != null ? $"; the engines left {gpu.LeftBehind}" : "")}");
        }

        public string ReloadName => "amdgpu";

        /// <summary>The GPU stops before the devices it might reach in memory would.</summary>
        public int ReloadOrder => 0;

        /// <summary>
        /// Before a reload: stops the driver, so the state handed on is what its stop actually left, and returns the word
        /// for the new boot's command line (<c>Gpu.Amd.Previous=…</c>), or null when the GPU is as the firmware left it.
        /// </summary>
        public string PrepareForReload(TextWriter output)
        {
            if (Gpu != null)
                Stop(output);
            return GpuHandOffWord.Format(HandOff);
        }

        /// <summary>How long the dry run lets a hung queue's fence wait: the model answers at once or never.</summary>
        private static readonly TimeSpan DryRunHangTimeout = TimeSpan.FromMilliseconds(250);

        /// <summary>
        /// The whole sequence against the driver's model of the 780M (<see cref="SimulatedGpu"/>), never the GPU: every
        /// exchange as the device would see it, with <paramref name="queues"/> R7's checks (SDMA, the hand kernel, both hung
        /// queues recovered, bandwidth), then the stop. With <paramref name="fault"/>, one answer is made wrong.
        /// </summary>
        /// <param name="unload">Stop with <see cref="EngineStopMode.Unload"/> and start again after it, as Tech-Debt S114's device try does.</param>
        public bool DryRun(TextWriter output, bool engines, bool queues, string fault, bool unload = false)
        {
            engines |= queues;
            GpuFirmware firmware = null;
            if (engines && !LoadFirmware(output, out firmware))
                return false;
            var model = new SimulatedGpu(DryRunCarveOutMiB);
            try
            {
                if (fault != null && Inject(model, fault) is { } refusal)
                {
                    output.WriteLine($"gpu: amd dry-run: {refusal}");
                    return false;
                }
                var options = new AmdGpuOptions { Engines = engines, Queues = queues, Firmware = firmware, SystemMemoryBytes = DryRunSystemMemoryBytes };
                AmdGpu gpu;
                try
                {
                    gpu = AmdGpu.Start(model, output.WriteLine, options);
                }
                catch (BringUpStoppedException e)
                {
                    output.WriteLine($"gpu: amd dry-run: stopped: {e.Message}; {model.PspCommands.Count} PSP commands, {model.SmuMessagesSent.Count} SMU messages; " +
                                     $"{(model.Violations.Count == 0 ? "no protocol error" : string.Join("; ", model.Violations))}");
                    return false;
                }
                string checks = "";
                if (queues)
                {
                    model.Interrupted = () => gpu.Interrupts.Drain();
                    var outcomes = new List<QueueChecks.Outcome>();
                    try
                    {
                        outcomes.Add(QueueChecks.Sdma(gpu, 64 << 10));
                        outcomes.Add(QueueChecks.VectorAdd(gpu, 1024));
                        outcomes.Add(QueueChecks.Hang(gpu, HangQueue.Sdma, DryRunHangTimeout));
                        outcomes.Add(QueueChecks.Hang(gpu, HangQueue.Compute, DryRunHangTimeout));
                        outcomes.Add(QueueChecks.Bandwidth(gpu, 1 << 20));
                        // Last: the graphics ring has no reset of its own, so its hang is the mode-2 reset, after which
                        // the model's SDMA0 stays out of use as the 780M's did (Tech-Debt S119).
                        outcomes.Add(QueueChecks.Hang(gpu, HangQueue.Graphics, DryRunHangTimeout));
                    }
                    catch (Exception e) when (e is BringUpStoppedException or InvalidOperationException or TimeoutException)
                    {
                        output.WriteLine($"gpu: amd dry-run: a check stopped: {e.Message}");
                        outcomes.Add(new QueueChecks.Outcome(false, []));
                    }
                    foreach (QueueChecks.Outcome outcome in outcomes)
                    {
                        foreach (string line in outcome.Lines)
                            output.WriteLine($"  {line}");
                    }
                    int passed = outcomes.Count(o => o.Passed);
                    checks = $"queue checks {passed} of {outcomes.Count} passed ({model.Dispatches} dispatches, {model.InterruptsRaised} interrupts, " +
                             $"{model.SdmaQueueResets + model.SdmaSoftResets + model.ComputeQueueResets + model.PipeResets} queue resets, {model.ModeTwoResets} mode-2); ";
                    if (passed != outcomes.Count)
                        model.Violations.Add("a queue check failed");
                }
                foreach (string line in gpu.Describe())
                    output.WriteLine($"  {line}");
                if (unload && engines)
                    gpu.StopMode = EngineStopMode.Unload;
                gpu.Dispose();
                string again = "";
                if (unload && engines)
                {
                    try
                    {
                        AmdGpu second = AmdGpu.Start(model, output.WriteLine, new AmdGpuOptions
                        {
                            Engines = engines, Queues = queues, Firmware = firmware, Previous = gpu.LeftBehind, SystemMemoryBytes = DryRunSystemMemoryBytes, AfterUnload = true,
                        });
                        if (queues)
                        {
                            model.Interrupted = () => second.Interrupts.Drain();
                            QueueChecks.Outcome check = QueueChecks.VectorAdd(second, 1024);
                            foreach (string line in check.Lines)
                                output.WriteLine($"  {line}");
                            if (!check.Passed)
                                model.Violations.Add("the vector add after the second start failed");
                        }
                        second.Dispose();
                        again = $"started again after the unload and stopped, leaving {second.LeftBehind}; ";
                    }
                    catch (BringUpStoppedException e)
                    {
                        again = $"the start after the unload stopped: {e.Message}; ";
                        model.Violations.Add("no second start");
                    }
                }
                output.WriteLine($"gpu: amd dry-run: {(queues ? "queues running" : engines ? "engines running" : "running")}; {model.PspCommands.Count} PSP commands, {model.SmuMessagesSent.Count} SMU messages; " +
                                 $"{checks}stopped, leaving {gpu.LeftBehind}, {model.KeptBlocks} system-memory blocks kept; {again}" +
                                 $"{(model.Violations.Count == 0 ? "no protocol error" : string.Join("; ", model.Violations))}");
                return model.Violations.Count == 0;
            }
            finally
            {
                model.Free();
            }
        }

        /// <summary>
        /// One wrong answer for the dry run: <c>psp:COMMAND</c> (a non-zero status), <c>smu:MESSAGE</c> (rejected),
        /// <c>autoload</c>, <c>cp</c>; for the queues' hang checks, <c>sdma-reset</c> (the queue reset never completes, so
        /// the soft reset), <c>dequeue</c> (the compute queue never leaves its slot, so the pipe reset), <c>pipe</c> (the
        /// pipe stays dead, so mode 2). Two change the model's SDMA after a mode-2 reset from the device's answer (it never
        /// fetches): <c>sdma-after-mode2</c> (it works), <c>sdma-revives</c> (its soft reset brings it back).
        /// </summary>
        private static string Inject(SimulatedGpu model, string fault)
        {
            string[] parts = fault.Split(':', 2);
            switch (parts[0])
            {
                case "sdma-reset":
                    model.SdmaQueueResetFails = true;
                    return null;
                case "sdma-after-mode2":
                    model.SdmaStallsAfterModeTwo = false;
                    return null;
                case "sdma-revives":
                    model.SdmaSoftResetRevives = true;
                    return null;
                case "dequeue":
                    model.DequeueNeverCompletes = true;
                    return null;
                case "pipe":
                    model.DequeueNeverCompletes = true;
                    model.PipeResetFails = true;
                    return null;
                case "psp" when parts.Length == 2 && Enum.TryParse(parts[1], ignoreCase: true, out PspCommand command):
                    model.PspStatus[command] = 0xFFFF000A;
                    return null;
                case "smu" when parts.Length == 2 && Enum.TryParse(parts[1], ignoreCase: true, out SmuMessage message):
                    model.SmuAnswers[message] = SmuResults.CmdRejectedPrereq;
                    return null;
                case "autoload":
                    model.AutoloadNeverCompletes = true;
                    return null;
                case "cp":
                    model.CpNeverIdle = true;
                    return null;
                default:
                    return $"--fail={fault}: one of psp:{string.Join("|", Enum.GetNames<PspCommand>())}, smu:{string.Join("|", Enum.GetNames<SmuMessage>())}, autoload, cp, " +
                           "sdma-reset, dequeue, pipe, sdma-after-mode2, sdma-revives";
            }
        }

        /// <summary>The image's firmware for the device's versions (GC 11.0.1, MP0 13.0.4, SDMA0 6.0.1, R1), or false with the reason printed.</summary>
        private bool LoadFirmware(TextWriter output, out GpuFirmware firmware)
        {
            firmware = null;
            try
            {
                FirmwareStore store = FirmwareStore.Open();
                if (store == null)
                {
                    _failure = $"no {FirmwareStore.ImagePath}: the engines need the firmware device images carry";
                    output?.WriteLine($"gpu: amd: {_failure}");
                    return false;
                }
                firmware = GpuFirmware.Load(store, IpDiscoveryTable.Parse(SimulatedGpu.Discovery780m()));
                return true;
            }
            catch (InvalidDataException e)
            {
                _failure = e.Message;
                output?.WriteLine($"gpu: amd: firmware: {e.Message}");
                return false;
            }
        }

        /// <summary>The driver's state as lines: absent, not started (and why, after a failure), or running.</summary>
        public IEnumerable<string> Status()
        {
            AmdGpu gpu = Gpu;
            if (gpu != null)
                return _vulkan is { } vulkan ? gpu.Describe().Append(vulkan.Describe()) : gpu.Describe();
            PciFunctionInfo found = AmdGpuProbe.Find();
            if (found == null)
                return ["no AMD GPU"];
            return [$"{found}: not started{(_failure != null ? "; the last start stopped: " + _failure : "")} (gpu amd start [--engines|--queues], or Gpu.Amd=start|engines|queues at boot); " +
                    $"the GPU as earlier instances left it: {HandOff}"];
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            string mode = configuration["Gpu:Amd"];
            bool queues = string.Equals(mode, "queues", StringComparison.OrdinalIgnoreCase);
            bool engines = queues || string.Equals(mode, "engines", StringComparison.OrdinalIgnoreCase);
            if (engines || string.Equals(mode, "start", StringComparison.OrdinalIgnoreCase))
            {
                // Apps.Start's Vulkan apps start beside it: their instances wait for the backend (Tech-Debt B21).
                IDisposable starting = queues && AmdGpuProbe.Find() != null ? VulkanDriver.Current?.BackendStarting() : null;
                _ = Task.Run(() =>
                {
                    try
                    {
                        Start(null, engines, queues);
                    }
                    finally
                    {
                        starting?.Dispose();
                    }
                }, CancellationToken.None);
            }
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            if (Gpu != null)
                Stop(null);
            return Task.CompletedTask;
        }
    }
}
