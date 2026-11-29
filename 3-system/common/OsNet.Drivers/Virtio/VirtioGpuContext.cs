using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Virtio
{
    /// <summary>
    /// A virtio-gpu 3D context running one capset's protocol (Venus for GPU-Plan.md V3). Command buffers go to one of
    /// its rings, each a fence timeline (<see cref="Ring"/>): submitting returns the fence at once, and waiting for it
    /// blocks or awaits. Owns the blobs made in it: disposing waits for its rings, destroys them, then the context.
    /// </summary>
    /// <remarks>
    /// Venus retires ring 0's fences as soon as it has consumed the submission before them; rings 1 and up retire
    /// through a VkQueue bound to them (V3). A fence on a ring without one ends the context in the render server
    /// (virglrenderer 1.3: that fence retires, later ones never do, so they fail by the driver's timeout). Telling the
    /// owner its context is lost is the Vulkan front end's (V3: device loss).
    /// </remarks>
    public sealed class VirtioGpuContext : IDisposable
    {
        private readonly VirtioGpuFenceTimeline[] _rings = new VirtioGpuFenceTimeline[VirtioGpu.MaxRings];
        private int _disposed;
        private int _aborted;

        internal VirtioGpuContext(VirtioGpu gpu, uint id, uint capsetId, string name)
        {
            Gpu = gpu;
            Id = id;
            CapsetId = capsetId;
            Name = name;
        }

        public VirtioGpu Gpu { get; }
        public uint Id { get; }
        public uint CapsetId { get; }
        public string Name { get; }

        /// <summary>The blobs made in this context and not destroyed; guarded by the driver's object lock.</summary>
        internal List<VirtioGpuBlob> Blobs { get; } = new List<VirtioGpuBlob>();

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        /// <summary>Ring <paramref name="index"/>'s fence timeline, made on first use.</summary>
        public VirtioGpuFenceTimeline Ring(int index)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)VirtioGpu.MaxRings, nameof(index));
            VirtioGpuFenceTimeline ring = Volatile.Read(ref _rings[index]);
            if (ring != null)
                return ring;
            Interlocked.CompareExchange(ref _rings[index], new VirtioGpuFenceTimeline(index), null);
            return _rings[index];
        }

        /// <summary>Submits <paramref name="commands"/> (at most <see cref="VirtioGpu.MaxInlineSubmitBytes"/>, a multiple of 4) on <paramref name="ring"/>; returns its fence. Allocates nothing.</summary>
        public long Submit(ReadOnlySpan<byte> commands, int ring = 0)
        {
            ThrowIfUnusable(commands.Length);
            return Gpu.Submit(this, ring, commands);
        }

        /// <summary>Submits <paramref name="length"/> bytes of <paramref name="commands"/>, which must stay untouched until the returned fence completes.</summary>
        public long Submit(DmaBuffer commands, int offset, int length, int ring = 0)
        {
            ThrowIfUnusable(length);
            return Gpu.Submit(this, ring, commands, offset, length);
        }

        /// <summary>Submits and blocks until the device has run it; throws its ring's failure.</summary>
        public void SubmitAndWait(ReadOnlySpan<byte> commands, int ring = 0) => Ring(ring).Wait(Submit(commands, ring));

        /// <summary>Submits and completes when the device has run it; allocates nothing once warm.</summary>
        public ValueTask SubmitAsync(ReadOnlySpan<byte> commands, int ring = 0, CancellationToken cancellationToken = default)
            => Ring(ring).WaitAsync(Submit(commands, ring), cancellationToken);

        /// <summary>CTX_ATTACH_RESOURCE: lets this context's renderer use a resource made elsewhere (a guest blob).</summary>
        public void Attach(VirtioGpuBlob blob) => Gpu.AttachResource(this, blob.Id, attach: true);

        public void Detach(VirtioGpuBlob blob) => Gpu.AttachResource(this, blob.Id, attach: false);

        private void ThrowIfUnusable(int length)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (Volatile.Read(ref _aborted) != 0)
                throw new VirtioGpuException(0, "virtio-gpu: context " + Id + " was aborted");
            if (length <= 0 || length % 4 != 0)
                throw new ArgumentOutOfRangeException(nameof(length), "virtio-gpu: a command buffer is whole 32-bit words");
        }

        /// <summary>Waits (bounded by the driver's timeout) for what its rings have in flight; failures are its waiters' to see.</summary>
        internal void DrainRings()
        {
            foreach (VirtioGpuFenceTimeline ring in _rings)
            {
                if (ring == null || ring.CompletedFence >= ring.LastSubmitted)
                    continue;
                try
                {
                    ring.Wait(ring.LastSubmitted);
                }
                catch (Exception e) when (e is VirtioGpuException or TimeoutException)
                {
                }
            }
        }

        /// <summary>
        /// Its owner judged it lost (GPU-Plan.md V3, Tech-Debt S36): every ring fails what is in flight and every later
        /// wait, and nothing more may be submitted. Fences the device never answers keep their command slots.
        /// </summary>
        public void Abort(Exception failure)
        {
            Volatile.Write(ref _aborted, 1);
            foreach (VirtioGpuFenceTimeline ring in _rings)
                ring?.Fail(ring.LastSubmitted, failure);
        }

        /// <summary>The device was reset: its rings fail what is still in flight.</summary>
        internal void Abandon()
        {
            Volatile.Write(ref _disposed, 1);
            var stopped = new VirtioGpuException(0, "virtio-gpu: the device was reset; context " + Id + " is gone");
            foreach (VirtioGpuFenceTimeline ring in _rings)
                ring?.Fail(ring.LastSubmitted, stopped);
        }

        /// <summary>Waits for its rings, destroys its blobs, then the context on the device.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            Gpu.DestroyContext(this);
        }
    }
}
