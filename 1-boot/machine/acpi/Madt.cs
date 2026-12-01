using OsNet.Kernel.Diagnostics;

namespace OsNet.Kernel.Platform.Acpi
{
    /// <summary>The machine's MADT ("APIC" table), read once at boot: its I/O APICs and ISA routing (<see cref="MadtLayout"/>).</summary>
    internal static unsafe class Madt
    {
        private static MadtLayout s_layout;

        public static ref MadtLayout Layout => ref s_layout;

        public static void Initialize()
        {
            AcpiTables.Header* madt = AcpiTables.Find("APIC");
            if (madt == null || !MadtLayout.TryParse(AcpiTables.Bytes(madt), out s_layout))
                Panic.Halt("ACPI MADT not found or malformed");
            if (s_layout.IoApicCount == 0)
                Panic.Halt("MADT lists no I/O APIC");
        }
    }
}
