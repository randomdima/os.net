using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Virtio
{
    /// <summary>
    /// virtio-gpu's 3D side (virtio spec 5.7.6.7–5.7.6.9, GPU-Plan.md V2): capability sets, contexts initialised with a
    /// capset, command buffers submitted to a context ring with a fence per submission, and blob resources, which the
    /// host-visible shared memory region shows to the CPU once mapped.
    /// </summary>
    public sealed unsafe partial class VirtioGpu
    {
        /// <summary>VIRTIO_GPU_SHM_ID_HOST_VISIBLE: the region blobs are mapped into.</summary>
        private const byte SharedMemoryHostVisible = 1;
        private const int MaxCapsets = 16;
        /// <summary>A context's rings: ring_idx is a byte, and virglrenderer keeps 64 timelines per context.</summary>
        public const int MaxRings = 64;
        /// <summary>The largest command buffer a submission carries in its slot; larger ones come from the caller's DMA memory.</summary>
        public const int MaxInlineSubmitBytes = ResponseOffset - HeaderBytes - 8;
        private const int OverdueScanMilliseconds = 250;
        private const int IdleScanMilliseconds = 1000;
        private const ulong HostVisibleAlignment = 4096;

        private const uint CommandGetCapsetInfo = 0x0108;
        private const uint CommandGetCapset = 0x0109;
        private const uint CommandResourceCreateBlob = 0x010C;
        private const uint CommandContextCreate = 0x0200;
        private const uint CommandContextDestroy = 0x0201;
        private const uint CommandContextAttachResource = 0x0202;
        private const uint CommandContextDetachResource = 0x0203;
        private const uint CommandSubmit3D = 0x0207;
        private const uint CommandResourceMapBlob = 0x0208;
        private const uint CommandResourceUnmapBlob = 0x0209;
        private const uint ResponseCapsetInfo = 0x1102;
        private const uint ResponseCapset = 0x1103;
        private const uint ResponseMapInfo = 0x1106;
        private const int BlobRequestBytes = HeaderBytes + 32;
        private const int MaxBlobEntries = (ResponseOffset - BlobRequestBytes) / 16;

        private readonly VirtioSharedMemory? _hostVisible;
        private readonly DeviceMemory[] _hostVisibleViews = new DeviceMemory[3];
        private RangeAllocator _hostVisibleRanges;
        private readonly Lock _objectsLock = new Lock();
        private readonly Lock _submitLock = new Lock();
        private readonly List<VirtioGpuContext> _contexts = new List<VirtioGpuContext>();
        private readonly List<VirtioGpuBlob> _blobs = new List<VirtioGpuBlob>();
        private int _nextContextId;
        private int _submissionsInFlight;
        private long _submissions;

        /// <summary>The capability sets the device offers (GET_CAPSET_INFO for each index), read at start.</summary>
        public IReadOnlyList<VirtioGpuCapset> Capsets { get; }

        /// <summary>The host-visible shared memory region's size; 0 without one (no blob mapping).</summary>
        public ulong HostVisibleBytes => _hostVisible?.Length ?? 0;

        /// <summary>The BAR the host-visible region lives in, as the firmware placed it.</summary>
        public PciBar? HostVisibleBar => _hostVisible is { } region ? _pci.Bar(region.Bar) : null;

        /// <summary>Bytes of the host-visible region not mapped by a blob.</summary>
        public ulong HostVisibleFree
        {
            get
            {
                lock (_objectsLock)
                    return _hostVisibleRanges?.FreeBytes ?? HostVisibleBytes & ~(HostVisibleAlignment - 1);
            }
        }

        /// <summary>Context submissions sent to the device so far.</summary>
        public long Submissions => Interlocked.Read(ref _submissions);

        /// <summary>Live contexts and blobs (created and not destroyed).</summary>
        public int LiveContexts
        {
            get
            {
                lock (_objectsLock)
                    return _contexts.Count;
            }
        }

        public int LiveBlobs
        {
            get
            {
                lock (_objectsLock)
                {
                    int count = _blobs.Count;
                    foreach (VirtioGpuContext context in _contexts)
                        count += context.Blobs.Count;
                    return count;
                }
            }
        }

        private VirtioGpuCapset[] ReadCapsetInfo(int count)
        {
            var capsets = new VirtioGpuCapset[count];
            for (int i = 0; i < count; i++)
            {
                Slot slot = Begin(CommandGetCapsetInfo, HeaderBytes + 8);
                try
                {
                    *(uint*)(slot.Request + HeaderBytes) = (uint)i;
                    Run(slot, ResponseCapsetInfo, HeaderBytes + 16);
                    uint* info = (uint*)(slot.Response + HeaderBytes);
                    capsets[i] = new VirtioGpuCapset(info[0], info[1], info[2]);
                }
                finally
                {
                    Release(slot);
                }
            }
            return capsets;
        }

        /// <summary>The capset with <paramref name="id"/> the device offers, if any.</summary>
        public VirtioGpuCapset? FindCapset(uint id)
        {
            foreach (VirtioGpuCapset capset in Capsets)
            {
                if (capset.Id == id)
                    return capset;
            }
            return null;
        }

        /// <summary>GET_CAPSET: the capability set's data at <paramref name="version"/> (at most its maximum).</summary>
        /// <exception cref="VirtioGpuException">The device does not offer it.</exception>
        public byte[] GetCapset(uint id, uint version = 0)
        {
            uint size = FindCapset(id)?.MaxSize ?? throw new VirtioGpuException(VirtioGpuException.InvalidParameter, "virtio-gpu: no capset " + id);
            int responseBytes = HeaderBytes + (int)size;
            DmaBuffer extra = responseBytes > SlotResponseBytes ? DmaBuffer.Allocate(responseBytes - SlotResponseBytes) : null;
            Slot slot = Begin(CommandGetCapset, HeaderBytes + 8);
            try
            {
                *(uint*)(slot.Request + HeaderBytes) = id;
                *(uint*)(slot.Request + HeaderBytes + 4) = version;
                Submit(slot, Math.Min(responseBytes, SlotResponseBytes), extraResponsePhysical: extra?.Physical ?? 0, extraResponseBytes: (uint)(extra?.Length ?? 0));
                _control.Notify();
                Finish(slot, ResponseCapset);
                var data = new byte[size];
                int inSlot = Math.Min((int)size, SlotResponseBytes - HeaderBytes);
                new ReadOnlySpan<byte>(slot.Response + HeaderBytes, inSlot).CopyTo(data);
                extra?.Span[..((int)size - inSlot)].CopyTo(data.AsSpan(inSlot));
                return data;
            }
            finally
            {
                Release(slot);
                if (!slot.Retired)
                    extra?.Dispose();
            }
        }

        /// <summary>
        /// CTX_CREATE: a context running <paramref name="capsetId"/>'s protocol (VIRTIO_GPU_F_CONTEXT_INIT), e.g.
        /// <see cref="VirtioGpuCapset.Venus"/>. It is the caller's until disposed; the driver releases it when it stops.
        /// </summary>
        /// <remarks>
        /// The device does not answer a context it could not create with an error (QEMU ignores virglrenderer's
        /// result): such a context fails its first blob or fenced submission instead.
        /// </remarks>
        public VirtioGpuContext CreateContext(uint capsetId, string name)
        {
            if (!Has3D || !HasContextInit)
                throw new NotSupportedException("virtio-gpu: no 3D contexts (the device lacks VIRGL or CONTEXT_INIT)");
            uint id = (uint)Interlocked.Increment(ref _nextContextId);
            Slot slot = Begin(CommandContextCreate, HeaderBytes + 8 + 64, id);
            try
            {
                int length = Math.Min(name.Length, 63);
                *(uint*)(slot.Request + HeaderBytes) = (uint)length;
                *(uint*)(slot.Request + HeaderBytes + 4) = capsetId & 0xFF;     // VIRTIO_GPU_CONTEXT_INIT_CAPSET_ID_MASK
                for (int i = 0; i < length; i++)
                    slot.Request[HeaderBytes + 8 + i] = (byte)(name[i] < 0x80 ? name[i] : '?');
                Run(slot, ResponseOk, HeaderBytes);
            }
            finally
            {
                Release(slot);
            }
            var context = new VirtioGpuContext(this, id, capsetId, name);
            lock (_objectsLock)
                _contexts.Add(context);
            return context;
        }

        /// <summary>Waits for the context's rings, destroys its blobs, then CTX_DESTROY.</summary>
        internal void DestroyContext(VirtioGpuContext context)
        {
            lock (_objectsLock)
            {
                if (!_contexts.Remove(context))
                    return;
            }
            if (_disposed)
                return;
            context.DrainRings();
            VirtioGpuBlob[] blobs;
            lock (_objectsLock)
                blobs = context.Blobs.ToArray();
            foreach (VirtioGpuBlob blob in blobs)
                DestroyBlob(blob);
            Slot slot = Begin(CommandContextDestroy, HeaderBytes, context.Id);
            try
            {
                Run(slot, ResponseOk, HeaderBytes);
            }
            finally
            {
                Release(slot);
            }
        }

        /// <summary>
        /// SUBMIT_3D of <paramref name="commands"/> (copied into the command's slot) to <paramref name="context"/>,
        /// fenced on <paramref name="ring"/>. Returns the fence at once; the ring's timeline completes it.
        /// Allocates nothing.
        /// </summary>
        internal long Submit(VirtioGpuContext context, int ring, ReadOnlySpan<byte> commands)
        {
            if (commands.Length > MaxInlineSubmitBytes)
                throw new ArgumentOutOfRangeException(nameof(commands), "virtio-gpu: more than " + MaxInlineSubmitBytes + " bytes; submit DMA memory instead");
            Slot slot = Begin(CommandSubmit3D, HeaderBytes + 8 + commands.Length, context.Id, ring);
            *(uint*)(slot.Request + HeaderBytes) = (uint)commands.Length;
            commands.CopyTo(new Span<byte>(slot.Request + HeaderBytes + 8, commands.Length));
            return Send(slot, context.Ring(ring), 0, 0);
        }

        /// <summary>As the other overload, the command buffer read from DMA memory, which must stay untouched until the fence completes.</summary>
        internal long Submit(VirtioGpuContext context, int ring, DmaBuffer commands, int offset, int length)
        {
            if ((uint)offset > (uint)commands.Length || (uint)length > (uint)(commands.Length - offset))
                throw new ArgumentOutOfRangeException(nameof(length));
            Slot slot = Begin(CommandSubmit3D, HeaderBytes + 8, context.Id, ring);
            *(uint*)(slot.Request + HeaderBytes) = (uint)length;
            return Send(slot, context.Ring(ring), commands.Physical + (ulong)offset, (uint)length);
        }

        /// <summary>
        /// Hands a context submission to the device. Its fence is taken under one lock with the enqueue, so the device
        /// sees a ring's fences in increasing order, which its fence retirement (every fence up to the signalled one)
        /// relies on.
        /// </summary>
        /// <remarks>
        /// Returns the fence it took, never the slot's: once the device has the command, the completion thread may answer
        /// it, release the slot and another submission reuse it with a fence of its own, and a show waited for that one
        /// on the display timeline, which never reached it (Tech-Debt S44, S48).
        /// </remarks>
        private long Send(Slot slot, VirtioGpuFenceTimeline timeline, ulong payloadPhysical, uint payloadBytes)
        {
            long fence = 0;
            try
            {
                lock (_submitLock)
                {
                    fence = slot.Fence = Interlocked.Increment(ref _nextFence);
                    *(ulong*)(slot.Request + 8) = (ulong)fence;
                    slot.Timeline = timeline;
                    slot.SubmittedAt = Stopwatch.GetTimestamp();
                    timeline.Submitted(fence);
                    Interlocked.Increment(ref _submissionsInFlight);
                    Submit(slot, HeaderBytes, payloadPhysical, payloadBytes);
                }
            }
            catch
            {
                if (slot.Timeline != null)
                {
                    Interlocked.Decrement(ref _submissionsInFlight);
                    timeline.Fail(fence, new VirtioGpuException(0, "virtio-gpu: the submission was not sent"));
                    slot.Timeline = null;
                }
                Release(slot);
                throw;
            }
            _control.Notify();
            Interlocked.Increment(ref _submissions);
            return fence;
        }

        /// <summary>On the completion thread: a context submission came back; its slot returns to the pool, then its ring completes.</summary>
        private void CompleteSubmission(Slot slot)
        {
            if (!slot.TakePending())
            {
                if (slot.Retired)               // timed out earlier; the device let go of it now
                {
                    slot.Retired = false;
                    slot.Timeline = null;
                    Release(slot);
                }
                return;
            }
            Interlocked.Decrement(ref _submissionsInFlight);
            VirtioGpuFenceTimeline timeline = slot.Timeline;
            long fence = slot.Fence;
            VirtioGpuException failure = CheckResponse(slot, ResponseOk);
            slot.Timeline = null;
            Release(slot);
            if (failure == null)
                timeline.Complete(fence);
            else
                timeline.Fail(fence, failure);
        }

        /// <summary>Fails context submissions the device has not answered in time; their slots wait for the device.</summary>
        private void RetireOverdueSubmissions()
        {
            long overdue = Stopwatch.GetTimestamp() - CommandTimeoutMilliseconds * Stopwatch.Frequency / 1000;
            foreach (Slot slot in _slots)
            {
                VirtioGpuFenceTimeline timeline = slot.Timeline;
                if (timeline == null || !slot.IsPending || slot.SubmittedAt > overdue || !slot.TakePending())
                    continue;
                slot.Retired = true;
                Interlocked.Decrement(ref _submissionsInFlight);
                Interlocked.Increment(ref _errors);
                timeline.Fail(slot.Fence, new VirtioGpuException(0, "virtio-gpu: " + CommandName(*(uint*)slot.Request) + " on ring " + timeline.Ring + " not answered within "
                    + CommandTimeoutMilliseconds + " ms"));
            }
        }

        /// <summary>
        /// RESOURCE_CREATE_BLOB. <see cref="VirtioGpuBlobMemory.Guest"/>: <paramref name="size"/> bytes of zeroed DMA
        /// memory the host reads and writes, no context needed. <see cref="VirtioGpuBlobMemory.Host3D"/>: memory the
        /// context's renderer makes for <paramref name="blobId"/> (for Venus, 0 with only
        /// <see cref="VirtioGpuBlobFlags.Mappable"/> is shared memory; otherwise a VkDeviceMemory's id), which
        /// <see cref="VirtioGpuBlob.Map"/> shows to the CPU. A blob made in a context belongs to it and goes with it.
        /// </summary>
        /// <exception cref="VirtioGpuException">The device refused it (an unknown context or blob id: ERR_UNSPEC).</exception>
        public VirtioGpuBlob CreateBlob(VirtioGpuContext context, VirtioGpuBlobMemory memory, VirtioGpuBlobFlags flags, ulong size, ulong blobId = 0)
        {
            if (!HasBlobs)
                throw new NotSupportedException("virtio-gpu: no blob resources (the device lacks RESOURCE_BLOB)");
            ArgumentOutOfRangeException.ThrowIfZero(size);
            if (memory != VirtioGpuBlobMemory.Guest && context == null)
                throw new ArgumentNullException(nameof(context), "virtio-gpu: host blobs are made by a context");
            if (context != null && context.Gpu != this)
                throw new ArgumentException("virtio-gpu: the context is another device's", nameof(context));
            DmaBuffer[] backing = memory == VirtioGpuBlobMemory.Host3D ? Array.Empty<DmaBuffer>() : AllocateBacking(size);
            uint id = (uint)Interlocked.Increment(ref _nextResourceId);
            Slot slot = Begin(CommandResourceCreateBlob, BlobRequestBytes + backing.Length * 16, context?.Id ?? 0);
            try
            {
                uint* request = (uint*)(slot.Request + HeaderBytes);
                request[0] = id;
                request[1] = (uint)memory;
                request[2] = (uint)flags;
                request[3] = (uint)backing.Length;
                *(ulong*)(request + 4) = blobId;
                *(ulong*)(request + 6) = size;
                for (int i = 0; i < backing.Length; i++)
                {
                    byte* entry = slot.Request + BlobRequestBytes + i * 16;
                    *(ulong*)entry = backing[i].Physical;
                    *(uint*)(entry + 8) = (uint)backing[i].Length;
                }
                Run(slot, ResponseOk, HeaderBytes);
            }
            catch
            {
                if (!slot.Retired)
                    FreeBacking(backing);
                throw;
            }
            finally
            {
                Release(slot);
            }
            var blob = new VirtioGpuBlob(this, context, id, memory, flags, size, backing);
            lock (_objectsLock)
                (context?.Blobs ?? _blobs).Add(blob);
            return blob;
        }

        /// <summary>Guest backing in runs of at most <see cref="BackingChunkBytes"/>, so no large contiguous run is needed.</summary>
        private static DmaBuffer[] AllocateBacking(ulong size)
        {
            ulong count = (size + BackingChunkBytes - 1) / BackingChunkBytes;
            if (count > MaxBlobEntries)
                throw new OutOfMemoryException("virtio-gpu: a guest blob of " + size + " bytes needs too many backing runs");
            var backing = new DmaBuffer[count];
            try
            {
                for (ulong i = 0; i < count; i++)
                    backing[i] = DmaBuffer.Allocate((int)Math.Min(BackingChunkBytes, size - i * BackingChunkBytes));
            }
            catch
            {
                FreeBacking(backing);
                throw;
            }
            return backing;
        }

        private static void FreeBacking(DmaBuffer[] backing)
        {
            foreach (DmaBuffer run in backing)
                run?.Dispose();
        }

        /// <summary>CTX_ATTACH_RESOURCE / CTX_DETACH_RESOURCE: lets the context's renderer use a resource it did not make.</summary>
        internal void AttachResource(VirtioGpuContext context, uint resourceId, bool attach)
        {
            Slot slot = Begin(attach ? CommandContextAttachResource : CommandContextDetachResource, HeaderBytes + 8, context.Id);
            try
            {
                *(uint*)(slot.Request + HeaderBytes) = resourceId;
                Run(slot, ResponseOk, HeaderBytes);
            }
            finally
            {
                Release(slot);
            }
        }

        /// <summary>Picks room in the host-visible region, maps the blob there and returns where the CPU sees it.</summary>
        internal void MapBlob(VirtioGpuBlob blob)
        {
            if (_hostVisible is not { } region)
                throw new NotSupportedException("virtio-gpu: no host-visible shared memory region (QEMU's hostmem)");
            ulong bytes = (blob.Size + HostVisibleAlignment - 1) & ~(HostVisibleAlignment - 1);
            ulong offset;
            lock (_objectsLock)
            {
                if (blob.IsMapped)
                    throw new InvalidOperationException("virtio-gpu: the blob is mapped already");
                _hostVisibleRanges ??= new RangeAllocator(region.Length, HostVisibleAlignment);
                offset = _hostVisibleRanges.Allocate(bytes);
                if (offset == RangeAllocator.None)
                    throw new OutOfMemoryException("virtio-gpu: no room for " + bytes + " bytes in the host-visible region (" + _hostVisibleRanges.FreeBytes + " of " + region.Length + " free)");
                blob.Reserve(offset);
            }
            try
            {
                uint mapInfo = MapBlobAt(blob.Id, offset);
                MemoryCaching caching = CachingOf(mapInfo);
                DeviceMemory view = HostVisibleView(caching);
                blob.Mapped(view.At(offset, blob.Size), caching, mapInfo);
            }
            catch
            {
                lock (_objectsLock)
                {
                    _hostVisibleRanges.Free(offset, bytes);
                    blob.Unreserve();
                }
                throw;
            }
        }

        /// <summary>RESOURCE_UNMAP_BLOB, then the blob's room in the region is free again.</summary>
        internal void UnmapBlob(VirtioGpuBlob blob)
        {
            if (!blob.IsMapped)
                return;
            ulong offset = blob.Offset;
            UnmapBlob(blob.Id);
            lock (_objectsLock)
            {
                _hostVisibleRanges.Free(offset, (blob.Size + HostVisibleAlignment - 1) & ~(HostVisibleAlignment - 1));
                blob.Unreserve();
            }
        }

        /// <summary>
        /// The bare RESOURCE_MAP_BLOB at <paramref name="offset"/> into the host-visible region, without the driver's
        /// bookkeeping (diagnostics and tests; <see cref="VirtioGpuBlob.Map"/> is the API). Returns the map info
        /// (VIRTIO_GPU_MAP_CACHE_*).
        /// </summary>
        /// <exception cref="VirtioGpuException">An unknown resource, or a range outside the region (ERR_INVALID_PARAMETER).</exception>
        public uint MapBlobAt(uint resourceId, ulong offset)
        {
            Slot slot = Begin(CommandResourceMapBlob, HeaderBytes + 16);
            try
            {
                *(uint*)(slot.Request + HeaderBytes) = resourceId;
                *(ulong*)(slot.Request + HeaderBytes + 8) = offset;
                Run(slot, ResponseMapInfo, HeaderBytes + 8);
                return *(uint*)(slot.Response + HeaderBytes);
            }
            finally
            {
                Release(slot);
            }
        }

        /// <summary>The bare RESOURCE_UNMAP_BLOB (see <see cref="MapBlobAt"/>).</summary>
        public void UnmapBlob(uint resourceId)
        {
            Slot slot = Begin(CommandResourceUnmapBlob, HeaderBytes + 8);
            try
            {
                *(uint*)(slot.Request + HeaderBytes) = resourceId;
                Run(slot, ResponseOk, HeaderBytes);
            }
            finally
            {
                Release(slot);
            }
        }

        /// <summary>Unmaps, unreferences and frees a blob; its owner forgets it.</summary>
        internal void DestroyBlob(VirtioGpuBlob blob)
        {
            lock (_objectsLock)
            {
                if (!(blob.Context?.Blobs ?? _blobs).Remove(blob))
                    return;
            }
            if (_disposed)
                return;
            try
            {
                UnmapBlob(blob);
                Unreference(blob.Id);
            }
            finally
            {
                blob.Released();
            }
        }

        /// <summary>VIRTIO_GPU_MAP_CACHE_*: what the host's mapping of the blob expects of the guest's.</summary>
        private static MemoryCaching CachingOf(uint mapInfo) => (mapInfo & 0xF) switch
        {
            1 => MemoryCaching.WriteBack,
            3 => MemoryCaching.WriteCombining,
            _ => MemoryCaching.Uncached,
        };

        /// <summary>
        /// The whole host-visible region mapped with <paramref name="caching"/>, made once per caching mode: a blob's
        /// mapping is a window of it, so mapping costs the device command only.
        /// </summary>
        /// <remarks>
        /// One physical page can be seen through two caching modes only across blob lifetimes, and the host backs every
        /// mapping with the blob's own pages, so no page is ever accessed through two modes at once.
        /// </remarks>
        private DeviceMemory HostVisibleView(MemoryCaching caching)
        {
            lock (_hostVisibleViews)
            {
                ref DeviceMemory view = ref _hostVisibleViews[(int)caching];
                view ??= _transport.Map(_hostVisible!.Value, caching)
                         ?? throw new InvalidOperationException("virtio-gpu: the nucleus refused to map the host-visible region (BAR " + _hostVisible.Value.Bar + ")");
                return view;
            }
        }

        /// <summary>After the device reset: the host let go of everything, so only guest memory is freed and waiters failed.</summary>
        private void ReleaseAfterReset()
        {
            VirtioGpuContext[] contexts;
            List<VirtioGpuBlob> blobs = new List<VirtioGpuBlob>();
            lock (_objectsLock)
            {
                contexts = _contexts.ToArray();
                _contexts.Clear();
                blobs.AddRange(_blobs);
                _blobs.Clear();
                foreach (VirtioGpuContext context in contexts)
                {
                    blobs.AddRange(context.Blobs);
                    context.Blobs.Clear();
                }
                _hostVisibleRanges = null;
            }
            foreach (VirtioGpuContext context in contexts)
                context.Abandon();
            foreach (VirtioGpuBlob blob in blobs)
                blob.Released();
        }
    }

    /// <summary>One capability set the device offers: its id (VIRTIO_GPU_CAPSET_*), highest version and largest size.</summary>
    public readonly record struct VirtioGpuCapset(uint Id, uint MaxVersion, uint MaxSize)
    {
        public const uint Virgl = 1;
        public const uint Virgl2 = 2;
        public const uint GfxstreamVulkan = 3;
        public const uint Venus = 4;
        public const uint CrossDomain = 5;
        public const uint Drm = 6;

        public string Name => Id switch
        {
            Virgl => "virgl",
            Virgl2 => "virgl2",
            GfxstreamVulkan => "gfxstream-vulkan",
            Venus => "venus",
            CrossDomain => "cross-domain",
            Drm => "drm",
            _ => "capset " + Id,
        };
    }

    /// <summary>VIRTIO_GPU_BLOB_MEM_*: where a blob's memory lives.</summary>
    public enum VirtioGpuBlobMemory : uint
    {
        Guest = 1,
        Host3D = 2,
        Host3DGuest = 3,
    }

    /// <summary>VIRTIO_GPU_BLOB_FLAG_USE_*.</summary>
    [Flags]
    public enum VirtioGpuBlobFlags : uint
    {
        None = 0,
        Mappable = 1,
        Shareable = 2,
        CrossDevice = 4,
    }
}
