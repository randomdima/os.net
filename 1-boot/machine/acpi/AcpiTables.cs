using System.Runtime.InteropServices;
using OsNet.Kernel.Boot;
using OsNet.Kernel.Memory;

namespace OsNet.Kernel.Platform.Acpi
{
    /// <summary>Static ACPI tables (no AML): locates tables by signature through the RSDP and XSDT/RSDT.</summary>
    /// <remarks>Limine maps every ACPI table in the HHDM (base revision 4+), which the kernel's own HHDM preserves.</remarks>
    internal static unsafe class AcpiTables
    {
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct Rsdp
        {
            public ulong Signature;
            public byte Checksum;
            public fixed byte OemId[6];
            public byte Revision;
            public uint RsdtAddress;
            public uint Length;
            public ulong XsdtAddress;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct Header
        {
            public uint Signature;
            public uint Length;
            public byte Revision;
            public byte Checksum;
            public fixed byte OemId[6];
            public ulong OemTableId;
            public uint OemRevision;
            public uint CreatorId;
            public uint CreatorRevision;
        }

        private static Header* s_root;
        private static bool s_extended;

        public static bool IsAvailable => s_root != null;

        public static void Initialize(BootRequests* boot)
        {
            var response = (RsdpResponse*)boot->Rsdp.Response;
            if (response == null || response->Address == 0)
                return;
            var rsdp = (Rsdp*)ToVirtual(response->Address);
            if (rsdp->Revision >= 2 && rsdp->XsdtAddress != 0)
            {
                s_root = (Header*)ToVirtual(rsdp->XsdtAddress);
                s_extended = true;
            }
            else
            {
                s_root = (Header*)ToVirtual(rsdp->RsdtAddress);
            }
            if (!Valid(s_root))
                s_root = null;
        }

        /// <summary>The first table with the given 4-character signature (e.g. "APIC" for the MADT), or null.</summary>
        public static Header* Find(string signature)
        {
            if (s_root == null)
                return null;
            uint wanted = Signature(signature);
            byte* entries = (byte*)(s_root + 1);
            int entrySize = s_extended ? 8 : 4;
            int count = (int)((s_root->Length - (uint)sizeof(Header)) / (uint)entrySize);
            for (int i = 0; i < count; i++)
            {
                ulong physical = s_extended ? *(ulong*)(entries + i * 8) : *(uint*)(entries + i * 4);
                var table = (Header*)ToVirtual(physical);
                if (table->Signature == wanted && Valid(table))
                    return table;
            }
            return null;
        }

        /// <summary>A table the XSDT does not list (the DSDT, which the FADT points to) at <paramref name="physical"/>; null if its checksum fails.</summary>
        public static Header* At(ulong physical)
        {
            if (physical == 0)
                return null;
            var table = (Header*)ToVirtual(physical);
            return Valid(table) ? table : null;
        }

        /// <summary>The whole table, header included.</summary>
        public static System.ReadOnlySpan<byte> Bytes(Header* table) => new(table, (int)table->Length);

        private static bool Valid(Header* table)
        {
            byte sum = 0;
            for (uint i = 0; i < table->Length; i++)
                sum += ((byte*)table)[i];
            return sum == 0;
        }

        private static uint Signature(string text)
        {
            char* c = Runtime.StringData.Chars(text);
            return (uint)(byte)c[0] | (uint)(byte)c[1] << 8 | (uint)(byte)c[2] << 16 | (uint)(byte)c[3] << 24;
        }

        private static ulong ToVirtual(ulong address) =>
            address >= PhysicalMemory.HhdmOffset ? address : PhysicalMemory.ToVirtual(address);
    }
}
