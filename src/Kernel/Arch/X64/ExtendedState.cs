using OsNet.Kernel.Diagnostics;

namespace OsNet.Kernel.Arch.X64
{
    /// <summary>
    /// x87/SSE/AVX register state saved on interrupt entry (and, from M2, on context switch).
    /// </summary>
    /// <remarks>
    /// Only x87 and SSE are enabled in XCR0: the kernel is compiled for x86-64-v2 and the JIT ISA must never
    /// exceed the state the kernel saves (OS-Plan.md D10). AVX is enabled together with a raised ISA level.
    /// </remarks>
    internal static class ExtendedState
    {
        private const ulong Xcr0X87 = 1UL << 0;
        private const ulong Xcr0Sse = 1UL << 1;

        /// <summary>Must equal EXTENDED_STATE_AREA in boot/entry.S.</summary>
        private const uint InterruptSaveAreaBytes = 4096;

        public static uint SaveAreaBytes { get; private set; }

        public static void Initialize()
        {
            if (!CpuFeatures.Xsave)
            {
                SaveAreaBytes = 512;
                Cpu.SetInterruptXsaveMode(0, SaveAreaBytes);
                return;
            }

            Cpu.WriteCr4(Cpu.ReadCr4() | ControlRegisters.Cr4OsXsave);
            Cpu.WriteExtendedControlRegister(0, Xcr0X87 | Xcr0Sse);

            SaveAreaBytes = Cpu.Cpuid(0xD, 0).Ebx;
            if (SaveAreaBytes > InterruptSaveAreaBytes)
                Panic.Halt("XSAVE area for the enabled state exceeds the interrupt save area");

            // Every interrupt reserves this much of the interrupted thread's stack: what the state needs, not a page.
            Cpu.SetInterruptXsaveMode(1, (SaveAreaBytes + 63) & ~63u);
        }

        /// <summary>The same XSAVE setup on an application processor (CR4 and XCR0 are per CPU; allocation-free).</summary>
        public static void EnableOnThisCpu()
        {
            if (!CpuFeatures.Xsave)
                return;
            Cpu.WriteCr4(Cpu.ReadCr4() | ControlRegisters.Cr4OsXsave);
            Cpu.WriteExtendedControlRegister(0, Xcr0X87 | Xcr0Sse);
        }
    }
}
