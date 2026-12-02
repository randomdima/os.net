using System.Runtime.CompilerServices;
using System.Threading;
using OsNet.Kernel.Boot;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Arch.X64
{
    /// <summary>
    /// Application processors (M6): started through Limine's MP request, each moves onto the kernel's page tables, its
    /// own stack, GDT and TSS, the shared IDT and its local APIC, then adopts its start stack as its idle thread and
    /// runs threads from the shared run queue. Collections stop every other CPU (<see cref="StopOthers"/>).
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
            public Threading.ThreadControlBlock* Thread;
        }

        /// <summary>IPI that makes other CPUs enter the kernel lock (where they park while a collection runs).</summary>
        public const byte StopVector = 0xF1;

        [System.Runtime.RuntimeImport("osnet_spill_registers_and_call"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void SpillRegistersAndCall(delegate*<ulong, void> continuation);

        private static int s_stopRequested;
        private static int s_stopGeneration;
        private static int s_parked;

        /// <summary>
        /// <c>stop-trace</c> on the kernel command line: a stop that waits over <see cref="LateStopMicroseconds"/> for a CPU
        /// logs where that CPU was when it took the IPI, the end of an interrupts-off section (Tech-Debt R39).
        /// </summary>
        private static bool s_trace;
        /// <summary>
        /// <c>irq.stray-test</c>: every CPU finds an interrupt pending on an unowned device vector the moment it first takes
        /// interrupts, as an AP of the device did after a reset (Remote-Diagnostics-Plan.md §9, A9); the test image runs with it.
        /// </summary>
        public static bool StrayTest { get; private set; }
        private const ulong LateStopMicroseconds = 500;
        private const int MaxLateStopReports = 64;
        private static ulong s_stopStartedAt;
        private static ulong s_lateTicks, s_lateRip, s_lateReturn;
        private static int s_lateCpu, s_lateReports;

        [System.Runtime.RuntimeImport("osnet_ap_entry"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void ApEntryTrampoline();

        private static int s_online = 1;

        /// <summary>CPUs the firmware reported (1 without the MP response).</summary>
        public static int CpuCount { get; private set; } = 1;

        /// <summary>CPUs that have finished starting, the bootstrap CPU included.</summary>
        public static int OnlineCount => Volatile.Read(ref s_online);

        public static void StartApplicationProcessors(BootRequests* boot)
        {
            Interrupts.SetHandler(StopVector, &OnStopInterrupt);
            s_trace = CommandLine.HasFlag("stop-trace");
            StrayTest = CommandLine.HasFlag("irq.stray-test");
            if (StrayTest)
                LocalApic.SendToSelf(DeviceInterrupts.StrayTestVector);
            var response = (MpResponse*)boot->Mp.Response;
            if (response == null)
                return;
            CpuCount = (int)response->CpuCount;
            int nextIndex = 1;                  // the bootstrap CPU is 0 whatever its slot in the response
            for (ulong i = 0; i < response->CpuCount; i++)
            {
                MpInfo* cpu = response->Cpus[i];
                if (cpu->LapicId == response->BspLapicId)
                    continue;
                // The AP reads this before leaving the bootloader's page tables, which map the HHDM but not the
                // kernel's own ranges (the native heap): one frame, addressed through the HHDM.
                var start = (ApStart*)PhysicalMemory.ToVirtual(PhysicalMemory.AllocateZeroedFrame());
                start->Cr3 = Cpu.ReadCr3();
                start->StackTop = KernelAddressSpace.AllocateStack(ApStackBytes, out ulong stackBottom, commitAll: true);
                start->Thread = Threading.Scheduler.PrepareApplicationProcessorThread(stackBottom, start->StackTop);
                start->Entry = &ApMain;
                start->Descriptors = (byte*)NativeHeap.AllocateZeroed((ulong)Gdt.PerCpuBytes);
                start->Cpu = (PerCpu*)NativeHeap.AllocateZeroed((ulong)sizeof(PerCpu));
                KernelAddressSpace.RefillFrameReserve(start->Cpu);
                start->Index = nextIndex++;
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

        /// <summary>An AP's first managed code: no thread until it adopts one, so no allocation and nothing thread-local.</summary>
        private static void ApMain(ApStart* start)
        {
            PerCpu.Install(start->Cpu, start->Index);
            ExtendedState.EnableOnThisCpu();
            Gdt.LoadPerCpu(start->Descriptors);
            Interrupts.LoadOnThisCpu();
            LocalApic.EnableOnThisCpu();
            if (StrayTest)
                LocalApic.SendToSelf(DeviceInterrupts.StrayTestVector);
            Time.Timer.StartOnThisCpu();
            PerCpu.This->TlbGeneration = TlbShootdown.Generation;
            Interlocked.Increment(ref s_online);
            Threading.Scheduler.AdoptApplicationProcessor(start->Thread);
        }

        private static void OnStopInterrupt(InterruptFrame* frame)
        {
            LocalApic.EndOfInterrupt();
            if (StopRequested)
            {
                if (s_trace)
                    NoteArrival(frame);
                Park();
            }
        }

        /// <remarks>
        /// The latest CPU to arrive is kept (a race between two late ones only loses the earlier). Interrupted at a
        /// <c>ret</c>, as in <c>osnet_restore_flags</c>, the word at the stack pointer is the caller's return address.
        /// </remarks>
        private static void NoteArrival(InterruptFrame* frame)
        {
            ulong waited = Tsc.Now - Volatile.Read(ref s_stopStartedAt);
            if (waited <= s_lateTicks)
                return;
            s_lateTicks = waited;
            s_lateCpu = PerCpu.This->Index;
            s_lateRip = frame->Rip;
            s_lateReturn = *(ulong*)frame->Rsp;
        }

        /// <summary>The late CPU of the stop just completed, as frames <c>common/tools/qemu</c> (Symbolizer) names.</summary>
        private static void ReportLateStop()
        {
            ulong microseconds = Tsc.TicksToNanoseconds(s_lateTicks) / 1000;
            if (microseconds < LateStopMicroseconds || s_lateReports >= MaxLateStopReports)
                return;
            s_lateReports++;
            Log.Write("smp: a stop waited ");
            Log.WriteDecimal(microseconds);
            Log.Write(" us for cpu ");
            Log.WriteDecimal((ulong)s_lateCpu);
            Log.WriteLine(", interrupted at:");
            Log.Write("    in ");
            Log.WriteHex(s_lateRip);
            Log.WriteChar('\n');
            Log.Write("    at ");
            Log.WriteHex(s_lateReturn);
            Log.WriteChar('\n');
        }

        /// <summary>Whether a collection wants every other CPU parked.</summary>
        public static bool StopRequested => Volatile.Read(ref s_stopRequested) != 0;

        /// <summary>
        /// For the GC's suspension, with interrupts off (one caller at a time: the GC's own lock): stops every other online
        /// CPU and waits until each is parked (its registers spilled and its stack pointer recorded in its running thread).
        /// They stay parked until <see cref="ResumeOthers"/>.
        /// </summary>
        /// <remarks>
        /// A CPU parks in the IPI's handler. A CPU with interrupts off holds a lock, spins for one, or is in the GC's
        /// cooperative mode; it takes the IPI once that ends. No CPU parks holding a lock, so the holders run on. While
        /// waiting, this CPU answers TLB shootdowns, which a CPU holding the kernel lock may be waiting for.
        /// </remarks>
        public static void StopOthers()
        {
            if (OnlineCount <= 1)
                return;
            // Another CPU stopping the others (a collection against a reload) waits for this one: park as its IPI would have.
            while (Interlocked.CompareExchange(ref s_stopRequested, 1, 0) != 0)
                Park();
            Volatile.Write(ref s_parked, 0);
            if (s_trace)
            {
                s_lateTicks = 0;
                Volatile.Write(ref s_stopStartedAt, Tsc.Now);
            }
            LocalApic.SendToOthers(StopVector);
            while (Volatile.Read(ref s_parked) < OnlineCount - 1)
            {
                TlbShootdown.Serve();
                Cpu.Pause();
            }
            if (s_trace)
                ReportLateStop();
        }

        /// <summary>
        /// A reload's last step, with interrupts off and the host stopped: stops every other CPU, then sends each, and this
        /// one, to <paramref name="leave"/>, which never returns.
        /// </summary>
        public static void HandOver(delegate*<void> leave)
        {
            StopOthers();
            Volatile.Write(ref s_handOver, (nint)leave);
            leave();
        }

        private static nint s_handOver;

        public static void ResumeOthers()
        {
            if (OnlineCount <= 1)
                return;
            Volatile.Write(ref s_stopRequested, 0);
            Interlocked.Increment(ref s_stopGeneration);
        }

        /// <summary>From the stop IPI's handler.</summary>
        public static void Park() => SpillRegistersAndCall(&Parked);

        private static void Parked(ulong stackPointer)
        {
            Threading.ThreadControlBlock* thread = PerCpu.ReadCurrentThread();     // null on an AP still starting
            int generation = Volatile.Read(ref s_stopGeneration);
            if (thread != null)
                thread->SuspendedRsp = stackPointer;
            Interlocked.Increment(ref s_parked);
            while (StopRequested && Volatile.Read(ref s_stopGeneration) == generation)
            {
                TlbShootdown.Serve();
                var leave = (delegate*<void>)Volatile.Read(ref s_handOver);
                if (leave != null)
                    leave();
                Cpu.Pause();
            }
            if (thread != null)
                thread->SuspendedRsp = 0;
        }
    }
}
