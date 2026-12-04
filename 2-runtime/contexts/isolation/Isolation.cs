using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// Isolated universes (OS-Plan.md §3.11, P9): an untrusted app runs in a type universe of its own, with its own copies
    /// of CoreLib and the framework, their statics and their code, and reaches shared services only through copying proxies
    /// (<see cref="CrossCalls"/>). Its teardown ends every thread it started and drops the whole universe.
    /// </summary>
    /// <remarks>
    /// <para>The universe's threads wait through variants of the kernel's waits bound for its code alone
    /// (<see cref="Implementation"/>): a thread waiting there when its universe is torn down is woken and ends, holding
    /// nothing of another universe's. A thread inside host code (a socket read in the BCL ABI) ends at its next such wait,
    /// once closing the app's descriptors wakes it; one that never waits keeps the universe (Tech-Debt C32).</para>
    /// <para>The GC handles and the native memory the universe's code allocates (heap blocks, mappings, monitors) are
    /// recorded: its CoreLib holds some for good (the <c>Type</c> object of every MethodTable, the pool's mappings, frozen
    /// objects), which would root the universe or stay allocated. Handles are freed once its last thread ended, native
    /// memory once the universe is collected, as its live objects may point into it until then.</para>
    /// </remarks>
    internal static unsafe class Isolation
    {
        /// <summary>The exit code of an isolated app whose main thread its teardown ended (as a stopped app's, IAppManager.StoppedExitCode).</summary>
        private const int StoppedExitCode = 143;

        /// <summary>GC handles each isolated universe's code allocated and has not freed: handle to universe id.</summary>
        private static readonly Dictionary<nint, int> s_handles = new Dictionary<nint, int>();

        private enum NativeKind : byte
        {
            Heap,
            Aligned,
            Mapping,
            Monitor,
        }

        /// <summary>Native memory each isolated universe's code allocated and has not freed, by address.</summary>
        private static readonly Dictionary<nint, (int Universe, NativeKind Kind, ulong Length)> s_native = new Dictionary<nint, (int, NativeKind, ulong)>();

        // ---- the host's ABI (OsNetHost_*) ----

        /// <summary>OsNetHost_CreateIsolated: a new isolated universe for app <paramref name="name"/>; its id (its root context's).</summary>
        /// <returns>The id; -1 if it could not be created.</returns>
        public static int Create(char* name, int length)
        {
            try
            {
                return AppTypeSystemContext.CreateIsolated(new string(name, 0, length)).Id;
            }
            catch (Exception e)
            {
                Diagnostics.Log.WriteLine("os.net: cannot create an isolated universe: " + e.Message);
                return -1;
            }
        }

        private sealed class MainRun
        {
            public AppTypeSystemContext Universe;
            public string[] Words;
            public string BaseDirectory;
            public int ExitCode = StoppedExitCode;
        }

        /// <summary>
        /// OsNetHost_RunIsolated: runs the entry point of isolated universe <paramref name="id"/>'s assembly named by the
        /// command line's first word, with the rest as arguments, on a new thread of the universe; waits for it.
        /// <paramref name="baseDirectory"/> becomes the app's <c>AppContext.BaseDirectory</c>.
        /// </summary>
        /// <returns>The exit code (255 if the app failed, 143 if its teardown ended it); -1 if there is no such universe or assembly.</returns>
        public static int Run(int id, char* commandLine, int length, char* baseDirectory, int baseDirectoryLength)
        {
            AppTypeSystemContext universe = Universes.Find(id);
            string[] words = new string(commandLine, 0, length).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (universe == null || !universe.IsIsolated || universe.Doomed || words.Length == 0)
                return -1;
            var run = new MainRun { Universe = universe, Words = words, BaseDirectory = new string(baseDirectory, 0, baseDirectoryLength) };
            GCHandle handle = GCHandle.Alloc(run);
            ThreadControlBlock* thread = Scheduler.Create(&RunMain, (void*)GCHandle.ToIntPtr(handle), joinable: true,
                Memory.KernelAddressSpace.MaxStackBytes, ThreadRole.App, universe.Id, universe.Pool, owner: universe.Id);
            Scheduler.Join(thread);
            handle.Free();
            return universe.Shared.Crashed ? 255 : run.ExitCode;
        }

        /// <summary>The isolated app's first thread: sets up its universe's framework, enters the app, runs its entry point.</summary>
        private static void RunMain(void* argument)
        {
            var run = (MainRun)GCHandle.FromIntPtr((nint)argument).Target;
            AppTypeSystemContext universe = run.Universe;
            string name = run.Words[0];
            try
            {
                if (!universe.Initialized)
                {
                    ExecutionEngine.InitializeUniverse(universe);
                    universe.OutOfMemory = Runtime.RuntimeServices.AllocateHandle(AppObjects.New(universe.CoreLibType("System", "OutOfMemoryException")));
                    Track(universe.OutOfMemory, universe.Id);
                    Runtime.GcEnvironment.OutOfMemory = &ThrowOutOfMemory;
                }
                EcmaModule module = universe.Shared.Load(name, throwIfNotFound: false);
                if (module == null)
                {
                    run.ExitCode = -1;
                    return;
                }
                Enter(universe, name, run.BaseDirectory);
                run.ExitCode = ExecutionEngine.RunModuleSafely(module, name, run.Words.AsSpan(1).ToArray(), universe.Shared);
            }
            catch (Exception e) when (e is TypeSystemException or InvalidOperationException or BadImageFormatException or JitFailure)
            {
                Diagnostics.Log.WriteLine("os.net: cannot run " + name + " isolated: " + e.Message);
                run.ExitCode = 255;
            }
            finally
            {
                Statics.ReleaseThreadStatics();
            }
        }

        /// <summary>
        /// Makes the universe's <c>OsNet.Runtime</c> serve the app: <c>App.Current</c> for every thread of the universe, its
        /// broker for calls from other universes (<c>OsNet.Runtime.Isolated.Enter(id, name, baseDirectory)</c>).
        /// </summary>
        private static void Enter(AppTypeSystemContext universe, string name, string baseDirectory)
        {
            MethodDesc enter = universe.OsNetRuntimeType("Isolated")?.GetMethod("Enter"u8, null);
            if (enter == null)
                return;
            ((delegate*<int, void*, void*, void>)MethodEntryPoints.Code(enter))(universe.Id, AppObjects.NewString(universe, name), AppObjects.NewString(universe, baseDirectory));
        }

        /// <summary>
        /// OsNetHost_TeardownIsolated: ends isolated universe <paramref name="id"/>. Nothing runs in it any more: its calls in
        /// and out fail, its threads end as they wait (a reaper thread keeps waking them), its finalizers are dropped; once its
        /// last thread is gone its GC handles are freed and its root context is to unload, which drops the whole universe.
        /// </summary>
        /// <returns>How many of its threads were still alive; -1 if there is no such universe.</returns>
        public static int Teardown(int id)
        {
            AppTypeSystemContext universe = Universes.Find(id);
            if (universe == null || !universe.IsIsolated)
                return -1;
            if (universe.Doomed)
                return Scheduler.InterruptUniverse(id);
            universe.Doomed = true;
            CrossCalls.Close(id);
            universe.Finalizers.Close();
            int alive = Scheduler.InterruptUniverse(id);
            GCHandle handle = GCHandle.Alloc(universe);
            Scheduler.Create(&Reap, (void*)GCHandle.ToIntPtr(handle), joinable: false);
            return alive;
        }

        /// <summary>Wakes the universe's threads until the last one ended, then lets the universe go.</summary>
        private static void Reap(void* argument)
        {
            GCHandle handle = GCHandle.FromIntPtr((nint)argument);
            var universe = (AppTypeSystemContext)handle.Target;
            handle.Free();
            int alive;
            for (int round = 0; (alive = Scheduler.InterruptUniverse(universe.Id)) != 0; round++)
            {
                if (round == 100)
                {
                    Diagnostics.Log.WriteLine("os.net: isolated " + universe.Shared.Name + " (" + universe.Id.ToString() + "): "
                        + alive.ToString() + " threads still run its code; it stays until they wait or end");
                    if (ContextCollector.Tracing)
                        Diagnostics.ThreadDump.Universe(universe.Id);
                }
                Scheduler.Sleep(round < 100 ? 20UL : 500UL);
            }
            FreeHandles(universe.Id);
            universe.Shared.RequestUnload();
        }

        /// <summary>
        /// After the universe's root context was reclaimed: what the engine keeps per universe rather than per context, and
        /// the native memory its code allocated, which its CoreLib's frozen objects may live in until then.
        /// </summary>
        public static void Reclaimed(AppTypeSystemContext universe)
        {
            FreeNative(universe.Id);
            MethodEntryPoints.ForgetUniverse(universe);
            RuntimeTypes.ForgetUniverse(universe);
            JitHost.ForgetUniverse(universe);
            if (universe.Pool != null)
                Memory.NativeHeap.Free(universe.Pool);
        }

        // ---- GC handles of isolated universes ----

        private static void Track(void** handle, void* obj)
        {
            int universe = Scheduler.Current->UniverseId;
            if (universe == 0 && obj != null)
                universe = Universes.OfMethodTable(*(Runtime.MethodTable**)obj)?.Id ?? 0;
            Track(handle, universe);
        }

        /// <summary>A handle the engine allocated for isolated universe <paramref name="universe"/>: freed with it if not before.</summary>
        public static void Track(void** handle, int universe)
        {
            if (universe == 0 || handle == null)
                return;
            lock (s_handles)
                s_handles[(nint)handle] = universe;
        }

        /// <summary>Frees a handle, tracked or not.</summary>
        public static void FreeHandle(void** handle) => HandleFree(handle);

        private static void** HandleAlloc(void* obj, int type)
        {
            void** handle = Runtime.RuntimeServices.AllocateHandle(obj, type);
            Track(handle, obj);
            return handle;
        }

        private static void** HandleAllocDependent(void* primary, void* secondary)
        {
            void** handle = Runtime.RuntimeServices.AllocateDependentHandle(primary, secondary);
            Track(handle, primary);
            return handle;
        }

        private static void HandleFree(void** handle)
        {
            lock (s_handles)
                s_handles.Remove((nint)handle);
            Runtime.RuntimeServices.FreeHandle(handle);
        }

        private static void FreeHandles(int universe)
        {
            var owned = new List<nint>();
            lock (s_handles)
            {
                foreach (KeyValuePair<nint, int> entry in s_handles)
                {
                    if (entry.Value == universe)
                        owned.Add(entry.Key);
                }
                foreach (nint handle in owned)
                    s_handles.Remove(handle);
            }
            foreach (nint handle in owned)
                Runtime.RuntimeServices.FreeHandle((void**)handle);
        }

        // ---- what stops the machine for trusted code stops only an isolated app ----

        /// <summary>SystemNative_Abort and OsNetApps_FailFast from an isolated universe: its app crashed; the universe is torn down.</summary>
        private static void Abort() => AbortUniverse("abort");

        private static void FailFast(char* message, int length) => AbortUniverse("FailFast: " + new string(message, 0, length));

        private static void AbortUniverse(string reason)
        {
            int id = Scheduler.Current->UniverseId;
            Diagnostics.Log.WriteLine("os.net: isolated app " + id.ToString() + " ended by " + reason);
            if (LoadContext.Find(id) is { IsIsolated: true } root)
            {
                root.Crashed = true;
                Teardown(id);
            }
            AppThreads.ExitDoomed();
        }

        /// <summary>OsNetApps_MarkCrashed from an isolated universe: only its own app.</summary>
        private static void MarkCrashed(int id)
        {
            if (id == Scheduler.Current->UniverseId)
                LoadContextExports.MarkCrashed(id);
        }

        /// <summary>
        /// The heap cannot satisfy an allocation of <paramref name="type"/>: on a thread of the isolated universe the type
        /// belongs to, that universe's preallocated OutOfMemoryException, as upstream throws one; it unwinds to the app,
        /// which may catch it, or crashes it. A full heap never halts the machine on an isolated app's account.
        /// </summary>
        private static void ThrowOutOfMemory(Runtime.MethodTable* type)
        {
            if (Universes.OfMethodTable(type) is not { IsIsolated: true, OutOfMemory: not null } universe || Scheduler.Current->UniverseId != universe.Id)
                return;
            Diagnostics.Log.WriteLine("os.net: isolated app " + universe.Id.ToString() + ": managed heap exhausted");
            AppClassLibrary.Throw(*universe.OutOfMemory);
        }

        // ---- native memory of isolated universes ----

        private static void* Record(void* memory, NativeKind kind, ulong length = 0)
        {
            int universe = Scheduler.Current->UniverseId;
            if (memory != null && memory != (void*)-1 && universe != 0)
            {
                lock (s_native)
                    s_native[(nint)memory] = (universe, kind, length);
            }
            return memory;
        }

        private static bool Forget(void* memory)
        {
            lock (s_native)
                return s_native.Remove((nint)memory);
        }

        private static void* Malloc(nuint size) => Record(Platform.SystemNative.Malloc(size), NativeKind.Heap);

        private static void* Calloc(nuint count, nuint size) => Record(Platform.SystemNative.Calloc(count, size), NativeKind.Heap);

        private static void Free(void* memory)
        {
            Forget(memory);
            Platform.SystemNative.Free(memory);
        }

        private static void* AlignedAlloc(nuint alignment, nuint size) => Record(Platform.SystemNative.AlignedAlloc(alignment, size), NativeKind.Aligned);

        private static void AlignedFree(void* memory)
        {
            Forget(memory);
            Platform.SystemNative.AlignedFree(memory);
        }

        private static void* MMap(void* address, ulong length, int protection, int flags, nint fd, long offset)
            => Record(Platform.SystemNative.MMap(address, length, protection, flags, fd, offset), NativeKind.Mapping, length);

        private static int MUnmap(void* address, ulong length)
        {
            Forget(address);
            return Platform.SystemNative.MUnmap(address, length);
        }

        private static void* MonitorCreate() => Record(LowLevelMonitor.Create(), NativeKind.Monitor);

        private static void MonitorDestroy(void* monitor)
        {
            Forget(monitor);
            LowLevelMonitor.Destroy(monitor);
        }

        private static void FreeNative(int universe)
        {
            var owned = new List<(nint Address, NativeKind Kind, ulong Length)>();
            lock (s_native)
            {
                foreach (KeyValuePair<nint, (int Universe, NativeKind Kind, ulong Length)> entry in s_native)
                {
                    if (entry.Value.Universe == universe)
                        owned.Add((entry.Key, entry.Value.Kind, entry.Value.Length));
                }
                foreach ((nint address, _, _) in owned)
                    s_native.Remove(address);
            }
            foreach ((nint address, NativeKind kind, ulong length) in owned)
            {
                switch (kind)
                {
                    case NativeKind.Aligned:
                        Platform.SystemNative.AlignedFree((void*)address);
                        break;
                    case NativeKind.Mapping:
                        Platform.SystemNative.MUnmap((void*)address, length);
                        break;
                    default:
                        Platform.SystemNative.Free((void*)address);
                        break;
                }
            }
        }

        // ---- the waits an isolated universe's code binds to ----

        /// <summary>
        /// What an isolated universe's code binds <paramref name="name"/> to instead of the kernel's export: waits its
        /// teardown can end, GC handles it records. Null for everything else.
        /// </summary>
        public static void* Implementation(string name) => name switch
        {
            "SystemNative_LowLevelMonitor_Acquire" => (delegate*<void*, void>)&MonitorAcquire,
            "SystemNative_LowLevelMonitor_Wait" => (delegate*<void*, void>)&MonitorWait,
            "SystemNative_LowLevelMonitor_TimedWait" => (delegate*<void*, int, int>)&MonitorTimedWait,
            "SystemNative_LowLevelFutex_WaitOnAddress" => (delegate*<int*, int, void>)&FutexWait,
            "SystemNative_LowLevelFutex_WaitOnAddressTimeout" => (delegate*<int*, int, int, int>)&FutexWaitTimeout,
            "OsNetApps_PoolPark" => (delegate*<int, int>)&PoolPark,
            "OsNetApps_PoolBlockedWait" => (delegate*<int, int>)&PoolBlockedWait,
            "OsNetApps_CrossCall" => (delegate*<int, byte*, int, byte**, int*, int>)&CrossCall,
            "OsNetApps_CrossReceive" => (delegate*<byte**, int*, int*, int, long>)&CrossReceive,
            "RhpWaitForFinalizerRequest" => (delegate*<uint>)&WaitForFinalizerRequest,
            "SystemNative_Malloc" => (delegate*<nuint, void*>)&Malloc,
            "SystemNative_Calloc" => (delegate*<nuint, nuint, void*>)&Calloc,
            "SystemNative_Free" => (delegate*<void*, void>)&Free,
            "SystemNative_AlignedAlloc" => (delegate*<nuint, nuint, void*>)&AlignedAlloc,
            "SystemNative_AlignedFree" => (delegate*<void*, void>)&AlignedFree,
            "SystemNative_MMap" => (delegate*<void*, ulong, int, int, nint, long, void*>)&MMap,
            "SystemNative_MUnmap" => (delegate*<void*, ulong, int>)&MUnmap,
            "SystemNative_LowLevelMonitor_Create" => (delegate*<void*>)&MonitorCreate,
            "SystemNative_LowLevelMonitor_Destroy" => (delegate*<void*, void>)&MonitorDestroy,
            "SystemNative_CreateThread" => (delegate*<nint, delegate* unmanaged<nint, nint>, nint, bool>)&AppThreads.CreateIsolated,
            "RhGetThreadEntryPointAddress" => (delegate*<void*>)&AppThreads.EntryPointAddressIsolated,
            "RhSetThreadExitCallback" => (delegate*<delegate* unmanaged<void>, void>)&AppThreads.SetExitCallbackIsolated,
            "OsNetApps_TypeForMetadata" => (delegate*<int, int, Runtime.MethodTable*>)&AppTypeLoader.TypeForMetadataIsolated,
            "OsNetApps_SyncModules" => (delegate*<void>)&AppResources.SyncModulesIsolated,
            "SystemNative_Abort" => (delegate*<void>)&Abort,
            "OsNetApps_FailFast" => (delegate*<char*, int, void>)&FailFast,
            "OsNetApps_MarkCrashed" => (delegate*<int, void>)&MarkCrashed,
            "RhpHandleAlloc" => (delegate*<void*, int, void**>)&HandleAlloc,
            "RhpHandleAllocDependent" => (delegate*<void*, void*, void**>)&HandleAllocDependent,
            "RhHandleFree" => (delegate*<void**, void>)&HandleFree,
            _ => null,
        };

        /// <summary>Before a wait for the universe's code: a doomed thread ends now; otherwise teardown may wake it from here.</summary>
        private static void BeginWait()
        {
            ThreadControlBlock* self = Scheduler.Current;
            if (self->Doomed != 0)
                AppThreads.ExitDoomed();
            self->IsolatedWait = 1;
        }

        /// <summary>After it: a thread its universe's teardown woke ends; the caller's frames are that universe's.</summary>
        private static void EndWait()
        {
            ThreadControlBlock* self = Scheduler.Current;
            self->IsolatedWait = 0;
            if (self->Doomed != 0)
                AppThreads.ExitDoomed();
        }

        private static void MonitorAcquire(void* monitor)
        {
            BeginWait();
            LowLevelMonitor.AcquireOrDoom(monitor);
            EndWait();
        }

        private static void MonitorWait(void* monitor)
        {
            BeginWait();
            LowLevelMonitor.WaitOrDoom(monitor, -1);
            EndWait();
        }

        private static int MonitorTimedWait(void* monitor, int timeoutMilliseconds)
        {
            BeginWait();
            int result = LowLevelMonitor.WaitOrDoom(monitor, timeoutMilliseconds);
            EndWait();
            return result;
        }

        private static void FutexWait(int* address, int comparand)
        {
            BeginWait();
            Futex.WaitOnAddress(address, comparand);
            EndWait();
        }

        private static int FutexWaitTimeout(int* address, int comparand, int timeoutMilliseconds)
        {
            BeginWait();
            int woken = Futex.WaitOnAddressTimeout(address, comparand, timeoutMilliseconds);
            EndWait();
            return woken;
        }

        private static int PoolPark(int timeoutMilliseconds)
        {
            BeginWait();
            int released = PoolScheduling.Park(timeoutMilliseconds);
            EndWait();
            return released;
        }

        private static int PoolBlockedWait(int reported)
        {
            BeginWait();
            int blocked = PoolScheduling.BlockedWait(reported);
            EndWait();
            return blocked;
        }

        private static int CrossCall(int target, byte* request, int length, byte** reply, int* replyLength)
        {
            BeginWait();
            int status = CrossCalls.Call(target, request, length, reply, replyLength);
            EndWait();
            return status;
        }

        private static long CrossReceive(byte** request, int* length, int* source, int timeoutMilliseconds)
        {
            BeginWait();
            long call = CrossCalls.Receive(request, length, source, timeoutMilliseconds);
            EndWait();
            return call;
        }

        private static uint WaitForFinalizerRequest()
        {
            if (!Runtime.Finalization.WaitForFinalizerRequestOrDoom())
                AppThreads.ExitDoomed();
            return 1;
        }
    }
}
