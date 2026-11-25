using System.Runtime.InteropServices;

namespace OsNet.Kernel.Arch.X64
{
    /// <summary>Kernel GDT and TSS for the bootstrap CPU; replaces the bootloader's GDT.</summary>
    /// <remarks>
    /// Every interrupt vector runs on an IST stack, so interrupt entry never writes to the interrupted
    /// stack. Nested use of one IST (an exception inside a handler on the same IST) overwrites the outer
    /// frame; that is accepted while handlers run with interrupts disabled and only fatal exceptions nest.
    /// </remarks>
    internal static unsafe class Gdt
    {
        public const ushort KernelCode = 0x08;
        public const ushort KernelData = 0x10;
        public const ushort Tss = 0x18;

        public const byte IstDoubleFault = 1;
        public const byte IstNmi = 2;
        public const byte IstMachineCheck = 3;
        public const byte IstGeneral = 4;

        private const int EntryCount = 5;   // null, code, data, TSS (two slots)

        private const ulong KernelCodeDescriptor = 0x00AF_9A00_0000_FFFF;   // 64-bit, present, DPL 0, execute/read
        private const ulong KernelDataDescriptor = 0x00CF_9200_0000_FFFF;   // present, DPL 0, read/write
        private const ulong TssAvailable64 = 0x89;

        private const int SmallIstBytes = 16 * 1024;
        private const int GeneralIstBytes = 32 * 1024;

        [StructLayout(LayoutKind.Sequential)]
        private struct Table { public fixed ulong Entries[EntryCount]; }

        [StructLayout(LayoutKind.Sequential)]
        private struct IstStacks
        {
            public fixed byte DoubleFault[SmallIstBytes];
            public fixed byte Nmi[SmallIstBytes];
            public fixed byte MachineCheck[SmallIstBytes];
            public fixed byte General[GeneralIstBytes];
        }

#pragma warning disable CS0169 // only accessed through `fixed`, which Roslyn does not count as a use
        private static Table s_table;
        private static TaskStateSegment s_tss;
        private static IstStacks s_istStacks;
#pragma warning restore CS0169

        public static void Initialize()
        {
            fixed (TaskStateSegment* tss = &s_tss)
            fixed (byte* doubleFault = s_istStacks.DoubleFault)
            fixed (byte* nmi = s_istStacks.Nmi)
            fixed (byte* machineCheck = s_istStacks.MachineCheck)
            fixed (byte* general = s_istStacks.General)
            fixed (ulong* entries = s_table.Entries)
            {
                tss->SetIst(IstDoubleFault, StackTop(doubleFault, SmallIstBytes));
                tss->SetIst(IstNmi, StackTop(nmi, SmallIstBytes));
                tss->SetIst(IstMachineCheck, StackTop(machineCheck, SmallIstBytes));
                tss->SetIst(IstGeneral, StackTop(general, GeneralIstBytes));
                tss->IoMapBase = (ushort)sizeof(TaskStateSegment);

                entries[0] = 0;
                entries[KernelCode / 8] = KernelCodeDescriptor;
                entries[KernelData / 8] = KernelDataDescriptor;

                ulong tssBase = (ulong)tss;
                ulong tssLimit = (ulong)sizeof(TaskStateSegment) - 1;
                entries[Tss / 8] = (tssLimit & 0xFFFF)
                    | ((tssBase & 0xFF_FFFF) << 16)
                    | (TssAvailable64 << 40)
                    | (((tssLimit >> 16) & 0xF) << 48)
                    | (((tssBase >> 24) & 0xFF) << 56);
                entries[Tss / 8 + 1] = tssBase >> 32;

                DescriptorTablePointer gdtr;
                gdtr.Limit = (ushort)(EntryCount * sizeof(ulong) - 1);
                gdtr.Base = (ulong)entries;
                Cpu.LoadGdt(&gdtr, KernelCode, KernelData, Tss);
            }
        }

        private static ulong StackTop(byte* stack, int size) => ((ulong)stack + (ulong)size) & ~15UL;
    }

    /// <summary>64-bit Task State Segment: only the IST table and the I/O map base are used.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 104)]
    internal unsafe struct TaskStateSegment
    {
        [FieldOffset(4)] public ulong Rsp0;
        [FieldOffset(36)] private fixed byte _ist[56];
        [FieldOffset(102)] public ushort IoMapBase;

        /// <param name="index">IST slot, 1..7.</param>
        public void SetIst(byte index, ulong stackTop)
        {
            fixed (byte* ist = _ist)
                *(ulong*)(ist + (index - 1) * 8) = stackTop;
        }
    }
}
