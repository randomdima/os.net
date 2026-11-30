using System;
using System.Threading;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Virtio
{
    /// <summary>
    /// A split virtqueue (virtio spec 2.7): descriptor table, available ring (driver to device) and used ring (device to
    /// driver) in DMA memory. Requests are descriptor chains, each with a token that identifies it on completion; many
    /// may be in flight. Thread-safe: submitters and the completion thread share it.
    /// </summary>
    public sealed unsafe class Virtqueue : IDisposable
    {
        private const ushort DescriptorNext = 1;
        private const ushort DescriptorWrite = 2;
        private const ushort NoDescriptor = 0xFFFF;

        private struct Descriptor
        {
            public ulong Address;
            public uint Length;
            public ushort Flags;
            public ushort Next;
        }

        private readonly ushort _size;
        private readonly ushort _index;
        private readonly MmioRegion _notify;
        private readonly uint _notifyOffset;
        private readonly DmaBuffer _memory;
        private readonly Descriptor* _descriptors;
        private readonly ushort* _available;      // flags, idx, ring[size], used_event
        private readonly ushort* _used;           // flags, idx, ring[size] of { uint id, uint len }, avail_event
        private readonly Lock _lock = new Lock();
        private readonly object[] _tokens;
        private ushort _freeHead;
        private int _freeCount;
        private ushort _lastUsed;

        /// <summary>For a queue an app's thread and the completion thread both use at a high rate (<see cref="LockWaitEvents"/>).</summary>
        internal void PrepareLockWaitEvent() => LockWaitEvents.Prepare(_lock);

        internal Virtqueue(ushort size, ushort index, MmioRegion notify, uint notifyOffset)
        {
            _size = size;
            _index = index;
            _notify = notify;
            _notifyOffset = notifyOffset;
            int descriptorBytes = size * 16;
            int availableBytes = 6 + 2 * size;
            int usedOffset = (descriptorBytes + availableBytes + 3) & ~3;
            _memory = DmaBuffer.Allocate(usedOffset + 6 + 8 * size);
            _descriptors = (Descriptor*)_memory.Pointer;
            _available = (ushort*)(_memory.Pointer + descriptorBytes);
            _used = (ushort*)(_memory.Pointer + usedOffset);
            DescriptorsPhysical = _memory.Physical;
            AvailablePhysical = _memory.Physical + (ulong)descriptorBytes;
            UsedPhysical = _memory.Physical + (ulong)usedOffset;
            for (int i = 0; i < size; i++)
                _descriptors[i].Next = (ushort)(i + 1 < size ? i + 1 : NoDescriptor);
            _freeHead = 0;
            _freeCount = size;
            _tokens = new object[size];
        }

        public ulong DescriptorsPhysical { get; }
        public ulong AvailablePhysical { get; }
        public ulong UsedPhysical { get; }
        public ushort Size => _size;

        /// <summary>The line the device signals used buffers on; null if the queue has none (poll <see cref="TryTakeUsed"/>).</summary>
        public InterruptLine Interrupt { get; internal set; }

        /// <summary>One buffer of a request: physical address, length, and whether the device writes it.</summary>
        public struct Buffer
        {
            public ulong Physical;
            public uint Length;
            public bool DeviceWrites;
        }

        /// <summary>Makes <paramref name="chain"/> available to the device as one request; call <see cref="Notify"/> after.</summary>
        /// <param name="token">What <see cref="TryTakeUsed"/> returns when the device is done with the request.</param>
        /// <returns>False if the queue has too few free descriptors.</returns>
        public bool Add(ReadOnlySpan<Buffer> chain, object token)
        {
            lock (_lock)
            {
                if (chain.Length == 0 || chain.Length > _freeCount)
                    return false;
                ushort head = _freeHead;
                ushort current = head;
                for (int i = 0; i < chain.Length; i++)
                {
                    Descriptor* descriptor = &_descriptors[current];
                    descriptor->Address = chain[i].Physical;
                    descriptor->Length = chain[i].Length;
                    bool last = i + 1 == chain.Length;
                    descriptor->Flags = (ushort)((chain[i].DeviceWrites ? DescriptorWrite : 0) | (last ? 0 : DescriptorNext));
                    if (last)
                    {
                        _freeHead = descriptor->Next;
                        descriptor->Next = 0;
                    }
                    else
                    {
                        current = descriptor->Next;
                    }
                }
                _freeCount -= chain.Length;
                _tokens[head] = token;
                ushort availableIndex = Volatile.Read(ref _available[1]);
                _available[2 + availableIndex % _size] = head;
                Volatile.Write(ref _available[1], (ushort)(availableIndex + 1));     // publishes the entry (release)
                return true;
            }
        }

        /// <summary>Asks the device not to interrupt when it uses buffers (VIRTQ_AVAIL_F_NO_INTERRUPT): for a queue reclaimed lazily.</summary>
        public void SuppressInterrupts() => Volatile.Write(ref _available[0], 1);

        /// <summary>Tells the device that requests were added.</summary>
        public void Notify()
        {
            Interlocked.MemoryBarrier();                // the ring index is visible before the notify
            _notify.Write16(_notifyOffset, _index);
        }

        /// <summary>The next request the device finished: its token and the bytes it wrote. Frees the chain's descriptors.</summary>
        public bool TryTakeUsed(out object token, out uint written)
        {
            lock (_lock)
            {
                if (Volatile.Read(ref _used[1]) == _lastUsed)
                {
                    token = null;
                    written = 0;
                    return false;
                }
                ushort* entry = _used + 2 + (_lastUsed % _size) * 4;
                ushort head = (ushort)Volatile.Read(ref *(uint*)entry);
                token = _tokens[head];
                _tokens[head] = null;
                written = Volatile.Read(ref *(uint*)(entry + 2));
                _lastUsed++;
                ushort last = head;
                int count = 1;
                while ((_descriptors[last].Flags & DescriptorNext) != 0)
                {
                    last = _descriptors[last].Next;
                    count++;
                }
                _descriptors[last].Next = _freeHead;
                _freeHead = head;
                _freeCount += count;
                return true;
            }
        }

        /// <summary>Frees the rings; only after the device was reset.</summary>
        public void Dispose()
        {
            Interrupt?.Dispose();
            _memory.Dispose();
        }
    }
}
