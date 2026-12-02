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
            if (Boot.CommandLine.HasFlag("memory-trace"))
                TestRun.AfterEach = &ReserveReport.Write;
            TestWatchdog.Start();
            if (Diagnostics.Profiler.IsEnabled)
                Diagnostics.Profiler.Start();               // the tests' window, without the boot

            run.Run("interrupts.breakpoint_resumes", &BreakpointResumes);
            run.Run("interrupts.handler_can_redirect_rip", &InvalidOpcodeHandlerCanSkipInstruction);
            run.Run("interrupts.extended_state_preserved", &ExtendedStatePreservedAcrossInterrupt);
            run.Run("memory.frames_distinct_and_reusable", &FramesAreDistinctAndReusable);
            run.Run("memory.contiguous_frames_aligned", &ContiguousFramesAreAligned);
            run.Run("memory.native_heap_reuses_and_merges", &NativeHeapReusesAndMerges);
            run.Run("memory.native_heap_trim_gives_frames_back", &NativeHeapTrimGivesFramesBack);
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
            ResourceTests.Register(ref run);
            CodeCacheTests.Register(ref run);
            UnloadTests.Register(ref run);
            IsolationTests.Register(ref run);
            BenchTests.Register(ref run);
            SystemHostTests.StopAtEnd();

            Diagnostics.Profiler.Report();
            run.WriteSummary();
            ReserveReport.Write("end of the suites");
            return run.Succeeded;
        }

        // ---- interrupts ----

        [RuntimeImport("osnet_test_breakpoint"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void RaiseBreakpoint();

        [RuntimeImport("osnet_test_invalid_opcode"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void RaiseInvalidOpcode();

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

        /// <summary>
        /// Breakpoint handler that dirties every vector and opmask register of the enabled width, then the XMM registers
        /// through ordinary managed floating-point code.
        /// </summary>
        private static void ClobberVectorRegisters(InterruptFrame* frame)
        {
            VectorRegisters.Clobber(ExtendedState.VectorBytes);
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
            uint width = ExtendedState.VectorBytes;
            int bytes = VectorRegisters.Bytes(width);
            byte* values = stackalloc byte[bytes];
            byte* observed = stackalloc byte[bytes];
            VectorRegisters.Fill(values, bytes, 0x5A5A_0000_0000_0000);
            var previous = Interrupts.SetHandler(ExceptionVector.Breakpoint, &ClobberVectorRegisters);
            VectorRegisters.Hold(values, observed, width, spins: 0);
            Interrupts.SetHandler(ExceptionVector.Breakpoint, previous);
            Assert.Equal(0, (ulong)VectorRegisters.CountDifferences(values, observed, bytes),
                width.ToString() + "-byte vector and opmask words changed by the interrupt");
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

        /// <summary>
        /// Blocks of sizes across the heap's classes, freed in a scrambled order: the rest keep their contents, every size
        /// class hands back what it got; three freed neighbours merge into one block.
        /// </summary>
        private static void NativeHeapReusesAndMerges()
        {
            const int Count = 600;
            var blocks = stackalloc byte*[Count];
            var sizes = stackalloc ulong[Count];
            ulong usedBefore = NativeHeap.UsedBytes;
            uint random = 12345;
            for (int i = 0; i < Count; i++)
            {
                random = random * 1103515245 + 12345;
                sizes[i] = (i % 3) switch { 0 => 1 + (random >> 16) % 240, 1 => 256 + (random >> 12) % 4096, _ => 4096 + (random >> 8) % 70000 };
                blocks[i] = (byte*)NativeHeap.Allocate(sizes[i]);
                Assert.True(blocks[i] != null && ((ulong)blocks[i] & 15) == 0, "16-byte aligned block");
                Assert.True(NativeHeap.SizeOf(blocks[i]) >= sizes[i] + 16, "size includes the header");
                Runtime.MemoryOps.Fill(blocks[i], (byte)i, (nuint)sizes[i]);
            }
            for (int step = 0; step < Count; step++)
            {
                int victim = (int)((ulong)step * 7919 % Count);
                NativeHeap.Free(blocks[victim]);
                blocks[victim] = null;
                if (step % 50 != 0)
                    continue;
                for (int i = 0; i < Count; i++)
                {
                    if (blocks[i] != null && (blocks[i][0] != (byte)i || blocks[i][sizes[i] - 1] != (byte)i))
                        Assert.True(false, "a live block kept its contents");
                }
                int refill = (int)((ulong)step * 31 % Count);
                if (blocks[refill] == null)
                {
                    blocks[refill] = (byte*)NativeHeap.Allocate(sizes[refill]);
                    Runtime.MemoryOps.Fill(blocks[refill], (byte)refill, (nuint)sizes[refill]);
                    NativeHeap.Free(blocks[refill]);
                    blocks[refill] = null;
                }
            }
            Assert.Equal(usedBefore, NativeHeap.UsedBytes, "every byte given back");

            // Larger than any block free so early: taken from the end, one after another.
            const ulong Big = 2 * 1024 * 1024;
            byte* first = (byte*)NativeHeap.Allocate(Big), second = (byte*)NativeHeap.Allocate(Big), third = (byte*)NativeHeap.Allocate(Big);
            byte* guard = (byte*)NativeHeap.Allocate(Big);
            ulong span = NativeHeap.SizeOf(first);
            Assert.True(second == first + span && third == second + span, "fresh blocks follow each other");
            NativeHeap.Free(first);
            NativeHeap.Free(third);
            NativeHeap.Free(second);
            byte* whole = (byte*)NativeHeap.Allocate(3 * span - 16);
            Assert.True(whole == first, "three freed neighbours merged into one block");
            NativeHeap.Free(whole);
            NativeHeap.Free(guard);
            Assert.Equal(usedBefore, NativeHeap.UsedBytes, "the merged block given back");
        }

        /// <summary>
        /// A trimmed free block's frames return to the physical allocator; split, merged with a freed neighbour and taken
        /// again, it is mapped where it is used; the range's unused end is given back too.
        /// </summary>
        private static void NativeHeapTrimGivesFramesBack()
        {
            // Larger than any block free so early: taken from the range's end, one after another.
            const ulong Big = 4 * 1024 * 1024, Small = 1024 * 1024;
            NativeHeap.Trim();
            ulong mappedBefore = NativeHeap.MappedBytes;
            byte* block = (byte*)NativeHeap.Allocate(Big);
            byte* neighbour = (byte*)NativeHeap.Allocate(Small);
            byte* after = (byte*)NativeHeap.Allocate(Small);
            Assert.True(neighbour == block + NativeHeap.SizeOf(block) && after == neighbour + NativeHeap.SizeOf(neighbour), "fresh blocks follow each other");
            Runtime.MemoryOps.Fill(block, 1, (nuint)Big);
            Runtime.MemoryOps.Fill(neighbour, 2, (nuint)Small);
            NativeHeap.Free(block);
            ulong freeBefore = PhysicalMemory.FreeBytes;
            ulong trimmed = NativeHeap.Trim();
            Assert.True(trimmed >= Big - 2 * PageTables.Size4K, "the free block's interior given back");
            Assert.True(PhysicalMemory.FreeBytes >= freeBefore + Big - 2 * PageTables.Size4K, "its frames are free");
            Assert.Equal(0UL, NativeHeap.Trim(), "a trimmed block is not trimmed again");

            byte* part = (byte*)NativeHeap.Allocate(Big / 2);
            Assert.True(part == block, "taken from the trimmed block's start");
            Runtime.MemoryOps.Fill(part, 3, (nuint)(Big / 2));
            NativeHeap.Free(neighbour);                     // merges with the rest of the trimmed block
            byte* rest = (byte*)NativeHeap.Allocate(Big / 2 + Small / 2);
            Assert.True(rest == part + NativeHeap.SizeOf(part), "the remainder and the freed neighbour, merged");
            Runtime.MemoryOps.Fill(rest, 4, (nuint)(Big / 2 + Small / 2));
            Assert.True(part[0] == 3 && part[Big / 2 - 1] == 3, "the first part kept its contents");
            NativeHeap.Free(part);
            NativeHeap.Free(rest);
            NativeHeap.Free(after);
            NativeHeap.Trim();
            Assert.True(NativeHeap.MappedBytes <= mappedBefore + NativeHeap.TrimBytes, "the range's end given back");
            byte* again = (byte*)NativeHeap.Allocate(Big);
            Runtime.MemoryOps.Fill(again, 5, (nuint)Big);
            NativeHeap.Free(again);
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
