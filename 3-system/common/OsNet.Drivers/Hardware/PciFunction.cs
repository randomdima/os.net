using System;
using System.Threading;

namespace OsNet.Drivers.Hardware
{
    /// <summary>Where a PCI function sits: bus, device and function.</summary>
    public readonly record struct PciAddress(byte Bus, byte Device, byte Function)
    {
        /// <summary>bus &lt;&lt; 8 | device &lt;&lt; 3 | function, as PCI routing IDs.</summary>
        public uint Value => (uint)(Bus << 8 | Device << 3 | Function);

        public override string ToString() => $"{Bus:x2}:{Device:x2}.{Function}";
    }

    /// <summary>
    /// An opened PCI function: its configuration space, memory BARs and MSI-X interrupt lines. Only one driver holds a
    /// function at a time; disposing it closes its lines, stops its DMA and frees it for the next.
    /// </summary>
    public sealed unsafe class PciFunction : IDisposable
    {
        private const int CommandRegister = 0x04;
        private const ushort CommandMemorySpace = 1 << 1;
        private const ushort CommandBusMaster = 1 << 2;
        private const ushort CommandInterruptDisable = 1 << 10;
        private const ushort StatusCapabilitiesList = 1 << 4;

        private nint _handle;

        private PciFunction(nint handle, PciAddress address)
        {
            _handle = handle;
            Address = address;
        }

        /// <summary>The function at <paramref name="address"/>; null if it does not exist or another driver (the nucleus's too) holds it.</summary>
        public static PciFunction Open(PciAddress address)
        {
            nint handle = Nucleus.PciOpen(address.Value);
            return handle == 0 ? null : new PciFunction(handle, address);
        }

        public PciAddress Address { get; }
        public ushort VendorId => Read16(0x00);
        public ushort DeviceId => Read16(0x02);

        private nint Handle => _handle != 0 ? _handle : throw new ObjectDisposedException(nameof(PciFunction));

        public byte Read8(int offset) => (byte)Nucleus.PciConfigRead(Handle, offset, 1);
        public ushort Read16(int offset) => (ushort)Nucleus.PciConfigRead(Handle, offset, 2);
        public uint Read32(int offset) => Nucleus.PciConfigRead(Handle, offset, 4);
        public void Write16(int offset, ushort value) => Nucleus.PciConfigWrite(Handle, offset, 2, value);
        public void Write32(int offset, uint value) => Nucleus.PciConfigWrite(Handle, offset, 4, value);

        /// <summary>Offset of the first capability with ID <paramref name="id"/> after the one at <paramref name="after"/> (0: from the start); 0 if none.</summary>
        public int NextCapability(byte id, int after = 0)
        {
            if ((Read16(0x06) & StatusCapabilitiesList) == 0)
                return 0;
            int offset = after == 0 ? Read8(0x34) & 0xFC : Read8(after + 1) & 0xFC;
            for (int guard = 0; offset != 0 && guard < 48; guard++)
            {
                if (Read8(offset) == id)
                    return offset;
                offset = Read8(offset + 1) & 0xFC;
            }
            return 0;
        }

        /// <summary>Lets the device decode its memory BARs; legacy INTx stays masked (drivers use MSI-X or poll).</summary>
        /// <remarks>
        /// Bus mastering comes separately, once the driver has reset the device (<see cref="EnableBusMaster"/>): one a previous
        /// nucleus left running (a reload, Remote-Diagnostics-Plan.md A4) would otherwise write to its old buffers, memory this
        /// nucleus has reused.
        /// </remarks>
        public void EnableMemory()
            => Write16(CommandRegister, (ushort)((Read16(CommandRegister) | CommandMemorySpace | CommandInterruptDisable) & ~CommandBusMaster));

        /// <summary>Lets the device master DMA: after its reset, before its rings are handed to it.</summary>
        public void EnableBusMaster()
            => Write16(CommandRegister, (ushort)(Read16(CommandRegister) | CommandBusMaster));

        /// <summary>Registers: <paramref name="length"/> bytes at <paramref name="offset"/> into memory BAR <paramref name="bar"/>, uncached; null if it is not a memory BAR or the range is not inside it.</summary>
        public MmioRegion MapBar(int bar, uint offset, uint length)
        {
            byte* mapped = Nucleus.PciMapBar(Handle, bar, offset, length, (int)MemoryCaching.Uncached);
            return mapped == null ? null : new MmioRegion(mapped, length);
        }

        /// <summary>
        /// Memory the CPU reads and writes like RAM: <paramref name="length"/> bytes at <paramref name="offset"/> into
        /// memory BAR <paramref name="bar"/> with <paramref name="caching"/>; null if it is not a memory BAR or the range
        /// is not inside it. Mapping the same range with the same caching again returns the same memory.
        /// </summary>
        public DeviceMemory MapMemory(int bar, ulong offset, ulong length, MemoryCaching caching)
        {
            byte* mapped = Nucleus.PciMapBar(Handle, bar, offset, length, (int)caching);
            return mapped == null ? null : new DeviceMemory(mapped, length, caching);
        }

        /// <summary>
        /// Memory the firmware set aside for the function outside its BARs (an integrated GPU's carve-out): <paramref name="length"/>
        /// bytes at physical address <paramref name="physical"/> with <paramref name="caching"/>; null if any of it is RAM
        /// the system hands out (<see cref="PhysicalMemoryMap"/>).
        /// </summary>
        public DeviceMemory MapReservedMemory(ulong physical, ulong length, MemoryCaching caching)
        {
            byte* mapped = Nucleus.PciMapReserved(Handle, physical, length, (int)caching);
            return mapped == null ? null : new DeviceMemory(mapped, length, caching);
        }

        /// <summary>Memory BAR <paramref name="bar"/>'s place and size, sized by the nucleus at enumeration; null if it is not a memory BAR.</summary>
        public PciBar? Bar(int bar)
        {
            ulong address, size;
            int flags = Nucleus.PciBar(Handle, bar, &address, &size);
            return flags < 0 ? null : new PciBar(bar, address, size, (flags & 1) != 0, (flags & 2) != 0);
        }

        /// <summary>The interrupt line MSI-X table entry <paramref name="entry"/> signals; null without MSI-X or vectors.</summary>
        public InterruptLine OpenMsiX(int entry)
        {
            nint line = Nucleus.PciMsiX(Handle, entry);
            return line == 0 ? null : new InterruptLine(line);
        }

        /// <summary>
        /// Register writes the nucleus makes if it panics, before it draws its report on the boot framebuffer: how a display
        /// controller that shows another buffer shows the boot framebuffer again (GPU-Device-Plan.md R11, Tech-Debt S110).
        /// They replace any given before; an empty span clears them, and so does closing the function.
        /// </summary>
        /// <returns>False if the nucleus refused them: not a memory BAR, an offset outside it or unaligned, more than <see cref="MaxPanicWrites"/>.</returns>
        public bool SetPanicWrites(int bar, ReadOnlySpan<PanicWrite> writes)
        {
            if (writes.Length > MaxPanicWrites)
                return false;
            uint* offsets = stackalloc uint[MaxPanicWrites];
            uint* values = stackalloc uint[MaxPanicWrites];
            for (int i = 0; i < writes.Length; i++)
            {
                offsets[i] = writes[i].Offset;
                values[i] = writes[i].Value;
            }
            return Nucleus.PciPanicWrites(Handle, bar, offsets, values, writes.Length) == 0;
        }

        /// <summary>The most writes <see cref="SetPanicWrites"/> takes (the nucleus's table).</summary>
        public const int MaxPanicWrites = 4;

        /// <summary>
        /// Closes the lines and frees the function for the next driver. If this driver wrote the command register
        /// (<see cref="EnableMemory"/>, <see cref="EnableBusMaster"/>), bus mastering goes off with it; a function only
        /// read and mapped keeps the DMA it was found with, such as the firmware's display scanning out.
        /// </summary>
        public void Dispose()
        {
            nint handle = Interlocked.Exchange(ref _handle, 0);
            if (handle != 0)
                Nucleus.PciClose(handle);
        }
    }

    /// <summary>A 32-bit register write at a byte offset into a memory BAR, made by the nucleus on a panic (<see cref="PciFunction.SetPanicWrites"/>).</summary>
    public readonly record struct PanicWrite(uint Offset, uint Value);

    /// <summary>A memory BAR: where the firmware placed it and how large it is.</summary>
    public readonly record struct PciBar(int Index, ulong Address, ulong Size, bool Is64Bit, bool Prefetchable);

    /// <summary>How the CPU caches a BAR mapping (the nucleus's page attributes).</summary>
    public enum MemoryCaching
    {
        /// <summary>Registers: every access reaches the device, in order.</summary>
        Uncached = 0,
        /// <summary>Memory the CPU streams writes into (a framebuffer, VRAM): writes combine, reads are uncached.</summary>
        WriteCombining = 1,
        /// <summary>Host memory a virtual device exposes (virtio shared memory the host maps cached).</summary>
        WriteBack = 2,
    }

    /// <summary>
    /// A BAR's memory, mapped once for the driver's life and possibly larger than 4 GiB: plain memory accesses, bounds-checked
    /// per request, never the GC heap (GPU-Plan.md §4.5a).
    /// </summary>
    public sealed unsafe class DeviceMemory(byte* address, ulong length, MemoryCaching caching)
    {
        public ulong Length => length;
        public MemoryCaching Caching => caching;

        /// <summary>The CPU's view of [<paramref name="offset"/>, <paramref name="offset"/> + <paramref name="bytes"/>).</summary>
        /// <exception cref="ArgumentOutOfRangeException">The range is not inside the mapping.</exception>
        public byte* At(ulong offset, ulong bytes)
        {
            if (offset > length || bytes > length - offset)
                throw new ArgumentOutOfRangeException(nameof(offset), "device memory access outside the mapping");
            return address + offset;
        }

        public Span<byte> Span(ulong offset, int bytes) => new Span<byte>(At(offset, (ulong)bytes), bytes);
    }

    /// <summary>A device's registers by offset, at the access's own width: MMIO, or a test's model of the device.</summary>
    public interface IRegisterSpace
    {
        byte Read8(uint offset);
        ushort Read16(uint offset);
        uint Read32(uint offset);
        void Write8(uint offset, byte value);
        void Write16(uint offset, ushort value);
        void Write32(uint offset, uint value);
    }

    /// <summary>Device registers: volatile accesses of exactly the given width (OS-Plan.md §5.2), checked against the region.</summary>
    public sealed unsafe class MmioRegion(byte* address, uint length) : IRegisterSpace
    {
        public uint Length => length;

        public byte Read8(uint offset) => Volatile.Read(ref *At(offset, 1));
        public ushort Read16(uint offset) => Volatile.Read(ref *(ushort*)At(offset, 2));
        public uint Read32(uint offset) => Volatile.Read(ref *(uint*)At(offset, 4));
        public void Write8(uint offset, byte value) => Volatile.Write(ref *At(offset, 1), value);
        public void Write16(uint offset, ushort value) => Volatile.Write(ref *(ushort*)At(offset, 2), value);
        public void Write32(uint offset, uint value) => Volatile.Write(ref *(uint*)At(offset, 4), value);

        /// <summary>Two 32-bit writes, low half first, as virtio's 64-bit fields allow.</summary>
        public void Write64(uint offset, ulong value)
        {
            Write32(offset, (uint)value);
            Write32(offset + 4, (uint)(value >> 32));
        }

        /// <summary>One 64-bit store, for registers that must see both halves at once: AMD's 64-bit doorbells (amdgpu's <c>writeq</c>).</summary>
        public void Write64Single(uint offset, ulong value) => Volatile.Write(ref *(ulong*)At(offset, 8), value);

        private byte* At(uint offset, uint width)
        {
            if (offset + width > length || offset % width != 0)
                throw new ArgumentOutOfRangeException(nameof(offset), "MMIO access outside the region or misaligned");
            return address + offset;
        }
    }

    /// <summary>Zeroed, physically contiguous memory a device reads and writes by DMA, outside the GC heap.</summary>
    public sealed unsafe class DmaBuffer : IDisposable
    {
        private byte* _address;

        private DmaBuffer(byte* address, ulong physical, int length)
        {
            _address = address;
            Physical = physical;
            Length = length;
        }

        /// <exception cref="OutOfMemoryException">No contiguous run of that size is free.</exception>
        public static DmaBuffer Allocate(int bytes)
        {
            ulong physical;
            byte* address = Nucleus.DmaAllocate((ulong)bytes, &physical);
            if (address == null)
                throw new OutOfMemoryException("no DMA memory for " + bytes + " bytes");
            return new DmaBuffer(address, physical, bytes);
        }

        public ulong Physical { get; }
        public int Length { get; }

        /// <summary>The CPU's view; valid until <see cref="Dispose"/>.</summary>
        public byte* Pointer => _address != null ? _address : throw new ObjectDisposedException(nameof(DmaBuffer));

        public Span<byte> Span => new Span<byte>(Pointer, Length);

        /// <summary>Give the memory back only once the device can no longer touch it.</summary>
        public void Dispose()
        {
            byte* address = _address;
            _address = null;
            if (address != null)
                Nucleus.DmaFree(address);
        }
    }

    /// <summary>A range of I/O ports (legacy devices); the nucleus refuses the ones it drives itself.</summary>
    public sealed class PortRange : IDisposable
    {
        private nint _handle;

        private PortRange(nint handle) => _handle = handle;

        /// <summary>Ports [<paramref name="first"/>, <paramref name="first"/> + <paramref name="count"/>); null if refused.</summary>
        public static PortRange Open(int first, int count)
        {
            nint handle = Nucleus.PortOpen(first, count);
            return handle == 0 ? null : new PortRange(handle);
        }

        public byte Read8(int offset) => (byte)Nucleus.PortRead(_handle, offset, 1);
        public ushort Read16(int offset) => (ushort)Nucleus.PortRead(_handle, offset, 2);
        public uint Read32(int offset) => Nucleus.PortRead(_handle, offset, 4);
        public void Write8(int offset, byte value) => Nucleus.PortWrite(_handle, offset, 1, value);
        public void Write16(int offset, ushort value) => Nucleus.PortWrite(_handle, offset, 2, value);
        public void Write32(int offset, uint value) => Nucleus.PortWrite(_handle, offset, 4, value);

        public void Dispose()
        {
            nint handle = Interlocked.Exchange(ref _handle, 0);
            if (handle != 0)
                Nucleus.PortClose(handle);
        }
    }
}
