using System.Runtime.CompilerServices;
using System.Threading;
using OsNet.Kernel.Boot;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Arch.X64
{
    /// <summary>
    /// Application processors (M6, first step): started through Limine's MP request, each moves onto the kernel's page
    /// tables, its own stack, GDT and TSS, the shared IDT and its local APIC, then parks with interrupts off. They run
    /// no threads yet: the scheduler, its locks and the collector's stop-the-world still assume one CPU.
    /// </summary>
    internal static unsafe class Smp
    {
        private const ulong ApStackBytes = 64 * 1024;
        private const ulong StartTimeoutMicroseconds = 1_000_000;

        /// <summary>What an AP needs before it has a thread; read by <c>osnet_ap_entry</c> (offsets 0, 8, 16).</summary>
        private struct ApStart
        {
            public ulong Cr3;
            public ulong StackTop;
            public delegate*<ApStart*, void> Entry;
            public byte* Descriptors;     // GDT, TSS and IST stacks (Gdt.LoadPerCpu)
            public PerCpu* Cpu;
            public int Index;
        }

        [System.Runtime.RuntimeImport("osnet_ap_entry"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void ApEntryTrampoline();

        private static int s_online = 1;

        /// <summary>CPUs the firmware reported (1 without the MP response).</summary>
        public static int CpuCount { get; private set; } = 1;

        /// <summary>CPUs that have finished starting, the bootstrap CPU included.</summary>
        public static int OnlineCount => Volatile.Read(ref s_online);

        public static void StartApplicationProcessors(BootRequests* boot)
        {
            var response = (MpResponse*)boot->Mp.Response;
            if (response == null)
                return;
            CpuCount = (int)response->CpuCount;
            for (ulong i = 0; i < response->CpuCount; i++)
            {
                MpInfo* cpu = response->Cpus[i];
                if (cpu->LapicId == response->BspLapicId)
                    continue;
                // The AP reads this before leaving the bootloader's page tables, which map the HHDM but not the
                // kernel's own ranges (the native heap): one frame, addressed through the HHDM.
                var start = (ApStart*)PhysicalMemory.ToVirtual(PhysicalMemory.AllocateZeroedFrame());
                start->Cr3 = Cpu.ReadCr3();
                start->StackTop = KernelAddressSpace.AllocateStack(ApStackBytes, out _);
                start->Entry = &ApMain;
                start->Descriptors = (byte*)NativeHeap.AllocateZeroed((ulong)Gdt.PerCpuBytes);
                start->Cpu = (PerCpu*)NativeHeap.AllocateZeroed((ulong)sizeof(PerCpu));
                start->Index = (int)i;
                cpu->ExtraArgument = (ulong)start;
                Volatile.Write(ref cpu->GotoAddress, (ulong)(delegate*<void>)&ApEntryTrampoline);
            }

            ulong deadline = Tsc.NanosecondsSinceBoot + StartTimeoutMicroseconds * 1000;
            while (OnlineCount < CpuCount && Tsc.NanosecondsSinceBoot < deadline)
                Cpu.Pause();
            if (OnlineCount < CpuCount)
            {
                Log.Write("smp: only ");
                Log.WriteDecimal((ulong)OnlineCount);
                Log.Write(" of ");
                Log.WriteDecimal((ulong)CpuCount);
                Log.WriteLine(" CPUs started");
            }
        }

        /// <summary>An AP's first managed code: no thread, so no allocation and nothing thread-local.</summary>
        private static void ApMain(ApStart* start)
        {
            PerCpu.Install(start->Cpu, start->Index);
            Gdt.LoadPerCpu(start->Descriptors);
            Interrupts.LoadOnThisCpu();
            LocalApic.EnableOnThisCpu();
            Interlocked.Increment(ref s_online);
            // Returning parks the CPU (osnet_ap_entry halts with interrupts off).
        }
    }
}
