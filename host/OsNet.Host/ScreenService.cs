using System;
using System.Collections.Generic;
using System.Threading;
using OsNet.Devices;
using OsNet.Drivers.Virtio;

namespace OsNet.Host
{
    /// <summary>
    /// <see cref="IScreen"/> over the virtio-gpu scanout the console draws on: a lease is a 2D resource of the scanout's
    /// size set on the scanout in the console's place; presenting transfers and flushes it. The console keeps drawing on
    /// its own resource meanwhile, and is shown again, whole, when the lease ends.
    /// </summary>
    internal sealed class ScreenService(IServiceProvider services) : IScreen
    {
        private int _leased;

        public IScreenLease TryAcquire()
        {
            if (services.GetService(typeof(VirtioGpu)) is not VirtioGpu gpu || gpu.Scanout is not { } scanout)
                return null;
            if (Interlocked.CompareExchange(ref _leased, 1, 0) != 0)
                return null;
            try
            {
                VirtioGpuResource resource = gpu.CreateResource(scanout.Width, scanout.Height);
                scanout.Show(resource);
                return new Lease(this, gpu, scanout, resource);
            }
            catch
            {
                Volatile.Write(ref _leased, 0);
                throw;
            }
        }

        private sealed class Lease(ScreenService owner, VirtioGpu gpu, VirtioGpuScanout scanout, VirtioGpuResource resource) : IScreenLease
        {
            private int _errors;
            private int _disposed;

            public int Width => resource.Width;
            public int Height => resource.Height;
            public int Errors => Volatile.Read(ref _errors);

            public uint Pack(uint rgb) => rgb & 0xFFFFFF;

            public Span<uint> Row(int y) => resource.Row(y);

            public void Present(int x, int y, int width, int height)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return;
                x = Math.Clamp(x, 0, Width);
                y = Math.Clamp(y, 0, Height);
                width = Math.Clamp(width, 0, Width - x);
                height = Math.Clamp(height, 0, Height - y);
                if (width == 0 || height == 0)
                    return;
                try
                {
                    gpu.TransferAndFlush(resource.Id, x, y, width, height, resource.Stride);
                }
                catch (VirtioGpuException)
                {
                    Interlocked.Increment(ref _errors);
                }
            }

            /// <summary>The lease keeps its size; the console follows the window when it gets the screen back.</summary>
            public event Action ModeRequested
            {
                add { }
                remove { }
            }

            public bool ApplyRequestedMode() => false;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;
                try
                {
                    scanout.Show(null);
                    gpu.Destroy(resource);
                }
                catch (VirtioGpuException)
                {
                }
                finally
                {
                    Volatile.Write(ref owner._leased, 0);
                }
            }
        }
    }

    /// <summary>An app's view of the screen: the leases it took end with its scope.</summary>
    internal sealed class AppScreen(IScreen screen) : IScreen, IDisposable
    {
        private readonly List<IScreenLease> _leases = new List<IScreenLease>();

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
