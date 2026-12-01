using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Execution;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Testing
{
    /// <summary>
    /// Scheduling (OS-Plan.md P4) and runtime (Runtime-Perf-Plan.md S0) measurements, run only when selected
    /// (<c>dotnet build -t:Kernel -p:Tests=bench -p:Smp=8</c>): their
    /// numbers go to the log; they fail only when the work itself does.
    /// </summary>
    internal static unsafe class BenchTests
    {
        public static void Register(ref TestRun run)
        {
            run.Run("bench.primes", &Primes);
            run.Run("bench.alloc", &Alloc);
            run.Run("bench.blocking", &Blocking);
            run.Run("bench.pingpong", &PingPong);
            run.Run("bench.interrupts", &InterruptRoundTrips);
            run.Run("bench.blocked_thread_bytes", &BlockedThreadBytes);
            run.Run("bench.memory", &MemoryPrimitives);
            run.Run("bench.runtime", &RuntimeMicrobenchmarks);
            run.Run("bench.branches", &Branches);
        }

        private const int Repeats = 3;

        private static void Primes()
        {
            for (int i = 0; i < Repeats; i++)
                Assert.Equal(0, (ulong)ExecutionEngine.Run("primes", new[] { "6000000" }), "primes.dll exit code");
            for (int i = 0; i < Repeats; i++)
                Assert.Equal(0, (ulong)ExecutionEngine.Run("schedbench", new[] { "primes", "6000000" }), "schedbench primes exit code");
            for (int i = 0; i < Repeats; i++)
                Assert.Equal(0, (ulong)ExecutionEngine.Run("schedbench", new[] { "pfor", "6000000" }), "schedbench pfor exit code");
        }

        /// <summary><c>bench.alloc=MIB</c> on the kernel command line allocates more than P4's 48 MiB, which KVM does in milliseconds.</summary>
        private static void Alloc()
        {
            string megabytes = Boot.CommandLine.Option("bench.alloc") ?? "48";
            Runtime.GcStatistics.Reset();
            for (int i = 0; i < Repeats; i++)
                Assert.Equal(0, (ulong)ExecutionEngine.Run("schedbench", new[] { "alloc", megabytes }), "schedbench alloc exit code");
            Runtime.GcStatistics.LogReport("bench.alloc: ");
        }

        private static void Blocking() =>
            Assert.Equal(0, (ulong)ExecutionEngine.Run("schedbench", new[] { "blocking" }), "schedbench blocking: queued work ran");

        private static void PingPong()
        {
            for (int i = 0; i < Repeats; i++)
                Assert.Equal(0, (ulong)ExecutionEngine.Run("schedbench", new[] { "pingpong" }), "schedbench pingpong: every turn returned");
        }

        [System.Runtime.RuntimeImport("osnet_bench_breakpoints"), System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.InternalCall)]
        private static extern void Breakpoints(ulong count);

        private static void IgnoreBreakpoint(Arch.X64.InterruptFrame* frame)
        {
        }

        /// <summary>
        /// What an interrupt costs the interrupted thread: <c>int3</c> to a handler that returns at once. First with the
        /// thread's vector registers as kernel code leaves them, then, if AVX state is enabled, with every register of the
        /// enabled width dirty (Runtime-Perf-Plan.md S3), as when JIT-compiled vector code is interrupted.
        /// </summary>
        private static void InterruptRoundTrips()
        {
            var previous = Arch.X64.Interrupts.SetHandler(Arch.X64.ExceptionVector.Breakpoint, &IgnoreBreakpoint);
            TimeBreakpoints("interrupt round trip ", dirtyWidth: 0);
            uint width = Arch.X64.ExtendedState.VectorBytes;
            if (width > 16)
                TimeBreakpoints(width == 64 ? "interrupt round trip, ZMM and opmask state dirty " : "interrupt round trip, YMM state dirty ", width);
            Arch.X64.Interrupts.SetHandler(Arch.X64.ExceptionVector.Breakpoint, previous);
        }

        private static void TimeBreakpoints(string what, uint dirtyWidth)
        {
            const ulong Count = 1_000_000;
            for (int round = 0; round < Repeats; round++)
            {
                if (dirtyWidth != 0)
                    VectorRegisters.Clobber(dirtyWidth);
                ulong start = Time.Tsc.NanosecondsSinceBoot;
                Breakpoints(Count);
                ulong elapsed = Time.Tsc.NanosecondsSinceBoot - start;
                Log.Write("bench: ");
                Log.Write(what);
                Log.WriteDecimal(elapsed * 10 / Count);
                Log.WriteLine(" ns/10");
            }
        }

        private const int ParkedThreads = 200;

        private static KernelEvent s_release;

        private static void WaitForRelease(void* argument) => s_release.Wait();

        /// <summary>Physical memory per blocked thread: kernel threads on an event, then app threads in a managed wait.</summary>
        private static void BlockedThreadBytes()
        {
            s_release = new KernelEvent(autoReset: false);
            var threads = new ThreadControlBlock*[ParkedThreads];
            KernelAddressSpace.TrimStackPool();
            ulong before = PhysicalMemory.FreeBytes;
            for (int i = 0; i < ParkedThreads; i++)
                threads[i] = Scheduler.Create(&WaitForRelease, null, joinable: true);
            Scheduler.Sleep(100);
            ulong kernelBytes = before - PhysicalMemory.FreeBytes;
            s_release.Set();
            for (int i = 0; i < ParkedThreads; i++)
                Scheduler.Join(threads[i]);
            Report("kernel thread blocked on an event", kernelBytes, 0);

            var start = (delegate*<int, int>)ExecutionEngine.Compile("schedbench", "OsNet.Apps.SchedBench", "Program", "StartParked");
            var release = (delegate*<int>)ExecutionEngine.Compile("schedbench", "OsNet.Apps.SchedBench", "Program", "ReleaseParked");
            start(4);                                       // compiles the thread start path before measuring
            release();
            Runtime.GcEnvironment.Collect();
            KernelAddressSpace.TrimStackPool();
            before = PhysicalMemory.FreeBytes;
            ulong heapBefore = Runtime.GcEnvironment.BytesInUse;
            Assert.Equal(ParkedThreads, (ulong)start(ParkedThreads), "app threads parked");
            ulong appBytes = before - PhysicalMemory.FreeBytes;
            ulong heapBytes = Runtime.GcEnvironment.BytesInUse - heapBefore;
            Assert.Equal(ParkedThreads, (ulong)release(), "app threads released");
            Report("app thread blocked in ManualResetEventSlim.Wait", appBytes, heapBytes);
        }

        /// <summary>memset and memmove (the asm primitives behind heap zeroing and CoreLib's large copies) over 16 MiB.</summary>
        private static void MemoryPrimitives()
        {
            const ulong Bytes = 16 * 1024 * 1024;
            byte* a = (byte*)KernelAddressSpace.AllocateZeroed(Bytes);
            byte* b = (byte*)KernelAddressSpace.AllocateZeroed(Bytes);
            for (int round = 0; round < Repeats; round++)
            {
                ulong start = Time.Tsc.NanosecondsSinceBoot;
                Runtime.MemoryOps.Zero(a, (nuint)Bytes);
                ulong zeroed = Time.Tsc.NanosecondsSinceBoot;
                Runtime.MemoryOps.Move(b, a, (nuint)Bytes);
                ulong copied = Time.Tsc.NanosecondsSinceBoot;
                Runtime.MemoryOps.Move(a + 1, b + 3, (nuint)(Bytes - 3));
                ulong unaligned = Time.Tsc.NanosecondsSinceBoot;
                Log.Write("bench: memset ");
                Log.WriteDecimal(Bytes * 1000 / (zeroed - start));
                Log.Write(" MB/s, memmove ");
                Log.WriteDecimal(Bytes * 1000 / (copied - zeroed));
                Log.Write(" MB/s, unaligned memmove ");
                Log.WriteDecimal(Bytes * 1000 / (unaligned - copied));
                Log.WriteLine(" MB/s");
            }
            Assert.True(b[Bytes - 1] == 0 && a[0] == 0, "copies intact");
            KernelAddressSpace.FreeZeroed((ulong)a, Bytes);
            KernelAddressSpace.FreeZeroed((ulong)b, Bytes);
        }

        /// <summary>
        /// 2-runtime/common/tests/apps/RuntimeBench (Runtime-Perf-Plan.md S0), five runs of each benchmark; <c>runtimebench=PREFIX,...</c> on the
        /// kernel command line selects some.
        /// </summary>
        private static void RuntimeMicrobenchmarks()
        {
            var arguments = new System.Collections.Generic.List<string> { "--runs=5" };
            string selected = Boot.CommandLine.Option("runtimebench");
            if (selected != null)
                arguments.AddRange(selected.Split(','));
            Assert.Equal(0, (ulong)ExecutionEngine.Run("runtimebench", arguments.ToArray()), "runtimebench: every checksum stable");
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static int Step(int x) => x * 3 + 1;

        /// <summary>
        /// What one call costs on this CPU at CPL 0, apart from anything the JIT or the engine does (Runtime-Perf-Plan.md
        /// S0): a direct call and one through a register in the nucleus's own code, the latter again with interrupts
        /// off (so no timer interrupt or VM exit comes between them), and one through memory from the code heap, as
        /// JIT-compiled code called through its cells before Tech-Debt E30; then a direct call to a stub shaped as a precode,
        /// first unbound (<c>jmp</c> through its cell) and then bound (<c>jmp rel32</c>), as JIT-compiled code calls now.
        /// </summary>
        /// <remarks>Where the cell, the caller and the callee lie (code heap or not) made no difference on KVM.</remarks>
        private static void Branches()
        {
            const int Calls = 20_000_000;
            delegate*<int, int> target = &Step;
            var cell = (nint*)NativeHeap.Allocate((ulong)sizeof(nint));
            *cell = (nint)target;
            // for (i = 0; i < rdi; i++) call [rsi] with edi = i
            byte[] cellLoop = { 0x53, 0x41, 0x54, 0x41, 0x55, 0x48, 0x89, 0xFB, 0x49, 0x89, 0xF4, 0x45, 0x31, 0xED,
                                0x44, 0x89, 0xEF, 0x41, 0xFF, 0x14, 0x24, 0x41, 0xFF, 0xC5, 0x41, 0x39, 0xDD, 0x7C, 0xF1,
                                0x41, 0x5D, 0x41, 0x5C, 0x5B, 0xC3 };
            byte* writable = Runtime.Jit.CodeHeap.Allocate((ulong)cellLoop.Length, 16, out byte* executable);
            new System.Span<byte>(cellLoop).CopyTo(new System.Span<byte>(writable, cellLoop.Length));
            var callThroughCell = (delegate*<long, nint*, void>)executable;
            byte* precodes = PrecodeLoops(target, out byte* unboundLoop, out byte* boundLoop);
            for (int round = 0; round < Repeats; round++)
            {
                long sum = 0;
                ulong start = Time.Tsc.NanosecondsSinceBoot;
                for (int i = 0; i < Calls; i++)
                    sum += Step(i);
                ulong direct = Time.Tsc.NanosecondsSinceBoot;
                for (int i = 0; i < Calls; i++)
                    sum += target(i);
                ulong register = Time.Tsc.NanosecondsSinceBoot;
                InterruptGuard guard = InterruptGuard.Enter();
                for (int i = 0; i < Calls; i++)
                    sum += target(i);
                ulong quiet = Time.Tsc.NanosecondsSinceBoot;
                guard.Exit();
                ulong memoryStart = Time.Tsc.NanosecondsSinceBoot;
                callThroughCell(Calls, cell);
                ulong memory = Time.Tsc.NanosecondsSinceBoot;
                ((delegate*<long, void>)unboundLoop)(Calls);
                ulong unbound = Time.Tsc.NanosecondsSinceBoot;
                ((delegate*<long, void>)boundLoop)(Calls);
                ulong bound = Time.Tsc.NanosecondsSinceBoot;
                Log.Write("bench: call direct ");
                Log.WriteDecimal((direct - start) * 100 / Calls);
                Log.Write(" ns/100, through a register ");
                Log.WriteDecimal((register - direct) * 100 / Calls);
                Log.Write(" ns/100 (interrupts off ");
                Log.WriteDecimal((quiet - register) * 100 / Calls);
                Log.Write("), through memory ");
                Log.WriteDecimal((memory - memoryStart) * 100 / Calls);
                Log.Write(" ns/100, to a precode through its cell ");
                Log.WriteDecimal((unbound - memory) * 100 / Calls);
                Log.Write(" ns/100, to a bound precode ");
                Log.WriteDecimal((bound - unbound) * 100 / Calls);
                Log.Write(" ns/100 (");
                Log.WriteDecimal((ulong)sum & 0xFF);
                Log.WriteLine(")");
            }
            Runtime.Jit.CodeHeap.Free(executable, (ulong)cellLoop.Length);
            Runtime.Jit.CodeHeap.Free(precodes, PrecodeLoopBytes);
            NativeHeap.Free(cell);
        }

        private const ulong PrecodeLoopBytes = 160;

        /// <summary>
        /// Two loops, <c>for (i = 0; i &lt; rdi; i++) call rel32 stub</c> with edi = i: one to <c>jmp [rip+2]</c> through a
        /// cell holding <paramref name="target"/>, one to <c>jmp rel32</c> straight to it.
        /// </summary>
        private static byte* PrecodeLoops(delegate*<int, int> target, out byte* unboundLoop, out byte* boundLoop)
        {
            byte[] loop = { 0x53, 0x41, 0x54, 0x41, 0x55, 0x48, 0x89, 0xFB, 0x45, 0x31, 0xED,
                            0x44, 0x89, 0xEF, 0xE8, 0, 0, 0, 0, 0x41, 0xFF, 0xC5, 0x41, 0x39, 0xDD, 0x7C, 0xF0,
                            0x41, 0x5D, 0x41, 0x5C, 0x5B, 0xC3 };
            const int CallEnd = 19, Unbound = 0, Bound = 48, UnboundStub = 96, BoundStub = 128;
            byte* writable = Runtime.Jit.CodeHeap.Allocate(PrecodeLoopBytes, 16, out byte* executable);
            for (int i = 0; i < 2; i++)
            {
                int at = i == 0 ? Unbound : Bound, stub = i == 0 ? UnboundStub : BoundStub;
                new System.Span<byte>(loop).CopyTo(new System.Span<byte>(writable + at, loop.Length));
                *(int*)(writable + at + CallEnd - 4) = stub - (at + CallEnd);
            }
            writable[UnboundStub] = 0xFF; writable[UnboundStub + 1] = 0x25;         // jmp [rip+2]
            *(int*)(writable + UnboundStub + 2) = 2;
            *(nint*)(writable + UnboundStub + 8) = (nint)target;
            writable[BoundStub] = 0xE9;                                                 // jmp rel32
            *(int*)(writable + BoundStub + 1) = (int)((byte*)target - (executable + BoundStub + 5));
            unboundLoop = executable + Unbound;
            boundLoop = executable + Bound;
            return executable;
        }

        private static void Report(string what, ulong bytes, ulong heapBytes)
        {
            Log.Write("bench: ");
            Log.Write(what);
            Log.Write(": ");
            Log.WriteDecimal(bytes / ParkedThreads);
            Log.Write(" bytes each (of which GC heap commit ");
            Log.WriteDecimal(heapBytes / ParkedThreads);
            Log.WriteLine(")");
        }
    }
}
