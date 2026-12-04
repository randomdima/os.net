using System.Collections.Generic;
using System.Runtime;
using System.Runtime.CompilerServices;
using ILCompiler;
using Internal.TypeSystem;
using OsNet.Kernel.Execution.Caching;
using OsNet.Kernel.Runtime.Jit;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// Lazy compilation. Every app method has a precode: its stable entry point, which direct calls (<c>call rel32</c>),
    /// vtables, delegates and function pointers all reach. It jumps through the method's cell, which starts at the
    /// precode's tail, entering the JIT; once the method is compiled the cell holds its code. Once that code is final
    /// (optimized, or tier 0 that tier-up gave up on: never replaced), the precode's jump is rebound to it directly
    /// (<see cref="BindPrecode"/>).
    /// </summary>
    /// <remarks>
    /// Precode (code heap, 48 bytes; the cell is data in the RX mapping, written through the RW alias):
    /// <code>
    ///   +0   jmp [rip+2]            ; through the cell; once final: jmp rel32 to the code
    ///   +8   cell                   ; initially +16, later the compiled code (or the counting stub)
    ///   +16  mov r10, index
    ///   +26  jmp [rip+0]
    ///   +32  .quad osnet_jit_prestub
    /// </code>
    /// <c>osnet_jit_prestub</c> (1-boot/machine/boot/entry.S) preserves the argument registers around <see cref="Prepare"/>.
    /// <para>Tiered compilation: a method is first compiled at tier 0 (quick to produce; the JIT still optimizes
    /// methods with loops, as there is no on-stack replacement). Its cell then points at a call-counting stub;
    /// the call that uses up the count queues it, and a background thread compiles it optimized and points the
    /// cell at that code. Counting stub (code heap, 64 bytes; the counter is in writable memory):</para>
    /// <code>
    ///   +0   mov rax, counter
    ///   +10  lock dec dword [rax]
    ///   +13  jz +21
    ///   +15  jmp [rip+19]           ; tier-0 code, at +40
    ///   +21  mov r10, index
    ///   +31  jmp [rip+11]           ; osnet_jit_promote_stub, at +48
    /// </code>
    /// </remarks>
    internal static unsafe class MethodEntryPoints
    {
        [RuntimeImport("osnet_jit_prestub"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void Prestub();

        [RuntimeImport("osnet_jit_promote_stub"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void PromoteStub();

        /// <summary>Calls at tier 0 before a method is recompiled optimized (CoreCLR's default).</summary>
        private const int CallCountThreshold = 30;
        public const int CountingStubBytes = 64;

        /// <summary>Off with the <c>notiering</c> kernel command-line flag: every method is compiled optimized at once.</summary>
        public static bool TieringEnabled = true;

        private const int PrecodeBytes = 48;
        private const int CellOffset = 8;
        private const int TailOffset = 16;
        private const int UnboxingStubBytes = 16;

        private sealed class Entry
        {
            public int Index;
            public MethodDesc Method;
            public LoadContext Owner;
            public byte* Precode;
            public void* Code;
            public void* UnboxingStub;
            /// <summary>The tier-0 code's record, call-counting stub and counter, retired once optimized code replaces them.</summary>
            public MethodRecord Tier0;
            public byte* CountingStub;
            public int* Counter;
        }

        private static readonly Dictionary<MethodDesc, Entry> s_entries = new Dictionary<MethodDesc, Entry>();
        private static readonly List<Entry> s_byIndex = new List<Entry>();
        /// <summary>Indexes of collected contexts' methods: nothing reaches them any more (their precodes went with their code).</summary>
        private static readonly Stack<int> s_freeIndexes = new Stack<int>();
        private static readonly System.Threading.Lock s_lock = new System.Threading.Lock();

        /// <summary>The stable entry point of <paramref name="method"/>: its precode, or the native code it is bound to.</summary>
        public static void* EntryPoint(MethodDesc method)
            => NativeBinding.IsNative(method) ? NativeBinding.Target(method) : GetEntry(method).Precode;

        /// <summary>
        /// Entry point for calls through a boxed value type's vtable: moves <c>this</c> past the MethodTable
        /// pointer to the value, then continues in <paramref name="method"/>'s precode.
        /// </summary>
        public static void* UnboxingStub(MethodDesc method)
        {
            Entry entry = GetEntry(method);
            lock (s_lock)
            {
                if (entry.UnboxingStub == null)
                {
                    byte* writable = entry.Owner.AllocateCode(UnboxingStubBytes, 16, out byte* stub);
                    writable[0] = 0x48; writable[1] = 0x83; writable[2] = 0xC7; writable[3] = 0x08;    // add rdi, 8
                    writable[4] = 0xE9;                                                                 // jmp rel32 -> precode
                    *(int*)(writable + 5) = (int)(entry.Precode - (stub + UnboxingStubJumpEnd));
                    entry.UnboxingStub = stub;
                }
                return entry.UnboxingStub;
            }
        }

        private const int UnboxingStubJumpEnd = 9;

        /// <summary>
        /// The method whose stable entry point (precode or unboxing stub) is <paramref name="address"/>, or null: what
        /// <c>ldftn</c> gave a delegate, mapped back for <c>Delegate.Method</c>.
        /// </summary>
        public static MethodDesc MethodAtEntryPoint(void* address)
        {
            var code = (byte*)address;
            if (!CodeHeap.Contains(code) || !CodeHeap.Contains(code + PrecodeBytes - 1))
                return null;
            if (code[0] == 0x48 && code[1] == 0x83 && code[2] == 0xC7 && code[3] == 0x08 && code[4] == 0xE9)
                code = code + UnboxingStubJumpEnd + *(int*)(code + 5);
            if (!CodeHeap.Contains(code) || !CodeHeap.Contains(code + PrecodeBytes - 1) || code[16] != 0x49 || code[17] != 0xBA)
                return null;
            ulong index = *(ulong*)(code + 18);
            lock (s_lock)
            {
                if (index >= (ulong)s_byIndex.Count || s_byIndex[(int)index]?.Precode != code)
                    return null;
                return s_byIndex[(int)index].Method;
            }
        }

        /// <summary>
        /// A callable entry point of <paramref name="method"/>, compiled now if needed: its precode, which follows the
        /// method from tier 0 to optimized code (callers may keep it; tier-0 code is freed once replaced).
        /// </summary>
        public static void* Code(MethodDesc method)
        {
            if (NativeBinding.IsNative(method))
                return NativeBinding.Target(method);
            Entry entry = GetEntry(method);
            EnsureCompiled(entry);
            return entry.Precode;
        }

        /// <summary>The compiled body <paramref name="method"/>'s precode leads to, compiled if need be (tests).</summary>
        public static void* CompiledBody(MethodDesc method)
        {
            Entry entry = GetEntry(method);
            EnsureCompiled(entry);
            return entry.Code;
        }

        private static Entry GetEntry(MethodDesc method)
        {
            lock (s_lock)
            {
                if (s_entries.TryGetValue(method, out Entry entry))
                    return entry;
            }
            LoadContext owner = LoadContext.Of(method);
            owner.BeginUse();
            try
            {
                lock (s_lock)
                {
                    if (s_entries.TryGetValue(method, out Entry entry))
                        return entry;
                    int index = s_freeIndexes.TryPop(out int reused) ? reused : s_byIndex.Count;
                    entry = new Entry { Index = index, Method = method, Owner = owner, Precode = CreatePrecode(owner, index) };
                    s_entries.Add(method, entry);
                    if (index == s_byIndex.Count)
                        s_byIndex.Add(entry);
                    else
                        s_byIndex[index] = entry;
                    owner.Record(method);
                    return entry;
                }
            }
            finally
            {
                owner.EndUse();
            }
        }

        /// <summary>Forgets a collected context's methods: their precodes and stubs went with its code, their indexes are reused.</summary>
        public static void Forget(MethodDesc[] methods)
        {
            lock (s_lock)
            {
                foreach (MethodDesc method in methods)
                    Remove(method);
            }
        }

        private static void Remove(MethodDesc method)
        {
            if (s_entries.Remove(method, out Entry entry))
            {
                s_byIndex[entry.Index] = null;
                s_freeIndexes.Push(entry.Index);
            }
        }

        /// <summary>Forgets the entry points of an unloaded isolated universe's methods that its context did not record.</summary>
        public static void ForgetUniverse(AppTypeSystemContext universe)
        {
            lock (s_lock)
            {
                var stale = new List<MethodDesc>();
                foreach (KeyValuePair<MethodDesc, Entry> entry in s_entries)
                {
                    if (entry.Key.Context == universe)
                        stale.Add(entry.Key);
                }
                foreach (MethodDesc method in stale)
                    Remove(method);
            }
        }

        private static byte* CreatePrecode(LoadContext owner, int index)
        {
            byte* writable = owner.AllocateCode(PrecodeBytes, 16, out byte* precode);
            writable[0] = 0xFF; writable[1] = 0x25;                         // jmp [rip+2]
            *(uint*)(writable + 2) = CellOffset - 6;
            writable[6] = 0xCC; writable[7] = 0xCC;
            *(ulong*)(writable + CellOffset) = (ulong)(precode + TailOffset);
            writable[16] = 0x49; writable[17] = 0xBA;                       // mov r10, imm64
            *(ulong*)(writable + 18) = (ulong)index;
            writable[26] = 0xFF; writable[27] = 0x25;                       // jmp [rip+0]
            *(uint*)(writable + 28) = 0;
            *(ulong*)(writable + 32) = (ulong)(delegate*<void>)&Prestub;
            return precode;
        }

        /// <remarks>
        /// The entry's own lock makes threads first calling the same method wait for one compilation. A pool worker
        /// waiting here is not reported blocked (<see cref="Threading.ThreadControlBlock.EngineDepth"/>): more workers
        /// would only wait for the same compilations.
        /// </remarks>
        private static void* EnsureCompiled(Entry entry)
        {
            if (entry.Code != null)
                return entry.Code;
            Threading.ThreadControlBlock* self = Threading.Scheduler.Current;
            self->EngineDepth++;
            Runtime.EngineAllocations allocations = Runtime.EngineAllocations.Enter();
            try
            {
                return CompileOnce(entry);
            }
            finally
            {
                allocations.Exit();
                self->EngineDepth--;
            }
        }

        private static void* CompileOnce(Entry entry)
        {
            lock (entry)
            {
                if (entry.Code == null)
                {
                    // A runtime-async method has one code version: a continuation holds its code's resume data and is
                    // resumed through the precode, so tier-1 code would get a tier-0 continuation, and freeing the tier-0
                    // code (RetiredCode) would free the data a pending continuation still reads.
                    bool tier0 = TieringEnabled && !entry.Method.IsAggressiveOptimization && !entry.Method.IsAsyncCall();
                    MethodRecord record;
                    void* code;
                    bool producedTier0;
                    if (CodeCache.TryLink(entry.Method, entry.Owner, out code, out bool optimized))
                    {
                        record = null;
                        producedTier0 = tier0 && !optimized;
                    }
                    else
                    {
                        code = JitHost.Compile(entry.Method, tier0, out producedTier0);
                        record = JitHost.TakeRecord();
                        System.Threading.Interlocked.Increment(ref CodeCache.Compiled);
                        record.Optimized = !producedTier0;
                        CodeCache.Keep(record, entry.Owner);
                    }
                    lock (s_lock)
                    {
                        entry.Code = code;
                        if (producedTier0)
                        {
                            entry.Tier0 = record ?? CodeCache.RecordOf(entry.Method, entry.Owner);
                            SetCell(entry, CreateCountingStub(entry));
                            Tier0Methods++;
                        }
                        else
                        {
                            SetFinalCode(entry, code);
                        }
                    }
                }
                return entry.Code;
            }
        }

        /// <summary>Under <see cref="s_lock"/>: whether <paramref name="entry"/> is not forgotten, so its precode is still its own.</summary>
        private static bool IsCurrent(Entry entry) => s_entries.TryGetValue(entry.Method, out Entry current) && current == entry;

        private static void SetCell(Entry entry, void* target) => *(void**)CodeHeap.WritableAlias(entry.Precode + CellOffset) = target;

        /// <summary>Under <see cref="s_lock"/>: <paramref name="code"/> is the method's code for the rest of its context's life.</summary>
        private static void SetFinalCode(Entry entry, void* code)
        {
            SetCell(entry, code);
            if (BindingEnabled && BindPrecode(entry.Precode, code))
                BoundMethods++;
        }

        /// <summary>Off with the <c>jit.nobind</c> kernel command-line flag: precodes keep jumping through their cells.</summary>
        public static bool BindingEnabled = true;

        /// <summary>Methods whose precodes were rebound to their final code.</summary>
        public static int BoundMethods { get; private set; }

        /// <summary>
        /// Rewrites the precode's first instruction, <c>jmp [rip+2]</c> through the cell, as <c>jmp rel32</c> straight to
        /// <paramref name="code"/>, so a call through a vtable, a delegate or a function pointer takes one indirect branch,
        /// and a direct call none.
        /// </summary>
        /// <remarks>
        /// Other CPUs may be executing the precode meanwhile. Both instructions start at +0 and end before +8, and one
        /// aligned 8-byte store replaces the first with the second, so an instruction fetch sees one or the other whole;
        /// both reach the same code (the cell already holds it). A CPU that fetched the old one keeps using it until it
        /// next refetches, which is equally correct. This is the protocol CoreCLR's x64 precodes and HotSpot's call sites
        /// rely on (an atomic store of a whole instruction within one aligned word, no serialization). A precode is
        /// rebound once and never back: final code is freed only with the precode's own context.
        /// </remarks>
        private static bool BindPrecode(byte* precode, void* code)
        {
            long delta = (long)code - (long)(precode + PrecodeJumpEnd);
            if (delta != (int)delta)
                return false;                   // out of rel32 reach (not with one near-kernel code heap): stays indirect
            ulong jump = 0xE9UL | (ulong)(uint)(int)delta << 8 | 0xCCCCCCUL << 40;
            System.Threading.Volatile.Write(ref *(ulong*)CodeHeap.WritableAlias(precode), jump);
            return true;
        }

        /// <summary>Whether <paramref name="method"/>'s precode jumps straight to its code (<see cref="BindPrecode"/>).</summary>
        public static bool IsBound(MethodDesc method)
        {
            Entry entry = GetEntry(method);
            lock (s_lock)
                return entry.Code != null && entry.Precode[0] == 0xE9 && entry.Precode + PrecodeJumpEnd + *(int*)(entry.Precode + 1) == entry.Code;
        }

        private const int PrecodeJumpEnd = 5;

        /// <summary>Methods compiled at tier 0, and those since recompiled optimized.</summary>
        public static int Tier0Methods { get; private set; }
        public static int TieredUpMethods { get; private set; }

        /// <summary>Whether calls to <paramref name="method"/> reach optimized code (tier 1, or optimized from the start).</summary>
        public static bool IsOptimized(MethodDesc method)
        {
            Entry entry = GetEntry(method);
            lock (s_lock)
                return entry.Code != null && *(void**)(entry.Precode + CellOffset) == entry.Code;
        }

        private static void* CreateCountingStub(Entry entry)
        {
            var counter = (int*)entry.Owner.AllocateNative(sizeof(int));
            *counter = CallCountThreshold;
            byte* writable = entry.Owner.AllocateCode(CountingStubBytes, 16, out byte* stub);
            entry.Counter = counter;
            entry.CountingStub = stub;
            writable[0] = 0x48; writable[1] = 0xB8;                         // mov rax, imm64
            *(ulong*)(writable + 2) = (ulong)counter;
            writable[10] = 0xF0; writable[11] = 0xFF; writable[12] = 0x08;  // lock dec dword [rax]
            writable[13] = 0x74; writable[14] = 0x06;                       // jz +6
            writable[15] = 0xFF; writable[16] = 0x25;                       // jmp [rip+19]
            *(int*)(writable + 17) = 19;
            writable[21] = 0x49; writable[22] = 0xBA;                       // mov r10, imm64
            *(ulong*)(writable + 23) = (ulong)entry.Index;
            writable[31] = 0xFF; writable[32] = 0x25;                       // jmp [rip+11]
            *(int*)(writable + 33) = 11;
            *(ulong*)(writable + 40) = (ulong)entry.Code;
            *(ulong*)(writable + 48) = (ulong)(delegate*<void>)&PromoteStub;
            return stub;
        }

        /// <remarks>Sized up front: its growth happens on whichever app thread queues a method, and counted against that
        /// thread an allocation-free measurement's window (vkcompute bench's first loop did, once more methods existed).</remarks>
        private static readonly Queue<Entry> s_tierUpQueue = new Queue<Entry>(1024);
        private static readonly Threading.KernelEvent s_tierUpRequested = new Threading.KernelEvent(autoReset: true);
        private static bool s_tierUpWorkerStarted;

        /// <summary>Called by <c>osnet_jit_promote_stub</c> when a tier-0 method's count runs out; returns its tier-0 code.</summary>
        [RuntimeExport("osnet_jit_promote")]
        private static void* Promote(nint index)
        {
            Entry entry;
            lock (s_lock)
            {
                entry = s_byIndex[(int)index];
                s_tierUpQueue.Enqueue(entry);
                if (!s_tierUpWorkerStarted)
                {
                    s_tierUpWorkerStarted = true;
                    Threading.Scheduler.Create(&TierUpWorker, null, joinable: false);
                }
            }
            s_tierUpRequested.Set();
            return entry.Code;
        }

        /// <summary>Recompiles queued methods optimized, on its own thread (another CPU, if one is idle).</summary>
        private static void TierUpWorker(void* argument)
        {
            while (true)
            {
                s_tierUpRequested.Wait();
                while (TierUpNext())
                {
                }
            }
        }

        /// <summary>
        /// Recompiles the next queued method optimized; false when the queue is empty. Out of line: the code addresses it
        /// handles must not stay in the worker's frame while it waits, where the conservative stack scan would find them and
        /// keep an app's context (Tech-Debt C31).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TierUpNext()
        {
            Entry entry;
            lock (s_lock)
            {
                if (!s_tierUpQueue.TryDequeue(out entry))
                    return false;
            }
            if (entry.Owner.State != LoadContextState.Live)
            {
                // A stopped app's: not worth optimizing. Once forgotten, its precode may be freed and reused.
                lock (s_lock)
                {
                    if (IsCurrent(entry))
                        SetFinalCode(entry, entry.Code);
                }
                return true;
            }
            void* code;
            MethodRecord record;
            try
            {
                code = JitHost.Compile(entry.Method);
                record = JitHost.TakeRecord();
            }
            catch (System.Exception e) when (e is JitFailure or System.InvalidOperationException)
            {
                lock (s_lock)
                {
                    if (IsCurrent(entry))
                        SetFinalCode(entry, entry.Code);    // stays at tier 0, without counting calls again (Tech-Debt E9)
                }
                return true;
            }
            MethodRecord tier0;
            byte* countingStub;
            int* counter;
            lock (s_lock)
            {
                if (!IsCurrent(entry))
                    return true;
                entry.Code = code;
                SetFinalCode(entry, code);
                TieredUpMethods++;
                tier0 = entry.Tier0;
                countingStub = entry.CountingStub;
                counter = entry.Counter;
                entry.Tier0 = null;
                entry.CountingStub = null;
                entry.Counter = null;
            }
            record.Optimized = true;
            CodeCache.Keep(record, entry.Owner);
            // An app's tier-0 code goes with its context; the shared context's is freed once no stack holds it.
            if (!entry.Owner.IsCollectible && tier0 != null)
                RetiredCode.Retire(tier0, countingStub, counter);
            return true;
        }

        /// <summary>Called by <c>osnet_jit_prestub</c> with the precode's index; returns the code to continue in.</summary>
        [RuntimeExport("osnet_jit_prepare")]
        private static void* Prepare(nint index)
        {
            Entry entry;
            lock (s_lock)
                entry = s_byIndex[(int)index];
            JitFailure failure;
            try
            {
                return EnsureCompiled(entry);
            }
            catch (JitFailure e)
            {
                failure = e;
            }
            // Thrown from here, outside the kernel's own dispatch, it unwinds through the prestub into the caller:
            // the app sees the failure as its own exception type, which it can catch.
            AppClassLibrary.Throw(Universes.Of(entry.Method), failure.AppExceptionNamespace, failure.AppExceptionName, failure.Message);
            return null;
        }
    }
}
