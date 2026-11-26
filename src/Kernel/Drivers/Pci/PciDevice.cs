using OsNet.Kernel.Memory;

namespace OsNet.Kernel.Drivers.Pci
{
    /// <summary>One PCI function: identity, BARs, capabilities, and the command register bits drivers need.</summary>
    internal sealed unsafe class PciDevice
    {
        private const int CommandRegister = 0x04;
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
        public ushort VendorId => *(ushort*)_config;
        public ushort DeviceId => *(ushort*)(_config + 0x02);
        public byte ProgIf => _config[0x09];
        public byte Subclass => _config[0x0A];
        public byte Class => _config[0x0B];
        public byte HeaderType => (byte)(_config[0x0E] & 0x7F);

        public byte ReadByte(int offset) => _config[offset];
        public ushort ReadWord(int offset) => *(ushort*)(_config + offset);
        public uint ReadDword(int offset) => *(uint*)(_config + offset);
        public void WriteWord(int offset, ushort value) => *(ushort*)(_config + offset) = value;
        public void WriteDword(int offset, uint value) => *(uint*)(_config + offset) = value;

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
