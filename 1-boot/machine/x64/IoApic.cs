using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Platform.Acpi;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Arch.X64
{
    /// <summary>The I/O APICs: route device interrupt lines (global system interrupts) to CPU vectors.</summary>
    internal static unsafe class IoApic
    {
        private const uint RegisterSelect = 0x00;
        private const uint RegisterWindow = 0x10;
        private const uint RegisterVersion = 0x01;
        private const uint RedirectionTableBase = 0x10;

        private const ulong Masked = 1UL << 16;
        private const ulong LevelTriggered = 1UL << 15;
        private const ulong ActiveLow = 1UL << 13;

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct Controllers
        {
            public fixed ulong Registers[MadtLayout.MaxIoApics];
            public fixed uint Inputs[MadtLayout.MaxIoApics];
        }

#pragma warning disable CS0169, CS0649 // accessed through `fixed`
        private static Controllers s_controllers;
#pragma warning restore CS0169, CS0649

        /// <summary>Maps every I/O APIC the MADT lists and masks all its inputs: firmware may leave any of them routed.</summary>
        public static void Initialize()
        {
            ref MadtLayout madt = ref Madt.Layout;
            for (int i = 0; i < madt.IoApicCount; i++)
            {
                ulong registers = KernelAddressSpace.MapMmio(madt.IoApicAddress(i), PageTables.Size4K);
                uint inputs = ((Read(registers, RegisterVersion) >> 16) & 0xFF) + 1;
                s_controllers.Registers[i] = registers;
                s_controllers.Inputs[i] = inputs;
                for (uint input = 0; input < inputs; input++)
                    WriteEntry(registers, input, Masked);
            }
        }

        /// <summary>Masks every input of every I/O APIC, as at <see cref="Initialize"/>: before a reload's jump.</summary>
        public static void MaskAll()
        {
            for (int i = 0; i < Madt.Layout.IoApicCount; i++)
            {
                for (uint input = 0; input < s_controllers.Inputs[i]; input++)
                    WriteEntry(s_controllers.Registers[i], input, Masked);
            }
        }

        /// <summary>
        /// Routes legacy ISA <paramref name="irq"/> to <paramref name="vector"/> on the bootstrap CPU, honouring MADT
        /// overrides, on the I/O APIC that serves its GSI.
        /// </summary>
        /// <returns>False, and logged, when no I/O APIC has an input for it.</returns>
        public static bool RouteIsaIrq(int irq, byte vector)
        {
            ref MadtLayout madt = ref Madt.Layout;
            uint gsi = madt.IsaGsi(irq);
            int index = madt.IoApicFor(gsi);
            uint input = index < 0 ? 0 : gsi - madt.IoApicGsiBase(index);
            if (index < 0 || input >= s_controllers.Inputs[index])
            {
                Log.Write("ioapic: no input for ISA IRQ ");
                Log.WriteDecimal((ulong)irq);
                Log.Write(" (GSI ");
                Log.WriteDecimal(gsi);
                Log.WriteLine(")");
                return false;
            }
            ushort flags = madt.IsaFlags(irq);
            ulong entry = vector;
            if ((flags & 0x3) == 0x3)
                entry |= ActiveLow;
            if (((flags >> 2) & 0x3) == 0x3)
                entry |= LevelTriggered;
            entry |= (ulong)LocalApic.Id << 56;
            WriteEntry(s_controllers.Registers[index], input, entry);
            return true;
        }

        /// <summary>The redirection entry of ISA <paramref name="irq"/>'s input, as it reads back now (diagnostics); 0 if it has none.</summary>
        public static ulong IsaEntry(int irq)
        {
            ref MadtLayout madt = ref Madt.Layout;
            uint gsi = madt.IsaGsi(irq);
            int index = madt.IoApicFor(gsi);
            if (index < 0 || gsi - madt.IoApicGsiBase(index) >= s_controllers.Inputs[index])
                return 0;
            ulong registers = s_controllers.Registers[index];
            uint input = gsi - madt.IoApicGsiBase(index);
            InterruptGuard guard = InterruptGuard.Enter();
            ulong entry = Read(registers, RedirectionTableBase + input * 2) | (ulong)Read(registers, RedirectionTableBase + input * 2 + 1) << 32;
            guard.Exit();
            return entry;
        }

        private static void WriteEntry(ulong registers, uint input, ulong value)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            Write(registers, RedirectionTableBase + input * 2, (uint)value);
            Write(registers, RedirectionTableBase + input * 2 + 1, (uint)(value >> 32));
            guard.Exit();
        }

        private static uint Read(ulong registers, uint register)
        {
            Cpu.MmioWrite32(registers + RegisterSelect, register);
            return Cpu.MmioRead32(registers + RegisterWindow);
        }

        private static void Write(ulong registers, uint register, uint value)
        {
            Cpu.MmioWrite32(registers + RegisterSelect, register);
            Cpu.MmioWrite32(registers + RegisterWindow, value);
        }
    }
}
