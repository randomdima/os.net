using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using OsNet.Devices;
using OsNet.Drivers.Display;
using OsNet.Drivers.Virtio;

namespace OsNet.Host
{
    /// <summary>
    /// <see cref="IScreen"/> over the virtio-gpu scanout the console draws on. A lease is a presentation port (GPU-Plan.md
    /// §4.0): a 2D resource of the scanout's size, set on the scanout in the console's place, which presenting transfers
    /// and flushes; or, with 3D and blobs, a blob shown in place (SET_SCANOUT_BLOB). The console keeps drawing on its own
    /// resource meanwhile, and is shown again, whole, when the lease ends. Without virtio-gpu, a lease is a port on the AMD
    /// driver's display while the driver runs (GPU-Device-Plan.md R11, <see cref="AmdLease"/>).
    /// </summary>
    /// <remarks>
    /// The system UI's lease (System-UI-Plan.md U5.3: the app <c>SystemUi:App</c> names, <c>desktop</c> by default) is
    /// handed over: another app that asks for the screen gets it, the system UI's lease is suspended meanwhile (what it
    /// shows is kept, not scanned out), and it is shown again when that app's lease ends. Other leases are exclusive.
    /// </remarks>
    internal sealed partial class ScreenService(IServiceProvider services, Microsoft.Extensions.Configuration.IConfiguration configuration) : IScreen
    {
        /// <summary>Without a refresh rate in the display's EDID: QEMU's displays refresh at about this.</summary>
        private const int DefaultRefreshMillihertz = 60_000;

        /// <summary>Where the screen's refresh clock starts: one clock for every presenter (GPU-Perf-Plan.md F2).</summary>
        private readonly long _clockOrigin = Stopwatch.GetTimestamp();
        /// <summary>Read from the EDID at first use; 0 until then.</summary>
        private int _refreshMillihertz;

        private readonly Lock _lock = new Lock();
        private ScreenLease _lease;
        /// <summary>The system UI's lease while another app has the screen.</summary>
        private ScreenLease _under;
        /// <summary>Apps <see cref="Back"/> took the screen from: they do not get it again (a presenter would take it back at once).</summary>
        private readonly HashSet<int> _sentBack = new HashSet<int>();

        private VirtioGpu Gpu => services.GetService(typeof(VirtioGpu)) as VirtioGpu;

        private string SystemUi => configuration["SystemUi:App"] ?? "desktop";

        /// <summary>Whether an app has the screen (a lease or a swapchain's): input goes to apps then (InputService).</summary>
        public bool IsLent => Volatile.Read(ref _lease) is { IsLost: false };

        /// <summary>The app whose lease is shown, which input goes to; 0 for none, or a lease the host took itself.</summary>
        public int Owner => Volatile.Read(ref _lease) is { IsLost: false } lease ? lease.Owner : 0;

        private string NameOf(int app) => app == 0 ? "the host" : (services.GetService(typeof(Apps.AppManager)) as Apps.AppManager)?.FindRunning(app)?.Name ?? $"app {app}";

        public (int Width, int Height) Mode
            => Gpu?.Scanout is { } scanout ? Requested(Gpu, scanout) : AmdDisplay is { } display ? (display.Width, display.Height) : (0, 0);

        /// <summary>
        /// virtio-gpu: the preferred mode's rate from the display's EDID (75 Hz from QEMU 11 under egl-headless), else 60 Hz;
        /// virtio-gpu reports no vertical blank, so a timer at this rate is the refresh (Tech-Debt S41). Read once. The AMD
        /// driver's display: the monitor's timing that the pipe runs, else the measured rate (<see cref="AmdDisplay.RefreshMillihertz"/>).
        /// </summary>
        public int RefreshMillihertz
        {
            get
            {
                if (Gpu == null && AmdDisplay is { RefreshMillihertz: > 0 } display)
                    return display.RefreshMillihertz;
                int rate = Volatile.Read(ref _refreshMillihertz);
                if (rate == 0)
                    Volatile.Write(ref _refreshMillihertz, rate = ReadRefreshMillihertz());
                return rate;
            }
        }

        private int ReadRefreshMillihertz()
        {
            try
            {
                if (Gpu is { HasEdid: true } gpu && Edid.TryRefreshMillihertz(gpu.GetEdid(0), out int rate) && rate is >= 10_000 and <= 1_000_000)
                    return rate;
            }
            catch (VirtioGpuException)
            {
            }
            return DefaultRefreshMillihertz;
        }

        private sealed record ParsedEdid(byte[] Bytes, EdidInfo Info);

        /// <summary>The virtio-gpu display's EDID as last read, parsed again only when it changed (QEMU's follows the window).</summary>
        private ParsedEdid _virtioEdid;

        /// <summary>The virtio-gpu display's EDID (QEMU's, which follows the window's size), else the monitor the AMD driver's pipe drives.</summary>
        public DisplayIdentity Display => Monitor?.Identity();

        /// <summary>What the display's EDID says, for <see cref="Display"/> and the shell's <c>display</c>; null when there is none.</summary>
        public EdidInfo Monitor
        {
            get
            {
                if (Gpu is { HasEdid: true } gpu)
                {
                    try
                    {
                        byte[] edid = gpu.GetEdid(gpu.Scanout?.Index ?? 0);
                        ParsedEdid cached = Volatile.Read(ref _virtioEdid);
                        if (cached == null || !cached.Bytes.AsSpan().SequenceEqual(edid))
                            Volatile.Write(ref _virtioEdid, cached = new ParsedEdid(edid, Edid.Parse(edid)));
                        return cached.Info;
                    }
                    catch (VirtioGpuException)
                    {
                        return null;
                    }
                }
                return Gpu == null ? AmdDisplay?.Monitor ?? FirmwareMonitor : null;
            }
        }

        private EdidInfo _firmwareMonitor;
        private bool _firmwareMonitorRead;

        /// <summary>The display the firmware lit, from the EDID it read (the nucleus keeps it): what the device's monitor is before a driver runs it.</summary>
        private EdidInfo FirmwareMonitor
        {
            get
            {
                if (!Volatile.Read(ref _firmwareMonitorRead))
                {
                    _firmwareMonitor = Edid.Parse(FirmwareFramebuffer.ReadEdid());
                    Volatile.Write(ref _firmwareMonitorRead, true);
                }
                return _firmwareMonitor;
            }
        }

        /// <summary>A grid of refreshes at <see cref="RefreshMillihertz"/> from the service's start.</summary>
        public long NextRefresh(long timestamp)
        {
            if (timestamp <= _clockOrigin)
                return _clockOrigin;
            long period = Stopwatch.Frequency * 1000 / RefreshMillihertz;
            return _clockOrigin + (timestamp - _clockOrigin + period - 1) / period * period;
        }

        private static (int Width, int Height) Requested(VirtioGpu gpu, VirtioGpuScanout scanout)
        {
            DisplayMode mode = gpu.Mode(scanout.Index);
            return mode.Enabled && mode.Width > 0 && mode.Height > 0 ? (mode.Width, mode.Height) : (scanout.Width, scanout.Height);
        }

        public IScreenLease TryAcquire()
        {
            // A lease whose port was taken away (the AMD driver stopped) ends here if its app has not ended it.
            if (Volatile.Read(ref _lease) is { IsLost: true } stale)
                stale.Dispose();
            int app = OsNet.Runtime.App.CurrentId;
            string name = NameOf(app);
            ScreenLease lease;
            if (Gpu is { Scanout: { } scanout } gpu)
                lease = new Lease(this, gpu, scanout, app, name == SystemUi);
            else if (AmdDisplay is { } display)
                lease = new AmdLease(this, display, app, name == SystemUi);
            else
                return null;
            lock (_lock)
            {
                ScreenLease shown = _lease;
                if (_sentBack.Contains(app) || (shown != null && !(shown.YieldsToApps && shown.Owner != app && _under == null)))
                    return null;
                if (shown != null)
                {
                    shown.Suspend();
                    _under = shown;
                    Nucleus.Log($"screen: handed from {NameOf(shown.Owner)} ({shown.Owner}) to {name} ({app}), {Environment.TickCount64} ms after boot\n");
                }
                _lease = lease;
                try
                {
                    lease.Start();
                    return lease;
                }
                catch
                {
                    _lease = _under;
                    _under = null;
                    _lease?.Resume();
                    throw;
                }
            }
        }

        /// <summary>What the shown lease shows (<see cref="ScreenCapture"/>); null when no lease is shown, so the console is.</summary>
        public ScreenCaptureResult? CaptureLease(Span<uint> pixels)
        {
            ScreenLease lease = Volatile.Read(ref _lease);
            return lease?.Capture(pixels, $"{NameOf(lease.Owner)}'s lease of {lease.Screen}");
        }

        /// <summary>The current lease, if any, is lost: its presenter finds the port gone; the console is shown again.</summary>
        public bool Revoke()
        {
            ScreenLease lease = Volatile.Read(ref _lease);
            lease?.Dispose();
            return lease != null;
        }

        /// <summary>
        /// Ctrl+Alt+Backspace (InputService): the shown lease ends, which shows what was under it: the system UI when the
        /// screen was handed over from it, the console otherwise.
        /// </summary>
        public void Back()
        {
            ScreenLease lease = Volatile.Read(ref _lease);
            if (lease == null)
                return;
            Nucleus.Log($"screen: {NameOf(lease.Owner)} ({lease.Owner}) loses the screen (Ctrl+Alt+Backspace)\n");
            if (lease.Owner != 0)
            {
                lock (_lock)
                    _sentBack.Add(lease.Owner);
            }
            lease.Dispose();
        }

        /// <summary>A lease ended: the lease under it is shown again, or the console.</summary>
        private void Ended(ScreenLease lease)
        {
            lock (_lock)
            {
                if (_under == lease)
                {
                    _under = null;                      // the system UI ended while another app had the screen
                    return;
                }
                if (_lease != lease)
                    return;
                _lease = _under;
                _under = null;
                if (_lease != null)
                {
                    Nucleus.Log($"screen: back to {NameOf(_lease.Owner)} ({_lease.Owner}), {Environment.TickCount64} ms after boot\n");
                    _lease.Resume();
                }
                else
                    lease.ShowConsole();
            }
        }

        /// <summary>What <see cref="ScreenService"/> does with a lease, whatever device shows it.</summary>
        private abstract class ScreenLease(int app, bool yieldsToApps) : IScreenLease
        {
            public int Owner => app;

            /// <summary>The system UI's: it yields to an app that asks, and is shown again after.</summary>
            public bool YieldsToApps => yieldsToApps;

            /// <summary>What the lease is of, for captures.</summary>
            public abstract string Screen { get; }

            /// <summary>Shows the lease in the console's place; throws if it cannot.</summary>
            public abstract void Start();

            /// <summary>Another app has the screen: presents are kept, not shown.</summary>
            public abstract void Suspend();

            /// <summary>Shown again: the newest frame it was given.</summary>
            public abstract void Resume();

            /// <summary>The lease ended with nothing under it: the console on the screen again.</summary>
            public abstract void ShowConsole();

            /// <summary>What the lease shows, or why it cannot be read; null once the lease ended.</summary>
            public abstract ScreenCaptureResult? Capture(Span<uint> pixels, string source);

            public abstract int Width { get; }
            public abstract int Height { get; }
            public abstract bool CanScanOut { get; }
            public abstract int RefreshMillihertz { get; }
            public abstract int RequestedWidth { get; }
            public abstract int RequestedHeight { get; }
            public abstract bool IsLost { get; }
            public abstract int Errors { get; }
            public abstract long NextRefresh(long timestamp);
            public abstract uint Pack(uint rgb);
            public abstract Span<uint> Row(int y);
            public abstract void Present(int x, int y, int width, int height);
            public abstract void Show(ScanoutBuffer buffer, int x, int y, int width, int height);
            public abstract event Action ModeRequested;
            public abstract bool ApplyRequestedMode();
            public abstract void Dispose();
        }

        private sealed class Lease(ScreenService owner, VirtioGpu gpu, VirtioGpuScanout scanout, int app, bool yieldsToApps) : ScreenLease(app, yieldsToApps)
        {
            private readonly Lock _lock = new Lock();
            private VirtioGpuResource _resource;
            /// <summary>A blob is shown in place: the 2D resource is set on the scanout again before a copy is presented.</summary>
            private bool _blobShown;
            private int _errors;
            private int _disposed;
            /// <summary>Another app has the screen: presents are kept, not shown (<see cref="Resume"/> shows the newest).</summary>
            private bool _suspended;
            private ScanoutBuffer _newest;

            public override string Screen => "the virtio-gpu scanout";

            public override void ShowConsole()
            {
                try
                {
                    scanout.Show(null);
                }
                catch (VirtioGpuException)
                {
                }
            }

            public override void Suspend()
            {
                lock (_lock)
                    _suspended = true;
            }

            /// <summary>Shown again: the newest buffer it showed (or presented while suspended), or its 2D resource whole.</summary>
            public override void Resume()
            {
                lock (_lock)
                {
                    _suspended = false;
                    if (IsLost)
                        return;
                    try
                    {
                        scanout.Show(_resource);                // the scanout takes a blob only from the resource lent to it
                        if (_blobShown && _newest.Resource != 0)
                            scanout.ShowBlob(_resource, (uint)_newest.Resource, VirtioGpuFormat.B8G8R8X8, _newest.Width, _newest.Height, _newest.Stride,
                                (0, 0, _newest.Width, _newest.Height));
                        else
                            gpu.TransferAndFlush(_resource.Id, 0, 0, _resource.Width, _resource.Height, _resource.Stride);
                    }
                    catch (Exception e) when (e is VirtioGpuException or ObjectDisposedException)
                    {
                        Interlocked.Increment(ref _errors);
                    }
                }
            }

            /// <summary>The lease's surface as last drawn, or why it cannot be read; null once the lease ended.</summary>
            public override ScreenCaptureResult? Capture(Span<uint> pixels, string source)
            {
                lock (_lock)
                {
                    if (IsLost)
                        return null;
                    if (_blobShown)
                        return new ScreenCaptureResult(ScreenCaptureStatus.Unreadable, _newest.Width, _newest.Height,
                            source + ": a frame shown in place from GPU memory (a blob), which is not read back");
                    VirtioGpuResource resource = _resource;
                    if ((long)resource.Width * resource.Height > pixels.Length)
                        return new ScreenCaptureResult(ScreenCaptureStatus.BufferTooSmall, resource.Width, resource.Height, source);
                    for (int y = 0; y < resource.Height; y++)
                    {
                        Span<uint> row = pixels.Slice(y * resource.Width, resource.Width);
                        resource.Row(y).CopyTo(row);
                        ScanoutRead.ToRgb(row, PixelLayout.Rgb);
                    }
                    return new ScreenCaptureResult(ScreenCaptureStatus.Captured, resource.Width, resource.Height, source);
                }
            }

            public override void Start()
            {
                (int width, int height) = Requested(gpu, scanout);
                _resource = gpu.CreateResource(width, height);
                scanout.ModeRequested += OnModeRequested;
                scanout.Show(_resource);
            }

            public override int Width => _resource.Width;
            public override int Height => _resource.Height;
            public override int Errors => Volatile.Read(ref _errors);
            public override bool IsLost => Volatile.Read(ref _disposed) != 0;
            public override bool CanScanOut => gpu.HasBlobs && gpu.Has3D;
            public override int RefreshMillihertz => owner.RefreshMillihertz;
            public override long NextRefresh(long timestamp) => owner.NextRefresh(timestamp);
            public override int RequestedWidth => Requested(gpu, scanout).Width;
            public override int RequestedHeight => Requested(gpu, scanout).Height;

            public override uint Pack(uint rgb) => rgb & 0xFFFFFF;

            public override Span<uint> Row(int y) => _resource.Row(y);

            public override void Present(int x, int y, int width, int height)
            {
                lock (_lock)
                {
                    if (IsLost)
                        return;
                    VirtioGpuResource resource = _resource;
                    x = Math.Clamp(x, 0, resource.Width);
                    y = Math.Clamp(y, 0, resource.Height);
                    width = Math.Clamp(width, 0, resource.Width - x);
                    height = Math.Clamp(height, 0, resource.Height - y);
                    if (width == 0 || height == 0)
                        return;
                    try
                    {
                        if (_blobShown && !_suspended)
                        {
                            scanout.Show(resource);
                            _blobShown = false;
                        }
                        else if (_suspended)
                            _blobShown = false;            // shown whole on resume
                        gpu.TransferAndFlush(resource.Id, x, y, width, height, resource.Stride);
                    }
                    catch (VirtioGpuException)
                    {
                        Interlocked.Increment(ref _errors);
                    }
                }
            }

            /// <summary>Sent under the lease's lock, waited for outside it, so presents and mode changes do not wait for the device's answer.</summary>
            public override void Show(ScanoutBuffer buffer, int x, int y, int width, int height)
            {
                if (buffer.Resource == 0 || buffer.Resource > uint.MaxValue || buffer.Format != ScanoutFormat.B8G8R8X8)
                    throw new ArgumentException("virtio-gpu: not a blob this scanout can show", nameof(buffer));
                VirtioGpuShow show;
                lock (_lock)
                {
                    if (IsLost)
                        throw new ObjectDisposedException(nameof(IScreenLease), "the screen's lease ended");
                    // After the lease's own surface was shown (copied presents), the whole blob is new to the display.
                    bool whole = !_blobShown;
                    _blobShown = true;
                    _newest = buffer;
                    if (_suspended)
                        return;
                    (int X, int Y, int Width, int Height) damage = Clip(x, y, width, height, buffer.Width, buffer.Height);
                    if (whole || damage.Width == 0 || damage.Height == 0)  // nothing changed: the buffer still changes, flushed whole
                        damage = (0, 0, buffer.Width, buffer.Height);
                    try
                    {
                        show = scanout.ShowBlob(_resource, (uint)buffer.Resource, VirtioGpuFormat.B8G8R8X8, buffer.Width, buffer.Height, buffer.Stride, damage);
                    }
                    catch (Exception e) when (e is VirtioGpuException or ObjectDisposedException)
                    {
                        Interlocked.Increment(ref _errors);
                        throw;
                    }
                }
                try
                {
                    show.Wait();
                }
                catch (Exception e) when (e is VirtioGpuException or TimeoutException)
                {
                    Interlocked.Increment(ref _errors);
                    throw;
                }
            }

            private static (int X, int Y, int Width, int Height) Clip(int x, int y, int width, int height, int boundsWidth, int boundsHeight)
            {
                int left = Math.Clamp(x, 0, boundsWidth), top = Math.Clamp(y, 0, boundsHeight);
                return (left, top, Math.Clamp(width, 0, boundsWidth - left), Math.Clamp(height, 0, boundsHeight - top));
            }

            public override event Action ModeRequested;

            private void OnModeRequested() => ModeRequested?.Invoke();

            /// <summary>The 2D resource follows the display's mode; a blob shown in place has its own size.</summary>
            public override bool ApplyRequestedMode()
            {
                lock (_lock)
                {
                    (int width, int height) = Requested(gpu, scanout);
                    if (IsLost || (width == _resource.Width && height == _resource.Height))
                        return false;
                    VirtioGpuResource old = _resource;
                    try
                    {
                        _resource = gpu.CreateResource(width, height);
                        if (!_blobShown)
                            scanout.Show(_resource);
                        gpu.Destroy(old);
                    }
                    catch (Exception e) when (e is VirtioGpuException or OutOfMemoryException)
                    {
                        Interlocked.Increment(ref _errors);
                        return false;
                    }
                    return true;
                }
            }

            public override void Dispose()
            {
                lock (_lock)
                {
                    if (Interlocked.Exchange(ref _disposed, 1) != 0)
                        return;
                    scanout.ModeRequested -= OnModeRequested;
                }
                owner.Ended(this);                              // shows what was under it before its resource goes
                lock (_lock)
                {
                    try
                    {
                        gpu.Destroy(_resource);
                    }
                    catch (VirtioGpuException)
                    {
                    }
                }
            }
        }
    }

    /// <summary>An app's view of the screen: the leases it took end with its scope.</summary>
    internal sealed class AppScreen(IScreen screen) : IScreen, IDisposable
    {
        private readonly List<IScreenLease> _leases = new List<IScreenLease>();

        public (int Width, int Height) Mode => screen.Mode;

        public int RefreshMillihertz => screen.RefreshMillihertz;

        public DisplayIdentity Display => screen.Display;

        public IScreenLease TryAcquire()
        {
            IScreenLease lease = screen.TryAcquire();
            if (lease != null)
            {
                lock (_leases)
                    _leases.Add(lease);
            }
            return lease;
        }

        public void Dispose()
        {
            lock (_leases)
            {
                foreach (IScreenLease lease in _leases)
                    lease.Dispose();
                _leases.Clear();
            }
        }
    }
}
