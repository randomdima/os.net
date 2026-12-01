using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Internal.IL;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using OsNet.Kernel.Boot;
using OsNet.Kernel.Execution;

namespace OsNet.Kernel.Testing
{
    /// <summary>The execution engine for IL apps (OS-Plan.md M4), against the ramdisk's <c>smoke.dll</c>.</summary>
    internal static unsafe class ExecutionTests
    {
        public static void Register(ref TestRun run)
        {
            run.Run("ee.ramdisk_has_smoke", &RamdiskHasSmoke);
            run.Run("ee.metadata_entry_point", &ReadsEntryPointFromMetadata);
            run.Run("ee.type_system_loads_smoke", &TypeSystemLoadsSmoke);
            run.Run("ee.jit_recursion", &JitCompilesRecursion);
            run.Run("ee.jit_calls_and_inlining", &JitCompilesCallsAndInlining);
            run.Run("ee.jit_long_arithmetic", &JitCompilesLongArithmetic);
            run.Run("ee.run_smoke", &RunsSmoke);
            run.Run("ee.objects_classes", &ObjectsClasses);
            run.Run("ee.objects_virtual_calls", &ObjectsVirtualCalls);
            run.Run("ee.objects_arrays", &ObjectsArrays);
            run.Run("ee.objects_structs", &ObjectsStructs);
            run.Run("ee.objects_strings", &ObjectsStrings);
            run.Run("ee.objects_linked_list", &ObjectsLinkedList);
            run.Run("ee.objects_statics", &ObjectsStatics);
            run.Run("ee.objects_failed_type_initializer", &ObjectsFailedTypeInitializer);
            run.Run("ee.objects_interfaces", &ObjectsInterfaces);
            run.Run("ee.objects_checked_conversions", &ObjectsCheckedConversions);
            run.Run("ee.objects_faulting_type_initializer", &ObjectsFaultingTypeInitializer);
            run.Run("ee.objects_member_tokens", &ObjectsMemberTokens);
            run.Run("ee.kernel_exports", &KernelExportTable);
            run.Run("ee.objects_runtime", &ObjectsRuntime);
            run.Run("ee.app_runtime_exception", &AppRuntimeException);
            run.Run("ee.objects_exceptions", &ObjectsExceptions);
            run.Run("ee.objects_delegates", &ObjectsDelegates);
            run.Run("ee.objects_simd", &ObjectsSimd);
            run.Run("ee.objects_encoding", &ObjectsEncoding);
            run.Run("ee.run_objects", &RunsObjects);
            run.Run("ee.run_hello", &RunsHello);
            run.Run("ee.threads_start_join", &ThreadsStartAndJoin);
            run.Run("ee.threads_lock", &ThreadsLock);
            run.Run("ee.threads_identity", &ThreadsIdentity);
            run.Run("ee.threads_large_stack", &ThreadsLargeStack);
            run.Run("ee.app_context_data", &AppContextData);
            run.Run("ee.run_threads", &RunsThreads);
            run.Run("ee.tasks_run", &TasksRun);
            run.Run("ee.tasks_wait_all", &TasksWaitAll);
            run.Run("ee.tasks_async_await", &TasksAsyncAwait);
            run.Run("ee.tasks_delay", &TasksDelay);
            run.Run("ee.tasks_runtime_async", &TasksRuntimeAsync);
            run.Run("ee.run_tasks", &RunsTasks);
            run.Run("ee.pool_threads_have_roles", &PoolThreadsHaveRoles);
            run.Run("ee.pool_compensates_blocking", &PoolCompensatesBlocking);
            run.Run("ee.app_not_found", &AppNotFound);
            run.Run("ee.app_catches_jit_failure", &AppCatchesJitFailure);
            run.Run("ee.tiering_promotes_hot_methods", &TieringPromotesHotMethods);
            run.Run("ee.csc_compiles_and_runs", &CscCompilesAndRuns);
            run.Run("ee.csi_runs_lines", &CsiRunsLines);
            run.Run("ee.compiles_concurrently", &CompilesConcurrently);
            run.Run("ee.app_unhandled_exception", &AppUnhandledException);
            run.Run("ee.app_thread_unhandled_exception", &AppThreadUnhandledException);
            run.Run("ee.run_bcl", &RunsBcl);
            run.Run("ee.run_from_disk", &RunsAppFromDisk);
            run.Run("ee.run_primes", &RunsPrimes);
            run.Run("ee.run_net", &RunsNet);
            run.Run("ee.host_shell_scripted", &HostShellScripted);
        }

        private static void RamdiskHasSmoke()
        {
            LimineFile* file = BootModules.Find("smoke.dll");
            Assert.True(file != null, "smoke.dll is a boot module");
            if (file != null)
                Assert.True(file->Address[0] == (byte)'M' && file->Address[1] == (byte)'Z', "PE signature");
        }

        private static void ReadsEntryPointFromMetadata()
        {
            LimineFile* file = BootModules.Find("smoke.dll");
            if (file == null)
            {
                Assert.True(false, "smoke.dll is a boot module");
                return;
            }
            using var pe = new PEReader(file->Address, (int)file->Size);
            MetadataReader metadata = pe.GetMetadataReader();
            Assert.True(metadata.GetString(metadata.GetAssemblyDefinition().Name) == "smoke", "assembly name");

            var entryPoint = (MethodDefinitionHandle)MetadataTokens.EntityHandle(pe.PEHeaders.CorHeader.EntryPointTokenOrRelativeVirtualAddress);
            MethodDefinition method = metadata.GetMethodDefinition(entryPoint);
            TypeDefinition type = metadata.GetTypeDefinition(method.GetDeclaringType());
            Assert.True(metadata.GetString(method.Name) == "Main", "entry point name");
            Assert.True(metadata.GetString(type.Name) == "Program", "entry point type");

            MethodBodyBlock body = pe.GetMethodBody(method.RelativeVirtualAddress);
            Assert.True(body.Size > 0, "entry point has an IL body");
        }
    
        private static void TypeSystemLoadsSmoke()
        {
            var context = new AppTypeSystemContext();
            Assert.True(context.GetWellKnownType(WellKnownType.Int32).Name.StringEquals("Int32"), "CoreLib's Int32");

            EcmaModule smoke = context.LoadModule("smoke", throwIfNotFound: true);
            MethodDesc main = smoke.EntryPoint;
            Assert.True(main != null && main.Name.StringEquals("Main"), "entry point");
            if (main == null)
                return;
            Assert.True(main.Signature.IsStatic && main.Signature.Length == 0, "static, no parameters");
            Assert.True(main.Signature.ReturnType == context.GetWellKnownType(WellKnownType.Int32), "returns System.Int32, forwarded from System.Runtime");

            var program = (MetadataType)main.OwningType;
            MethodDesc fibonacci = program.GetMethod("Fibonacci"u8, null);
            Assert.True(fibonacci != null, "Fibonacci found by name");
            if (fibonacci == null)
                return;
            MethodIL il = EcmaMethodIL.Create((EcmaMethod)fibonacci);
            Assert.True(il.GetILBytes().Length > 0, "IL body");
            object callee = il.GetObject(CallTargetToken(il.GetILBytes()));
            Assert.True(callee == fibonacci, "the recursive call's token resolves to Fibonacci itself");
        }

        /// <summary>The token of the first <c>call</c> instruction in <paramref name="il"/>.</summary>
        private static int CallTargetToken(byte[] il)
        {
            for (int i = 0; i + 4 < il.Length; i++)
            {
                if (il[i] == 0x28)
                    return il[i + 1] | il[i + 2] << 8 | il[i + 3] << 16 | il[i + 4] << 24;
            }
            return 0;
        }
    
        private static void JitCompilesRecursion()
        {
            var fibonacci = (delegate*<int, int>)ExecutionEngine.Compile("smoke", "OsNet.Apps.Smoke", "Program", "Fibonacci");
            Assert.Equal(6765, (ulong)fibonacci(20), "Fibonacci(20), through lazily compiled recursive calls");
            Assert.Equal(1, (ulong)fibonacci(1), "Fibonacci(1)");
        }

        private static void JitCompilesCallsAndInlining()
        {
            var sumOfSquares = (delegate*<int, long>)ExecutionEngine.Compile("smoke", "OsNet.Apps.Smoke", "Program", "SumOfSquares");
            Assert.Equal(338350, (ulong)sumOfSquares(100), "SumOfSquares(100)");
            Assert.Equal(0, (ulong)sumOfSquares(0), "SumOfSquares(0)");
        }

        private static void JitCompilesLongArithmetic()
        {
            var collatz = (delegate*<long, int>)ExecutionEngine.Compile("smoke", "OsNet.Apps.Smoke", "Program", "Collatz");
            Assert.Equal(111, (ulong)collatz(27), "Collatz(27)");
            Assert.Equal(0, (ulong)collatz(1), "Collatz(1)");
        }

        private static void RunsSmoke() => Assert.Equal(0, (ulong)ExecutionEngine.Run("smoke"), "smoke.dll exit code");
    
        private static int CallObjects(string method) => ((delegate*<int>)ExecutionEngine.Compile("objects", "OsNet.Apps.Objects", "Program", method))();

        private static void ObjectsClasses() => Assert.Equal(30, (ulong)CallObjects("Points"), "new Point(10, 20).Sum()");

        private static void ObjectsVirtualCalls() => Assert.Equal(7, (ulong)CallObjects("Shapes"), "Triangle.Sides() + Square.Sides() through Shape");

        private static void ObjectsArrays() => Assert.Equal(4950, (ulong)CallObjects("Arrays"), "sum of int[100]");

        private static void ObjectsStructs() => Assert.Equal(7, (ulong)CallObjects("Structs"), "struct passed by value");

        private static void ObjectsStrings() => Assert.Equal(11, (ulong)CallObjects("Strings"), "string literal lengths");

        private static void ObjectsLinkedList()
        {
            var linked = (delegate*<int, int>)ExecutionEngine.Compile("objects", "OsNet.Apps.Objects", "Program", "Linked");
            Assert.Equal(5050, (ulong)linked(100), "linked list of 100 nodes");
            Runtime.GcEnvironment.Collect();
            Assert.Equal(500500, (ulong)linked(1000), "after a collection, a list of 1000 nodes");
        }

        private static void ObjectsFailedTypeInitializer() =>
            Assert.Equal(3, (ulong)CallObjects("FailedTypeInitializer"), "a throwing class constructor fails every use with TypeInitializationException, not hangs");

        private static void ObjectsFaultingTypeInitializer() =>
            Assert.Equal(1, (ulong)CallObjects("FaultingTypeInitializer"), "a null dereference in a class constructor is a catchable TypeInitializationException");

        private static void ObjectsMemberTokens() =>
            Assert.Equal(3, (ulong)CallObjects("MemberTokens"), "ldtoken of a method and a field name them (GetMethodFromHandle, GetFieldFromHandle)");

        private static void ObjectsCheckedConversions() =>
            Assert.Equal(127, (ulong)CallObjects("CheckedConversions"), "checked double conversions in and out of range; double and float remainders");

        private static void ObjectsStatics()
        {
            Assert.Equal(81, (ulong)CallObjects("Statics"), "statics and class constructors");
            Assert.Equal(81, (ulong)CallObjects("Statics"), "class constructors run once; static state persists");
        }

        private static void ObjectsInterfaces()
            => Assert.Equal(70, (ulong)CallObjects("Interfaces"), "12 + 12 + 25 + 14 (boxed struct) + 2 + 5 (generic interface)");

        private static void KernelExportTable()
        {
            Assert.True(KernelExports.Count > 100, "the build-time export table is linked in");
            Assert.True(KernelExports.Find("RhpNewFast") != null, "an asm export");
            Assert.True(KernelExports.Find("SystemNative_GetTimestamp") != null, "an os.net ABI export");
            Assert.True(KernelExports.Find("no_such_export") == null, "unknown names");
        }

        private static void ObjectsRuntime() => Assert.Equal((ulong)Arch.X64.Smp.OnlineCount, (ulong)CallObjects("Runtime"), "GC.Collect(), Environment.ProcessorCount");

        /// <summary>An unmodified top-level-statements hello world, against os.net's System.Console.</summary>
        private static void RunsHello() => Assert.Equal(0, (ulong)ExecutionEngine.Run("hello"), "hello.dll exit code");

        /// <summary>The app domain's exception objects for runtime-detected errors (hardware faults in app code).</summary>
        private static void AppRuntimeException()
        {
            Assert.True(AppClassLibrary.CreateRuntimeException(ExecutionEngine.Context, 4) != null, "DivideByZeroException created");
            Assert.True(AppClassLibrary.CreateRuntimeException(ExecutionEngine.Context, 8) != null, "NullReferenceException created");
        }

        private static void ObjectsExceptions()
            => Assert.Equal(255, (ulong)CallObjects("Exceptions"), "typed catch, finally, #DE and #PF as exceptions, finally before an outer catch, a null interface receiver");

        private static void ObjectsDelegates()
            => Assert.Equal(63, (ulong)CallObjects("Delegates"), "lambdas, captures, static and virtual method groups, generic and multicast delegates");

        private static int CallThreads(string method) => ((delegate*<int>)ExecutionEngine.Compile("threads", "OsNet.Apps.Threads", "Program", method))();

        private static void ThreadsStartAndJoin() => Assert.Equal(4000, (ulong)CallThreads("StartAndJoin"), "four threads, Interlocked.Increment, Join");

        private static void ThreadsLock() => Assert.Equal(2000, (ulong)CallThreads("Locked"), "lock (Monitor) with Thread.Yield inside");

        private static void ThreadsIdentity() => Assert.Equal(1, (ulong)CallThreads("ThreadIdentity"), "Thread.CurrentThread on a started thread");

        private static void ThreadsLargeStack() => Assert.Equal(160, (ulong)CallThreads("LargeStack"), "640 KiB used on a thread created with a 1 MiB stack");

        private static void AppContextData() => Assert.Equal(42, (ulong)CallThreads("CommandLineAppContextData"), "app.* command-line option read through AppContext.GetData");

        private static void RunsThreads() => Assert.Equal(0, (ulong)ExecutionEngine.Run("threads"), "threads.dll exit code");

        private static void ObjectsSimd() => Assert.Equal(127, (ulong)CallObjects("Simd"), "Vector128 load, narrow, mask, compare, TestZ, store");

        private static void ObjectsEncoding() => Assert.Equal(1225, (ulong)CallObjects("Encoding"), "UTF-8 byte counts of ASCII prefixes");

        private static int CallTasks(string method) => ((delegate*<int>)ExecutionEngine.Compile("tasks", "OsNet.Apps.Tasks", "Program", method))();

        private static void TasksRun() => Assert.Equal(42, (ulong)CallTasks("TaskRun"), "Task.Run(...).Result");

        private static void TasksWaitAll() => Assert.Equal(1000, (ulong)CallTasks("WhenAll"), "four pool tasks, Task.WaitAll");

        private static void TasksAsyncAwait() => Assert.Equal(3, (ulong)CallTasks("AsyncAwait"), "async method awaiting pool work and Task.Yield");

        private static void TasksDelay() => Assert.Equal(1, (ulong)CallTasks("Delay"), "Task.Delay(50) through the timer queue");

        private static void TasksRuntimeAsync() => Assert.Equal(0, (ulong)CallTasks("AsyncShapes"), "runtime-async awaits, ValueTask, generic, exceptions, deep chain");

        private static int s_poolWorkers, s_poolGates, s_idleParked;

        private static void CountPoolThread(Threading.ThreadControlBlock* thread)
        {
            if (thread->Role == Threading.ThreadRole.PoolWorker)
            {
                s_poolWorkers++;
                if (thread->WaitKind == Threading.WaitKind.IdlePark)
                    s_idleParked++;
            }
            else if (thread->Role == Threading.ThreadRole.PoolGate)
            {
                s_poolGates++;
            }
        }

        /// <summary>The pool's threads tell the kernel their roles, and its idle workers park in the kernel (Scheduling-Plan.md S2).</summary>
        private static void PoolThreadsHaveRoles()
        {
            Assert.Equal(1000, (ulong)CallTasks("WhenAll"), "pool work ran");
            for (int i = 0; i < 300; i++)
            {
                s_poolWorkers = s_poolGates = s_idleParked = 0;
                Threading.InterruptGuard guard = Threading.InterruptGuard.Enter();
                Threading.Scheduler.ForEachThread(&CountPoolThread);
                guard.Exit();
                if (s_poolWorkers > 0 && s_poolGates > 0 && s_idleParked > 0)
                    break;
                Threading.Scheduler.Sleep(10);
            }
            Assert.True(s_poolWorkers > 0, "pool workers marked");
            Assert.True(s_poolGates == 1, "one pool gate thread marked");
            Assert.True(s_idleParked > 0, "an idle worker parked in the kernel");
        }

        /// <summary>
        /// Every pool worker blocks in lock, Monitor.Wait, Sleep or a socket read; queued work still starts within 250 ms
        /// (Scheduling-Plan.md S3), not after the pool's starvation check (500 ms and more).
        /// </summary>
        private static void PoolCompensatesBlocking() =>
            Assert.Equal(0, (ulong)ExecutionEngine.Run("schedbench", new[] { "blocking", "250" }), "schedbench blocking: queued work started within 250 ms");

        private static void RunsTasks() => Assert.Equal(0, (ulong)ExecutionEngine.Run("tasks"), "tasks.dll exit code");

        /// <summary>A method that cannot compile (its assembly is absent) throws FileNotFoundException in the app, which carries on.</summary>
        private static void AppCatchesJitFailure()
        {
            Assert.Equal(0, (ulong)ExecutionEngine.Run("missing"), "missing.dll caught the failure");
            Assert.Equal(0, (ulong)ExecutionEngine.Run("smoke"), "another app runs afterwards");
        }

        /// <summary>Roslyn, on the data disk, compiles /disk/greet.cs to /disk/apps/greet.dll, which then runs (exit code: 385 % 256).</summary>
        private static void CscCompilesAndRuns()
        {
            Runtime.GcStatistics.Reset();
            Assert.Equal(0, (ulong)SystemHostTests.RunThroughAppManager("csc /disk/greet.cs"), "csc exit code");
            Runtime.GcStatistics.LogReport("ee.csc_compiles_and_runs: ");
            Assert.Equal(129, (ulong)SystemHostTests.RunThroughAppManager("greet"), "greet.dll exit code");
        }

        /// <summary>Roslyn's parallel work and the background tier-up compile on several CPUs at once (Tech-Debt E15).</summary>
        private static void CompilesConcurrently()
        {
            if (Arch.X64.Smp.OnlineCount > 1)
                Assert.True(JitHost.PeakConcurrentCompilations > 1, "compilations ran at the same time");
        }

        /// <summary>Interactive C#: lines typed at csi compile in-process and run from memory; exit code 1 if a line failed.</summary>
        private static void CsiRunsLines()
        {
            foreach (char c in "Enumerable.Range(1, 10).Sum()\nvar words = new[] { \"os\", \"net\" }; Console.WriteLine(string.Join(\".\", words));\nMath.Sqrt(2)\nexit\n")
                Console.ConsoleInput.Push(c);
            Assert.Equal(0, (ulong)SystemHostTests.RunThroughAppManager("csi"), "csi exit code (1: a line failed)");
        }

        /// <summary>A loop-free method starts at tier 0; calls through its entry point past the threshold get it recompiled optimized.</summary>
        private static void TieringPromotesHotMethods()
        {
            LoadContext context = LoadContext.Create("objects-tiering");
            var type = (Internal.TypeSystem.MetadataType)context.Load("objects", throwIfNotFound: true)
                .GetType("OsNet.Apps.Objects"u8, "Program"u8);
            Internal.TypeSystem.MethodDesc points = type.GetMethod("Points"u8, null);
            var entry = (delegate*<int>)MethodEntryPoints.EntryPoint(points);
            int sum = 0;
            for (int i = 0; i < 100; i++)
                sum += entry();
            for (int i = 0; i < 300 && !MethodEntryPoints.IsOptimized(points); i++)
                Threading.Scheduler.Sleep(10);
            Assert.True(MethodEntryPoints.IsOptimized(points), "Points() recompiled optimized after 100 calls");
            Assert.Equal(30, (ulong)entry(), "same result from the optimized code");
            Assert.Equal(3000, (ulong)sum, "100 calls across the tiers");
            context.RequestUnload();
        }

        private static void AppNotFound() => Assert.Equal(unchecked((ulong)-1), (ulong)(long)ExecutionEngine.Run("no-such-app"), "missing app");

        /// <summary>An exception the app does not handle ends the app with 255; the kernel carries on.</summary>
        private static void AppUnhandledException()
        {
            Assert.Equal(255, (ulong)ExecutionEngine.Run("fault"), "fault.dll exit code");
            Assert.Equal(0, (ulong)ExecutionEngine.Run("smoke"), "another app runs afterwards");
        }

        /// <summary>
        /// An exception nothing catches on an app's own thread or a pool worker ends that thread, after its <c>finally</c>
        /// blocks ran, and the app with 255 (Tech-Debt C28); the pool keeps its worker.
        /// </summary>
        private static void AppThreadUnhandledException()
        {
            Assert.Equal(255, (ulong)ExecutionEngine.Run("fault", new[] { "thread" }), "fault thread: the app ends with 255");
            Assert.Equal(255, (ulong)ExecutionEngine.Run("fault", new[] { "pool" }), "fault pool: the app ends with 255");
            Assert.Equal(0, (ulong)ExecutionEngine.Run("smoke"), "another app runs afterwards");
        }

        /// <summary>
        /// The background host stops on request; a new one starts its shell, which reads commands from the console: here
        /// a script queued as keyboard input. Its drivers start again on the same devices, the shell restarts after
        /// <c>crash</c>, and <c>recovery</c> stops the host with exit code 0.
        /// </summary>
        private static void HostShellScripted()
        {
            SystemHostTests.Stop();
            foreach (char c in "apps\necho from the host shell\nrun hello\nrun diskhello\nrun fault thread\nconfig app\ncrash\ntime\nrecovery\n")
                Console.ConsoleInput.Push(c);
            Assert.Equal(0, (ulong)SystemHost.Run(SystemHostTests.NoStartApps), "OsNet.Host exit code after 'recovery'");
            Console.ConsoleInput.Claim(null);
        }

        /// <summary>The conformance subset: bcl.dll returns its number of failing checks; its file checks need the host's disk.</summary>
        private static void RunsBcl()
        {
            SystemHostTests.Ensure();
            Assert.Equal(0, (ulong)ExecutionEngine.Run("bcl"), "bcl.dll failures");
        }

        /// <summary>diskhello.dll is only on the FAT data disk (/disk/apps); it returns 7.</summary>
        private static void RunsAppFromDisk() => Assert.Equal(7, (ulong)SystemHostTests.RunThroughAppManager("diskhello"), "diskhello.dll exit code");

        /// <summary>primes.dll counts primes sequentially and with Parallel.For; it returns 0 when both agree.</summary>
        private static void RunsPrimes() => Assert.Equal(0, (ulong)ExecutionEngine.Run("primes"), "primes.dll exit code");

        /// <summary>
        /// net.dll: UDP and TCP through System.Net.Sockets to the host's echo server (the Kernel target starts it), over the host's
        /// network, which the test host configures before it reports started and points at the echo server's DNS.
        /// </summary>
        private static void RunsNet()
        {
            SystemHostTests.Ensure();
            Assert.Equal(0, (ulong)ExecutionEngine.Run("net"), "net.dll exit code");
        }

        private static void RunsObjects() => Assert.Equal(0, (ulong)ExecutionEngine.Run("objects"), "objects.dll exit code");
    }
}
