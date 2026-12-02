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
    /// resource meanwhile, and is shown again, whole, when the lease ends.
    /// </summary>
    /// <remarks>
    /// The system UI's lease (System-UI-Plan.md U5.3: the app <c>SystemUi:App</c> names, <c>desktop</c> by default) is
    /// handed over: another app that asks for the screen gets it, the system UI's lease is suspended meanwhile (what it
    /// shows is kept, not scanned out), and it is shown again when that app's lease ends. Other leases are exclusive.
    /// </remarks>
    internal sealed class ScreenService(IServiceProvider services, Microsoft.Extensions.Configuration.IConfiguration configuration) : IScreen
    {
        /// <summary>Without a refresh rate in the display's EDID: QEMU's displays refresh at about this.</summary>
        private const int DefaultRefreshMillihertz = 60_000;

        /// <summary>Where the screen's refresh clock starts: one clock for every presenter (GPU-Perf-Plan.md F2).</summary>
        private readonly long _clockOrigin = Stopwatch.GetTimestamp();
        /// <summary>Read from the EDID at first use; 0 until then.</summary>
        private int _refreshMillihertz;

        private readonly Lock _lock = new Lock();
        private Lease _lease;
        /// <summary>The system UI's lease while another app has the screen.</summary>
        private Lease _under;
        /// <summary>Apps <see cref="Back"/> took the screen from: they do not get it again (a presenter would take it back at once).</summary>
        private readonly HashSet<int> _sentBack = new HashSet<int>();

        private VirtioGpu Gpu => services.GetService(typeof(VirtioGpu)) as VirtioGpu;

        private string SystemUi => configuration["SystemUi:App"] ?? "desktop";

        /// <summary>Whether an app has the screen (a lease or a swapchain's): input goes to apps then (InputService).</summary>
        public bool IsLent => Volatile.Read(ref _lease) != null;

        /// <summary>The app whose lease is shown, which input goes to; 0 for none, or a lease the host took itself.</summary>
        public int Owner => Volatile.Read(ref _lease)?.Owner ?? 0;

        private string NameOf(int app) => app == 0 ? "the host" : (services.GetService(typeof(Apps.AppManager)) as Apps.AppManager)?.FindRunning(app)?.Name ?? $"app {app}";

        public (int Width, int Height) Mode => Gpu?.Scanout is { } scanout ? Requested(Gpu, scanout) : (0, 0);

        /// <summary>
        /// The preferred mode's rate from the display's EDID (75 Hz from QEMU 11 under egl-headless), else 60 Hz. virtio-gpu
        /// reports no vertical blank, so a timer at this rate is the refresh (Tech-Debt S41). Read once.
        /// </summary>
        public int RefreshMillihertz
        {
            get
            {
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
            if (Gpu is not { } gpu || gpu.Scanout is not { } scanout)
                return null;
            int app = OsNet.Runtime.App.CurrentId;
            string name = NameOf(app);
            var lease = new Lease(this, gpu, scanout, app, name == SystemUi);
            lock (_lock)
            {
                Lease shown = _lease;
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
            Lease lease = Volatile.Read(ref _lease);
            return lease?.Capture(pixels, $"{NameOf(lease.Owner)}'s lease of the virtio-gpu scanout");
        }

        /// <summary>The current lease, if any, is lost: its presenter finds the port gone; the console is shown again.</summary>
        public bool Revoke()
        {
            Lease lease = Volatile.Read(ref _lease);
            lease?.Dispose();
            return lease != null;
        }

        /// <summary>
        /// Ctrl+Alt+Backspace (InputService): the shown lease ends, which shows what was under it: the system UI when the
        /// screen was handed over from it, the console otherwise.
        /// </summary>
        public void Back()
        {
            Lease lease = Volatile.Read(ref _lease);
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
        private void Ended(Lease lease, VirtioGpuScanout scanout)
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
                {
                    try
                    {
                        scanout.Show(null);
                    }
                    catch (VirtioGpuException)
                    {
                    }
                }
            }
        }

        private sealed class Lease(ScreenService owner, VirtioGpu gpu, VirtioGpuScanout scanout, int app, bool yieldsToApps) : IScreenLease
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

            public int Owner => app;

            public bool YieldsToApps => yieldsToApps;

            public void Suspend()
            {
                lock (_lock)
                    _suspended = true;
            }

            /// <summary>Shown again: the newest buffer it showed (or presented while suspended), or its 2D resource whole.</summary>
            public void Resume()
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
            public ScreenCaptureResult? Capture(Span<uint> pixels, string source)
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

            public void Start()
            {
                (int width, int height) = Requested(gpu, scanout);
                _resource = gpu.CreateResource(width, height);
                scanout.ModeRequested += OnModeRequested;
                scanout.Show(_resource);
            }

            public int Width => _resource.Width;
            public int Height => _resource.Height;
            public int Errors => Volatile.Read(ref _errors);
            public bool IsLost => Volatile.Read(ref _disposed) != 0;
            public bool CanScanOut => gpu.HasBlobs && gpu.Has3D;
            public int RefreshMillihertz => owner.RefreshMillihertz;
            public long NextRefresh(long timestamp) => owner.NextRefresh(timestamp);
            public int RequestedWidth => Requested(gpu, scanout).Width;
            public int RequestedHeight => Requested(gpu, scanout).Height;

            public uint Pack(uint rgb) => rgb & 0xFFFFFF;

            public Span<uint> Row(int y) => _resource.Row(y);

            public void Present(int x, int y, int width, int height)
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
            public void Show(ScanoutBuffer buffer, int x, int y, int width, int height)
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

            public event Action ModeRequested;

            private void OnModeRequested() => ModeRequested?.Invoke();

            /// <summary>The 2D resource follows the display's mode; a blob shown in place has its own size.</summary>
            public bool ApplyRequestedMode()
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

            public void Dispose()
            {
                lock (_lock)
                {
                    if (Interlocked.Exchange(ref _disposed, 1) != 0)
                        return;
                    scanout.ModeRequested -= OnModeRequested;
                }
                owner.Ended(this, scanout);                     // shows what was under it before its resource goes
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
