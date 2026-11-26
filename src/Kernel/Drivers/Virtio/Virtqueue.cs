using System;
using System.Threading;
using OsNet.Kernel.Memory;

namespace OsNet.Kernel.Drivers.Virtio
{
    /// <summary>
    /// A split virtqueue (virtio spec 2.7): descriptor table, available ring (driver to device), used ring (device to
    /// driver), in physically contiguous memory the device reads by DMA. Requests are descriptor chains; completion
    /// is detected through the queue's interrupt when it has one (<see cref="Completion"/>), else by polling.
    /// </summary>
    /// <remarks>
    /// Two ways to use a queue, not mixed on one queue: <see cref="Submit"/> (one request chain in flight, waited for),
    /// or <see cref="Post"/>/<see cref="TryTakeUsed"/> (single-descriptor buffers, one per descriptor, many outstanding:
    /// receive queues). Not thread-safe: the owning driver serialises access.
    /// </remarks>
    internal sealed unsafe class Virtqueue
    {
        private const ushort DescriptorNext = 1;
        private const ushort DescriptorWrite = 2;

        private struct Descriptor
        {
            public ulong Address;
            public uint Length;
            public ushort Flags;
            public ushort Next;
        }

        private readonly ushort _size;
        private readonly ushort _index;
        private readonly ushort* _notify;
        private readonly Descriptor* _descriptors;
        private readonly ushort* _available;      // flags, idx, ring[size], used_event
        private readonly ushort* _used;           // flags, idx, ring[size] of { uint id, uint len }, avail_event
        private ushort _lastUsed;

        public Virtqueue(ushort size, ushort* notify, ushort index)
        {
            _size = size;
            _notify = notify;
            _index = index;
            ulong descriptorBytes = (ulong)size * 16;
            ulong availableBytes = 6 + 2UL * size;
            ulong usedBytes = 6 + 8UL * size;
            ulong usedOffset = PhysicalMemory.AlignUp(descriptorBytes + availableBytes, 4);
            ulong frames = PhysicalMemory.AlignUp(usedOffset + usedBytes, PhysicalMemory.FrameSize) / PhysicalMemory.FrameSize;
            ulong physical = PhysicalMemory.AllocateContiguous(frames, PhysicalMemory.FrameSize);
            var memory = (byte*)PhysicalMemory.ToVirtual(physical);
            for (ulong i = 0; i < frames * PhysicalMemory.FrameSize; i++)
                memory[i] = 0;
            _descriptors = (Descriptor*)memory;
            _available = (ushort*)(memory + descriptorBytes);
            _used = (ushort*)(memory + usedOffset);
            DescriptorsPhysical = physical;
            AvailablePhysical = physical + descriptorBytes;
            UsedPhysical = physical + usedOffset;
        }

        public ulong DescriptorsPhysical { get; }
        public ulong AvailablePhysical { get; }
        public ulong UsedPhysical { get; }

        /// <summary>Whether the device interrupts when it uses buffers (an MSI-X vector is routed to this queue).</summary>
        public bool HasInterrupt { get; set; }

        /// <summary>Set by the queue's interrupt handler; <see cref="Submit"/> sleeps on it instead of spinning.</summary>
        public Threading.KernelEvent Completion { get; set; }

        /// <summary>One buffer of a request: physical address, length, and whether the device writes it.</summary>
        public struct Buffer
        {
            public ulong Physical;
            public uint Length;
            public bool DeviceWrites;
        }

        /// <summary>
        /// Submits <paramref name="buffers"/> as one chain (descriptors 0..n-1: one request in flight at a time),
        /// notifies the device and waits for it to complete. Returns the number of bytes the device wrote.
        /// </summary>
        public uint Submit(ReadOnlySpan<Buffer> buffers)
        {
            if (buffers.Length == 0 || buffers.Length > _size)
                throw new ArgumentException("virtqueue: bad chain length");
            for (int i = 0; i < buffers.Length; i++)
            {
                Descriptor* descriptor = &_descriptors[i];
                descriptor->Address = buffers[i].Physical;
                descriptor->Length = buffers[i].Length;
                descriptor->Flags = (ushort)((buffers[i].DeviceWrites ? DescriptorWrite : 0) | (i + 1 < buffers.Length ? DescriptorNext : 0));
                descriptor->Next = (ushort)(i + 1);
            }

            ushort availableIndex = Volatile.Read(ref _available[1]);
            _available[2 + availableIndex % _size] = 0;                 // the chain starts at descriptor 0
            Volatile.Write(ref _available[1], (ushort)(availableIndex + 1));    // publishes the entry (release)
            Interlocked.MemoryBarrier();                                 // the index is visible before the notify
            Volatile.Write(ref *_notify, _index);

            Threading.KernelEvent completion = HasInterrupt ? Completion : null;
            while (Volatile.Read(ref _used[1]) == _lastUsed)
            {
                if (completion != null)
                    completion.Wait();
                else
                    Arch.X64.Cpu.Pause();
            }
            uint written = Volatile.Read(ref *(uint*)(_used + 2 + (_lastUsed % _size) * 4 + 2));
            _lastUsed++;
            return written;
        }
    
        public ushort Size => _size;

        /// <summary>Makes descriptor <paramref name="descriptor"/> (0..Size-1) a single buffer available to the device.</summary>
        public void Post(ushort descriptor, ulong physical, uint length, bool deviceWrites)
        {
            Descriptor* entry = &_descriptors[descriptor];
            entry->Address = physical;
            entry->Length = length;
            entry->Flags = deviceWrites ? DescriptorWrite : (ushort)0;
            entry->Next = 0;
            ushort availableIndex = Volatile.Read(ref _available[1]);
            _available[2 + availableIndex % _size] = descriptor;
            Volatile.Write(ref _available[1], (ushort)(availableIndex + 1));
        }

        /// <summary>Tells the device that buffers were posted.</summary>
        public void Notify()
        {
            Interlocked.MemoryBarrier();
            Volatile.Write(ref *_notify, _index);
        }

        /// <summary>The next buffer the device has finished with, if any: its descriptor and the bytes it wrote.</summary>
        public bool TryTakeUsed(out ushort descriptor, out uint written)
        {
            if (Volatile.Read(ref _used[1]) == _lastUsed)
            {
                descriptor = 0;
                written = 0;
                return false;
            }
            ushort* entry = _used + 2 + (_lastUsed % _size) * 4;
            descriptor = (ushort)Volatile.Read(ref *(uint*)entry);
            written = Volatile.Read(ref *(uint*)(entry + 2));
            _lastUsed++;
            return true;
        }
    }
}
