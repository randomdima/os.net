using static OsNet.Kernel.Arch.X64.CycleCounterBits;

namespace OsNet.Kernel.Arch.X64
{
    /// <summary>
    /// Each CPU's AMD core performance counter 0, counting the core's unhalted cycles and raising an NMI through the local
    /// APIC's performance-counter entry when it overflows: the NMI check's clock (Remote-Diagnostics-Plan.md A10), which no
    /// CPU's interrupt flag can hold off.
    /// </summary>
    /// <remarks>
    /// <para>Linux's hard-lockup detector on AMD runs on the same counter and event. The local APIC's timer entry cannot be
    /// the source: it has no delivery-mode field (AMD APM vol. 2, "Local Vector Table"; Intel SDM vol. 3A, the same), while the performance-counter
    /// entry (LVTPC, APIC+0x340) delivers an NMI. The core counters (<see cref="PerfEvtSel0"/>) are what CPUID 8000_0001h
    /// ECX[23] announces; KVM announces them only when it gives the guest a PMU, so the bit is the test, and no MSR is
    /// touched without it. With PerfMonV2 a counter counts only while its bit in PerfCntrGlobalCtl is set too, and its
    /// overflow status is cleared after each NMI, as Linux's <c>amd_pmu_v2_handle_irq</c> does.</para>
    /// <para>A halted CPU counts no cycles, so it takes no NMI: one in <c>hlt</c> with interrupts on wakes on its timer, and
    /// one halted with them off (a panic's other CPUs) is stopped on purpose.</para>
    /// <para>All calls act on the calling CPU's counter and are allocation-free, the NMI's included.</para>
    /// </remarks>
    internal static class CycleCounterNmi
    {
        private const uint VendorAmdEbx = 0x6874_7541;     // "Auth"

        private static bool s_globalControl;

        /// <summary>Null when the counter can be used; otherwise why not, for the log.</summary>
        public static string Unavailable()
        {
            if (Cpu.Cpuid(0).Ebx != VendorAmdEbx)
                return "not an AMD CPU (the NMI check drives AMD's core performance counters only)";
            uint maxExtended = Cpu.Cpuid(0x8000_0000).Eax;
            if (maxExtended < 0x8000_0001 || (Cpu.Cpuid(0x8000_0001).Ecx & PerfCtrExtCore) == 0)
                return "no core performance counters (CPUID 8000_0001h ECX[23] clear; under QEMU, a CPU model without a PMU)";
            s_globalControl = maxExtended >= ExtendedPerfMonLeaf && (Cpu.Cpuid(ExtendedPerfMonLeaf).Eax & PerfMonV2) != 0;
            return null;
        }

        /// <summary>Whether PerfMonV2's global control applies (known after <see cref="Unavailable"/>).</summary>
        public static bool GlobalControlled => s_globalControl;

        /// <summary>The event select as this CPU had it before <see cref="Arm"/>: nonzero means firmware left the counter set up.</summary>
        public static ulong FoundSelect() => Cpu.ReadMsr(PerfEvtSel0);

        /// <summary>Starts this CPU's counter: an NMI after <paramref name="cycles"/> unhalted cycles, and again after each <see cref="TakeOverflow"/>.</summary>
        public static void Arm(ulong cycles)
        {
            Cpu.WriteMsr(PerfEvtSel0, 0);
            Cpu.WriteMsr(PerfCtr0, Preload(cycles));
            if (s_globalControl)
            {
                Cpu.WriteMsr(GlobalStatusClear, CounterZero);
                Cpu.WriteMsr(GlobalControl, Cpu.ReadMsr(GlobalControl) | CounterZero);
            }
            Cpu.WriteMsr(PerfEvtSel0, EventSelect);
        }

        /// <summary>From the NMI: whether this CPU's counter overflowed; if so it is loaded again for the next period.</summary>
        public static bool TakeOverflow(ulong cycles)
        {
            if (!Overflowed(Cpu.ReadMsr(PerfCtr0)))
                return false;
            Cpu.WriteMsr(PerfCtr0, Preload(cycles));
            if (s_globalControl)
                Cpu.WriteMsr(GlobalStatusClear, CounterZero);
            return true;
        }

        /// <summary>Stops this CPU's counter (before a reload's jump); its global enable is left to the next owner.</summary>
        public static void Stop()
        {
            if ((Cpu.ReadMsr(PerfEvtSel0) & Enabled) != 0)
                Cpu.WriteMsr(PerfEvtSel0, 0);
        }
    }
}
