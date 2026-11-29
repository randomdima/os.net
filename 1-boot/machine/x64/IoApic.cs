using OsNet.Kernel.Memory;
using OsNet.Kernel.Platform.Acpi;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Arch.X64
{
    /// <summary>The I/O APIC: routes device interrupt lines (global system interrupts) to CPU vectors.</summary>
    internal static class IoApic
    {
        private const uint RegisterSelect = 0x00;
        private const uint RegisterWindow = 0x10;
        private const uint RegisterVersion = 0x01;
        private const uint RedirectionTableBase = 0x10;

        private const ulong Masked = 1UL << 16;
        private const ulong LevelTriggered = 1UL << 15;
        private const ulong ActiveLow = 1UL << 13;

        private static ulong s_registers;
        private static uint s_inputs;

        public static void Initialize()
        {
            s_registers = KernelAddressSpace.MapMmio(Madt.IoApicAddress, PageTables.Size4K);
            s_inputs = ((Read(RegisterVersion) >> 16) & 0xFF) + 1;
            for (uint input = 0; input < s_inputs; input++)
                WriteEntry(input, Masked);
        }

        /// <summary>Routes legacy ISA <paramref name="irq"/> to <paramref name="vector"/> on the bootstrap CPU, honouring MADT overrides.</summary>
        public static void RouteIsaIrq(int irq, byte vector)
        {
            uint input = Madt.IsaGsi(irq) - Madt.IoApicGsiBase;
            ushort flags = Madt.IsaFlags(irq);
            ulong entry = vector;
            if ((flags & 0x3) == 0x3)
                entry |= ActiveLow;
            if (((flags >> 2) & 0x3) == 0x3)
                entry |= LevelTriggered;
            entry |= (ulong)LocalApic.Id << 56;
            WriteEntry(input, entry);
        }

        private static void WriteEntry(uint input, ulong value)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            Write(RedirectionTableBase + input * 2, (uint)value);
            Write(RedirectionTableBase + input * 2 + 1, (uint)(value >> 32));
            guard.Exit();
        }

        private static uint Read(uint register)
        {
            Cpu.MmioWrite32(s_registers + RegisterSelect, register);
            return Cpu.MmioRead32(s_registers + RegisterWindow);
        }

        private static void Write(uint register, uint value)
        {
            Cpu.MmioWrite32(s_registers + RegisterSelect, register);
            Cpu.MmioWrite32(s_registers + RegisterWindow, value);
        }
    }
}
