using System;
using System.Collections.Generic;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Virtio
{
    /// <summary>
    /// A blob resource: guest memory the host uses, or host memory (a renderer's allocation) the guest maps into the
    /// host-visible region. Belongs to the context that made it, or to the caller for a guest blob made without one;
    /// either way the driver releases it when it stops.
    /// </summary>
    public sealed unsafe class VirtioGpuBlob : IDisposable
    {
        private readonly DmaBuffer[] _backing;
        private byte* _pointer;
        private ulong _offset = ulong.MaxValue;
        private bool _released;

        internal VirtioGpuBlob(VirtioGpu gpu, VirtioGpuContext context, uint id, VirtioGpuBlobMemory memory, VirtioGpuBlobFlags flags, ulong size, DmaBuffer[] backing)
        {
            Gpu = gpu;
            Context = context;
            Id = id;
            Memory = memory;
            Flags = flags;
            Size = size;
            _backing = backing;
        }

        public VirtioGpu Gpu { get; }

        /// <summary>The context that made it; null for a guest blob made without one.</summary>
        public VirtioGpuContext Context { get; }

        public uint Id { get; }
        public VirtioGpuBlobMemory Memory { get; }
        public VirtioGpuBlobFlags Flags { get; }
        public ulong Size { get; }

        /// <summary>A guest blob's memory, in runs of DMA memory, in order.</summary>
        public IReadOnlyList<DmaBuffer> Backing => _backing;

        public bool IsMapped => _pointer != null;

        /// <summary>Where the mapping starts in the host-visible region.</summary>
        public ulong Offset => _offset;

        /// <summary>How the CPU caches the mapping, as the host's map info asked (VIRTIO_GPU_MAP_CACHE_*).</summary>
        public MemoryCaching Caching { get; private set; }

        public uint MapInfo { get; private set; }

        /// <summary>RESOURCE_MAP_BLOB into room the driver picks in the host-visible region.</summary>
        /// <exception cref="OutOfMemoryException">The region has no room for it.</exception>
        /// <exception cref="VirtioGpuException">The device refused (a blob it cannot map).</exception>
        public void Map() => Gpu.MapBlob(this);

        public void Unmap() => Gpu.UnmapBlob(this);

        /// <summary>The mapped blob's memory, as the CPU sees it until <see cref="Unmap"/>; bounds-checked.</summary>
        public byte* At(ulong offset, ulong bytes)
        {
            byte* pointer = _pointer;
            if (pointer == null)
                throw new InvalidOperationException("virtio-gpu: blob " + Id + " is not mapped");
            if (offset > Size || bytes > Size - offset)
                throw new ArgumentOutOfRangeException(nameof(offset), "outside blob " + Id);
            return pointer + offset;
        }

        public Span<byte> Span(ulong offset, int bytes) => new Span<byte>(At(offset, (ulong)bytes), bytes);

        internal void Reserve(ulong offset) => _offset = offset;

        internal void Mapped(byte* pointer, MemoryCaching caching, uint mapInfo)
        {
            Caching = caching;
            MapInfo = mapInfo;
            _pointer = pointer;
        }

        internal void Unreserve()
        {
            _pointer = null;
            _offset = ulong.MaxValue;
        }

        /// <summary>The device no longer has it: its guest memory is free.</summary>
        internal void Released()
        {
            if (_released)
                return;
            _released = true;
            _pointer = null;
            foreach (DmaBuffer run in _backing)
                run.Dispose();
        }

        /// <summary>Unmaps it, RESOURCE_UNREF, and frees its guest memory.</summary>
        public void Dispose() => Gpu.DestroyBlob(this);
    }
}
