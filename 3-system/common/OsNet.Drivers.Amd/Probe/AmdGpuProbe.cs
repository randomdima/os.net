using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using OsNet.Drivers.Amd.Discovery;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Display;
using OsNet.Drivers.Hardware;
using OsNet.Drivers.Pci;

namespace OsNet.Drivers.Amd.Probe
{
    /// <summary>
    /// The firmware framebuffer as the host's console has it: where the probe looks for the scanout in the CPU's address
    /// space, and the console's own mapping (<paramref name="Console"/>, optional) whose read times it compares.
    /// </summary>
    public readonly record struct FramebufferPlacement(ulong Physical, int Width, int Height, int Pitch, FirmwareFramebuffer Console = null);

    /// <summary>What <see cref="AmdGpuProbe.Run"/> found worth keeping beyond its text.</summary>
    public sealed class ProbeResult
    {
        /// <summary>The discovery table's bytes (its own length), or null if it was not read.</summary>
        public byte[] DiscoveryTable { get; init; }
    }

    /// <summary>
    /// GPU-Device-Plan.md R1: reads an AMD integrated GPU's state as the firmware left it and writes it out as text, for
    /// the plan's records: PCI configuration (BARs, MSI-X), the IP discovery table, the carve-out's place in the GPU's and
    /// the CPU's address spaces, the PSP's and the SMU's mailboxes, and the display engine's scanout.
    /// </summary>
    /// <remarks>
    /// <para>Reads only. Nothing is written to the GPU: not its command register (so closing the function leaves its bus
    /// mastering on, and the display scanning out), not an index register; the one write is the root complex's SMN index
    /// (<see cref="SmnWindow"/>). Registers are the generated ones for each block's discovery version (<see cref="AmdRegisters"/>);
    /// a block whose version has no definitions is skipped, with the reason.</para>
    /// <para>The graphics core is read only with <c>readGc</c>: before the SMU's <c>EnableGfxImu</c> it may be unpowered,
    /// and amdgpu touches none of its registers until the RLC's autoload is done (GPU-Device-Bringup.md §3).</para>
    /// </remarks>
    public static unsafe class AmdGpuProbe
    {
        public const ushort VendorAmd = 0x1002;
        private const int CapabilityMsi = 0x05, CapabilityPciExpress = 0x10, CapabilityMsiX = 0x11;
        private const int ExtendedResizableBar = 0x15;

        /// <summary>The first AMD display controller (class 03); null if there is none.</summary>
        public static PciFunctionInfo Find()
        {
            foreach (PciFunctionInfo function in PciEnumerator.Scan())
            {
                if (function.VendorId == VendorAmd && function.Class == 0x03)
                    return function;
            }
            return null;
        }

        public static ProbeResult Run(PciFunctionInfo gpu, FramebufferPlacement? framebuffer, bool readGc, TextWriter output)
        {
            var probe = new Session(output);
            return probe.Run(gpu, framebuffer, readGc);
        }

        private sealed class Session(TextWriter output)
        {
            private PciFunction _pci;
            private MmioRegion _mmio;
            private RegisterReader _registers;
            private AmdRegisters _regs;
            private IpDiscoveryTable _discovery;
            private byte[] _table;
            private ulong _memSizeBytes;
            private ulong _fbBase, _fbOffset;
            private bool _haveFbWindow;
            /// <summary>Where the CPU reaches the carve-out: <c>FB_OFFSET</c>, or the memory map's place whose start BAR 0 shows.</summary>
            private ulong? _carveOutCpu;

            public ProbeResult Run(PciFunctionInfo gpu, FramebufferPlacement? framebuffer, bool readGc)
            {
                output.WriteLine($"gpu probe: {gpu}, reads only");
                _pci = PciFunction.Open(gpu.Address);
                if (_pci == null)
                {
                    output.WriteLine("  the function is held by a driver; nothing read");
                    return new ProbeResult();
                }
                ushort commandBefore = _pci.Read16(0x04);
                try
                {
                    Configuration();
                    if (!MapRegisters())
                        return new ProbeResult();
                    Discovery(framebuffer);
                    if (_discovery != null)
                    {
                        MemoryHub(framebuffer);
                        SecurityProcessor();
                        PowerFirmware();
                        Display(framebuffer);
                        if (readGc)
                            GraphicsCore();
                        else
                            output.WriteLine("gc: not read (gpu probe --gc): before EnableGfxImu the core may be unpowered, and amdgpu reads none of it before the RLC's autoload");
                    }
                    else
                    {
                        output.WriteLine($"smu: FIRMWARE_FLAGS {FirmwareFlags()}; nothing else without the discovery table's bases");
                    }
                    ReadTimes(framebuffer);
                }
                finally
                {
                    _pci.Dispose();
                    output.WriteLine($"pci: command 0x{commandBefore:x4} before, 0x{ReadConfig16(gpu.Address, 0x04):x4} after the function was closed");
                }
                return new ProbeResult { DiscoveryTable = _table };
            }

            private void Configuration()
            {
                ushort command = _pci.Read16(0x04), status = _pci.Read16(0x06);
                output.WriteLine($"pci: revision 0x{_pci.Read8(0x08):x2}, command 0x{command:x4} (memory {On(command, 1)}, bus master {On(command, 2)}, INTx disabled {On(command, 10)}), status 0x{status:x4}");
                for (int bar = 0; bar < 6; bar++)
                {
                    uint raw = _pci.Read32(0x10 + bar * 4);
                    if ((raw & 1) != 0)
                    {
                        output.WriteLine($"  BAR {bar}: I/O at 0x{raw & ~3u:x} (I/O BARs are not sized by the nucleus)");
                        continue;
                    }
                    if (_pci.Bar(bar) is not { } memory)
                        continue;
                    output.WriteLine($"  BAR {bar}: memory at 0x{memory.Address:x}, {Size(memory.Size)}{(memory.Is64Bit ? ", 64-bit" : ", 32-bit")}{(memory.Prefetchable ? ", prefetchable" : "")}");
                    if (memory.Is64Bit)
                        bar++;
                }
                var ids = new List<string>();
                for (int at = FirstCapability(), guard = 0; at != 0 && guard < 48; at = _pci.Read8(at + 1) & 0xFC, guard++)
                    ids.Add($"0x{_pci.Read8(at):x2}@0x{at:x2}");
                output.WriteLine($"  capabilities: {string.Join(", ", ids)}");
                if (_pci.NextCapability(CapabilityMsi) is var msi and not 0)
                {
                    ushort control = _pci.Read16(msi + 2);
                    output.WriteLine($"  MSI: enabled {On(control, 0)}, {1 << ((control >> 1) & 7)} vector(s) capable, {(((control >> 7) & 1) != 0 ? "64-bit" : "32-bit")}");
                }
                if (_pci.NextCapability(CapabilityMsiX) is var msix and not 0)
                {
                    ushort control = _pci.Read16(msix + 2);
                    uint table = _pci.Read32(msix + 4), pba = _pci.Read32(msix + 8);
                    output.WriteLine($"  MSI-X: {(control & 0x7FF) + 1} vectors, enabled {On(control, 15)}, function mask {On(control, 14)}; table in BAR {table & 7} at 0x{table & ~7u:x}, PBA in BAR {pba & 7} at 0x{pba & ~7u:x}");
                }
                if (_pci.NextCapability(CapabilityPciExpress) is var express and not 0)
                    output.WriteLine($"  PCI Express: port type {(_pci.Read16(express + 2) >> 4) & 0xF}");
                var extended = new List<string>();
                int resizable = 0;
                for (int at = 0x100, guard = 0; at != 0 && guard < 64; guard++)
                {
                    uint header = _pci.Read32(at);
                    if (header == 0 || header == uint.MaxValue)
                        break;
                    extended.Add($"0x{header & 0xFFFF:x4}@0x{at:x3}");
                    if ((header & 0xFFFF) == ExtendedResizableBar)
                        resizable = at;
                    at = (int)(header >> 20) & 0xFFC;
                }
                output.WriteLine($"  extended capabilities: {(extended.Count == 0 ? "none" : string.Join(", ", extended))}");
                if (resizable != 0)
                {
                    int count = (int)(_pci.Read32(resizable + 8) >> 5) & 7;
                    for (int i = 0; i < Math.Max(count, 1); i++)
                    {
                        uint capability = _pci.Read32(resizable + 4 + i * 8), control = _pci.Read32(resizable + 8 + i * 8);
                        var sizes = new List<string>();
                        for (int bit = 4; bit < 32; bit++)
                        {
                            if ((capability >> bit & 1) != 0)
                                sizes.Add(Size(1UL << (bit + 16)));
                        }
                        output.WriteLine($"  resizable BAR {control & 7}: now {Size(1UL << ((int)(control >> 8 & 0x3F) + 20))}, supports {string.Join(" ", sizes)}");
                    }
                }
            }

            private int FirstCapability() => (_pci.Read16(0x06) & (1 << 4)) != 0 ? _pci.Read8(0x34) & 0xFC : 0;

            private bool MapRegisters()
            {
                if (_pci.Bar(5) is not { } bar || bar.Size > uint.MaxValue)
                {
                    output.WriteLine("mmio: no memory BAR 5; nothing more read");
                    return false;
                }
                _mmio = _pci.MapBar(5, 0, (uint)bar.Size);
                return _mmio != null;
            }

            private void Discovery(FramebufferPlacement? framebuffer)
            {
                _registers = new RegisterReader(_mmio);
                uint c2pmsg33 = _registers.ReadFixed(FixedRegisters.MP0_SMN_C2PMSG_33);
                uint memSize = _registers.ReadFixed(FixedRegisters.RCC_CONFIG_MEMSIZE);
                output.WriteLine($"early: MP0_SMN_C2PMSG_33 0x{c2pmsg33:x8} (firmware init {(c2pmsg33 >> 31 != 0 ? "done" : "NOT done")}), RCC_CONFIG_MEMSIZE {memSize} MiB, " +
                                 $"IP_DISCOVERY_VERSION 0x{_registers.ReadFixed(FixedRegisters.IP_DISCOVERY_VERSION):x}, DRIVER_SCRATCH_0..2 0x{_registers.ReadFixed(FixedRegisters.DRIVER_SCRATCH_0):x} " +
                                 $"0x{_registers.ReadFixed(FixedRegisters.DRIVER_SCRATCH_1):x} 0x{_registers.ReadFixed(FixedRegisters.DRIVER_SCRATCH_2):x}");
                if (memSize == 0 || memSize == uint.MaxValue)
                {
                    output.WriteLine("discovery: no carve-out size; the table's place is unknown, not read");
                    return;
                }
                _memSizeBytes = (ulong)memSize << 20;
                ulong offset = _memSizeBytes - IpDiscoveryTable.OffsetFromTop;

                byte[] bytes = null;
                string path = null;
                if (_pci.Bar(0) is { } aperture && aperture.Size >= offset + IpDiscoveryTable.ReservedBytes)
                {
                    bytes = ReadDwords(_pci.MapMemory(0, offset, IpDiscoveryTable.ReservedBytes, MemoryCaching.Uncached), IpDiscoveryTable.ReservedBytes);
                    path = $"BAR 0 + 0x{offset:x}";
                }
                else if (framebuffer is { } fb && !InAnyBar(fb.Physical))
                {
                    bytes = ReadDwords(_pci.MapReservedMemory(fb.Physical + offset, IpDiscoveryTable.ReservedBytes, MemoryCaching.Uncached), IpDiscoveryTable.ReservedBytes);
                    path = $"the framebuffer's physical address 0x{fb.Physical:x} + 0x{offset:x}, taken as the carve-out's start";
                }
                else if (FindCarveOutInMemoryMap(offset) is { } start)
                {
                    bytes = ReadDwords(_pci.MapReservedMemory(start + offset, IpDiscoveryTable.ReservedBytes, MemoryCaching.Uncached), IpDiscoveryTable.ReservedBytes);
                    path = $"the CPU at 0x{start:x} + 0x{offset:x}, a carve-out start found in the memory map";
                }
                if (bytes == null)
                {
                    output.WriteLine($"discovery: carve-out offset 0x{offset:x} is beyond BAR 0, and neither the framebuffer nor the memory map gives the carve-out's start; not read (MM_INDEX would be a write)");
                    return;
                }
                if (!IpDiscoveryTable.HasSignature(bytes))
                {
                    output.WriteLine($"discovery: no signature at {path} (0x{BitConverter.ToUInt32(bytes):x8})");
                    return;
                }
                try
                {
                    _discovery = IpDiscoveryTable.Parse(bytes);
                }
                catch (InvalidDataException e)
                {
                    output.WriteLine($"discovery: at {path}: {e.Message}");
                    return;
                }
                _table = bytes.AsSpan(0, _discovery.Length).ToArray();
                _regs = AmdRegisters.From(_discovery);
                output.WriteLine($"discovery: read through {path}: binary v{_discovery.VersionMajor}.{_discovery.VersionMinor}, {_discovery.Length} bytes, IP list v{_discovery.IpListVersion}, checksums good");
                foreach (IpBlock block in _discovery.Blocks)
                {
                    IpVersion v = block.Version;
                    string extra = (v.Variant != 0 || v.SubRevision != 0 ? $" variant {v.Variant} sub-revision {v.SubRevision}" : "") + (block.Harvest != 0 ? $" harvest 0x{block.Harvest:x}" : "");
                    output.WriteLine($"  die {block.Die} {block.Name,-10} #{block.Instance} {v}{extra}  bases {string.Join(" ", block.Bases.Select(b => $"0x{b:x}"))}");
                }
                if (_discovery.GcInfoVersion != null)
                {
                    var fields = new List<string>();
                    foreach (KeyValuePair<string, uint> field in _discovery.GcInfo)
                        fields.Add($"{field.Key}={field.Value}");
                    output.WriteLine($"  gc info v{_discovery.GcInfoVersion}: {string.Join(" ", fields)}");
                }
                output.WriteLine($"  harvested: {(_discovery.Harvested.Count == 0 ? "none" : string.Join(", ", _discovery.Harvested.Select(h => $"{h.Id} #{h.Instance}")))}");
                foreach ((int instance, uint fuses) in _discovery.VcnInstances)
                    output.WriteLine($"  vcn #{instance}: fuses 0x{fuses:x} (bit 0 AV1, 1 VP9, 2 HEVC, 3 H.264 disabled)");
            }

            /// <summary>
            /// The carve-out's CPU address when BAR 0 is smaller than the carve-out (the 780M's: 256 MiB of 512) and the
            /// console draws through BAR 0: the first place the memory map leaves for a carve-out of this size whose
            /// table offset holds the discovery signature. <see cref="MemoryHub"/> checks the answer against
            /// <c>FB_OFFSET</c>.
            /// </summary>
            /// <remarks>
            /// Candidates are reserved entries of at least the carve-out's size (either end), then the space just past
            /// each RAM entry, on <c>FB_OFFSET</c>'s 16 MiB grid, all above 4 GiB: below it the map's reserved entries
            /// and gaps hold the chipset's and devices' registers, where even a read may act.
            /// </remarks>
            private ulong? FindCarveOutInMemoryMap(ulong tableOffset)
            {
                const ulong grid = 1UL << 24, fourGiB = 1UL << 32;
                IReadOnlyList<MemoryRegion> map = PhysicalMemoryMap.Read();
                var candidates = new List<ulong>();
                foreach (MemoryRegion region in map)
                {
                    if (region.Kind is MemoryRegionKind.Reserved or MemoryRegionKind.ReservedMapped && region.Length >= _memSizeBytes)
                        candidates.AddRange([region.Start, region.End - _memSizeBytes]);
                }
                foreach (MemoryRegion region in map)
                {
                    if (region.Kind == MemoryRegionKind.Usable)
                        candidates.Add(region.End);
                }
                int ram = 0;
                foreach (ulong start in candidates.Where(c => c >= fourGiB && c % grid == 0).Distinct())
                {
                    if (_pci.MapReservedMemory(start + tableOffset, 4, MemoryCaching.Uncached) is not { } signature)
                    {
                        ram++;
                        continue;
                    }
                    uint first = Volatile.Read(ref *(uint*)signature.At(0, 4));
                    bool startsAtBar0 = SameAsBar0(start);
                    output.WriteLine($"discovery: carve-out start 0x{start:x}? 0x{first:x8} at its table offset; its first 64 KiB {(startsAtBar0 ? "are" : "are not")} BAR 0's");
                    if (startsAtBar0)
                        _carveOutCpu ??= start;
                    if (first == IpDiscoveryTable.BinarySignature)
                        return start;
                    if (startsAtBar0)
                        ReportUnreadableTop(start);
                }
                output.WriteLine($"discovery: no carve-out start in the memory map's {map.Count} entries ({ram} candidates were RAM)");
                return null;
            }

            /// <summary>Whether <paramref name="physical"/> holds what BAR 0 shows at offset 0 (the scanout, so up to three tries).</summary>
            private bool SameAsBar0(ulong physical)
            {
                const int bytes = 64 << 10;
                DeviceMemory direct = _pci.MapReservedMemory(physical, bytes, MemoryCaching.Uncached);
                DeviceMemory aperture = _pci.MapMemory(0, 0, bytes, MemoryCaching.Uncached);
                for (int attempt = 0; direct != null && aperture != null && attempt < 3; attempt++)
                {
                    if (ReadDwords(direct, bytes).AsSpan().SequenceEqual(ReadDwords(aperture, bytes)))
                        return true;
                }
                return false;
            }

            /// <summary>
            /// How much of the carve-out's top the CPU reads as all-ones at <paramref name="start"/>: on the 780M exactly the
            /// discovery table's 64 KiB, which amdgpu reads only through the GPU (<c>MM_INDEX</c>).
            /// </summary>
            private void ReportUnreadableTop(ulong start)
            {
                const ulong span = 32UL << 20, stride = 4096;
                if (_pci.MapReservedMemory(start + _memSizeBytes - span, span, MemoryCaching.Uncached) is not { } top)
                    return;
                ulong lowest = span;
                while (lowest > 0 && Volatile.Read(ref *(uint*)top.At(lowest - stride, 4)) == uint.MaxValue)
                    lowest -= stride;
                output.WriteLine($"  the carve-out's top {Size(span - lowest)} read all-ones through the CPU (from offset 0x{_memSizeBytes - span + lowest:x}, 4 KiB steps); below it, 0x{(lowest == 0 ? 0 : Volatile.Read(ref *(uint*)top.At(lowest - stride, 4))):x8}");
            }

            private bool InAnyBar(ulong physical)
            {
                for (int bar = 0; bar < 6; bar++)
                {
                    if (_pci.Bar(bar) is { } b && physical >= b.Address && physical - b.Address < b.Size)
                        return true;
                }
                return false;
            }

            private void MemoryHub(FramebufferPlacement? framebuffer)
            {
                MmhubRegisters mm = _regs.Mmhub;
                if (mm == null)
                {
                    output.WriteLine($"mmhub: {_discovery.Find(HardwareId.Mmhub)?.Version.ToString() ?? "absent"}, not one of {MmhubRegisters.Versions} there are definitions for; not read");
                    return;
                }
                uint? location = Read(mm.MMMC_VM_FB_LOCATION_BASE), top = Read(mm.MMMC_VM_FB_LOCATION_TOP), offset = Read(mm.MMMC_VM_FB_OFFSET);
                if (location == null || top == null || offset == null)
                    return;
                _fbBase = Address24(location, MmhubRegisters.MMMC_VM_FB_LOCATION_BASE__FB_BASE_MASK);
                ulong fbTop = Address24(top, MmhubRegisters.MMMC_VM_FB_LOCATION_TOP__FB_TOP_MASK) | 0xFFFFFF;
                _fbOffset = Address24(offset, MmhubRegisters.MMMC_VM_FB_OFFSET__FB_OFFSET_MASK);
                _haveFbWindow = true;
                _carveOutCpu = _fbOffset;
                ulong windowBytes = fbTop + 1 - _fbBase;
                output.WriteLine($"mmhub {mm.Version}: frame buffer at GPU 0x{_fbBase:x}..0x{fbTop:x} ({Size(windowBytes)}), at CPU physical 0x{_fbOffset:x} (FB_OFFSET); " +
                                 $"RCC_CONFIG_MEMSIZE says {Size(_memSizeBytes)}");
                uint? agpBot = Read(mm.MMMC_VM_AGP_BOT), agpTop = Read(mm.MMMC_VM_AGP_TOP), agpBase = Read(mm.MMMC_VM_AGP_BASE);
                uint? low = Read(mm.MMMC_VM_SYSTEM_APERTURE_LOW_ADDR), high = Read(mm.MMMC_VM_SYSTEM_APERTURE_HIGH_ADDR);
                // The system aperture's ends are in 256 KiB units (mmhub_v3_3_init_system_aperture_regs()).
                ulong apertureLow = (ulong)((low ?? 0) & MmhubRegisters.MMMC_VM_SYSTEM_APERTURE_LOW_ADDR__LOGICAL_ADDR_MASK) << 18;
                ulong apertureHigh = (ulong)((high ?? 0) & MmhubRegisters.MMMC_VM_SYSTEM_APERTURE_HIGH_ADDR__LOGICAL_ADDR_MASK) << 18 | 0x3FFFF;
                output.WriteLine($"  AGP 0x{Address24(agpBot, MmhubRegisters.MMMC_VM_AGP_BOT__AGP_BOT_MASK):x}..0x{Address24(agpTop, MmhubRegisters.MMMC_VM_AGP_TOP__AGP_TOP_MASK) | 0xFFFFFF:x} " +
                                 $"base 0x{Address24(agpBase, MmhubRegisters.MMMC_VM_AGP_BASE__AGP_BASE_MASK):x}; system aperture 0x{apertureLow:x}..0x{apertureHigh:x}");
                output.WriteLine($"  MX_L1_TLB_CNTL 0x{Read(mm.MMMC_VM_MX_L1_TLB_CNTL):x8}, VM_L2_CNTL 0x{Read(mm.MMVM_L2_CNTL):x8}, VM_CONTEXT0_CNTL 0x{Read(mm.MMVM_CONTEXT_CNTL(0)):x8}");

                IReadOnlyList<MemoryRegion> map = PhysicalMemoryMap.Read();
                ulong start = _fbOffset, end = _fbOffset + windowBytes;
                output.WriteLine($"memory map: {map.Count} entries; around the carve-out [0x{start:x}, 0x{end:x}):");
                bool overlapsRam = false;
                foreach (MemoryRegion region in map)
                {
                    if (region.End + (16UL << 20) < start || region.Start > end + (16UL << 20))
                        continue;
                    bool overlaps = region.Start < end && start < region.End;
                    overlapsRam |= overlaps && region.Kind is not (MemoryRegionKind.Reserved or MemoryRegionKind.Framebuffer or MemoryRegionKind.ReservedMapped);
                    output.WriteLine($"  0x{region.Start:x}..0x{region.End:x} {Size(region.Length)} {region.Kind}{(overlaps ? "  (overlaps)" : "")}");
                }
                output.WriteLine($"  the carve-out {(overlapsRam ? "OVERLAPS RAM in the map" : "is no RAM of the map")}" +
                                 (framebuffer is { } fb ? $"; the firmware framebuffer is at 0x{fb.Physical:x}, {(fb.Physical >= start && fb.Physical < end ? $"carve-out offset 0x{fb.Physical - start:x}" : InAnyBar(fb.Physical) ? "in a BAR" : "outside the carve-out")}" : ""));

                if (_table != null && !overlapsRam)
                {
                    DeviceMemory direct = _pci.MapReservedMemory(_fbOffset + _memSizeBytes - IpDiscoveryTable.OffsetFromTop, (ulong)_table.Length, MemoryCaching.Uncached);
                    byte[] again = direct == null ? null : ReadDwords(direct, _table.Length);
                    output.WriteLine($"  the table through the CPU at FB_OFFSET + 0x{_memSizeBytes - IpDiscoveryTable.OffsetFromTop:x}: " +
                                     (again == null ? "refused" : again.AsSpan().SequenceEqual(_table) ? "the same bytes" : "DIFFERENT bytes"));
                }
            }

            private void SecurityProcessor()
            {
                Mp0Registers mp0 = _regs.Mp0;
                if (mp0 == null)
                {
                    output.WriteLine($"psp: MP0 {_discovery.Find(HardwareId.Mp0)?.Version.ToString() ?? "absent"}, not one of {Mp0Registers.Versions}; not read");
                    return;
                }
                uint? v33 = Read(mp0.MP0_SMN_C2PMSG_33), v64 = Read(mp0.MP0_SMN_C2PMSG_64), v71 = Read(mp0.MP0_SMN_C2PMSG_71), v81 = Read(mp0.MP0_SMN_C2PMSG_81);
                output.WriteLine($"psp (MP0 {mp0.Version}): C2PMSG_81 0x{v81:x8} (sOS {(v81 is not (0 or null) ? "alive" : "NOT alive")}), C2PMSG_64 0x{v64:x8} (ready {(v64 >> 31 == 1 ? "yes" : "no")}), " +
                                 $"C2PMSG_71 0x{v71:x8} ({(v71 == 0 ? "no ring" : "a ring exists")}), C2PMSG_33 0x{v33:x8}");
            }

            private void PowerFirmware()
            {
                Mp1Registers mp1 = _regs.Mp1;
                if (mp1 == null)
                {
                    output.WriteLine($"smu: MP1 {_discovery.Find(HardwareId.Mp1)?.Version.ToString() ?? "absent"}, not one of {Mp1Registers.Versions}; not read");
                    return;
                }
                uint? message = Read(mp1.MP1_SMN_C2PMSG_66), argument = Read(mp1.MP1_SMN_C2PMSG_82), response = Read(mp1.MP1_SMN_C2PMSG_90);
                output.WriteLine($"smu (MP1 {mp1.Version}): last message 0x{message:x} argument 0x{argument:x} response 0x{response:x} " +
                                 $"({(response == 1 ? "OK" : response == 0 ? "busy or none yet" : "not OK")}); FIRMWARE_FLAGS {FirmwareFlags()}");
            }

            /// <summary>The PMFW's flags word, on the SMN: it needs no discovery base.</summary>
            private static string FirmwareFlags()
            {
                // MP1 13.0.4 and 13.0.11 alike (smu_v13_0_check_fw_status()).
                const uint address = SmnAddresses.MP1_Public | SmnAddresses.smnMP1_V13_0_4_FIRMWARE_FLAGS;
                using SmnWindow smn = SmnWindow.Open(out string why);
                uint? value = smn?.Read(address);
                bool up = value is { } v && Field.Get(v, Mp1Registers.MP1_FIRMWARE_FLAGS__INTERRUPTS_ENABLED_MASK, Mp1Registers.MP1_FIRMWARE_FLAGS__INTERRUPTS_ENABLED__SHIFT) != 0;
                return $"(SMN 0x{address:x}) " + (value is { } f ? $"0x{f:x8} (interrupts enabled {up}: the PMFW is {(up ? "up" : "NOT up")})" : $"not read: {why}");
            }

            private void Display(FramebufferPlacement? framebuffer)
            {
                DcnRegisters d = _regs.Dcn;
                if (d == null)
                {
                    output.WriteLine($"dcn: {_discovery.Find(HardwareId.Dmu)?.Version.ToString() ?? "absent"}, not one of {DcnRegisters.Versions}; not read");
                    return;
                }
                uint? dcnBase = Read(d.DCN_VM_FB_LOCATION_BASE), dcnTop = Read(d.DCN_VM_FB_LOCATION_TOP), dcnOffset = Read(d.DCN_VM_FB_OFFSET);
                output.WriteLine($"dcn {d.Version}: DCN_VM_FB_LOCATION 0x{Address24(dcnBase, DcnRegisters.DCN_VM_FB_LOCATION_BASE__FB_BASE_MASK):x}.." +
                                 $"0x{Address24(dcnTop, DcnRegisters.DCN_VM_FB_LOCATION_TOP__FB_TOP_MASK) | 0xFFFFFF:x}, DCN_VM_FB_OFFSET 0x{Address24(dcnOffset, DcnRegisters.DCN_VM_FB_OFFSET__FB_OFFSET_MASK):x}");
                for (int otg = 0; otg < d.OTG_OTG_CONTROL_Count; otg++)
                {
                    uint? control = Read(d.OTG_OTG_CONTROL(otg));
                    if (control is not { } c || Get(c, DcnRegisters.OTG_OTG_CONTROL__OTG_MASTER_EN_MASK, DcnRegisters.OTG_OTG_CONTROL__OTG_MASTER_EN__SHIFT) == 0)
                    {
                        output.WriteLine($"  OTG{otg}: control 0x{control:x8}, not running");
                        continue;
                    }
                    uint hTotal = Get(Read(d.OTG_OTG_H_TOTAL(otg)), DcnRegisters.OTG_OTG_H_TOTAL__OTG_H_TOTAL_MASK, DcnRegisters.OTG_OTG_H_TOTAL__OTG_H_TOTAL__SHIFT);
                    uint vTotal = Get(Read(d.OTG_OTG_V_TOTAL(otg)), DcnRegisters.OTG_OTG_V_TOTAL__OTG_V_TOTAL_MASK, DcnRegisters.OTG_OTG_V_TOTAL__OTG_V_TOTAL__SHIFT);
                    uint? hBlank = Read(d.OTG_OTG_H_BLANK_START_END(otg)), vBlank = Read(d.OTG_OTG_V_BLANK_START_END(otg));
                    uint frames0 = FrameCount(Read(d.OTG_OTG_STATUS_FRAME_COUNT(otg)));
                    var watch = Stopwatch.StartNew();
                    Thread.Sleep(500);
                    uint frames1 = FrameCount(Read(d.OTG_OTG_STATUS_FRAME_COUNT(otg)));
                    double hz = ((frames1 - frames0) & DcnRegisters.OTG_OTG_STATUS_FRAME_COUNT__OTG_FRAME_COUNT_MASK) / watch.Elapsed.TotalSeconds;
                    uint line = Get(Read(d.OTG_OTG_STATUS_POSITION(otg)), DcnRegisters.OTG_OTG_STATUS_POSITION__OTG_VERT_COUNT_MASK, DcnRegisters.OTG_OTG_STATUS_POSITION__OTG_VERT_COUNT__SHIFT);
                    output.WriteLine($"  OTG{otg}: running (control 0x{c:x8}), total {hTotal + 1}x{vTotal + 1}, " +
                                     $"h blank {Get(hBlank, DcnRegisters.OTG_OTG_H_BLANK_START_END__OTG_H_BLANK_START_MASK, DcnRegisters.OTG_OTG_H_BLANK_START_END__OTG_H_BLANK_START__SHIFT)}.." +
                                     $"{Get(hBlank, DcnRegisters.OTG_OTG_H_BLANK_START_END__OTG_H_BLANK_END_MASK, DcnRegisters.OTG_OTG_H_BLANK_START_END__OTG_H_BLANK_END__SHIFT)}, " +
                                     $"v blank {Get(vBlank, DcnRegisters.OTG_OTG_V_BLANK_START_END__OTG_V_BLANK_START_MASK, DcnRegisters.OTG_OTG_V_BLANK_START_END__OTG_V_BLANK_START__SHIFT)}.." +
                                     $"{Get(vBlank, DcnRegisters.OTG_OTG_V_BLANK_START_END__OTG_V_BLANK_END_MASK, DcnRegisters.OTG_OTG_V_BLANK_START_END__OTG_V_BLANK_END__SHIFT)}, " +
                                     $"frame {frames1}, {hz:F2} frames/s measured, at line {line}, status 0x{Read(d.OTG_OTG_STATUS(otg)):x8}");
                }
                // Power domains 0-3 are the four pipes' (dcn31_enable_power_gating_plane()).
                for (int pipe = 0; pipe < d.HUBP_DCHUBP_CNTL_Count; pipe++)
                {
                    uint? pg = Read(d.DOMAIN_PG_STATUS(pipe));
                    if (pg is not { } power || Get(power, DcnRegisters.DOMAIN_PG_STATUS__DOMAIN_PGFSM_PWR_STATUS_MASK, DcnRegisters.DOMAIN_PG_STATUS__DOMAIN_PGFSM_PWR_STATUS__SHIFT) != 0)
                    {
                        output.WriteLine($"  HUBP{pipe}: power domain status 0x{pg:x8}, gated: not read");
                        continue;
                    }
                    uint? control = Read(d.HUBP_DCHUBP_CNTL(pipe));
                    ulong address = (ulong)Get(Read(d.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS_HIGH(pipe)), DcnRegisters.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS_HIGH__PRIMARY_SURFACE_ADDRESS_HIGH_MASK,
                                        DcnRegisters.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS_HIGH__PRIMARY_SURFACE_ADDRESS_HIGH__SHIFT) << 32
                                    | (Read(d.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS(pipe)) ?? 0);
                    uint pitch = Get(Read(d.HUBPREQ_DCSURF_SURFACE_PITCH(pipe)), DcnRegisters.HUBPREQ_DCSURF_SURFACE_PITCH__PITCH_MASK, DcnRegisters.HUBPREQ_DCSURF_SURFACE_PITCH__PITCH__SHIFT);
                    uint format = Get(Read(d.HUBP_DCSURF_SURFACE_CONFIG(pipe)), DcnRegisters.HUBP_DCSURF_SURFACE_CONFIG__SURFACE_PIXEL_FORMAT_MASK, DcnRegisters.HUBP_DCSURF_SURFACE_CONFIG__SURFACE_PIXEL_FORMAT__SHIFT);
                    uint swMode = Get(Read(d.HUBP_DCSURF_TILING_CONFIG(pipe)), DcnRegisters.HUBP_DCSURF_TILING_CONFIG__SW_MODE_MASK, DcnRegisters.HUBP_DCSURF_TILING_CONFIG__SW_MODE__SHIFT);
                    uint? start = Read(d.HUBP_DCSURF_PRI_VIEWPORT_START(pipe)), size = Read(d.HUBP_DCSURF_PRI_VIEWPORT_DIMENSION(pipe));
                    output.WriteLine($"  HUBP{pipe}: powered, blank {On(Get(control, DcnRegisters.HUBP_DCHUBP_CNTL__HUBP_BLANK_EN_MASK, DcnRegisters.HUBP_DCHUBP_CNTL__HUBP_BLANK_EN__SHIFT))}, " +
                                     $"follows OTG{Get(control, DcnRegisters.HUBP_DCHUBP_CNTL__HUBP_VTG_SEL_MASK, DcnRegisters.HUBP_DCHUBP_CNTL__HUBP_VTG_SEL__SHIFT)}; " +
                                     $"surface at GPU 0x{address:x}, pitch {pitch} pixels, format {format} (8 is ARGB8888), tiling SW_MODE {swMode} (0 linear), " +
                                     $"viewport {Get(size, DcnRegisters.HUBP_DCSURF_PRI_VIEWPORT_DIMENSION__PRI_VIEWPORT_WIDTH_MASK, DcnRegisters.HUBP_DCSURF_PRI_VIEWPORT_DIMENSION__PRI_VIEWPORT_WIDTH__SHIFT)}x" +
                                     $"{Get(size, DcnRegisters.HUBP_DCSURF_PRI_VIEWPORT_DIMENSION__PRI_VIEWPORT_HEIGHT_MASK, DcnRegisters.HUBP_DCSURF_PRI_VIEWPORT_DIMENSION__PRI_VIEWPORT_HEIGHT__SHIFT)} " +
                                     $"at {Get(start, DcnRegisters.HUBP_DCSURF_PRI_VIEWPORT_START__PRI_VIEWPORT_X_START_MASK, DcnRegisters.HUBP_DCSURF_PRI_VIEWPORT_START__PRI_VIEWPORT_X_START__SHIFT)}," +
                                     $"{Get(start, DcnRegisters.HUBP_DCSURF_PRI_VIEWPORT_START__PRI_VIEWPORT_Y_START_MASK, DcnRegisters.HUBP_DCSURF_PRI_VIEWPORT_START__PRI_VIEWPORT_Y_START__SHIFT)}; " +
                                     $"SURFACE_CONTROL 0x{Read(d.HUBPREQ_DCSURF_SURFACE_CONTROL(pipe)):x8}, FLIP_CONTROL 0x{Read(d.HUBPREQ_DCSURF_FLIP_CONTROL(pipe)):x8}");
                    if (_haveFbWindow && address >= _fbBase && address - _fbBase < _memSizeBytes)
                    {
                        ulong carveOffset = address - _fbBase, cpu = _fbOffset + carveOffset;
                        output.WriteLine($"    the surface is at carve-out offset 0x{carveOffset:x}{(carveOffset == 0 ? " (offset 0)" : "")}, CPU physical 0x{cpu:x}" +
                                         (framebuffer is { } fb ? $"; the console draws at 0x{fb.Physical:x}, {(fb.Physical == cpu ? "the same memory" : InAnyBar(fb.Physical) ? "in a BAR: " + BarView(fb.Physical, carveOffset) : "ANOTHER place")}" : ""));
                    }
                }
            }

            private string BarView(ulong physical, ulong carveOffset)
            {
                PciBar? aperture = _pci.Bar(0);
                return aperture is { } bar && physical - bar.Address == carveOffset ? $"BAR 0 + 0x{carveOffset:x}, the surface seen through the GPU's aperture" : "not the surface's offset";
            }

            private void GraphicsCore()
            {
                GcRegisters gc = _regs.Gc;
                if (gc == null)
                {
                    output.WriteLine($"gc: {_discovery.Find(HardwareId.Gc)?.Version.ToString() ?? "absent"}, not one of {GcRegisters.Versions}; not read");
                    return;
                }
                output.WriteLine($"gc {gc.Version}: GRBM_STATUS 0x{Read(gc.GRBM_STATUS):x8}, CP_STAT 0x{Read(gc.CP_STAT):x8}, RLC_RLCS_BOOTLOAD_STATUS 0x{Read(gc.RLC_RLCS_BOOTLOAD_STATUS):x8}");
            }

            /// <summary>
            /// GPU-Device-Plan.md R0's open measurement: a whole frame read from the firmware framebuffer with plain dword
            /// loads, the BCL's copy and streaming loads (<see cref="ScanoutRead.CopyStreaming"/>), each through the
            /// address the console uses and, where it differs, through the carve-out's own CPU address.
            /// </summary>
            private void ReadTimes(FramebufferPlacement? framebuffer)
            {
                if (framebuffer is not { } fb)
                    return;
                ulong bytes = (ulong)fb.Pitch * (ulong)fb.Height;
                PciBar? aperture = _pci.Bar(0);
                bool inAperture = aperture is { } a && fb.Physical >= a.Address && fb.Physical - a.Address + bytes <= a.Size;
                ulong cpu = _carveOutCpu ?? 0;
                bool inCarveOut = _carveOutCpu != null && fb.Physical >= cpu && fb.Physical - cpu + bytes <= _memSizeBytes;
                var paths = new List<(string Name, DeviceMemory Memory)>();
                if (inAperture)
                {
                    ulong offset = fb.Physical - aperture.Value.Address;
                    paths.Add(($"BAR 0 + 0x{offset:x} (the console's address)", _pci.MapMemory(0, offset, bytes, MemoryCaching.WriteCombining)));
                    if (_carveOutCpu != null && offset + bytes <= _memSizeBytes)
                        paths.Add(($"the carve-out's CPU address 0x{cpu + offset:x}", _pci.MapReservedMemory(cpu + offset, bytes, MemoryCaching.WriteCombining)));
                }
                else
                {
                    paths.Add(($"0x{fb.Physical:x} (the console's address)", _pci.MapReservedMemory(fb.Physical, bytes, MemoryCaching.WriteCombining)));
                    if (inCarveOut && aperture is { } bar && fb.Physical - cpu + bytes <= bar.Size)
                        paths.Add(($"BAR 0 + 0x{fb.Physical - cpu:x}", _pci.MapMemory(0, fb.Physical - cpu, bytes, MemoryCaching.WriteCombining)));
                }
                uint[] row = new uint[fb.Width];
                foreach ((string name, DeviceMemory memory) in paths)
                {
                    if (memory == null)
                    {
                        output.WriteLine($"frame read through {name}: refused by the nucleus");
                        continue;
                    }
                    double plain = Time(y => { uint* source = (uint*)memory.At((ulong)y * (ulong)fb.Pitch, (ulong)fb.Width * 4); for (int x = 0; x < row.Length; x++) row[x] = source[x]; });
                    double copy = Time(y => new ReadOnlySpan<uint>(memory.At((ulong)y * (ulong)fb.Pitch, (ulong)fb.Width * 4), fb.Width).CopyTo(row));
                    double streaming = Time(y => ScanoutRead.CopyStreaming((uint*)memory.At((ulong)y * (ulong)fb.Pitch, (ulong)fb.Width * 4), row));
                    output.WriteLine($"frame read ({fb.Width}x{fb.Height}, {Size(bytes)}) through {name}, write-combining: plain loads {plain:F1} ms, Span.CopyTo {copy:F1} ms, streaming loads {streaming:F1} ms");
                }
                if (fb.Console is { } console)
                {
                    double streaming = Time(y => { fixed (uint* source = console.Row(y)) ScanoutRead.CopyStreaming(source, row); });
                    var rgb = new uint[fb.Width];
                    double capture = Time(y => console.ReadRow(y, rgb));
                    uint[] frame = new uint[fb.Width * fb.Height];
                    double whole = Time(y => console.ReadRow(y, frame.AsSpan(y * fb.Width, fb.Width)));
                    output.WriteLine($"frame read through the console's own mapping (what /screen reads): streaming loads {streaming:F1} ms, ReadRow {capture:F1} ms into one row, {whole:F1} ms into a whole frame");
                }

                double Time(Action<int> readRow)
                {
                    var watch = Stopwatch.StartNew();
                    for (int y = 0; y < fb.Height; y++)
                        readRow(y);
                    return watch.Elapsed.TotalMilliseconds;
                }
            }

            private uint? Read(Register register, [CallerArgumentExpression(nameof(register))] string name = null)
            {
                uint? value = _registers.Read(register, out string why);
                if (value == null)
                    output.WriteLine($"  ({name}: {why})");
                return value;
            }

            private static byte[] ReadDwords(DeviceMemory memory, int bytes)
            {
                if (memory == null)
                    return null;
                byte[] result = new byte[bytes];
                for (int i = 0; i + 4 <= bytes; i += 4)
                    BitConverter.TryWriteBytes(result.AsSpan(i), Volatile.Read(ref *(uint*)memory.At((ulong)i, 4)));
                return result;
            }

            private static ushort ReadConfig16(PciAddress address, int offset)
            {
                using PciFunction function = PciFunction.Open(address);
                return function?.Read16(offset) ?? 0xFFFF;
            }

            /// <summary>A frame-buffer window register's address field (in 16 MiB units, at bit 0) as a byte address.</summary>
            private static ulong Address24(uint? value, uint mask) => (ulong)((value ?? 0) & mask) << 24;

            private static uint Get(uint? value, uint mask, int shift) => Field.Get(value ?? 0, mask, shift);

            private static uint FrameCount(uint? value)
                => Get(value, DcnRegisters.OTG_OTG_STATUS_FRAME_COUNT__OTG_FRAME_COUNT_MASK, DcnRegisters.OTG_OTG_STATUS_FRAME_COUNT__OTG_FRAME_COUNT__SHIFT);

            private static string On(uint value, int bit) => On((value >> bit) & 1);

            private static string On(uint bit) => bit != 0 ? "on" : "off";

            private static string Size(ulong bytes)
                => bytes >= 1UL << 30 && bytes % (1UL << 30) == 0 ? $"{bytes >> 30} GiB" : bytes >= 1UL << 20 && bytes % (1UL << 20) == 0 ? $"{bytes >> 20} MiB" : bytes >= 1024 && bytes % 1024 == 0 ? $"{bytes >> 10} KiB" : $"{bytes} B";
        }
    }
}
