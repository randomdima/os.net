using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OsNet.Devices;
using OsNet.Drivers.Virtio;

namespace OsNet.Host
{
    /// <summary>
    /// <see cref="IScreen"/> over the virtio-gpu scanout the console draws on. A lease is a presentation port (GPU-Plan.md
    /// §4.0): a 2D resource of the scanout's size, set on the scanout in the console's place, which presenting transfers
    /// and flushes; or, with 3D and blobs, a blob shown in place (SET_SCANOUT_BLOB). The console keeps drawing on its own
    /// resource meanwhile, and is shown again, whole, when the lease ends.
    /// </summary>
    internal sealed class ScreenService(IServiceProvider services) : IScreen
    {
        /// <summary>virtio-gpu reports no refresh rate; QEMU's displays refresh at about this.</summary>
        private const int RefreshMillihertz = 60_000;

        private Lease _lease;

        private VirtioGpu Gpu => services.GetService(typeof(VirtioGpu)) as VirtioGpu;

        /// <summary>Whether an app has the screen (a lease or a swapchain's): input goes to apps then (InputService).</summary>
        public bool IsLent => Volatile.Read(ref _lease) != null;

        public (int Width, int Height) Mode => Gpu?.Scanout is { } scanout ? Requested(Gpu, scanout) : (0, 0);

        private static (int Width, int Height) Requested(VirtioGpu gpu, VirtioGpuScanout scanout)
        {
            DisplayMode mode = gpu.Mode(scanout.Index);
            return mode.Enabled && mode.Width > 0 && mode.Height > 0 ? (mode.Width, mode.Height) : (scanout.Width, scanout.Height);
        }

        public IScreenLease TryAcquire()
        {
            if (Gpu is not { } gpu || gpu.Scanout is not { } scanout)
                return null;
            var lease = new Lease(this, gpu, scanout);
            if (Interlocked.CompareExchange(ref _lease, lease, null) != null)
                return null;
            try
            {
                lease.Start();
                return lease;
            }
            catch
            {
                Volatile.Write(ref _lease, null);
                throw;
            }
        }

        /// <summary>The current lease, if any, is lost: its presenter finds the port gone; the console is shown again.</summary>
        public bool Revoke()
        {
            Lease lease = Volatile.Read(ref _lease);
            lease?.Dispose();
            return lease != null;
        }

        private sealed class Lease(ScreenService owner, VirtioGpu gpu, VirtioGpuScanout scanout) : IScreenLease
        {
            private readonly Lock _lock = new Lock();
            private VirtioGpuResource _resource;
            /// <summary>A blob is shown in place: the 2D resource is set on the scanout again before a copy is presented.</summary>
            private bool _blobShown;
            private int _errors;
            private int _disposed;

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
            public int RefreshMillihertz => ScreenService.RefreshMillihertz;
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
                        if (_blobShown)
                        {
                            scanout.Show(resource);
                            _blobShown = false;
                        }
                        gpu.TransferAndFlush(resource.Id, x, y, width, height, resource.Stride);
                    }
                    catch (VirtioGpuException)
                    {
                        Interlocked.Increment(ref _errors);
                    }
                }
            }

            public ValueTask ShowAsync(ScanoutBuffer buffer, CancellationToken cancellationToken = default)
            {
                if (buffer.Resource == 0 || buffer.Resource > uint.MaxValue || buffer.Format != ScanoutFormat.B8G8R8X8)
                    return ValueTask.FromException(new ArgumentException("virtio-gpu: not a blob this scanout can show", nameof(buffer)));
                lock (_lock)
                {
                    if (IsLost)
                        return ValueTask.FromException(new ObjectDisposedException(nameof(IScreenLease), "the screen's lease ended"));
                    _blobShown = true;
                    try
                    {
                        return scanout.ShowBlobAsync(_resource, (uint)buffer.Resource, VirtioGpuFormat.B8G8R8X8, buffer.Width, buffer.Height, buffer.Stride);
                    }
                    catch (Exception e) when (e is VirtioGpuException or ObjectDisposedException)
                    {
                        Interlocked.Increment(ref _errors);
                        return ValueTask.FromException(e);
                    }
                }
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
                    try
                    {
                        scanout.Show(null);
                        gpu.Destroy(_resource);
                    }
                    catch (VirtioGpuException)
                    {
                    }
                    finally
                    {
                        Interlocked.CompareExchange(ref owner._lease, null, this);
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
