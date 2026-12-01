using System;

namespace OsNet.Kernel.Platform.Acpi
{
    /// <summary>A Generic Address Structure (ACPI 6.5 §5.2.3.2): a register in an address space.</summary>
    internal readonly struct GenericAddress
    {
        public const byte SystemMemory = 0;
        public const byte SystemIo = 1;

        public readonly byte Space;
        public readonly byte BitWidth;
        public readonly ulong Address;

        public GenericAddress(byte space, byte bitWidth, ulong address)
        {
            Space = space;
            BitWidth = bitWidth;
            Address = address;
        }

        public bool IsPresent => Address != 0;

        /// <summary>An I/O port of 8, 16 or 32 bits: the only kind the nucleus writes.</summary>
        public bool IsIoPort => Space == SystemIo && IsPresent && Address <= ushort.MaxValue && BitWidth is 8 or 16 or 32;

        public static GenericAddress Read(ReadOnlySpan<byte> table, int offset) =>
            new(table[offset], table[offset + 1], Fadt.U64(table, offset + 4));

        /// <summary>A FADT 1.0 block: a 32-bit port number and a length in bytes.</summary>
        public static GenericAddress Port(uint port, int bytes) => new(SystemIo, (byte)(bytes * 8), port);
    }

    /// <summary>
    /// What the nucleus reads from the FADT ("FACP"; ACPI 6.5 §5.2.9, Table 5.9): reset, sleep control, the legacy
    /// devices firmware declares, and where the DSDT is. Hardware-free, so stock .NET tests it against captured tables.
    /// </summary>
    /// <remarks>
    /// The 64-bit X_ fields win over their 32-bit forms when present (§5.2.9). Fields past a table's length read as
    /// absent: revision 1 tables end before IAPC_BOOT_ARCH and RESET_REG.
    /// </remarks>
    internal readonly struct Fadt
    {
        /// <summary>Fixed feature flags (Table 5.10): RESET_REG_SUP.</summary>
        public const uint FlagResetRegisterSupported = 1u << 10;
        /// <summary>Fixed feature flags: HW_REDUCED_ACPI, which has no PM1 blocks (sleep goes through SLEEP_CONTROL_REG).</summary>
        public const uint FlagHardwareReduced = 1u << 20;
        /// <summary>IAPC_BOOT_ARCH (§5.2.9.3): the motherboard has an 8042 or equivalent.</summary>
        public const ushort BootArch8042 = 1 << 1;

        public readonly byte Revision;
        public readonly uint Flags;
        public readonly ushort BootArchitecture;
        public readonly GenericAddress ResetRegister;
        public readonly byte ResetValue;
        public readonly uint SmiCommand;
        public readonly byte AcpiEnable;
        public readonly GenericAddress Pm1aEvent;
        public readonly GenericAddress Pm1bEvent;
        public readonly GenericAddress Pm1aControl;
        public readonly GenericAddress Pm1bControl;
        public readonly ulong Dsdt;

        private Fadt(ReadOnlySpan<byte> table)
        {
            int length = table.Length;
            Revision = table[8];
            SmiCommand = U32(table, 48);
            AcpiEnable = table[52];
            int eventBytes = table[88], controlBytes = table[89];
            Pm1aEvent = Choose(table, 148, U32(table, 56), eventBytes);
            Pm1bEvent = Choose(table, 160, U32(table, 60), eventBytes);
            Pm1aControl = Choose(table, 172, U32(table, 64), controlBytes);
            Pm1bControl = Choose(table, 184, U32(table, 68), controlBytes);
            BootArchitecture = Revision >= 3 && length >= 111 ? (ushort)(table[109] | table[110] << 8) : (ushort)0;
            Flags = length >= 116 ? U32(table, 112) : 0;
            if (length >= 129)
            {
                ResetRegister = GenericAddress.Read(table, 116);
                ResetValue = table[128];
            }
            ulong extendedDsdt = length >= 148 ? U64(table, 140) : 0;
            Dsdt = extendedDsdt != 0 ? extendedDsdt : U32(table, 40);
        }

        /// <summary>The fields of <paramref name="table"/>, a whole FADT with its header; false if it is too short to be one.</summary>
        public static bool TryParse(ReadOnlySpan<byte> table, out Fadt fadt)
        {
            fadt = default;
            if (table.Length < 116 || table[0] != 'F' || table[1] != 'A' || table[2] != 'C' || table[3] != 'P' || U32(table, 4) != table.Length)
                return false;
            fadt = new Fadt(table);
            return true;
        }

        public bool ResetSupported => (Flags & FlagResetRegisterSupported) != 0 && ResetRegister.IsPresent;
        public bool HardwareReduced => (Flags & FlagHardwareReduced) != 0;
        public bool Declares8042 => (BootArchitecture & BootArch8042) != 0;

        /// <summary>The PM1 event block's status register: its first half (ACPI 6.5 §4.8, PM1 Event Grouping).</summary>
        public static GenericAddress StatusHalf(GenericAddress eventBlock) =>
            new(eventBlock.Space, (byte)(eventBlock.BitWidth / 2), eventBlock.Address);

        private static GenericAddress Choose(ReadOnlySpan<byte> table, int extendedOffset, uint legacyPort, int legacyBytes)
        {
            if (table.Length >= extendedOffset + 12)
            {
                GenericAddress extended = GenericAddress.Read(table, extendedOffset);
                if (extended.IsPresent)
                    return extended;
            }
            return legacyPort != 0 ? GenericAddress.Port(legacyPort, legacyBytes) : default;
        }

        internal static uint U32(ReadOnlySpan<byte> table, int offset) =>
            (uint)(table[offset] | table[offset + 1] << 8 | table[offset + 2] << 16 | table[offset + 3] << 24);

        internal static ulong U64(ReadOnlySpan<byte> table, int offset) => U32(table, offset) | (ulong)U32(table, offset + 4) << 32;
    }
}
