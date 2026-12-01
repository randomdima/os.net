using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OsNet.Devices;
using OsNet.Drivers.Display;
using OsNet.Drivers.Virtio;
using OsNet.Platform;

namespace OsNet.Host
{
    /// <summary>
    /// Puts the console on a screen while the host runs (Tech-Debt R12): a virtio-gpu scanout when there is one, else
    /// the firmware framebuffer. The framebuffer is claimed either way, so the nucleus log stays on serial, or without
    /// serial the terminal shows it (<see cref="Terminal.Attach"/>); when the host
    /// stops, it goes back to the nucleus for its recovery shell, and the GPU driver's reset hands virtio-vga's screen
    /// back to its VGA side, where the nucleus draws.
    /// </summary>
    internal sealed class TerminalService(Terminal terminal, IServiceProvider services, ILogger<TerminalService> logger) : IHostedService
    {
        public const string FontPath = "/system/ter-v16n.psf";

        private FirmwareFramebuffer _framebuffer;
        private VirtioGpuScanout _scanout;
        private TextScreen _screen;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            byte[] font;
            try
            {
                font = File.ReadAllBytes(FontPath);
            }
            catch (IOException e)
            {
                logger.LogWarning("No console font ({Message}); the console stays on serial and the nucleus's screen", e.Message);
                return Task.CompletedTask;
            }
            _framebuffer = FirmwareFramebuffer.Claim();
            _scanout = OpenScanout();
            IDisplaySurface surface = (IDisplaySurface)_scanout ?? _framebuffer;
            if (surface == null)
            {
                logger.LogInformation("No framebuffer or GPU for the terminal; the console is serial only");
                return Task.CompletedTask;
            }
            _screen = TextScreen.Create(surface, font);
            if (_screen == null)
            {
                logger.LogWarning("The console font {Path} is not a PSF font; the console is serial only", FontPath);
                Release();
                return Task.CompletedTask;
            }
            terminal.Attach(_screen);
            logger.LogInformation("Terminal on the {Width}x{Height} {Display}, {Columns}x{Rows} cells", _screen.PixelWidth, _screen.PixelHeight,
                _scanout != null ? "virtio-gpu scanout" : "framebuffer", _screen.Columns, _screen.Rows);
            return Task.CompletedTask;
        }

        private VirtioGpuScanout OpenScanout()
        {
            try
            {
                return services.GetService<VirtioGpu>()?.OpenScanout();
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or OutOfMemoryException)
            {
                logger.LogWarning(e, "The GPU's scanout could not be opened; the terminal uses the framebuffer");
                return null;
            }
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            if (_screen != null)
            {
                terminal.Detach(_screen);
                _screen.Dispose();
                _screen = null;
            }
            Release();
            return Task.CompletedTask;
        }

        private void Release()
        {
            try
            {
                _scanout?.Dispose();
            }
            catch (IOException e)
            {
                logger.LogWarning(e, "Closing the GPU's scanout failed");
            }
            _scanout = null;
            _framebuffer?.Dispose();
            _framebuffer = null;
        }
    }
}
