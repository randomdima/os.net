using System;
using System.Threading;
using OsNet.Devices;
using OsNet.Drivers.Amd.Display;

namespace OsNet.Host
{
    internal sealed partial class ScreenService
    {
        /// <summary>The AMD driver's display while the driver runs and found the pipe the firmware lit; null otherwise (QEMU).</summary>
        private AmdDisplay AmdDisplay
            => (services.GetService(typeof(AmdGpuService)) as AmdGpuService)?.Gpu?.Display is { IsDisposed: false } display ? display : null;

        private TerminalService Terminal => services.GetService(typeof(TerminalService)) as TerminalService;

        /// <summary>
        /// A lease of the AMD driver's display (GPU-Device-Plan.md R11): a port on the pipe the firmware lit
        /// (<see cref="AmdScanoutPort"/>). Ending it stops its flips, shows the lease under it or the console's
        /// framebuffer, and only then frees the port's surfaces. With <see cref="PresentPath.Copy"/> frames are copied into
        /// the console's framebuffer, so the console stops drawing while a lease is shown and draws itself whole after.
        /// </summary>
        private sealed class AmdLease(ScreenService owner, AmdDisplay display, int app, bool yieldsToApps) : ScreenLease(app, yieldsToApps)
        {
            private AmdScanoutPort _port;
            private int _disposed;

            public override string Screen => "the AMD GPU's display";

            public override void Start()
            {
                Volatile.Write(ref _port, display.OpenPort());
                if (display.Path == PresentPath.Copy)
                    owner.Terminal?.PauseConsole();
            }

            public override void Suspend() => _port.Suspend();

            public override void Resume() => _port.Resume();

            public override void ShowConsole()
            {
                if (!display.IsDisposed)
                    display.ShowConsole();
                if (display.Path == PresentPath.Copy)
                    owner.Terminal?.ResumeConsole();
            }

            /// <remarks>A capture can come between the lease's registration and its <see cref="Start"/>: nothing to read yet.</remarks>
            public override ScreenCaptureResult? Capture(Span<uint> pixels, string source) => Volatile.Read(ref _port)?.Capture(pixels, source);

            public override int Width => _port.Width;
            public override int Height => _port.Height;
            public override bool CanScanOut => _port.CanScanOut;
            public override int RefreshMillihertz => _port.RefreshMillihertz;
            public override int RequestedWidth => _port.RequestedWidth;
            public override int RequestedHeight => _port.RequestedHeight;
            public override bool IsLost => Volatile.Read(ref _disposed) != 0 || _port.IsLost;
            public override int Errors => _port.Errors;
            public override long NextRefresh(long timestamp) => _port.NextRefresh(timestamp);
            public override uint Pack(uint rgb) => _port.Pack(rgb);
            public override Span<uint> Row(int y) => _port.Row(y);
            public override void Present(int x, int y, int width, int height) => _port.Present(x, y, width, height);
            public override void Show(ScanoutBuffer buffer, int x, int y, int width, int height) => _port.Show(buffer, x, y, width, height);

            public override event Action ModeRequested
            {
                add { }
                remove { }
            }

            public override bool ApplyRequestedMode() => false;

            public override void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;
                _port?.End();                                   // no flip after this
                owner.Ended(this);                              // the lease under it, or the console
                _port?.Release();                               // the surfaces, once the pipe is off them
            }
        }
    }
}
