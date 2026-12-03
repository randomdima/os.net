using System.Collections.Generic;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Drivers.Pci;
using OsNet.Kernel.Memory;

namespace OsNet.Kernel.Platform
{
    /// <summary>
    /// Hardware as capabilities for the host's drivers (OS-Plan.md §3.4): a PCI function's configuration space, its
    /// memory BARs and MSI-X interrupt lines, DMA memory, port-I/O ranges and the framebuffer, behind handles. These are
    /// the <c>OsNetCap_*</c> entry points, which only system assemblies bind (<see cref="Execution.NativeBinding"/>).
    /// </summary>
    /// <remarks>
    /// Everything runs in ring 0 in one address space, so a handle confines a driver by construction, not by
    /// enforcement: a driver reaches only what it was granted, which keeps a later move out of ring 0 a refactor.
    /// </remarks>
    internal static unsafe class Capabilities
    {
        private const ushort CommandRegister = 0x04;
        private const ushort CommandBusMaster = 1 << 2;

        private sealed class PciFunction
        {
            public PciDevice Device;
            public MsiX MsiX;
            public readonly List<nint> Lines = new List<nint>();
            /// <summary>The driver wrote the command register: it took the device's decoding and DMA over from whoever had them.</summary>
            public bool CommandWritten;
        }

        /// <summary>A line and, for MSI-X, the table entry that signals it (masked when the line closes).</summary>
        private sealed class LineBinding
        {
            public InterruptLine Line;
            public MsiX MsiX;
            public int Entry;
        }

        private sealed class PortRange
        {
            public ushort First;
            public ushort Count;
        }

        /// <summary>Ports the nucleus drives itself: PICs, PIT, PS/2, CMOS, QEMU's debug exit, COM1, PCI's legacy window.</summary>
        private static readonly (ushort First, ushort Last)[] s_nucleusPorts =
        {
            (0x20, 0x21), (0x40, 0x43), (0x60, 0x64), (0x70, 0x71), (0xA0, 0xA1), (0xF4, 0xF7), (0x3F8, 0x3FF), (0xCF8, 0xCFF),
        };

        private static readonly HandleTable<PciFunction> s_pci = new HandleTable<PciFunction>();
        private static readonly HandleTable<LineBinding> s_lines = new HandleTable<LineBinding>();
        private static readonly HandleTable<InterruptGroup> s_groups = new HandleTable<InterruptGroup>();
        private static readonly HandleTable<PortRange> s_ports = new HandleTable<PortRange>();
        private static readonly Dictionary<ulong, ulong> s_dma = new Dictionary<ulong, ulong>();
        private static readonly Dictionary<(ulong Physical, ulong Bytes, CacheMode Cache), ulong> s_mappings = new Dictionary<(ulong, ulong, CacheMode), ulong>();
        private static readonly System.Threading.Lock s_lock = new System.Threading.Lock();

        // ---- PCI ----

        /// <summary>OsNetCap_PciRange: the buses configuration space covers; -1 without ECAM.</summary>
        public static int PciRange(int* startBus, int* endBus)
        {
            if (Platform.Acpi.Mcfg.EcamBase == 0)
                return -1;
            *startBus = Platform.Acpi.Mcfg.StartBus;
            *endBus = Platform.Acpi.Mcfg.EndBus;
            return 0;
        }

        /// <summary>OsNetCap_PciRead: reads any function's configuration space, for enumeration; -1 outside it.</summary>
        /// <param name="address">bus &lt;&lt; 8 | device &lt;&lt; 3 | function.</param>
        public static int PciRead(uint address, int offset, int width, uint* value)
        {
            if (!PciBus.HasBus((int)(address >> 8)) || address > 0xFFFF || !ValidAccess(offset, width, 4096))
                return -1;
            byte* config = PciBus.Config((byte)(address >> 8), (byte)((address >> 3) & 0x1F), (byte)(address & 7));
            *value = Read(config + offset, width);
            return 0;
        }

        /// <summary>OsNetCap_PciOpen: the function as a capability; 0 if it does not exist or someone drives it already.</summary>
        public static nint PciOpen(uint address)
        {
            PciDevice device = PciBus.FindAt(address);
            if (device == null || !device.TryClaim("host"))
                return 0;
            return s_pci.Add(new PciFunction { Device = device });
        }

        /// <summary>OsNetCap_PciConfigRead: the opened function's configuration space.</summary>
        public static uint PciConfigRead(nint pci, int offset, int width)
        {
            PciFunction function = s_pci.Get(pci);
            return function == null || !ValidAccess(offset, width, 4096) ? uint.MaxValue
                : width switch { 1 => function.Device.ReadByte(offset), 2 => function.Device.ReadWord(offset), _ => function.Device.ReadDword(offset) };
        }

        /// <summary>OsNetCap_PciConfigWrite; -1 for a bad handle or access.</summary>
        public static int PciConfigWrite(nint pci, int offset, int width, uint value)
        {
            PciFunction function = s_pci.Get(pci);
            if (function == null || !ValidAccess(offset, width, 4096))
                return -1;
            if (offset < CommandRegister + 2 && offset + width > CommandRegister)
                function.CommandWritten = true;
            switch (width)
            {
                case 1: function.Device.WriteByte(offset, (byte)value); break;
                case 2: function.Device.WriteWord(offset, (ushort)value); break;
                default: function.Device.WriteDword(offset, value); break;
            }
            return 0;
        }

        /// <summary>
        /// OsNetCap_PciMapBar: <paramref name="length"/> bytes at <paramref name="offset"/> into memory BAR
        /// <paramref name="bar"/> with <paramref name="caching"/> (0 uncached, for registers; 1 write-combining, for memory
        /// the CPU streams writes into; 2 write-back, for host memory a virtual device exposes); null if it is not a
        /// memory BAR, or the range is not inside it.
        /// </summary>
        /// <remarks>Mappings are kept and shared: mapping the same range again (a restarted driver) returns the same address.</remarks>
        public static void* PciMapBar(nint pci, int bar, ulong offset, ulong length, int caching)
        {
            PciFunction function = s_pci.Get(pci);
            if (function == null || bar < 0 || bar > 5 || length == 0)
                return null;
            CacheMode cache = caching switch { 0 => CacheMode.Uncached, 1 => CacheMode.WriteCombining, 2 => CacheMode.WriteBack, _ => (CacheMode)(-1) };
            ulong physical = function.Device.BarAddress(bar);
            ulong size = function.Device.BarSize(bar);
            if (physical == 0 || (int)cache < 0 || offset >= size || length > size - offset)
                return null;
            return (void*)Map(physical + offset, length, cache);
        }

        /// <summary>
        /// OsNetCap_PciMapReserved: <paramref name="length"/> bytes of physical memory at <paramref name="physical"/> that the
        /// firmware set aside for the function outside its BARs (an integrated GPU's carve-out), with <paramref name="caching"/>
        /// as for <see cref="PciMapBar"/>; null if any of it is RAM the boot loader or the nucleus hands out.
        /// </summary>
        /// <remarks>
        /// The range may lie in reserved or framebuffer entries of the memory map, or in none: the firmware may leave the
        /// carve-out out of the map altogether. RAM is refused because the direct map already maps it write-back, and a
        /// second mapping with other caching would break coherence. What the device owns is the driver's to know.
        /// </remarks>
        public static void* PciMapReserved(nint pci, ulong physical, ulong length, int caching)
        {
            PciFunction function = s_pci.Get(pci);
            CacheMode cache = caching switch { 0 => CacheMode.Uncached, 1 => CacheMode.WriteCombining, 2 => CacheMode.WriteBack, _ => (CacheMode)(-1) };
            if (function == null || length == 0 || (int)cache < 0 || physical + length < physical || OverlapsRam(physical, length))
                return null;
            return (void*)Map(physical, length, cache);
        }

        private static bool OverlapsRam(ulong physical, ulong length)
        {
            var memmap = (Boot.MemmapResponse*)Boot.Limine.Requests()->Memmap.Response;
            for (ulong i = 0; memmap != null && i < memmap->EntryCount; i++)
            {
                Boot.MemmapEntry* entry = memmap->Entries[i];
                bool ram = entry->Type is not (Boot.MemmapType.Reserved or Boot.MemmapType.Framebuffer or Boot.MemmapType.ReservedMapped);
                if (ram && physical < entry->Base + entry->Length && entry->Base < physical + length)
                    return true;
            }
            return false;
        }

        /// <summary>OsNetCap_PciBar: memory BAR <paramref name="bar"/>'s address and size; its flags (1: 64-bit, 2: prefetchable), or -1 if it is not a memory BAR.</summary>
        public static int PciBar(nint pci, int bar, ulong* address, ulong* size)
        {
            PciFunction function = s_pci.Get(pci);
            if (function == null || bar < 0 || bar > 5)
                return -1;
            ulong physical = function.Device.BarAddress(bar);
            if (physical == 0)
                return -1;
            uint low = function.Device.ReadDword(0x10 + bar * 4);
            *address = physical;
            *size = function.Device.BarSize(bar);
            return (((low >> 1) & 3) == 2 ? 1 : 0) | ((low & 8) != 0 ? 2 : 0);
        }

        private static ulong Map(ulong physical, ulong bytes, CacheMode cache)
        {
            lock (s_lock)
            {
                if (!s_mappings.TryGetValue((physical, bytes, cache), out ulong mapped))
                {
                    mapped = KernelAddressSpace.MapMmio(physical, bytes, cache);
                    s_mappings.Add((physical, bytes, cache), mapped);
                }
                return mapped;
            }
        }

        /// <summary>OsNetCap_PciMsiX: an interrupt line signalled by MSI-X table entry <paramref name="entry"/>; 0 if the function has no such entry, or vectors ran out.</summary>
        public static nint PciMsiX(nint pci, int entry)
        {
            PciFunction function = s_pci.Get(pci);
            if (function == null)
                return 0;
            lock (s_lock)
            {
                function.MsiX ??= MsiX.TryEnable(function.Device);
                if (function.MsiX == null || entry < 0 || entry >= function.MsiX.TableSize)
                    return 0;
                InterruptLine line = DeviceInterrupts.Allocate();
                if (line == null)
                    return 0;
                function.MsiX.Route(entry, line.Vector);
                nint handle = s_lines.Add(new LineBinding { Line = line, MsiX = function.MsiX, Entry = entry });
                function.Lines.Add(handle);
                return handle;
            }
        }

        /// <summary>
        /// OsNetCap_PciClose: closes the function's lines, stops its DMA (bus mastering off) if the driver wrote its command
        /// register, and frees it for another driver.
        /// </summary>
        /// <remarks>
        /// A driver that never wrote the command register only looked (GPU-Device-Plan.md R1's probe): the DMA running is
        /// not its own, and may be the firmware's display scanning out, so the function is left as it was found.
        /// </remarks>
        public static void PciClose(nint pci)
        {
            PciFunction function = s_pci.Remove(pci);
            if (function == null)
                return;
            lock (s_lock)
            {
                if (PanicWrites.Owner == pci)
                    PanicWrites.Clear();
            }
            foreach (nint line in function.Lines)
                InterruptClose(line);
            if (function.CommandWritten)
                function.Device.WriteWord(CommandRegister, (ushort)(function.Device.ReadWord(CommandRegister) & ~CommandBusMaster));
            function.Device.Release();
        }

        /// <summary>
        /// OsNetCap_PciPanicWrites: 32-bit register writes into memory BAR <paramref name="bar"/> of the function, made on a
        /// panic before the report is drawn (<see cref="Diagnostics.Panic"/>): how a display controller that shows another
        /// buffer shows the boot framebuffer again (GPU-Device-Plan.md R11). The nucleus learns nothing about the device: it
        /// stores the writes. They replace any given before, by this function or another; 0 writes clear them, and so does
        /// closing the function (<see cref="PanicWrites"/>).
        /// </summary>
        /// <returns>0, or -1 for a bad handle, not a memory BAR, an offset outside it or unaligned, or more than <see cref="PanicWrites.Max"/>.</returns>
        public static int PciPanicWrites(nint pci, int bar, uint* offsets, uint* values, int count)
        {
            PciFunction function = s_pci.Get(pci);
            if (function == null || count < 0 || count > PanicWrites.Max)
                return -1;
            lock (s_lock)
            {
                if (count == 0)
                {
                    PanicWrites.Clear();
                    return 0;
                }
                ulong physical = bar is >= 0 and <= 5 ? function.Device.BarAddress(bar) : 0;
                ulong size = physical != 0 ? function.Device.BarSize(bar) : 0;
                for (int i = 0; i < count; i++)
                {
                    if (physical == 0 || offsets[i] % 4 != 0 || offsets[i] + 4UL > size)
                        return -1;
                }
                // The whole BAR, uncached: the mapping a driver of its registers already holds (Map shares it).
                ulong mapped = Map(physical, size, CacheMode.Uncached);
                ulong* addresses = stackalloc ulong[PanicWrites.Max];
                for (int i = 0; i < count; i++)
                    addresses[i] = mapped + offsets[i];
                PanicWrites.Set(pci, addresses, values, count);
            }
            return 0;
        }

        // ---- interrupt lines ----

        /// <summary>OsNetCap_InterruptWait: see <see cref="InterruptLine.Wait"/>; -1 also for a bad handle.</summary>
        public static int InterruptWait(nint line, int timeoutMilliseconds) => s_lines.Get(line)?.Line.Wait(timeoutMilliseconds) ?? -1;

        /// <summary>OsNetCap_InterruptTake: see <see cref="InterruptLine.Take"/>.</summary>
        public static int InterruptTake(nint line) => s_lines.Get(line)?.Line.Take() ?? -1;

        /// <summary>OsNetCap_InterruptDelivered: interrupts the line has received.</summary>
        public static long InterruptDelivered(nint line) => s_lines.Get(line)?.Line.Delivered ?? -1;

        /// <summary>OsNetCap_InterruptSoftware: a line no device drives; <see cref="InterruptRaise"/> fires it (tests).</summary>
        public static nint InterruptSoftware()
        {
            InterruptLine line = DeviceInterrupts.Allocate();
            return line == null ? 0 : s_lines.Add(new LineBinding { Line = line, Entry = -1 });
        }

        /// <summary>OsNetCap_InterruptRaise: delivers the line's vector to this CPU, through the IDT like a device's.</summary>
        public static void InterruptRaise(nint line)
        {
            LineBinding binding = s_lines.Get(line);
            if (binding != null && binding.MsiX == null && !binding.Line.IsClosed)
                LocalApic.SendToSelf(binding.Line.Vector);
        }

        /// <summary>OsNetCap_InterruptClose: masks the source, frees the vector, and ends every wait on the line with -1.</summary>
        public static void InterruptClose(nint line)
        {
            LineBinding binding = s_lines.Remove(line);
            if (binding == null)
                return;
            binding.MsiX?.Mask(binding.Entry);
            binding.Line.Close();
        }

        /// <summary>OsNetCap_InterruptGroup: a set of lines one thread waits on (awaitable waits in the host).</summary>
        public static nint InterruptGroup() => s_groups.Add(new InterruptGroup());

        /// <summary>OsNetCap_InterruptGroupAdd: from now on <paramref name="line"/>'s interrupts also end the group's wait.</summary>
        public static int InterruptGroupAdd(nint group, nint line)
        {
            InterruptGroup set = s_groups.Get(group);
            LineBinding binding = s_lines.Get(line);
            if (set == null || binding == null)
                return -1;
            binding.Line.JoinGroup(set.Event);
            return 0;
        }

        /// <summary>OsNetCap_InterruptGroupWait: 1 when a member line fired or the group was woken, 0 on timeout, -1 for a bad handle.</summary>
        public static int InterruptGroupWait(nint group, int timeoutMilliseconds)
        {
            InterruptGroup set = s_groups.Get(group);
            return set == null ? -1 : set.Wait(timeoutMilliseconds) ? 1 : 0;
        }

        /// <summary>OsNetCap_InterruptGroupWake: ends the group's current or next wait.</summary>
        public static void InterruptGroupWake(nint group) => s_groups.Get(group)?.Wake();

        /// <summary>OsNetCap_InterruptGroupClose; its lines must have left it (closed) first.</summary>
        public static void InterruptGroupClose(nint group) => s_groups.Remove(group)?.Wake();

        // ---- DMA ----

        /// <summary>OsNetCap_DmaAllocate: zeroed, physically contiguous memory for a device; null if none is free.</summary>
        public static void* DmaAllocate(ulong bytes, ulong* physical)
        {
            if (bytes == 0)
                return null;
            ulong frames = PhysicalMemory.AlignUp(bytes, PhysicalMemory.FrameSize) / PhysicalMemory.FrameSize;
            ulong start = PhysicalMemory.TryAllocateContiguous(frames, PhysicalMemory.FrameSize);
            if (start == 0)
                return null;
            ulong address = PhysicalMemory.ToVirtual(start);
            lock (s_lock)
                s_dma.Add(address, frames);
            *physical = start;
            return (void*)address;
        }

        /// <summary>OsNetCap_DmaFree: memory from <see cref="DmaAllocate"/>, once no device uses it.</summary>
        public static void DmaFree(void* address)
        {
            ulong frames;
            lock (s_lock)
            {
                if (!s_dma.Remove((ulong)address, out frames))
                    return;
            }
            ulong physical = PhysicalMemory.FromVirtual((ulong)address);
            for (ulong i = 0; i < frames; i++)
                PhysicalMemory.FreeFrame(physical + i * PhysicalMemory.FrameSize);
        }

        /// <summary>
        /// OsNetCap_MemoryMap: entry <paramref name="index"/> of the physical memory map this boot was given (Limine's, from
        /// the firmware's; after a reload the handover's), sorted by base: its Limine type, or -1 past the last.
        /// </summary>
        public static int MemoryMap(int index, ulong* start, ulong* length)
        {
            var memmap = (Boot.MemmapResponse*)Boot.Limine.Requests()->Memmap.Response;
            if (memmap == null || index < 0 || (ulong)index >= memmap->EntryCount)
                return -1;
            Boot.MemmapEntry* entry = memmap->Entries[index];
            *start = entry->Base;
            *length = entry->Length;
            return (int)entry->Type;
        }

        // ---- port I/O ----

        /// <summary>OsNetCap_PortOpen: ports [first, first + count); 0 if the range overlaps one the nucleus drives.</summary>
        public static nint PortOpen(int first, int count)
        {
            if (first < 0 || count <= 0 || first + count > 0x10000)
                return 0;
            foreach ((ushort low, ushort high) in s_nucleusPorts)
            {
                if (first <= high && first + count - 1 >= low)
                    return 0;
            }
            return s_ports.Add(new PortRange { First = (ushort)first, Count = (ushort)count });
        }

        /// <summary>OsNetCap_PortRead: <paramref name="width"/> (1, 2 or 4) bytes at <paramref name="offset"/> in the range; all ones if outside it.</summary>
        public static uint PortRead(nint range, int offset, int width)
        {
            PortRange ports = s_ports.Get(range);
            if (ports == null || !ValidAccess(offset, width, ports.Count))
                return uint.MaxValue;
            ushort port = (ushort)(ports.First + offset);
            return width switch { 1 => Cpu.In8(port), 2 => Cpu.In16(port), _ => Cpu.In32(port) };
        }

        /// <summary>OsNetCap_PortWrite; ignored outside the range.</summary>
        public static void PortWrite(nint range, int offset, int width, uint value)
        {
            PortRange ports = s_ports.Get(range);
            if (ports == null || !ValidAccess(offset, width, ports.Count))
                return;
            ushort port = (ushort)(ports.First + offset);
            switch (width)
            {
                case 1: Cpu.Out8(port, (byte)value); break;
                case 2: Cpu.Out16(port, (ushort)value); break;
                default: Cpu.Out32(port, value); break;
            }
        }

        /// <summary>OsNetCap_PortClose.</summary>
        public static void PortClose(nint range) => s_ports.Remove(range);

        // ---- framebuffer ----

        /// <summary>OsNetCap_FramebufferClaim: the boot framebuffer, for the host's terminal; from now on the nucleus log is serial-only, or the terminal's to show.</summary>
        /// <returns>0, or -1 if there is no framebuffer or it is claimed already.</returns>
        public static int FramebufferClaim(Console.FramebufferInfo* info) => Diagnostics.Log.ClaimScreen(info) ? 0 : -1;

        /// <summary>OsNetCap_FramebufferRelease: the nucleus draws its log on the framebuffer again.</summary>
        public static void FramebufferRelease() => Diagnostics.Log.ReleaseScreen();

        /// <summary>
        /// OsNetCap_FramebufferEdid: the EDID the firmware read from the framebuffer's display, as bytes: up to
        /// <paramref name="capacity"/> copied to <paramref name="destination"/>. Claimed or not, and the nucleus reads none
        /// of it: the host's display services parse it.
        /// </summary>
        /// <returns>The EDID's whole size; 0 when the firmware gave none.</returns>
        public static int FramebufferEdid(byte* destination, int capacity) => capacity < 0 ? 0 : Console.FramebufferConsole.CopyEdid(destination, capacity);

        // ---- RAM disks ----

        /// <summary>
        /// OsNetCap_RamDisk: disk image <paramref name="index"/> that the boot loader loaded (a module under <c>/disks/</c>),
        /// to read and write in place through the direct map. Writes last until the machine resets.
        /// </summary>
        /// <remarks>
        /// The bytes stay in Limine's executable-and-modules memory, which the frame allocator never hands out and the GC
        /// never sees, so they are the host's for the whole boot; a host that restarts gets the same bytes, writes included.
        /// </remarks>
        /// <returns>0, or -1 when there is no such image.</returns>
        public static int RamDisk(int index, byte** data, ulong* size)
        {
            Boot.LimineFile* file = Boot.BootModules.Disk(index);
            if (file == null)
                return -1;
            *data = file->Address;
            *size = file->Size;
            return 0;
        }

        private static bool ValidAccess(int offset, int width, int size)
            => width is 1 or 2 or 4 && offset >= 0 && offset % width == 0 && offset + width <= size;

        private static uint Read(byte* address, int width) => width switch
        {
            1 => System.Threading.Volatile.Read(ref *address),
            2 => System.Threading.Volatile.Read(ref *(ushort*)address),
            _ => System.Threading.Volatile.Read(ref *(uint*)address),
        };

        // ---- physical runs ----

        /// <summary>
        /// OsNetCap_PhysicalRuns: the physical memory behind the kernel mapping [<paramref name="address"/>, +
        /// <paramref name="bytes"/>), as (physical, length) pairs in <paramref name="runs"/>, at most
        /// <paramref name="capacity"/> of them (<see cref="Memory.PhysicalRuns.Collect"/>); how many runs there are, or -1 if
        /// a page of it is unmapped or is not usable RAM (a device's memory, the kernel image).
        /// </summary>
        /// <remarks>
        /// The answer holds as long as the mapping does: for the GC heap that is the whole boot, since its pages are mapped
        /// once and never unmapped or moved, and a pinned object in it never moves (OS-Plan.md D37, D72). A driver gives a
        /// device a pinned array this way. Page tables are read without a lock: the GC heap's never change after boot.
        /// </remarks>
        public static int PhysicalRuns(void* address, ulong bytes, ulong* runs, int capacity)
        {
            var translation = new KernelTranslation();
            return Memory.PhysicalRuns.Collect(ref translation, (ulong)address, bytes, new System.Span<ulong>(runs, capacity < 0 ? 0 : 2 * capacity));
        }

        /// <summary>The kernel's page tables, and Limine's usable entries (the frames the allocator hands out) as RAM.</summary>
        private struct KernelTranslation : IPageTranslation
        {
            private ulong _usableStart, _usableEnd;

            public ulong Translate(ulong virtualAddress) => KernelAddressSpace.Tables->Translate(virtualAddress);

            public bool IsRam(ulong physical)
            {
                if (physical >= _usableStart && physical < _usableEnd)
                    return true;
                var memmap = (Boot.MemmapResponse*)Boot.Limine.Requests()->Memmap.Response;
                for (ulong i = 0; memmap != null && i < memmap->EntryCount; i++)
                {
                    Boot.MemmapEntry* entry = memmap->Entries[i];
                    if (entry->Type == Boot.MemmapType.Usable && physical >= entry->Base && physical - entry->Base < entry->Length)
                    {
                        _usableStart = entry->Base;
                        _usableEnd = entry->Base + entry->Length;
                        return true;
                    }
                }
                return false;
            }
        }
    }
}
