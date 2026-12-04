using System;
using System.Collections.Generic;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Internal.IL;
using Internal.JitInterface;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Execution.Caching;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Runtime.Jit;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// The execution engine's side of the JIT-EE interface (ICorJitInfo) over ILC's type system: compiles app
    /// methods with the in-kernel RyuJIT. Logic follows upstream's <c>CorInfoImpl</c> (tools/Common/JitInterface).
    /// </summary>
    /// <remarks>
    /// <para>Callbacks are static methods in the JitInterfaceCallbacks table that upstream's C++ wrapper
    /// (tools/aot/jitinterface) hands to RyuJIT; each receives (thisHandle, ppException, ...). A managed
    /// exception escaping a callback unwinds through RyuJIT's frames into <see cref="Compile(MethodDesc, bool, out bool)"/>,
    /// which fails the method with <see cref="JitFailure"/>. Slots without an implementation route to stubs
    /// in 1-boot/machine/boot/entry.S that panic with the callback's name.</para>
    /// <para>Compilations run concurrently, one per thread at most, never nested (Tech-Debt E15): what belongs to the
    /// compilation in progress is thread-static, as RyuJIT keeps its own per thread, and the engine's shared tables
    /// have their own locks. Handles given to the JIT index <see cref="s_handleChunks"/> and stay valid for the life of
    /// the engine.</para>
    /// <para>Unwind and EH info are registered with the kernel's frame iterator (<see cref="JitFrames"/>); GC info is kept
    /// with the frames but not decoded: the GC scans stacks conservatively.</para>
    /// <para>Code is compiled relocatable and every address handed to the JIT is noted with what it stands for, so each
    /// compilation's record can be cached and linked again in a later boot (<see cref="CodeCache"/>).</para>
    /// </remarks>
    internal static unsafe partial class JitHost
    {
        [RuntimeImport("osnet_jit_stubs"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void UnimplementedStubs();

        [RuntimeImport("JitCompileMethod"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern CorJitResult JitCompileMethod(IntPtr* exception, void* jit, void* thisHandle, void** callbacks,
            CORINFO_METHOD_INFO* methodInfo, uint flags, byte** entry, uint* codeSize);

        private const int StubStride = 16;
        private const int HandleBase = 0x420000;
        private const int HandleMultiplier = 8;

        private static readonly System.Threading.Lock s_callbacksLock = new System.Threading.Lock();
        private static void** s_callbacks;

        private static readonly Dictionary<object, IntPtr> s_objectToHandle = new Dictionary<object, IntPtr>();
        private static readonly System.Threading.Lock s_handleLock = new System.Threading.Lock();

        /// <summary>
        /// Handle index to object, in chunks that never move, so run-time helpers read it without a lock: an object is
        /// stored before <see cref="s_handleCount"/> covers it, and a larger chunk directory is published whole.
        /// </summary>
        private static object[][] s_handleChunks = new object[64][];
        private static int s_handleCount;
        /// <summary>Indexes of unloaded contexts' handles: only their code embedded them, and it is gone.</summary>
        private static readonly Stack<int> s_freeHandles = new Stack<int>();
        private const int HandleChunkShift = 12;
        private const int HandleChunkSize = 1 << HandleChunkShift;

        // The calling thread's compilation in progress.

        /// <summary>
        /// Keeps arrays whose addresses the JIT holds alive until the compilation ends; the GC does not move objects
        /// (a moving GC needs real pins here).
        /// </summary>
        [ThreadStatic] private static List<nint> t_pinned;

        [ThreadStatic] private static MethodDesc s_methodBeingCompiled;
        /// <summary>The load context of the method being compiled: it owns the code, unwind data and call cells made for it.</summary>
        [ThreadStatic] private static LoadContext t_owner;

        /// <summary>The method the JIT is compiling on this thread, or null.</summary>
        public static MethodDesc MethodBeingCompiled => s_methodBeingCompiled;

        /// <summary>The type universe of the method being compiled: every callback answers in it.</summary>
        private static AppTypeSystemContext Compiling => (AppTypeSystemContext)s_methodBeingCompiled.Context;

        // What the JIT reports about the method being compiled, registered with the frame iterator afterwards.
        [ThreadStatic] private static List<JitFrames.Region> t_unwindRegions;
        [ThreadStatic] private static CORINFO_EH_CLAUSE[] s_ehClauses;

        /// <summary>Native copies handed to the JIT for the compilation in progress (<see cref="Pin"/>), freed when it ends.</summary>
        private static List<nint> s_pinned => t_pinned ??= new List<nint>();
        private static List<JitFrames.Region> s_unwindRegions => t_unwindRegions ??= new List<JitFrames.Region>();

        private static long s_compiledMethods;
        private static long s_compiledBytes;

        public static ulong CompiledMethods => (ulong)System.Threading.Interlocked.Read(ref s_compiledMethods);
        public static ulong CompiledBytes => (ulong)System.Threading.Interlocked.Read(ref s_compiledBytes);

        /// <summary>Whether the compilation in progress asked for tier-0 code (quick to produce, not optimized).</summary>
        [ThreadStatic] private static bool s_tier0;
        /// <summary>Whether the compilation in progress is the MinOpts retry of a failed one.</summary>
        [ThreadStatic] private static bool s_minOpts;
        /// <summary>The JIT chose to optimize the method in progress although tier 0 was asked for (it has loops).</summary>
        [ThreadStatic] private static bool s_switchedToOptimized;

        /// <returns>The entry point of the generated code.</returns>
        public static void* Compile(MethodDesc method) => Compile(method, tier0: false, out _);

        /// <param name="tier0">Ask for tier-0 code; the JIT still optimizes methods with loops.</param>
        /// <param name="producedTier0">Whether the code is tier 0, so worth recompiling optimized once it is hot.</param>
        /// <returns>The entry point of the generated code.</returns>
        /// <remarks>
        /// When RyuJIT itself gives up (an implementation limit or internal assertion, often in an inlinee or an
        /// optimization), the method is compiled once more with MinOpts, which inlines nothing, as CoreCLR retries.
        /// </remarks>
        public static void* Compile(MethodDesc method, bool tier0, out bool producedTier0)
        {
            LoadContext owner = LoadContext.Of(method);
            owner.BeginUse();
            int active = System.Threading.Interlocked.Increment(ref s_activeCompilations);
            int peak;
            while (active > (peak = System.Threading.Volatile.Read(ref s_peakCompilations))
                   && System.Threading.Interlocked.CompareExchange(ref s_peakCompilations, active, peak) != peak)
            {
            }
            try
            {
                t_owner = owner;
                return CompileOne(method, tier0, out producedTier0);
            }
            finally
            {
                t_owner = null;
                System.Threading.Interlocked.Decrement(ref s_activeCompilations);
                owner.EndUse();
            }
        }

        private static int s_activeCompilations;
        private static int s_peakCompilations;

        /// <summary>The most compilations that have run at once.</summary>
        public static int PeakConcurrentCompilations => System.Threading.Volatile.Read(ref s_peakCompilations);

        private static void* CompileOne(MethodDesc method, bool tier0, out bool producedTier0)
        {
            {
                // The compilation state is per thread: a nested compile would corrupt it.
                if (s_methodBeingCompiled != null)
                    Panic.Halt("nested JIT compilation of " + method.ToString() + " inside " + s_methodBeingCompiled.ToString());
                EnsureCallbacks();
                if (TryCompile(method, tier0, minOpts: false, out byte* entry, out Exception error))
                {
                    producedTier0 = tier0 && !s_switchedToOptimized;
                    return entry;
                }
                if (error is null or InvalidProgramException)
                {
                    Log.WriteLine("jit: retrying with MinOpts: " + method.ToString());
                    if (TryCompile(method, tier0: false, minOpts: true, out entry, out error))
                    {
                        producedTier0 = false;
                        return entry;
                    }
                }
                var failure = new JitFailure(method, error);
                Log.WriteLine("jit: " + failure.Message);
                throw failure;
            }
        }

        /// <param name="error">Why the compilation failed: an exception from the type system or a callback (a JIT
        /// fatal error is an InvalidProgramException), or null when RyuJIT returned failure itself.</param>
        private static bool TryCompile(MethodDesc method, bool tier0, bool minOpts, out byte* entry, out Exception error)
        {
            MethodIL il = null;
            IntPtr exception = IntPtr.Zero;
            byte* code = null;
            entry = null;
            error = null;
            uint size = 0;
            CorJitResult result;
            t_record = null;
            Recorder.Reset();
            if (UseRunTimeState)
                Recorder.Uncacheable = RunTimeStateUncacheable;
            t_recording = true;
            try
            {
                il = GetMethodIL(method) ?? throw new NotSupportedException("no IL body: " + method.ToString());
                CORINFO_METHOD_INFO info;
                FillMethodInfo(method, il, &info);

                s_methodBeingCompiled = method;
                s_tier0 = tier0;
                s_minOpts = minOpts;
                s_switchedToOptimized = false;
                s_unwindRegions.Clear();
                s_codeChunks.Clear();
                s_ehClauses = null;
                t_gcInfo = null;
                result = JitCompileMethod(&exception, RyuJit.Compiler, null, s_callbacks, &info, 0, &code, &size);
            }
            catch (Exception e)
            {
                // Thrown by the type system resolving the method, or by a callback and unwound through the JIT's
                // C++ frames without their destructors. RyuJIT keeps per-compilation state in its arena (leaked
                // here); what it keeps globally (the thread's current compiler) is reset by the next compilation.
                s_methodBeingCompiled = null;
                t_recording = false;
                FreePinned();
                DiscardFailedCompilation();
                Recorder.Reset();
                error = e;
                return false;
            }
            s_methodBeingCompiled = null;
            t_recording = false;
            FreePinned();
            if (result != CorJitResult.CORJIT_OK || exception != IntPtr.Zero)
            {
                DiscardFailedCompilation();
                Recorder.Reset();
                return false;
            }
            JitFrames.Region[] regions = s_unwindRegions.ToArray();
            TypeDesc[] caught = CaughtTypes(il, s_ehClauses);
            int frameMethod = JitFrames.Register(il.OwningMethod, code, regions, s_ehClauses, caught, t_gcInfo, t_owner, out nint[] lsdas);
            t_record = Record(method, regions, caught);
            t_record.FrameMethod = frameMethod;
            t_record.Lsdas = lsdas;
            if (CodeDumpFilter != null && method.ToString().Contains(CodeDumpFilter, StringComparison.Ordinal))
                DumpCode(method, t_record, tier0 && !s_switchedToOptimized);
            // What the thread keeps between compilations must not keep an unloaded universe's entities.
            Recorder.Reset();
            s_ehClauses = null;
            entry = code;
            System.Threading.Interlocked.Increment(ref s_compiledMethods);
            System.Threading.Interlocked.Add(ref s_compiledBytes, size);
            return true;
        }

        /// <summary>
        /// <c>jit-code=TEXT</c> on the kernel command line: the code of every method whose name contains TEXT goes to the log
        /// in hex as it is compiled, for disassembly on a development machine.
        /// </summary>
        public static string CodeDumpFilter;

        private static void DumpCode(MethodDesc method, MethodRecord record, bool tier0)
        {
            Log.WriteLine("jit-code: " + method.ToString() + (tier0 ? " (tier 0)" : " (optimized)"));
            foreach (CodeChunk chunk in record.Chunks)
            {
                var line = new System.Text.StringBuilder();
                line.Append("jit-code: chunk at 0x").Append(((ulong)chunk.Start).ToString("x")).Append(", ").Append(chunk.Size).Append(" bytes:");
                for (uint i = 0; i < chunk.Size; i++)
                    line.Append(' ').Append(((byte*)chunk.Start)[i].ToString("x2"));
                Log.WriteLine(line.ToString());
            }
        }

        /// <summary>What the compilation in progress hands out and relocates (<see cref="CodeCache"/>).</summary>
        [ThreadStatic] private static CompileRecorder t_recorder;
        /// <summary>While a compilation runs on this thread: the JIT-EE handles it asks for are its dependencies.</summary>
        [ThreadStatic] private static bool t_recording;
        [ThreadStatic] private static MethodRecord t_record;

        private static CompileRecorder Recorder => t_recorder ??= new CompileRecorder();

        /// <summary>The record of this thread's last successful compilation (<see cref="MethodRecord.Uncacheable"/> if its code names something the cache cannot).</summary>
        public static MethodRecord TakeRecord()
        {
            MethodRecord record = t_record;
            t_record = null;
            return record;
        }

        private static MethodRecord Record(MethodDesc method, JitFrames.Region[] regions, TypeDesc[] caught)
        {
            CompileRecorder recorder = Recorder;
            if (recorder.Uncacheable != null && CodeCache.Trace)
                Log.WriteLine("jitcache: uncacheable " + method.ToString() + ": " + recorder.Uncacheable);
            var modules = new Internal.TypeSystem.Ecma.EcmaModule[recorder.Modules.Count];
            recorder.Modules.CopyTo(modules);
            return new MethodRecord
            {
                Method = method,
                Chunks = recorder.Chunks.ToArray(),
                Relocs = recorder.Relocs.ToArray(),
                Regions = regions,
                Clauses = s_ehClauses,
                CaughtTypes = caught,
                GcInfo = t_gcInfo,
                GcInfoSize = recorder.GcInfoSize,
                Modules = modules,
                Uncacheable = recorder.Uncacheable,
            };
        }

        /// <summary>Per clause, the type a typed catch names in <paramref name="il"/>; null for the other clauses.</summary>
        private static TypeDesc[] CaughtTypes(MethodIL il, CORINFO_EH_CLAUSE[] clauses)
        {
            if (clauses == null || clauses.Length == 0)
                return null;
            var caught = new TypeDesc[clauses.Length];
            for (int i = 0; i < clauses.Length; i++)
            {
                if ((clauses[i].Flags & (CORINFO_EH_CLAUSE_FLAGS.CORINFO_EH_CLAUSE_FAULT | CORINFO_EH_CLAUSE_FLAGS.CORINFO_EH_CLAUSE_FINALLY
                                         | CORINFO_EH_CLAUSE_FLAGS.CORINFO_EH_CLAUSE_FILTER)) == 0)
                    caught[i] = (TypeDesc)il.GetObject((int)clauses[i].ClassTokenOrOffset);
            }
            return caught;
        }

        /// <summary>Notes what an address handed to the JIT stands for, should the code embed it.</summary>
        private static void Note(void* address, SymbolKind kind, object payload, long number = 0) => Recorder.Note(address, kind, payload, number);

        /// <summary>
        /// ILC's own IL provider: metadata IL, instantiated for exact generic instantiations, with real IL for
        /// intrinsics whose CoreLib bodies are placeholders (Unsafe, Interlocked, RuntimeHelpers, comparers) and
        /// for delegate and array methods. Cached, so a method keeps one MethodIL (and one JIT scope handle).
        /// </summary>
        private static readonly ILProvider s_ilProvider = new NativeAotILProvider();
        private static readonly Dictionary<MethodDesc, MethodIL> s_methodIL = new Dictionary<MethodDesc, MethodIL>();
        private static readonly System.Threading.Lock s_methodILLock = new System.Threading.Lock();

        /// <remarks>
        /// Built outside the lock; when two threads build one method's IL, the first stored wins, so the method keeps one
        /// MethodIL (and one JIT scope handle).
        /// </remarks>
        private static MethodIL GetMethodIL(MethodDesc method)
        {
            lock (s_methodILLock)
            {
                if (s_methodIL.TryGetValue(method, out MethodIL cached))
                    return cached;
            }
            MethodIL il = NativeBinding.IsNative(method) || method.IsAbstract ? null
                : AppTypeLoader.TryGetRedirectedIL(method) ?? s_ilProvider.GetMethodIL(method);
            if (il != null)
                il = LoadContextRedirects.TryRedirect(method, il) ?? il;
            il = SchedulingRedirects.TryRedirect(method, il) ?? il;
            lock (s_methodILLock)
            {
                if (s_methodIL.TryGetValue(method, out MethodIL first))
                    return first;
                s_methodIL.Add(method, il);
            }
            LoadContext.Of(method).Record(method);
            return il;
        }

        private static volatile bool s_callbacksReady;

        private static void EnsureCallbacks()
        {
            if (s_callbacksReady)
                return;
            lock (s_callbacksLock)
            {
                if (!s_callbacksReady)
                {
                    BuildCallbacks();
                    s_callbacksReady = true;
                }
            }
        }

        private static void BuildCallbacks()
        {
            int count = (int)JitCallback.Count;
            s_callbacks = (void**)NativeHeap.AllocateZeroed((ulong)(count * sizeof(void*)));
            byte* stubs = (byte*)(delegate*<void>)&UnimplementedStubs;
            for (int i = 0; i < count; i++)
                s_callbacks[i] = stubs + i * StubStride;
            RegisterMethodCallbacks();
            RegisterTypeCallbacks();
            RegisterCallCallbacks();
            RegisterCodeCallbacks();
            RegisterObjectCallbacks();
            RegisterCastingCallbacks();
            RegisterDelegateCallbacks();
            RegisterAsyncCallbacks();
        }

        private static void Set(JitCallback slot, void* implementation) => s_callbacks[(int)slot] = implementation;

        [RuntimeExport("osnet_jit_unimplemented")]
        private static void Unimplemented(int slot)
        {
            Log.Write("jit: JIT-EE callback not implemented: ");
            Log.WriteLine(JitCallbackNames.Of(slot));
            if (s_methodBeingCompiled != null)
            {
                Log.Write("jit: while compiling ");
                Log.WriteLine(s_methodBeingCompiled.ToString());
            }
            Panic.Halt("unimplemented JIT-EE callback");
        }

        // ---- handles ----

        /// <summary>The JIT-EE handle of a type-system entity (cached code embeds method and field handles).</summary>
        public static nint HandleOf(object obj) => ObjectToHandle(obj);

        private static IntPtr ObjectToHandle(object obj)
        {
            if (t_recording)
                Recorder.Depend(obj);
            lock (s_handleLock)
            {
                if (s_objectToHandle.TryGetValue(obj, out IntPtr handle))
                    return handle;
                if (s_freeHandles.TryPop(out int reused))
                {
                    System.Threading.Volatile.Write(ref s_handleChunks[reused >> HandleChunkShift][reused & (HandleChunkSize - 1)], obj);
                    return Recorded(obj, reused);
                }
                int index = s_handleCount;
                object[][] chunks = s_handleChunks;
                if ((index >> HandleChunkShift) == chunks.Length)
                {
                    var larger = new object[chunks.Length * 2][];
                    Array.Copy(chunks, larger, chunks.Length);
                    System.Threading.Volatile.Write(ref s_handleChunks, larger);
                    chunks = larger;
                }
                ref object[] chunk = ref chunks[index >> HandleChunkShift];
                chunk ??= new object[HandleChunkSize];
                chunk[index & (HandleChunkSize - 1)] = obj;
                System.Threading.Volatile.Write(ref s_handleCount, index + 1);
                return Recorded(obj, index);
            }
        }

        /// <summary>Maps <paramref name="obj"/> to handle <paramref name="index"/>, owned by the context of what it describes.</summary>
        private static IntPtr Recorded(object obj, int index)
        {
            IntPtr handle = (IntPtr)(HandleMultiplier * index + HandleBase);
            s_objectToHandle.Add(obj, handle);
            LoadContext owner = obj switch
            {
                TypeDesc type => LoadContext.Of(type),
                MethodDesc method => LoadContext.Of(method),
                FieldDesc field => LoadContext.Of(field.OwningType),
                MethodIL il => LoadContext.Of(il.OwningMethod),
                MethodSignature signature => LoadContext.Of(signature),
                LocalVariableDefinition[] locals => LoadContext.Of(locals),
                ModuleDesc module => LoadContext.OfModule(module),
                _ => null,
            };
            if (owner != null && owner.IsCollectible)
                owner.RecordHandle(index);
            return handle;
        }

        /// <summary>
        /// Forgets what the engine recorded for an unloaded context: the JIT-EE handles of its types, methods and fields
        /// (their indexes are reused: only its code embedded them), the IL of its methods, and the virtual targets resolved
        /// for its types.
        /// </summary>
        public static void Forget(LoadContext context, int[] handles, MethodDesc[] methods)
        {
            var dead = new HashSet<nint>();
            lock (s_handleLock)
            {
                object[][] chunks = s_handleChunks;
                foreach (int index in handles)
                {
                    ref object slot = ref chunks[index >> HandleChunkShift][index & (HandleChunkSize - 1)];
                    if (slot != null)
                        s_objectToHandle.Remove(slot);
                    slot = null;
                    dead.Add((nint)(HandleMultiplier * index + HandleBase));
                    s_freeHandles.Push(index);
                }
            }
            lock (s_methodILLock)
            {
                foreach (MethodDesc method in methods)
                    s_methodIL.Remove(method);
            }
            lock (s_dispatchLock)
            {
                var stale = new List<(nint, nint)>();
                foreach ((nint Method, nint MethodTable) key in s_dispatchTargets.Keys)
                {
                    if (dead.Contains(key.Method) || context.OwnsTypeMemory(key.MethodTable))
                        stale.Add(key);
                }
                foreach ((nint, nint) key in stale)
                    s_dispatchTargets.Remove(key);
            }
        }

        /// <summary>
        /// Forgets whatever is left of an unloaded isolated universe: the JIT-EE handles of its entities and the IL of its
        /// methods, compiled or only read (inlinees), whichever context recorded them.
        /// </summary>
        public static void ForgetUniverse(AppTypeSystemContext universe)
        {
            lock (s_handleLock)
            {
                object[][] chunks = s_handleChunks;
                for (int index = 0; index < s_handleCount; index++)
                {
                    ref object slot = ref chunks[index >> HandleChunkShift][index & (HandleChunkSize - 1)];
                    if (slot != null && ContextOf(slot) == universe)
                    {
                        s_objectToHandle.Remove(slot);
                        slot = null;
                        s_freeHandles.Push(index);
                    }
                }
            }
            lock (s_methodILLock)
            {
                var stale = new List<MethodDesc>();
                foreach (MethodDesc method in s_methodIL.Keys)
                {
                    if (method.Context == universe)
                        stale.Add(method);
                }
                foreach (MethodDesc method in stale)
                    s_methodIL.Remove(method);
            }
        }

        /// <summary>The type universe a JIT-EE handle's object belongs to; null if it has none.</summary>
        private static TypeSystemContext ContextOf(object obj) => obj switch
        {
            TypeSystemEntity entity => entity.Context,
            MethodIL il => il.OwningMethod.Context,
            LocalVariableDefinition[] { Length: > 0 } locals => locals[0].Type.Context,
            _ => null,
        };

        private static object HandleToObject(void* handle)
        {
            nint index = ((nint)handle - HandleBase) / HandleMultiplier;
            if ((nint)handle < HandleBase || index >= System.Threading.Volatile.Read(ref s_handleCount) || ((nint)handle - HandleBase) % HandleMultiplier != 0)
                throw new ArgumentException("not a JIT-EE handle: 0x" + ((ulong)(nint)handle).ToString("x"));
            return System.Threading.Volatile.Read(ref s_handleChunks)[index >> HandleChunkShift][index & (HandleChunkSize - 1)];
        }

        private static MethodDesc HandleToObject(CORINFO_METHOD_STRUCT_* method) => (MethodDesc)HandleToObject((void*)method);
        private static CORINFO_METHOD_STRUCT_* ObjectToHandle(MethodDesc method) => (CORINFO_METHOD_STRUCT_*)ObjectToHandle((object)method);
        private static TypeDesc HandleToObject(CORINFO_CLASS_STRUCT_* type) => (TypeDesc)HandleToObject((void*)type);
        private static CORINFO_CLASS_STRUCT_* ObjectToHandle(TypeDesc type) => (CORINFO_CLASS_STRUCT_*)ObjectToHandle((object)type);
        private static FieldDesc HandleToObject(CORINFO_FIELD_STRUCT_* field) => (FieldDesc)HandleToObject((void*)field);
        private static CORINFO_FIELD_STRUCT_* ObjectToHandle(FieldDesc field) => (CORINFO_FIELD_STRUCT_*)ObjectToHandle((object)field);
        private static MethodIL HandleToObject(CORINFO_MODULE_STRUCT_* scope) => (MethodIL)HandleToObject((void*)scope);
        private static CORINFO_MODULE_STRUCT_* ObjectToHandle(MethodIL il) => (CORINFO_MODULE_STRUCT_*)ObjectToHandle((object)il);

        private static CORINFO_CONTEXT_STRUCT* ContextFromMethod(MethodDesc method)
            => (CORINFO_CONTEXT_STRUCT*)((nuint)ObjectToHandle(method) | (nuint)CorInfoContextFlags.CORINFO_CONTEXTFLAGS_METHOD);

        private static CORINFO_CONTEXT_STRUCT* ContextFromType(TypeDesc type)
            => (CORINFO_CONTEXT_STRUCT*)((nuint)ObjectToHandle(type) | (nuint)CorInfoContextFlags.CORINFO_CONTEXTFLAGS_CLASS);

        /// <summary>METHOD_BEING_COMPILED_CONTEXT (corinfo.h): the JIT's shorthand for the root method's own context.</summary>
        private static readonly CORINFO_CONTEXT_STRUCT* MethodBeingCompiledContext = (CORINFO_CONTEXT_STRUCT*)1;

        private static TypeSystemEntity EntityFromContext(CORINFO_CONTEXT_STRUCT* context)
            => context == MethodBeingCompiledContext
                ? s_methodBeingCompiled
                : (TypeSystemEntity)HandleToObject((void*)((nuint)context & ~(nuint)CorInfoContextFlags.CORINFO_CONTEXTFLAGS_MASK));

        /// <summary>
        /// A native copy of <paramref name="array"/>, valid until the compilation ends: the JIT keeps such pointers in its
        /// own memory, where the GC neither sees nor updates them, and objects move.
        /// </summary>
        private static T* Pin<T>(T[] array) where T : unmanaged
        {
            if (array.Length == 0)
                return null;
            ulong bytes = (ulong)array.Length * (ulong)sizeof(T);
            var copy = (T*)NativeHeap.Allocate(bytes);
            array.AsSpan().CopyTo(new Span<T>(copy, array.Length));
            s_pinned.Add((nint)copy);
            return copy;
        }

        private static void FreePinned()
        {
            foreach (nint block in s_pinned)
                NativeHeap.Free((void*)block);
            s_pinned.Clear();
        }

        /// <summary>A NUL-terminated UTF-8 copy of <paramref name="text"/>, kept alive until the compilation ends.</summary>
        private static byte* PinUtf8(string text)
        {
            byte[] bytes = new byte[Encoding.UTF8.GetByteCount(text) + 1];
            Encoding.UTF8.GetBytes(text, 0, text.Length, bytes, 0);
            return Pin(bytes);
        }
    }
}
