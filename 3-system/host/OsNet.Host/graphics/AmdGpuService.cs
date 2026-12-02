using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OsNet.Drivers.Amd;
using OsNet.Drivers.Amd.Probe;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Hardware;
using OsNet.Drivers.Pci;

namespace OsNet.Host
{
    /// <summary>
    /// The AMD GPU driver's place in the host (GPU-Device-Plan.md R5): it starts the driver on the machine's AMD display
    /// controller when asked (<c>gpu amd start</c>), or at boot with <c>Gpu.Amd=start</c> on the command line, and stops
    /// it with the host, which puts back every register it wrote before a reload or a reboot.
    /// </summary>
    /// <remarks>
    /// Not started by default until the bring-up has been verified on the device: every boot of the device image runs the
    /// device suites, which other work depends on. Without an AMD GPU (QEMU) it does and logs nothing.
    /// </remarks>
    internal sealed class AmdGpuService(IConfiguration configuration, ILoggerFactory loggers) : IHostedService
    {
        private readonly Lock _lock = new Lock();
        private readonly ILogger _log = loggers.CreateLogger("OsNet.Drivers.Amd");
        private AmdGpu _gpu;
        private string _failure;

        public AmdGpu Gpu
        {
            get
            {
                lock (_lock)
                    return _gpu;
            }
        }

        /// <summary>Brings the driver up, printing each exchange to <paramref name="output"/> too; false if it did not come up.</summary>
        public bool Start(TextWriter output)
        {
            lock (_lock)
            {
                if (_gpu != null)
                {
                    output?.WriteLine("gpu: amd: already running");
                    return true;
                }
                PciFunctionInfo found = AmdGpuProbe.Find();
                if (found == null)
                {
                    output?.WriteLine("gpu: amd: no AMD display controller");
                    return false;
                }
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
                try
                {
                    _gpu = AmdGpu.Start(hardware, line =>
                    {
                        _log.LogInformation("{Line}", line);
                        output?.WriteLine(line);
                    });
                    _failure = null;
                    return true;
                }
                catch (BringUpStoppedException e)
                {
                    _failure = e.Message;
                    _log.LogError("amdgpu: the bring-up stopped: {Reason}", e.Message);
                    return false;
                }
            }
        }

        public void Stop(TextWriter output)
        {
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
            gpu.Dispose();
            output?.WriteLine("gpu: amd: stopped, its registers put back");
        }

        /// <summary>The driver's state as lines: absent, not started (and why, after a failure), or running.</summary>
        public IEnumerable<string> Status()
        {
            AmdGpu gpu = Gpu;
            if (gpu != null)
                return gpu.Describe();
            PciFunctionInfo found = AmdGpuProbe.Find();
            if (found == null)
                return ["no AMD GPU"];
            return [$"{found}: not started{(_failure != null ? "; the last start stopped: " + _failure : "")} (gpu amd start, or Gpu.Amd=start at boot)"];
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            if (string.Equals(configuration["Gpu:Amd"], "start", StringComparison.OrdinalIgnoreCase))
                _ = Task.Run(() => Start(null), CancellationToken.None);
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
