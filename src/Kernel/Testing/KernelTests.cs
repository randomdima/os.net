using System.Runtime;
using System.Runtime.CompilerServices;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Testing
{
    /// <summary>In-kernel test suites for M1 (CPU, interrupts, memory, time); run with the <c>test</c> command-line flag.</summary>
    internal static unsafe class KernelTests
    {
        /// <returns>True if every test passed.</returns>
        public static bool RunAll()
        {
            var run = new TestRun();
            TestWatchdog.Start();
            if (Diagnostics.Profiler.IsEnabled)
                Diagnostics.Profiler.Start();               // the tests' window, without the boot

            run.Run("interrupts.breakpoint_resumes", &BreakpointResumes);
            run.Run("interrupts.handler_can_redirect_rip", &InvalidOpcodeHandlerCanSkipInstruction);
            run.Run("interrupts.extended_state_preserved", &ExtendedStatePreservedAcrossInterrupt);
            run.Run("memory.frames_distinct_and_reusable", &FramesAreDistinctAndReusable);
            run.Run("memory.contiguous_frames_aligned", &ContiguousFramesAreAligned);
            run.Run("paging.map_unmap", &MapAndUnmap);
            run.Run("paging.kernel_image_protection", &KernelImageIsWriteProtectedAndNx);
            run.Run("paging.no_execute_data", &DataPagesAreNotExecutable);
            run.Run("paging.stack_guard_page", &StackHasGuardPage);
            run.Run("time.tsc_frequency_plausible", &TscFrequencyIsPlausible);
            run.Run("time.timer_ticks", &TimerTicksWhileInterruptsEnabled);
            run.Run("time.halt_wakes_on_timer", &HaltWakesOnTimer);
            run.Run("time.rtc_wall_clock", &RealTimeClockIsPlausible);
            RuntimeTests.Register(ref run);
            TypeSystemTests.Register(ref run);
            ExceptionTests.Register(ref run);
            ThreadingTests.Register(ref run);
            SmpTests.Register(ref run);
            GcTests.Register(ref run);
            BclTests.Register(ref run);
            DeviceTests.Register(ref run);
            SystemHostTests.Register(ref run);
            ExecutionTests.Register(ref run);
            CodeGenerationTests.Register(ref run);
            BindingTests.Register(ref run);
            CodeCacheTests.Register(ref run);
            UnloadTests.Register(ref run);
            IsolationTests.Register(ref run);
            BenchTests.Register(ref run);
            SystemHostTests.StopAtEnd();

            Diagnostics.Profiler.Report();
            run.WriteSummary();
            return run.Succeeded;
        }

        // ---- interrupts ----

        [RuntimeImport("osnet_test_breakpoint"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void RaiseBreakpoint();

        [RuntimeImport("osnet_test_invalid_opcode"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void RaiseInvalidOpcode();

        [RuntimeImport("osnet_test_extended_state_survives_interrupt"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern ulong CountCorruptedVectorRegisters();

        private static ulong s_breakpoints;
        private static double s_handlerFloatSink;

        private static void CountBreakpoint(InterruptFrame* frame) => s_breakpoints++;

        private static void BreakpointResumes()
        {
            var previous = Interrupts.SetHandler(ExceptionVector.Breakpoint, &CountBreakpoint);
            ulong before = s_breakpoints;
            RaiseBreakpoint();
            RaiseBreakpoint();
            Interrupts.SetHandler(ExceptionVector.Breakpoint, previous);
            Assert.Equal(before + 2, s_breakpoints, "breakpoint handler ran once per int3");
        }

        private static void SkipUd2(InterruptFrame* frame) => frame->Rip += 2;

        private static void InvalidOpcodeHandlerCanSkipInstruction()
        {
            var previous = Interrupts.SetHandler(ExceptionVector.InvalidOpcode, &SkipUd2);
            RaiseInvalidOpcode();
            Interrupts.SetHandler(ExceptionVector.InvalidOpcode, previous);
            Assert.True(true, "execution resumed after ud2");
        }

        /// <summary>Breakpoint handler that dirties every XMM register through ordinary managed floating-point code.</summary>
        private static void ClobberVectorRegisters(InterruptFrame* frame)
        {
            double a = frame->Rip, b = 1.5, c = 2.25, d = 3.125, e = 4.0625, f = 5.03125, g = 6.015625, h = 7.0078125;
            for (int i = 0; i < 8; i++)
            {
                a = a * b + c; b = b * c + d; c = c * d + e; d = d * e + f;
                e = e * f + g; f = f * g + h; g = g * h + a; h = h * a + b;
            }
            s_handlerFloatSink = a + b + c + d + e + f + g + h;
        }

        private static void ExtendedStatePreservedAcrossInterrupt()
        {
            var previous = Interrupts.SetHandler(ExceptionVector.Breakpoint, &ClobberVectorRegisters);
            ulong corrupted = CountCorruptedVectorRegisters();
            Interrupts.SetHandler(ExceptionVector.Breakpoint, previous);
            Assert.Equal(0, corrupted, "xmm0-15 halves changed by the interrupt");
            Assert.True(s_handlerFloatSink != 0, "handler executed its floating-point work");
        }

        // ---- physical memory ----

        private static void FramesAreDistinctAndReusable()
        {
            ulong freeBefore = PhysicalMemory.FreeBytes;
            ulong a = PhysicalMemory.AllocateFrame();
            ulong b = PhysicalMemory.AllocateFrame();
            ulong c = PhysicalMemory.AllocateZeroedFrame();

            Assert.True(a != b && b != c && a != c, "frames are distinct");
            Assert.Equal(0, a % PhysicalMemory.FrameSize, "frames are page aligned");
            Assert.Equal(freeBefore - 3 * PhysicalMemory.FrameSize, PhysicalMemory.FreeBytes, "free bytes after 3 allocations");

            ulong* zeroed = (ulong*)PhysicalMemory.ToVirtual(c);
            ulong nonZero = 0;
            for (int i = 0; i < 512; i++)
                nonZero |= zeroed[i];
            Assert.Equal(0, nonZero, "zeroed frame content");

            PhysicalMemory.FreeFrame(a);
            PhysicalMemory.FreeFrame(b);
            PhysicalMemory.FreeFrame(c);
            Assert.Equal(freeBefore, PhysicalMemory.FreeBytes, "free bytes restored");
        }

        private static void ContiguousFramesAreAligned()
        {
            const ulong alignment = 64 * 1024;
            ulong freeBefore = PhysicalMemory.FreeBytes;
            ulong first = PhysicalMemory.AllocateContiguous(8, alignment);
            Assert.Equal(0, first % alignment, "start alignment");
            for (ulong i = 0; i < 8; i++)
                Assert.True(PhysicalMemory.IsAllocated(first + i * PhysicalMemory.FrameSize), "every frame of the run is allocated");
            for (ulong i = 0; i < 8; i++)
                PhysicalMemory.FreeFrame(first + i * PhysicalMemory.FrameSize);
            Assert.Equal(freeBefore, PhysicalMemory.FreeBytes, "free bytes restored");
        }

        // ---- paging ----

        private static void MapAndUnmap()
        {
            PageTables* tables = KernelAddressSpace.Tables;
            ulong frame = PhysicalMemory.AllocateZeroedFrame();
            ulong va = KernelAddressSpace.ReserveRange(PageTables.Size4K);

            Assert.False(FaultProbe.CanRead((void*)va), "reserved range is unmapped");
            tables->Map4K(va, frame, PageFlags.Writable);
            Assert.Equal(frame, tables->Translate(va), "translation");

            *(ulong*)va = 0x0123_4567_89AB_CDEF;
            Assert.Equal(0x0123_4567_89AB_CDEF, *(ulong*)PhysicalMemory.ToVirtual(frame), "write visible through the HHDM alias");

            ulong unmapped = tables->Unmap4K(va);
            Assert.Equal(frame, unmapped, "unmap returns the frame");
            Assert.False(FaultProbe.CanRead((void*)va), "page unreadable after unmap");
            PhysicalMemory.FreeFrame(frame);

            ulong readOnly = KernelAddressSpace.ReserveRange(PageTables.Size4K);
            ulong frame2 = PhysicalMemory.AllocateZeroedFrame();
            tables->Map4K(readOnly, frame2, PageFlags.None);
            Assert.True(FaultProbe.CanRead((void*)readOnly), "read-only page readable");
            Assert.False(FaultProbe.CanWrite((void*)readOnly, 0), "read-only page not writable (CR0.WP)");
            tables->Unmap4K(readOnly);
            PhysicalMemory.FreeFrame(frame2);
        }

        private static void KernelImageIsWriteProtectedAndNx()
        {
            byte* code = (byte*)(delegate*<void>)&KernelImageIsWriteProtectedAndNx;
            // Rewrites the byte already there, so a protection failure cannot corrupt the code.
            Assert.False(FaultProbe.CanWrite(code, *code), "kernel text is not writable");

            fixed (ulong* data = &s_breakpoints)
                Assert.True(FaultProbe.CanWrite((byte*)data, *(byte*)data), "kernel data is writable");
        }

        private static void DataPagesAreNotExecutable()
        {
            if (!CpuFeatures.NoExecute)
            {
                Assert.True(true, "CPU without NX: nothing to check");
                return;
            }
            PageTables* tables = KernelAddressSpace.Tables;
            ulong frame = PhysicalMemory.AllocateZeroedFrame();
            *(byte*)PhysicalMemory.ToVirtual(frame) = 0xC3;   // ret

            ulong dataPage = KernelAddressSpace.ReserveRange(PageTables.Size4K);
            tables->Map4K(dataPage, frame, PageFlags.Writable);
            Assert.False(FaultProbe.CanExecute((void*)dataPage), "writable data page is not executable");

            ulong codePage = KernelAddressSpace.ReserveRange(PageTables.Size4K);
            tables->Map4K(codePage, frame, PageFlags.Executable);
            Assert.True(FaultProbe.CanExecute((void*)codePage), "executable alias of the same frame runs");

            tables->Unmap4K(dataPage);
            tables->Unmap4K(codePage);
            PhysicalMemory.FreeFrame(frame);
        }

        private static void StackHasGuardPage()
        {
            ulong bottom = KernelMain.BootStackBottom;
            Assert.True(FaultProbe.CanRead((void*)bottom), "lowest stack byte readable");
            Assert.False(FaultProbe.CanRead((void*)(bottom - 1)), "byte below the stack faults");
        }

        // ---- time ----

        /// <summary>The CMOS clock gives a date in this century, and wall-clock time advances with the TSC.</summary>
        private static void RealTimeClockIsPlausible()
        {
            const long TicksPerYear = 365L * 24 * 3600 * 10_000_000;
            long years = RealTimeClock.BootTicks / TicksPerYear;     // approximate years since 0001
            Assert.InRange(2020, 2100, (ulong)years, "boot year from the RTC");
            long before = RealTimeClock.UtcNowTicks;
            Threading.Scheduler.Sleep(20);
            Assert.True(RealTimeClock.UtcNowTicks - before >= 200_000, "wall clock advanced by at least 20 ms");
        }

        private static void TscFrequencyIsPlausible() =>
            Assert.InRange(100_000_000, 10_000_000_000, Tsc.Frequency, "TSC Hz");

        /// <summary>A running thread's slice ends every 10 ms, on each busy CPU; TCG timing is loose, so only the order of magnitude is checked.</summary>
        private static void TimerTicksWhileInterruptsEnabled()
        {
            ulong before = Timer.Interrupts;
            Tsc.SpinMicroseconds(100_000);
            Assert.InRange(3, 200, Timer.Interrupts - before, "timer interrupts in 100 ms");
        }

        private static void HaltWakesOnTimer()
        {
            ulong before = Timer.Interrupts;
            while (Timer.Interrupts == before)
                Cpu.EnableInterruptsAndHalt();
            Assert.True(Timer.Interrupts > before, "hlt returned after a timer interrupt");
        }
    }
}
