using System;
using System.Threading;
using System.Threading.Tasks;
using OsNet.Devices;

namespace OsNet.Drivers.Virtio
{
    /// <summary>
    /// A virtio-gpu scanout as a display surface: a 2D resource of the size the display asks for, set on the scanout.
    /// Presenting transfers the damaged rectangle and flushes it. A mode change makes a resource of the new size, which
    /// replaces the old one on the scanout at the next present, once its consumer has drawn it.
    /// </summary>
    /// <remarks>
    /// Device failures while presenting are counted (<see cref="Errors"/>, <see cref="LastError"/>), never thrown: the
    /// console's writers must not fail because the screen did.
    /// </remarks>
    public sealed class VirtioGpuScanout : IDisplaySurface, IDisposable
    {
        private const int FallbackWidth = 1024;
        private const int FallbackHeight = 768;
        /// <summary>Largest mode accepted from the display information (16 MiB of pixels is 32 MiB of backing at 4 bytes).</summary>
        private const int MaxPixels = 4096 * 4096;

        private readonly VirtioGpu _gpu;
        private readonly int _index;
        private readonly Lock _lock = new Lock();
        private VirtioGpuResource _resource;
        private VirtioGpuResource _retiring;
        private VirtioGpuResource _shown;
        private bool _pendingScanout;
        private bool _closed;
        private long _presents;
        private long _presentedBytes;
        private int _errors;
        private int _modeChanges;
        private string _lastError;

        internal VirtioGpuScanout(VirtioGpu gpu, int index)
        {
            _gpu = gpu;
            _index = index;
            (int width, int height) = RequestedSize();
            _resource = gpu.CreateResource(width, height);
            _pendingScanout = true;
        }

        public int Width => _resource.Width;
        public int Height => _resource.Height;
        public int Index => _index;

        public long Presents => Interlocked.Read(ref _presents);
        public long PresentedBytes => Interlocked.Read(ref _presentedBytes);
        public int Errors => Volatile.Read(ref _errors);
        public int ModeChanges => Volatile.Read(ref _modeChanges);
        public string LastError => Volatile.Read(ref _lastError);

        /// <summary>Something other than the console is shown (<see cref="Show"/>): a lent screen.</summary>
        public bool IsLent
        {
            get
            {
                lock (_lock)
                    return _shown != null;
            }
        }

        /// <summary>B8G8R8X8 in memory: 0x00RRGGBB as a little-endian word.</summary>
        public uint Pack(uint rgb) => rgb & 0xFFFFFF;

        public Span<uint> Row(int y) => _resource.Row(y);

        public void Present(int x, int y, int width, int height)
        {
            lock (_lock)
            {
                if (_closed)
                    return;
                VirtioGpuResource resource = _resource;
                x = Math.Clamp(x, 0, resource.Width);
                y = Math.Clamp(y, 0, resource.Height);
                width = Math.Clamp(width, 0, resource.Width - x);
                height = Math.Clamp(height, 0, resource.Height - y);
                try
                {
                    if (_pendingScanout)
                    {
                        _gpu.Transfer(resource.Id, 0, 0, resource.Width, resource.Height, resource.Stride);
                        if (_shown == null)
                            _gpu.SetScanout(_index, resource.Id, 0, 0, resource.Width, resource.Height);
                        _pendingScanout = false;
                        RetireOld();
                        (x, y, width, height) = (0, 0, resource.Width, resource.Height);
                        _gpu.Flush(resource.Id, x, y, width, height);
                    }
                    else if (width > 0 && height > 0)
                    {
                        _gpu.TransferAndFlush(resource.Id, x, y, width, height, resource.Stride);
                    }
                    Interlocked.Increment(ref _presents);
                    Interlocked.Add(ref _presentedBytes, (long)width * height * 4);
                }
                catch (VirtioGpuException e)
                {
                    Failed(e);
                }
            }
        }

        public event Action ModeRequested;

        internal void OnModeRequested()
        {
            (int width, int height) = RequestedSize();
            if (width != Width || height != Height)
                ModeRequested?.Invoke();
        }

        public bool ApplyRequestedMode()
        {
            lock (_lock)
            {
                if (_closed)
                    return false;
                (int width, int height) = RequestedSize();
                if (width == _resource.Width && height == _resource.Height)
                    return false;
                VirtioGpuResource next;
                try
                {
                    next = _gpu.CreateResource(width, height);
                }
                catch (Exception e) when (e is VirtioGpuException or OutOfMemoryException)
                {
                    Failed(e);
                    return false;
                }
                RetireOld();
                _retiring = _resource;
                _resource = next;
                _pendingScanout = true;
                Interlocked.Increment(ref _modeChanges);
                return true;
            }
        }

        /// <summary>
        /// Shows <paramref name="other"/> on the scanout instead of this surface (a test image), or this surface again
        /// when null. Presents meanwhile update this surface without showing it.
        /// </summary>
        public void Show(VirtioGpuResource other)
        {
            lock (_lock)
            {
                if (_closed)
                    return;
                _shown = other;
                if (other == null)
                {
                    _pendingScanout = true;
                    Present(0, 0, Width, Height);
                }
                else
                {
                    _gpu.SetScanout(_index, other.Id, 0, 0, other.Width, other.Height);
                    _gpu.TransferAndFlush(other.Id, 0, 0, other.Width, other.Height, other.Stride);
                }
            }
        }

        /// <summary>
        /// While <paramref name="lender"/> is shown in the console's place (<see cref="Show"/>), shows the blob
        /// <paramref name="resourceId"/> in place instead (a swapchain image, scanned out without a copy). Completes once
        /// the device took it; faults if it refused it, or with <see cref="ObjectDisposedException"/> when the console
        /// has the scanout back, so a late frame never covers it.
        /// </summary>
        public ValueTask ShowBlobAsync(VirtioGpuResource lender, uint resourceId, VirtioGpuFormat format, int width, int height, int stride)
        {
            lock (_lock)
            {
                if (_closed || _shown != lender || lender == null)
                    return ValueTask.FromException(new ObjectDisposedException(nameof(VirtioGpuScanout), "virtio-gpu: the scanout is not lent to this presenter"));
                return _gpu.SetScanoutBlobAsync(_index, resourceId, format, width, height, stride);
            }
        }

        /// <summary>The previous mode's resource, once the scanout shows the new one.</summary>
        private void RetireOld()
        {
            VirtioGpuResource old = _retiring;
            _retiring = null;
            if (old != null)
                _gpu.Destroy(old);
        }

        private (int Width, int Height) RequestedSize()
        {
            DisplayMode mode = _gpu.Mode(_index);
            if (!mode.Enabled || mode.Width <= 0 || mode.Height <= 0 || (long)mode.Width * mode.Height > MaxPixels)
                return _resource != null ? (_resource.Width, _resource.Height) : (FallbackWidth, FallbackHeight);
            return (mode.Width, mode.Height);
        }

        private void Failed(Exception e)
        {
            Interlocked.Increment(ref _errors);
            Volatile.Write(ref _lastError, e.Message);
        }

        /// <summary>Disables the scanout and destroys its resources.</summary>
        public void Dispose()
        {
            lock (_lock)
            {
                if (_closed)
                    return;
                _closed = true;
                try
                {
                    _gpu.SetScanout(_index, 0, 0, 0, 0, 0);
                    RetireOld();
                    _gpu.Destroy(_resource);
                }
                finally
                {
                    _gpu.Closed(this);
                }
            }
        }
    }
}
