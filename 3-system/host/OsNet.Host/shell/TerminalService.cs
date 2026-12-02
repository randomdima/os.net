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
        /// <summary>Copies of the framebuffer without the console's lock before taking it (<see cref="TextScreen.Capture"/>).</summary>
        private const int UnlockedAttempts = 4;

        private FirmwareFramebuffer _framebuffer;
        private VirtioGpuScanout _scanout;
        private TextScreen _screen;

        /// <summary>The firmware framebuffer while the terminal holds it; null otherwise.</summary>
        public FirmwareFramebuffer Framebuffer => _framebuffer;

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

        /// <summary>
        /// What the console's surface shows (<see cref="ScreenCapture"/>): the framebuffer read in place, or the GPU
        /// scanout's resource as last drawn, which is what its presents transferred.
        /// </summary>
        public ScreenCaptureResult Capture(Span<uint> pixels)
        {
            TextScreen screen = Volatile.Read(ref _screen);
            VirtioGpuScanout scanout = _scanout;
            FirmwareFramebuffer framebuffer = _framebuffer;
            try
            {
                if (screen == null)
                    return new ScreenCaptureResult(ScreenCaptureStatus.NoScreen, 0, 0, "no console on a screen");
                if (scanout != null)
                {
                    const string source = "the console on the virtio-gpu scanout";
                    return scanout.IsLent
                        ? new ScreenCaptureResult(ScreenCaptureStatus.Unreadable, scanout.Width, scanout.Height, source + ": a test image is shown in its place")
                        : screen.Capture(pixels, (y, row) => ScanoutRead.ToRgb(CopyRow(scanout.Row(y), row), PixelLayout.Rgb), unlockedAttempts: 0, source);
                }
                return screen.Capture(pixels, framebuffer.ReadRow, UnlockedAttempts, "the console on the firmware framebuffer");
            }
            catch (ObjectDisposedException)
            {
                return new ScreenCaptureResult(ScreenCaptureStatus.NoScreen, 0, 0, "the console left the screen");
            }

            static Span<uint> CopyRow(Span<uint> source, Span<uint> destination)
            {
                source.CopyTo(destination);
                return destination[..source.Length];
            }
        }

        /// <summary>An app's frames are copied into the framebuffer the console draws on (GPU-Device-Plan.md R11's copy path): the console stops drawing.</summary>
        public void PauseConsole() => Volatile.Read(ref _screen)?.Pause();

        /// <summary>The console draws again, whole.</summary>
        public void ResumeConsole() => Volatile.Read(ref _screen)?.Resume();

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
