using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using OsNet.Drivers.Amd.Discovery;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Amd
{
    /// <summary>
    /// A model of the 780M as R1 read it, for the dry run (<c>gpu amd dry-run</c>) and the unit tests: the driver runs its
    /// whole sequence against it and logs every exchange as it would on the device, which it never touches. Registers hold
    /// what is written; the model answers where the device would: <c>MM_INDEX</c>/<c>MM_DATA</c> over its discovery table,
    /// NBIO's index pair for registers beyond the 512 KiB BAR, both hubs' TLB flushes, and the PSP, the SMU and the
    /// graphics core (<see cref="SimulatedGpu"/>'s other parts). The carve-out is native memory; the driver's pinned
    /// block gets made-up physical runs, and <see cref="Pointer"/> finds them.
    /// </summary>
    /// <remarks>
    /// <para>Its answers are what amdgpu's code expects, not recordings: what the device answers is the device run's to
    /// find. Where amdgpu's source does not say (whether <c>DESTROY_RINGS</c> clears <c>C2PMSG_71</c>, the PMFW's version,
    /// the TMR size <c>LOAD_TOC</c> answers, <c>GB_ADDR_CONFIG</c>), the model's choice is a property a test can change.</para>
    /// <para>Faults are injected by name: a PSP command's status or missing fence, an SMU message's answer or silence, an
    /// autoload that never completes, a CP that never idles.</para>
    /// </remarks>
    public unsafe partial class SimulatedGpu : IAmdGpuHardware
    {
        public const ulong CarveOutPhysical = 0x640000000, CarveOutGpu = 0x8000000000;
        public const uint BarBytes = 512 << 10;
        public const string DiscoveryResource = "780m-ip-discovery.bin";

        private readonly byte[] _table;
        private readonly Dictionary<uint, uint> _initial = [];
        private readonly List<nint> _native = [];
        private byte* _carveOut;
        private uint _mmIndex = 0x9fe087fc, _mmIndexHigh, _pcieIndex;

        /// <param name="carveOutMiB">The carve-out's size: 512 as the device's; the dry run in an image takes less memory.</param>
        public SimulatedGpu(int carveOutMiB = 512, byte[] discoveryTable = null)
        {
            _table = discoveryTable ?? Discovery780m();
            CarveOutBytes = (ulong)carveOutMiB << 20;
            Discovery = IpDiscoveryTable.Parse(_table);
            Regs = AmdRegisters.From(Discovery);
            Set(FixedRegisters.MP0_SMN_C2PMSG_33, 0x80000000);
            Set(FixedRegisters.RCC_CONFIG_MEMSIZE, (uint)carveOutMiB);
            Set(Regs.Mmhub.MMMC_VM_FB_LOCATION_BASE.Address, (uint)(CarveOutGpu >> 24));
            Set(Regs.Mmhub.MMMC_VM_FB_LOCATION_TOP.Address, (uint)((CarveOutGpu + CarveOutBytes - 1) >> 24));
            Set(Regs.Mmhub.MMMC_VM_FB_OFFSET.Address, (uint)(CarveOutPhysical >> 24));
            Set(Regs.Mmhub.MMMC_VM_MX_L1_TLB_CNTL.Address, 0x501);
            Set(Regs.Mmhub.MMVM_L2_CNTL.Address, 0x00080602);
            Set(Regs.Mmhub.MMVM_CONTEXT_CNTL(0).Address, 0x01fffe00);
            Set(Regs.Dcn.HUBP_DCSURF_PRI_VIEWPORT_DIMENSION(0).Address, 1440u << 16 | 2560);
            Set(Regs.Dcn.HUBPREQ_DCSURF_SURFACE_PITCH(0).Address, 2559);
            Set(Regs.Dcn.OTG_OTG_CONTROL(0).Address, 0x00010201);
            Set(Regs.Dcn.OTG_OTG_V_TOTAL(0).Address, 1480);
            Set(Regs.Dcn.OTG_OTG_H_TOTAL(0).Address, 2719);
            for (int mpcc = 0; mpcc < Regs.Dcn.MPCC_MPCC_OPP_ID_Count; mpcc++)
                Set(Regs.Dcn.MPCC_MPCC_OPP_ID(mpcc).Address, mpcc == 0 ? 0u : 0xFu);     // pipe 0's tree feeds OPP 0; the rest are in none
            Set(Regs.Dcn.HUBPREQ_REF_FREQ_TO_PIX_FREQ(0).Address, ReferenceToPixel);
            Set(Regs.Dcn.OTG_OTG_V_BLANK_START_END(0).Address, 1478u | 38u << 16);
            InitPlatform();
            InitDisplay();
            foreach ((uint address, uint value) in Values)
                _initial[address] = value;
        }

        /// <summary>The 780M's own discovery table (GPU-Device-Plan.md R1), which this assembly carries for the model.</summary>
        public static byte[] Discovery780m()
        {
            using Stream stream = typeof(SimulatedGpu).Assembly.GetManifestResourceStream(DiscoveryResource)
                                  ?? throw new InvalidOperationException($"{DiscoveryResource} is not embedded");
            var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            return bytes.ToArray();
        }

        public IpDiscoveryTable Discovery { get; }
        public AmdRegisters Regs { get; }
        public ulong CarveOutBytes { get; }

        /// <summary>Every register's value by dword address; unwritten ones read 0.</summary>
        public Dictionary<uint, uint> Values { get; } = [];

        /// <summary>Every write in order, by dword address, the index windows' own excepted.</summary>
        public List<(uint Address, uint Value)> Writes { get; } = [];

        /// <summary>Each written register's value before its first write: what a stop must put back.</summary>
        public Dictionary<uint, uint> FoundBefore { get; } = [];

        /// <summary>Every dword address read or written.</summary>
        public HashSet<uint> Touched { get; } = [];

        /// <summary>False: the hubs' TLB flushes are never acknowledged.</summary>
        public bool Acknowledge { get; set; } = true;

        /// <summary>Registers reached through NBIO's index pair because they lie beyond the BAR.</summary>
        public int IndirectAccesses { get; private set; }

        /// <summary>The dword addresses reached through the index pair.</summary>
        public HashSet<uint> Indirect { get; } = [];

        public bool Disposed { get; private set; }

        public IRegisterSpace Registers => new Space(this);
        public uint RegistersLength => BarBytes;

        public uint Initial(uint address) => _initial.TryGetValue(address, out uint value) ? value : 0;

        public uint Get(Register register) => Values.TryGetValue(register.Address, out uint value) ? value : 0;

        public DeviceMemory MapCarveOut(ulong physical, ulong length)
        {
            if (physical != CarveOutPhysical || length != CarveOutBytes)
                return null;
            if (_carveOut == null)
            {
                _carveOut = (byte*)NativeMemory.AllocZeroed((nuint)CarveOutBytes);
                _native.Add((nint)_carveOut);
            }
            return new DeviceMemory(_carveOut, length, MemoryCaching.WriteCombining);
        }

        public InterruptLine OpenInterrupt() => null;

        public void Dispose() => Disposed = true;

        /// <summary>Frees the native memory; the driver must be stopped.</summary>
        public void Free()
        {
            foreach (nint block in _native)
                NativeMemory.Free((void*)block);
            _native.Clear();
            _carveOut = null;
            _runs.Clear();
        }

        /// <summary>The CPU's view of a carve-out GPU address.</summary>
        public byte* CarveOut(ulong gpu) => _carveOut + (gpu - CarveOutGpu);

        /// <summary>
        /// What a GPU engine reaches at <paramref name="gpu"/>: the carve-out through the system aperture, or a page VMID 0's
        /// GART maps, by its table in the carve-out; null for an address neither covers or an entry that is not valid.
        /// </summary>
        public byte* Translate(ulong gpu)
        {
            // A 48-bit address space: a shader's 64-bit address is sign-extended from bit 47 (RADV's 32-bit window is
            // 0xFFFF8000_xxxxxxxx), a packet's is not; the hub sees bits 47-0 either way.
            ulong high = gpu >> 47;
            if (high != 0 && high != 0x1FFFF && high != 1)
                return null;
            gpu &= 0xFFFF_FFFF_FFFF;
            if (_carveOut != null && gpu >= CarveOutGpu && gpu < CarveOutGpu + CarveOutBytes)
                return CarveOut(gpu);
            MmhubRegisters mm = Regs.Mmhub;
            ulong start = (ulong)Get(mm.MMVM_CONTEXT_PAGE_TABLE_START_ADDR_HI32(0)) << 44 | (ulong)Get(mm.MMVM_CONTEXT_PAGE_TABLE_START_ADDR_LO32(0)) << 12;
            ulong end = (ulong)Get(mm.MMVM_CONTEXT_PAGE_TABLE_END_ADDR_HI32(0)) << 44 | (ulong)Get(mm.MMVM_CONTEXT_PAGE_TABLE_END_ADDR_LO32(0)) << 12 | 0xFFF;
            ulong table = ((ulong)Get(mm.MMVM_CONTEXT_PAGE_TABLE_BASE_ADDR_HI32(0)) << 32 | Get(mm.MMVM_CONTEXT_PAGE_TABLE_BASE_ADDR_LO32(0))) & ~0xFFFUL;
            if (_carveOut == null || start == 0 || gpu < start || gpu > end || table < CarveOutPhysical || table >= CarveOutPhysical + CarveOutBytes)
                return null;
            ulong entry = *(ulong*)(_carveOut + (table - CarveOutPhysical) + (gpu - start) / PageTableEntry.PageSize * 8);
            if ((PageTableEntry.FlagsOf(entry) & PteFlags.Valid) == 0)
                return null;
            byte* page = Pointer(PageTableEntry.AddressOf(entry));
            return page == null ? null : page + gpu % PageTableEntry.PageSize;
        }

        /// <summary>A register's address is the graphics core's; the tests' model knows which (the image's has no reflection to spare).</summary>
        protected virtual bool IsGraphicsCore(uint address) => false;

        /// <summary>Accesses to a graphics-core register while the core was powered down (the driver must make none).</summary>
        public int UnpoweredAccesses { get; private set; }

        protected void Set(uint address, uint value) => Values[address] = value;

        private uint Read(uint address)
        {
            uint index = Regs.Nbio.BIF_BX0_PCIE_INDEX2.Address, data = Regs.Nbio.BIF_BX0_PCIE_DATA2.Address;
            if (address == FixedRegisters.MM_INDEX)
                return _mmIndex;
            if (address == FixedRegisters.MM_INDEX_HI)
                return _mmIndexHigh;
            if (address == FixedRegisters.MM_DATA)
            {
                ulong offset = ((ulong)_mmIndexHigh << 31 | (_mmIndex & 0x7FFFFFFF)) - (CarveOutBytes - IpDiscoveryTable.OffsetFromTop);
                return offset + 4 <= (ulong)_table.Length ? BitConverter.ToUInt32(_table, (int)offset) : 0;
            }
            if (address == index)
                return _pcieIndex;
            if (address == data)
            {
                IndirectAccesses++;
                Indirect.Add(_pcieIndex / 4);
                return Register(_pcieIndex / 4);
            }
            if (address == Regs.Nbio.BIF_BX_PF0_RSMU_INDEX.Address)
                return _rsmuIndex;
            if (address == Regs.Nbio.BIF_BX_PF0_RSMU_DATA.Address)
            {
                Touched.Add(_rsmuIndex / 4);
                return Values.TryGetValue(_rsmuIndex / 4, out uint port) ? port : 0;
            }
            return Register(address);
        }

        private uint Register(uint address)
        {
            Touched.Add(address);
            if (IsGraphicsCore(address) && !GraphicsPowered)
            {
                UnpoweredAccesses++;
                return uint.MaxValue;
            }
            if (address == Regs.Mmhub.MMVM_INVALIDATE_ENG_SEM(17).Address)
                return 1;
            if (address == Regs.Mmhub.MMVM_INVALIDATE_ENG_ACK(17).Address || address == Regs.Gc.GCVM_INVALIDATE_ENG_ACK(17).Address)
                return Acknowledge ? 1u : 0;
            if (DisplayRead(address, out uint display))
                return display;
            if (IsBanked(address))
                return BankOf(SelectedKey()).TryGetValue(address, out uint banked) ? banked : 0;
            return Values.TryGetValue(address, out uint value) ? value : 0;
        }

        private void Write(uint address, uint value)
        {
            uint index = Regs.Nbio.BIF_BX0_PCIE_INDEX2.Address, data = Regs.Nbio.BIF_BX0_PCIE_DATA2.Address;
            if (address == FixedRegisters.MM_INDEX)
                _mmIndex = value;
            else if (address == FixedRegisters.MM_INDEX_HI)
                _mmIndexHigh = value;
            else if (address == index)
                _pcieIndex = value;
            else if (address == data)
            {
                IndirectAccesses++;
                Indirect.Add(_pcieIndex / 4);
                Store(_pcieIndex / 4, value);
            }
            else if (address == Regs.Nbio.BIF_BX_PF0_RSMU_INDEX.Address)
                _rsmuIndex = value;
            else if (address == Regs.Nbio.BIF_BX_PF0_RSMU_DATA.Address)
            {
                // The PCIe port's own space: recorded like any write, never through the BAR.
                Touched.Add(_rsmuIndex / 4);
                if (Recording)
                    Writes.Add((_rsmuIndex / 4, value));
                FoundBefore.TryAdd(_rsmuIndex / 4, Values.TryGetValue(_rsmuIndex / 4, out uint before) ? before : 0);
                Values[_rsmuIndex / 4] = value;
            }
            else
                Store(address, value);
        }

        private void Store(uint address, uint value)
        {
            if (address * 4UL >= BarBytes && address != _pcieIndex / 4)
                throw new InvalidOperationException($"a direct access at 0x{address:x}, beyond the BAR");
            Touched.Add(address);
            if (IsGraphicsCore(address) && !GraphicsPowered)
            {
                UnpoweredAccesses++;
                return;
            }
            if (Recording)
                Writes.Add((address, value));
            if (IsBanked(address))
            {
                int key = SelectedKey();
                BankOf(key)[address] = value;
                BankWritten(key, address, value);
                return;
            }
            FoundBefore.TryAdd(address, Values.TryGetValue(address, out uint before) ? before : 0);
            Values[address] = value;
            QueueWritten(address, value);
            // The IH's overflow ends when the driver pulses WPTR_OVERFLOW_CLEAR.
            if (address == Regs.Osssys.IH_RB_CNTL.Address && (value & OsssysRegisters.IH_RB_CNTL__WPTR_OVERFLOW_CLEAR_MASK) != 0
                && Values.TryGetValue(Regs.Osssys.IH_RB_WPTR.Address, out uint wptr))
                Values[Regs.Osssys.IH_RB_WPTR.Address] = wptr & ~OsssysRegisters.IH_RB_WPTR__RB_OVERFLOW_MASK;
            Written(address, value);
        }

        private sealed class Space(SimulatedGpu model) : IRegisterSpace
        {
            public uint Read32(uint offset) => model.Read(offset / 4);
            public void Write32(uint offset, uint value) => model.Write(offset / 4, value);
            public byte Read8(uint offset) => throw new InvalidOperationException();
            public ushort Read16(uint offset) => throw new InvalidOperationException();
            public void Write8(uint offset, byte value) => throw new InvalidOperationException();
            public void Write16(uint offset, ushort value) => throw new InvalidOperationException();
        }

        /// <summary>
        /// The CPU's view of a physical address the model handed out: the carve-out's, or a run of a pinned block's. A run's
        /// address is made up (from <see cref="SystemPhysicalBase"/>, below the 48 bits a page-table entry holds), since a
        /// pointer may lie in the kernel's upper half.
        /// </summary>
        public byte* Pointer(ulong physical)
        {
            if (_carveOut != null && physical >= CarveOutPhysical && physical < CarveOutPhysical + CarveOutBytes)
                return _carveOut + (physical - CarveOutPhysical);
            if (physical < SystemPhysicalBase || (physical - SystemPhysicalBase) / (2 * RunBytes) >= (ulong)_runs.Count)
                return null;
            (nint pointer, ulong length) = _runs[(int)((physical - SystemPhysicalBase) / (2 * RunBytes))];
            ulong offset = (physical - SystemPhysicalBase) % (2 * RunBytes);
            return offset < length ? (byte*)pointer + offset : null;
        }

        /// <summary>Where the made-up physical addresses of pinned blocks start: 64 GiB, far from the carve-out's.</summary>
        public const ulong SystemPhysicalBase = 0x10_0000_0000;

        /// <summary>
        /// How the model splits a block into runs: 64 KiB each, a gap between them, the last first, so the GART's entries
        /// are proven to follow the runs and not assume one contiguous range.
        /// </summary>
        public const ulong RunBytes = 64 << 10;

        /// <summary>Run <c>i</c> is at <see cref="SystemPhysicalBase"/> + 2i · <see cref="RunBytes"/>.</summary>
        private readonly List<(nint Pointer, ulong Length)> _runs = [];
        private readonly List<byte[]> _kept = [];

        /// <summary>Blocks the driver handed to <see cref="KeepForever"/>: memory it could not prove the GPU done with.</summary>
        public int KeptBlocks => _kept.Count;

        public PhysicalRun[] PhysicalRuns(byte* address, ulong bytes)
        {
            if ((ulong)address % PageTableEntry.PageSize != 0 || bytes % PageTableEntry.PageSize != 0)
                return null;
            int count = (int)((bytes + RunBytes - 1) / RunBytes);
            var runs = new PhysicalRun[count];
            for (int i = count - 1; i >= 0; i--)
            {
                ulong offset = (ulong)i * RunBytes, length = Math.Min(RunBytes, bytes - offset);
                runs[i] = new PhysicalRun(SystemPhysicalBase + (ulong)_runs.Count * 2 * RunBytes, length);
                _runs.Add(((nint)(address + offset), length));
            }
            return runs;
        }

        public void KeepForever(byte[] block) => _kept.Add(block);
    }
}
