using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using OsNet.Drivers.Amd;
using OsNet.Drivers.Amd.Discovery;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Hardware;

namespace OsNet.Kernel.HostTests
{
    /// <summary>
    /// A model of the 780M as R1 read it (GPU-Device-Plan.md §10), for the AMD driver's unit tests: its own discovery
    /// table behind <c>MM_INDEX</c>/<c>MM_DATA</c>, the frame-buffer window, the scanout the firmware set, registers that
    /// hold what is written, the TLB flush's semaphore and acknowledgement, NBIO's index pair for registers beyond the
    /// 512 KiB BAR, a carve-out and DMA memory in native memory (a DMA block's "physical" address is its pointer).
    /// </summary>
    internal sealed unsafe class AmdGpuModel : IAmdGpuHardware
    {
        public const ulong CarveOutPhysical = 0x640000000, CarveOutGpu = 0x8000000000, CarveOutBytes = 512UL << 20;
        public const uint BarBytes = 512 << 10;

        private readonly byte[] _table;
        private readonly Dictionary<uint, uint> _initial = [];
        private readonly List<nint> _native = [];
        private byte* _carveOut;
        private uint _mmIndex = 0x9fe087fc, _mmIndexHigh, _pcieIndex;

        public AmdGpuModel()
        {
            using Stream stream = typeof(AmdGpuModel).Assembly.GetManifestResourceStream("780m-ip-discovery.bin");
            var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            _table = bytes.ToArray();
            Discovery = IpDiscoveryTable.Parse(_table);
            Regs = AmdRegisters.From(Discovery);
            Set(FixedRegisters.MP0_SMN_C2PMSG_33, 0x80000000);
            Set(FixedRegisters.RCC_CONFIG_MEMSIZE, 512);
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
            Set(Regs.Dcn.OTG_OTG_V_BLANK_START_END(0).Address, 1478u | 38u << 16);
            foreach ((uint address, uint value) in Values)
                _initial[address] = value;
        }

        public IpDiscoveryTable Discovery { get; }
        public AmdRegisters Regs { get; }

        /// <summary>Every register's value by dword address; unwritten ones read 0.</summary>
        public Dictionary<uint, uint> Values { get; } = [];

        /// <summary>Every write in order, by dword address, the index windows' own excepted.</summary>
        public List<(uint Address, uint Value)> Writes { get; } = [];

        /// <summary>Every dword address read or written.</summary>
        public HashSet<uint> Touched { get; } = [];

        /// <summary>False: the TLB flush's acknowledgement never comes.</summary>
        public bool Acknowledge { get; set; } = true;

        /// <summary>Registers reached through NBIO's index pair because they lie beyond the BAR.</summary>
        public int IndirectAccesses { get; private set; }

        /// <summary>The dword addresses reached through the index pair.</summary>
        public HashSet<uint> Indirect { get; } = [];

        public int LiveDmaBlocks { get; private set; }
        public bool Disposed { get; private set; }

        public IRegisterSpace Registers => new Space(this);
        public uint RegistersLength => BarBytes;
        public IDmaAllocator Dma => new ModelDma(this);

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
        }

        /// <summary>The CPU's view of a GPU address the driver handed out: a carve-out address, or a GART page's.</summary>
        public byte* CarveOut(ulong gpu) => _carveOut + (gpu - CarveOutGpu);

        /// <summary>Every register address a block's generated class defines: its fields, and each family's units.</summary>
        public static HashSet<uint> AddressesOf(object registers) => [.. NamesOf(registers).Keys];

        /// <summary><see cref="AddressesOf"/> with each address's register name.</summary>
        public static Dictionary<uint, string> NamesOf(object registers)
        {
            var addresses = new Dictionary<uint, string>();
            foreach (FieldInfo field in registers.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                if (field.GetValue(registers) is Register r && r.IsPresent)
                    addresses.TryAdd(r.Address, field.Name);
            }
            foreach (MethodInfo method in registers.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (method.ReturnType != typeof(Register) || method.GetParameters().Length != 1)
                    continue;
                int count = (int)registers.GetType().GetProperty(method.Name + "_Count")!.GetValue(registers);
                for (int unit = 0; unit < count; unit++)
                {
                    var r = (Register)method.Invoke(registers, [unit]);
                    if (r.IsPresent)
                        addresses.TryAdd(r.Address, $"{method.Name}({unit})");
                }
            }
            return addresses;
        }

        private void Set(uint address, uint value) => Values[address] = value;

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
            return Register(address);
        }

        private uint Register(uint address)
        {
            Touched.Add(address);
            if (address == Regs.Mmhub.MMVM_INVALIDATE_ENG_SEM(17).Address)
                return 1;
            if (address == Regs.Mmhub.MMVM_INVALIDATE_ENG_ACK(17).Address)
                return Acknowledge ? 1u : 0;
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
            else
                Store(address, value);
        }

        private void Store(uint address, uint value)
        {
            if (address * 4UL >= BarBytes && address != _pcieIndex / 4)
                throw new InvalidOperationException($"a direct access at 0x{address:x}, beyond the BAR");
            Touched.Add(address);
            Writes.Add((address, value));
            Values[address] = value;
            // The IH's overflow ends when the driver pulses WPTR_OVERFLOW_CLEAR.
            if (address == Regs.Osssys.IH_RB_CNTL.Address && (value & OsssysRegisters.IH_RB_CNTL__WPTR_OVERFLOW_CLEAR_MASK) != 0
                && Values.TryGetValue(Regs.Osssys.IH_RB_WPTR.Address, out uint wptr))
                Values[Regs.Osssys.IH_RB_WPTR.Address] = wptr & ~OsssysRegisters.IH_RB_WPTR__RB_OVERFLOW_MASK;
        }

        private sealed class Space(AmdGpuModel model) : IRegisterSpace
        {
            public uint Read32(uint offset) => model.Read(offset / 4);
            public void Write32(uint offset, uint value) => model.Write(offset / 4, value);
            public byte Read8(uint offset) => throw new InvalidOperationException();
            public ushort Read16(uint offset) => throw new InvalidOperationException();
            public void Write8(uint offset, byte value) => throw new InvalidOperationException();
            public void Write16(uint offset, ushort value) => throw new InvalidOperationException();
        }

        private sealed class ModelDma(AmdGpuModel model) : IDmaAllocator
        {
            public DmaPages Allocate(int bytes)
            {
                byte* block = (byte*)NativeMemory.AlignedAlloc((nuint)bytes, 4096);
                new Span<byte>(block, bytes).Clear();
                model.LiveDmaBlocks++;
                return new DmaPages(block, (ulong)block, bytes, () =>
                {
                    model.LiveDmaBlocks--;
                    NativeMemory.AlignedFree(block);
                });
            }
        }
    }
}
