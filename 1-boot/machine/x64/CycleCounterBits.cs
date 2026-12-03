namespace OsNet.Kernel.Arch.X64
{
    /// <summary>
    /// The values <see cref="CycleCounterNmi"/> writes and tests: pure, shared with the unit tests. AMD's core performance
    /// counters as the APM (vol. 2, §13.2, "Performance Counters") and the family 1Ah PPR define them, and as Linux's
    /// <c>arch/x86/events/amd/core.c</c> drives them.
    /// </summary>
    internal static class CycleCounterBits
    {
        /// <summary>CPUID 8000_0001h ECX[23], PerfCtrExtCore: six core counters at <see cref="PerfEvtSel0"/>.</summary>
        public const uint PerfCtrExtCore = 1u << 23;
        /// <summary>CPUID 8000_0022h EAX[0], PerfMonV2: counters also need their bit in <see cref="GlobalControl"/>.</summary>
        public const uint ExtendedPerfMonLeaf = 0x8000_0022, PerfMonV2 = 1u << 0;

        /// <summary>PerfEvtSel0 and PerfCtr0 of the extended core counters (Linux's <c>MSR_F15H_PERF_CTL</c>, <c>_CTR</c>).</summary>
        public const uint PerfEvtSel0 = 0xC001_0200, PerfCtr0 = 0xC001_0201;
        /// <summary>PerfMonV2's PerfCntrGlobalCtl and PerfCntrGlobalStatusClr; counter 0 is bit 0 of each.</summary>
        public const uint GlobalControl = 0xC000_0301, GlobalStatusClear = 0xC000_0302;
        public const ulong CounterZero = 1;

        /// <summary>PerfEvtSel's user (16), OS (17), APIC interrupt on overflow (20) and enable (22) bits.</summary>
        public const ulong User = 1UL << 16, Os = 1UL << 17, Interrupt = 1UL << 20, Enabled = 1UL << 22;
        /// <summary>PMCx076, cycles not in halt: Linux's <c>PERF_COUNT_HW_CPU_CYCLES</c> on every AMD core it knows.</summary>
        public const ulong CyclesNotInHalt = 0x76;
        /// <summary>The event select: unhalted cycles in every mode, an interrupt (the local APIC's LVTPC, an NMI) on overflow.</summary>
        public const ulong EventSelect = CyclesNotInHalt | User | Os | Interrupt | Enabled;

        public const int CounterBits = 48;
        public const ulong CounterMask = (1UL << CounterBits) - 1, CounterTopBit = 1UL << (CounterBits - 1);

        /// <summary>The value that overflows after <paramref name="cycles"/> counts (2^48 − cycles); cycles below 2^47.</summary>
        public static ulong Preload(ulong cycles) => (CounterMask + 1 - cycles) & CounterMask;

        /// <summary>
        /// Whether a counter loaded by <see cref="Preload"/> has wrapped: its top bit stays set until then and clears at
        /// the wrap, the test Linux's <c>x86_pmu_handle_irq</c> makes.
        /// </summary>
        public static bool Overflowed(ulong counter) => (counter & CounterTopBit) == 0;
    }
}
