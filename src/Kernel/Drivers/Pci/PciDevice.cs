using System.Threading;
using OsNet.Kernel.Memory;

namespace OsNet.Kernel.Drivers.Pci
{
    /// <summary>One PCI function: identity, BARs, capabilities, and the command register bits drivers need.</summary>
    internal sealed unsafe class PciDevice
    {
        private const int CommandRegister = 0x04;
        private const ushort CommandIoSpace = 1 << 0;
        private const ushort CommandMemorySpace = 1 << 1;
        private const ushort CommandBusMaster = 1 << 2;
        private const ushort CommandInterruptDisable = 1 << 10;
        private const ushort StatusCapabilitiesList = 1 << 4;

        private readonly byte* _config;

        public PciDevice(byte bus, byte device, byte function, byte* config)
        {
            Bus = bus;
            Device = device;
            Function = function;
            _config = config;
        }

        public byte Bus { get; }
        public byte Device { get; }
        public byte Function { get; }
        public ushort VendorId => ReadWord(0x00);
        public ushort DeviceId => ReadWord(0x02);
        public byte ProgIf => ReadByte(0x09);
        public byte Subclass => ReadByte(0x0A);
        public byte Class => ReadByte(0x0B);
        public byte HeaderType => (byte)(ReadByte(0x0E) & 0x7F);

        /// <summary>bus &lt;&lt; 8 | device &lt;&lt; 3 | function, as PCI routing IDs.</summary>
        public uint Address => (uint)(Bus << 8 | Device << 3 | Function);

        private string _owner;

        /// <summary>Who drives the device: a nucleus driver's name, or the host's PCI capability; null while free.</summary>
        public string Owner => Volatile.Read(ref _owner);

        /// <returns>False if someone already owns the device.</returns>
        public bool TryClaim(string owner) => Interlocked.CompareExchange(ref _owner, owner, null) == null;

        public void Release() => Volatile.Write(ref _owner, null);

        public byte ReadByte(int offset) => Volatile.Read(ref _config[offset]);
        public ushort ReadWord(int offset) => Volatile.Read(ref *(ushort*)(_config + offset));
        public uint ReadDword(int offset) => Volatile.Read(ref *(uint*)(_config + offset));
        public void WriteByte(int offset, byte value) => Volatile.Write(ref _config[offset], value);
        public void WriteWord(int offset, ushort value) => Volatile.Write(ref *(ushort*)(_config + offset), value);
        public void WriteDword(int offset, uint value) => Volatile.Write(ref *(uint*)(_config + offset), value);

        /// <summary>Physical address of memory BAR <paramref name="index"/> (64-bit BARs span two slots); 0 for I/O or unset BARs.</summary>
        public ulong BarAddress(int index)
        {
            uint low = ReadDword(0x10 + index * 4);
            if ((low & 1) != 0)
                return 0;
            ulong address = low & ~0xFUL;
            if (((low >> 1) & 3) == 2)
                address |= (ulong)ReadDword(0x10 + (index + 1) * 4) << 32;
            return address;
        }

        private ulong[] _barSizes;

        /// <summary>The size of memory BAR <paramref name="index"/> found by <see cref="SizeBars"/>; 0 for I/O, unset or unimplemented BARs.</summary>
        public ulong BarSize(int index) => _barSizes != null && (uint)index < (uint)_barSizes.Length ? _barSizes[index] : 0;

        /// <summary>
        /// Sizes the memory BARs by the write-ones probe (PCI Local Bus 3.0 §6.2.5.1), with memory decoding off meanwhile
        /// so the device never decodes the probe's address. Once, at enumeration, before any driver maps a BAR.
        /// </summary>
        public void SizeBars()
        {
            int count = HeaderType switch { 0 => 6, 1 => 2, _ => 0 };
            _barSizes = new ulong[6];
            ushort command = ReadWord(CommandRegister);
            Threading.InterruptGuard guard = Threading.InterruptGuard.Enter();
            WriteWord(CommandRegister, (ushort)(command & ~(CommandMemorySpace | CommandIoSpace)));
            for (int index = 0; index < count; index++)
            {
                int register = 0x10 + index * 4;
                uint low = ReadDword(register);
                if ((low & 1) != 0)
                    continue;
                bool wide = ((low >> 1) & 3) == 2 && index + 1 < count;
                WriteDword(register, uint.MaxValue);
                ulong mask = ReadDword(register) & ~0xFUL;
                WriteDword(register, low);
                if (wide)
                {
                    uint high = ReadDword(register + 4);
                    WriteDword(register + 4, uint.MaxValue);
                    mask |= (ulong)ReadDword(register + 4) << 32;
                    WriteDword(register + 4, high);
                }
                else if (mask != 0)
                {
                    mask |= 0xFFFF_FFFF_0000_0000;
                }
                _barSizes[index] = mask == 0 ? 0 : ~mask + 1;           // a 64-bit BAR of 4 GiB or more has no size bit in its low half
                if (wide)
                    index++;
            }
            WriteWord(CommandRegister, command);
            guard.Exit();
        }

        /// <summary>Maps <paramref name="bytes"/> at <paramref name="offset"/> into memory BAR <paramref name="index"/> (uncached).</summary>
        public byte* MapBar(int index, uint offset, uint bytes)
        {
            ulong physical = BarAddress(index);
            return physical == 0 ? null : (byte*)KernelAddressSpace.MapMmio(physical + offset, bytes);
        }

        /// <summary>Offset of the first capability with ID <paramref name="id"/> after the one at <paramref name="after"/> (0: from the start); 0 if none.</summary>
        public int NextCapability(byte id, int after = 0)
        {
            if ((ReadWord(0x06) & StatusCapabilitiesList) == 0)
                return 0;
            int offset = after == 0 ? ReadByte(0x34) & 0xFC : ReadByte(after + 1) & 0xFC;
            for (int guard = 0; offset != 0 && guard < 48; guard++)
            {
                if (ReadByte(offset) == id)
                    return offset;
                offset = ReadByte(offset + 1) & 0xFC;
            }
            return 0;
        }

        /// <summary>Lets the device decode its memory BARs and master DMA; legacy INTx stays masked (drivers poll or use MSI-X).</summary>
        public void EnableMemoryAndBusMaster()
            => WriteWord(CommandRegister, (ushort)(ReadWord(CommandRegister) | CommandMemorySpace | CommandBusMaster | CommandInterruptDisable));

        public override string ToString()
            => $"{Bus:x2}:{Device:x2}.{Function} {VendorId:x4}:{DeviceId:x4} class {Class:x2}.{Subclass:x2}.{ProgIf:x2}";
    }
}
