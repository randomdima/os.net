using System;
using System.Collections.Generic;
using System.Threading;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Runtime;
using OsNet.Kernel.Threading;
using MethodTable = OsNet.Kernel.Runtime.MethodTable;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// Static fields and class constructors of app types. Each type's statics are allocated on first reference,
    /// laid out by ILC's static field layout: non-GC statics in unmanaged memory, GC statics inside a pinned
    /// holder object whose MethodTable describes them to the GC.
    /// </summary>
    /// <remarks>
    /// <para>Generic code is never shared, so each exact instantiation simply has its own statics.</para>
    /// <para>Statics belong to their type's load context (<see cref="LoadContext.Of(TypeDesc)"/>). A shared type's GC
    /// statics are rooted by a handle; an app type's by its context while it lives (<see cref="ContextCollector"/>), so
    /// they go when it is unloaded, its thread statics on every thread with them.</para>
    /// <para>A type with a class constructor has NativeAOT's <c>StaticClassConstructionContext</c> just before its
    /// non-GC statics: the constructor's entry point while it has not completed, then 0. Compiled code tests it inline
    /// (getIsClassInitedFlagAddress) and calls the static-base helpers only while it is set. The helpers run the
    /// constructor through the app CoreLib's <c>ClassConstructorRunner</c>, as NativeAOT does: one thread runs it while
    /// others wait, a thread re-entering it or closing a cycle proceeds (ECMA-335 II.10.5.3.3), and a failure becomes a
    /// TypeInitializationException that every later use rethrows. CoreLib's own types, which that runner relies on,
    /// are initialized by the engine (<see cref="RunInKernel"/>).</para>
    /// </remarks>
    internal static unsafe class Statics
    {
        private enum InitState
        {
            NotStarted,
            Running,
            Done,
            /// <summary>The constructor threw: every later use throws TypeInitializationException.</summary>
            Failed,
        }

        private sealed unsafe class TypeStatics
        {
            public MetadataType Type;
            public byte* NonGCBase;
            public byte* GCBase;
            /// <summary>The strong handle slot that roots, and holds, <see cref="GCBase"/>.</summary>
            public void** GCSlot;
            /// <summary>The construction context (before <see cref="NonGCBase"/>); null without a class constructor.</summary>
            public nint* Context;
            /// <summary>Index into each thread's <see cref="ThreadStaticsBlock"/>; -1 without thread statics.</summary>
            public int ThreadStaticIndex = -1;
            // Engine-run constructors only (RunInKernel):
            public InitState State;
            public ulong RunningThread;

            public bool Initialized => Context == null || Volatile.Read(ref *Context) == 0;
        }

        private static readonly Dictionary<TypeDesc, TypeStatics> s_types = new Dictionary<TypeDesc, TypeStatics>();
        private static readonly AddressMap<TypeStatics> s_byMethodTable = new AddressMap<TypeStatics>();
        private static readonly Lock s_lock = new Lock();
        private static int s_threadStaticTypes;
        /// <summary>The load context id of each thread-static index's type; read by the collector without a lock.</summary>
        private static NativeList s_threadStaticOwners;
        /// <summary>Indexes of unloaded contexts' types, cleared on every thread: each thread's block stays as large as the indexes in use.</summary>
        private static readonly Stack<int> s_freeThreadStaticIndexes = new Stack<int>();

        /// <summary>
        /// Called once <paramref name="universe"/>'s CoreLib library initializer ran: its class constructors go through
        /// that CoreLib's runner from now on.
        /// </summary>
        public static void UseClassConstructorRunner(AppTypeSystemContext universe)
            => universe.ClassConstructorRunner = (delegate*<nint*, void>)MethodEntryPoints.Code(
                universe.CoreLibMethod("System.Runtime.CompilerServices", "ClassConstructorRunner", "EnsureClassConstructorRun"));

        /// <summary>The address of a static field's storage; allocates the type's statics, does not initialize them.</summary>
        public static byte* FieldAddress(FieldDesc field)
        {
            if (field.HasRva)
                return RvaData(field);
            TypeStatics statics = Get((MetadataType)field.OwningType);
            return (field.HasGCStaticBase ? statics.GCBase : statics.NonGCBase) + field.Offset.AsInt;
        }

        /// <summary>
        /// The construction context compiled code tests inline (0 once initialized), and the statics base it then uses
        /// directly; false for a type without a class constructor or without that kind of statics.
        /// </summary>
        public static bool TryGetInlineInitialization(TypeDesc type, bool gcStatics, out void* context, out void* staticBase)
        {
            context = null;
            staticBase = null;
            if (!type.HasStaticConstructor || type is not MetadataType metadataType)
                return false;
            TypeStatics statics = Get(metadataType);
            context = statics.Context;
            staticBase = gcStatics ? statics.GCBase : statics.NonGCBase;
            return staticBase != null;
        }

        /// <summary>
        /// For reflection (NativeAOT's field accessors): the construction context of <paramref name="type"/>, or null
        /// without a class constructor; its non-GC statics base; and the address of the slot holding its GC statics
        /// object.
        /// </summary>
        public static void GetReflectionView(MetadataType type, out void* context, out void* nonGCBase, out void* gcSlot)
        {
            TypeStatics statics = Get(type);
            context = statics.Context;
            nonGCBase = statics.NonGCBase;
            gcSlot = statics.GCSlot;
        }

        /// <summary>Whether <paramref name="type"/>'s statics exist and its class constructor, if any, has run: reading them changes nothing.</summary>
        public static bool InUse(TypeDesc type)
        {
            lock (s_lock)
                return s_types.TryGetValue(type, out TypeStatics statics) && statics.Initialized;
        }

        /// <summary>Whether <paramref name="type"/>'s class constructor has run to completion; false while its statics are not allocated.</summary>
        public static bool HasCompleted(TypeDesc type)
        {
            lock (s_lock)
                return s_types.TryGetValue(type, out TypeStatics statics) && statics.Context != null && statics.Initialized;
        }

        /// <summary>Runs <paramref name="type"/>'s class constructor unless it ran or is running on this thread.</summary>
        public static void EnsureInitialized(TypeDesc type)
        {
            if (type.HasStaticConstructor)
                EnsureInitialized(Get((MetadataType)type));
        }

        private static void EnsureInitialized(TypeStatics statics)
        {
            if (statics.Initialized)
                return;
            delegate*<nint*, void> runner = Universes.Of(statics.Type).ClassConstructorRunner;
            if (runner != null && !IsCoreLibType(statics.Type))
                runner(statics.Context);
            else
                RunInKernel(statics);
        }

        private static bool IsCoreLibType(MetadataType type) => type.Module == type.Context.SystemModule;

        /// <summary>
        /// The engine's own constructor protocol, for the app CoreLib's types (and every type before its runner is
        /// ready): the first caller sees the constructor's exception unwrapped; others wait by yielding.
        /// </summary>
        private static void RunInKernel(TypeStatics statics)
        {
            ulong thread = Scheduler.Current->Id;
            while (true)
            {
                InitState state;
                lock (s_lock)
                {
                    state = statics.State;
                    if (state == InitState.Done || (state == InitState.Running && statics.RunningThread == thread))
                        return;
                    if (state == InitState.NotStarted)
                    {
                        statics.State = InitState.Running;
                        statics.RunningThread = thread;
                        break;
                    }
                }
                if (state == InitState.Failed)
                    AppClassLibrary.Throw(Universes.Of(statics.Type), "System", "TypeInitializationException", "The type initializer for '" + statics.Type.ToString() + "' threw an exception.");
                Scheduler.Yield();
            }

            // The constructor's own exception, an app object, passes on to the caller; a finally sees it without
            // having to catch an app-world type.
            bool completed = false;
            try
            {
                ((delegate*<void>)*statics.Context)();
                completed = true;
            }
            finally
            {
                lock (s_lock)
                {
                    statics.State = completed ? InitState.Done : InitState.Failed;
                    if (completed)
                        Volatile.Write(ref *statics.Context, 0);
                }
            }
        }

        private static TypeStatics Get(MetadataType type)
        {
            lock (s_lock)
            {
                if (s_types.TryGetValue(type, out TypeStatics statics))
                    return statics;
            }
            LoadContext owner = LoadContext.Of(type);
            owner.BeginUse();
            Runtime.EngineAllocations allocations = Runtime.EngineAllocations.Enter();
            try
            {
                lock (s_lock)
                {
                    if (s_types.TryGetValue(type, out TypeStatics statics))
                        return statics;
                    statics = new TypeStatics { Type = type };
                    int nonGCSize = type.NonGCStaticFieldSize.AsInt;
                    if (type.HasStaticConstructor)
                    {
                        // The context word sits just before the base; the prefix keeps the base aligned.
                        int alignment = Math.Max(type.NonGCStaticFieldAlignment.AsInt, sizeof(nint));
                        byte* block = owner.AllocateTypeMemory((ulong)(alignment + nonGCSize), (ulong)alignment);
                        statics.NonGCBase = block + alignment;
                        statics.Context = (nint*)statics.NonGCBase - 1;
                        *statics.Context = (nint)MethodEntryPoints.EntryPoint(type.GetStaticConstructor());
                    }
                    else if (nonGCSize != 0)
                    {
                        statics.NonGCBase = owner.AllocateTypeMemory((ulong)nonGCSize, (ulong)Math.Max(type.NonGCStaticFieldAlignment.AsInt, 1));
                    }
                    if (type.GCStaticFieldSize.AsInt != 0)
                    {
                        void* holder = GcHeap.AllocatePinned(RuntimeTypes.GCStaticsHolder(type, threadStatics: false));
                        if (owner.IsCollectible)
                        {
                            statics.GCSlot = (void**)owner.AllocateTypeMemory((ulong)sizeof(void*));
                            *statics.GCSlot = holder;
                            owner.AddStaticRoot(holder);
                        }
                        else
                        {
                            statics.GCSlot = RuntimeServices.AllocateHandle(holder);
                        }
                        statics.GCBase = (byte*)holder;
                    }
                    if (type.ThreadNonGcStaticFieldSize.AsInt != 0 || type.ThreadGcStaticFieldSize.AsInt != 0)
                    {
                        if (s_freeThreadStaticIndexes.TryPop(out int reused))
                        {
                            statics.ThreadStaticIndex = reused;
                            s_threadStaticOwners.Set(reused, owner.Id);
                        }
                        else
                        {
                            statics.ThreadStaticIndex = s_threadStaticTypes++;
                            s_threadStaticOwners.Add(owner.Id);
                        }
                    }
                    s_types.Add(type, statics);
                    owner.Record(type);
                    return statics;
                }
            }
            finally
            {
                allocations.Exit();
                owner.EndUse();
            }
        }

        /// <summary>Forgets the statics of an unloaded context's types; their memory goes with the context.</summary>
        public static void Forget(TypeDesc[] types)
        {
            var methodTables = new HashSet<nint>();
            lock (s_lock)
            {
                foreach (TypeDesc type in types)
                {
                    if (!s_types.Remove(type, out TypeStatics statics))
                        continue;
                    if (statics.ThreadStaticIndex >= 0)
                        s_freeThreadStaticIndexes.Push(statics.ThreadStaticIndex);
                    nint methodTable = RuntimeTypes.TryGetExisting(type);
                    if (methodTable != 0)
                        methodTables.Add(methodTable);
                }
            }
            s_byMethodTable.Remove(methodTables);
        }

        /// <summary>Initialized data of an RVA field, read in place from the module image (boot modules are never freed).</summary>
        private static byte* RvaData(FieldDesc field)
        {
            var ecmaField = (EcmaField)field.GetTypicalFieldDefinition();
            EcmaModule module = ecmaField.Module;
            int rva = module.MetadataReader.GetFieldDefinition(ecmaField.Handle).GetRelativeVirtualAddress();
            return module.PEReader.GetSectionData(rva).Pointer;
        }

        // ---- helpers called by JIT-compiled code (CORINFO_HELP_GET_*STATIC_BASE, CORINFO_HELP_INITCLASS) ----

        /// <summary>The statics of the type <paramref name="methodTable"/> describes: no lock once known.</summary>
        private static TypeStatics ForMethodTable(MethodTable* methodTable)
            => s_byMethodTable.Get((nint)methodTable)
                ?? s_byMethodTable.GetOrAdd((nint)methodTable, Get((MetadataType)RuntimeTypes.TypeOf(methodTable)));

        public static byte* NonGCStaticBase(MethodTable* type)
        {
            TypeStatics statics = ForMethodTable(type);
            EnsureInitialized(statics);
            return statics.NonGCBase;
        }

        public static byte* GCStaticBase(MethodTable* type)
        {
            TypeStatics statics = ForMethodTable(type);
            EnsureInitialized(statics);
            return statics.GCBase;
        }

        public static void InitClass(MethodTable* type) => EnsureInitialized(ForMethodTable(type));

        // ---- thread statics: per thread and type, allocated on the thread's first access ----

        private struct ThreadStaticsEntry
        {
            public byte* NonGCBase;
            public byte* GCBase;
            /// <summary>The handle that roots <see cref="GCBase"/>'s holder: strong for a shared type, dependent on the keeper for an app type's.</summary>
            public void** Handle;
            public bool Allocated;
        }

        /// <summary>A thread's thread statics (<see cref="ThreadControlBlock.AppThreadStatics"/>), touched only by that thread: a capacity, then entries.</summary>
        private struct ThreadStaticsBlock
        {
            public long Capacity;

            public static ThreadStaticsEntry* Entries(ThreadStaticsBlock* block) => (ThreadStaticsEntry*)(block + 1);
        }

        public static byte* NonGCThreadStaticBase(MethodTable* type) => CurrentThreadStatics(type)->NonGCBase;

        public static byte* GCThreadStaticBase(MethodTable* type) => CurrentThreadStatics(type)->GCBase;

        private static ThreadStaticsEntry* CurrentThreadStatics(MethodTable* methodTable)
        {
            TypeStatics statics = ForMethodTable(methodTable);
            EnsureInitialized(statics);
            int index = statics.ThreadStaticIndex;
            var block = (ThreadStaticsBlock*)Scheduler.Current->AppThreadStatics;
            if (block != null && index < block->Capacity && ThreadStaticsBlock.Entries(block)[index].Allocated)
                return &ThreadStaticsBlock.Entries(block)[index];
            return AllocateThreadStatics(statics);
        }

        private static ThreadStaticsEntry* AllocateThreadStatics(TypeStatics statics)
        {
            ThreadControlBlock* thread = Scheduler.Current;
            int index = statics.ThreadStaticIndex;
            var block = (ThreadStaticsBlock*)thread->AppThreadStatics;
            if (block == null || index >= block->Capacity)
            {
                int capacity = Math.Max(16, Math.Max(index + 1, block == null ? 0 : (int)block->Capacity * 2));
                var grown = (ThreadStaticsBlock*)NativeHeap.AllocateZeroed((ulong)(sizeof(ThreadStaticsBlock) + capacity * sizeof(ThreadStaticsEntry)));
                grown->Capacity = capacity;
                if (block != null)
                {
                    new Span<ThreadStaticsEntry>(ThreadStaticsBlock.Entries(block), (int)block->Capacity).CopyTo(new Span<ThreadStaticsEntry>(ThreadStaticsBlock.Entries(grown), capacity));
                    NativeHeap.Free(block);
                }
                thread->AppThreadStatics = grown;
                block = grown;
            }
            ThreadStaticsEntry* entry = &ThreadStaticsBlock.Entries(block)[index];
            MetadataType type = statics.Type;
            int nonGCSize = type.ThreadNonGcStaticFieldSize.AsInt;
            if (nonGCSize != 0)
            {
                entry->NonGCBase = (byte*)NativeHeap.AllocateAligned((ulong)type.ThreadNonGcStaticFieldAlignment.AsInt, (ulong)nonGCSize);
                new Span<byte>(entry->NonGCBase, nonGCSize).Clear();
            }
            if (type.ThreadGcStaticFieldSize.AsInt != 0)
            {
                void* holder = GcHeap.AllocatePinned(RuntimeTypes.GCStaticsHolder(type, threadStatics: true));
                // A shared type's is rooted by a strong handle; an app type's lives as long as its context's keeper.
                entry->GCBase = (byte*)holder;
                int owner = (int)s_threadStaticOwners[index];
                entry->Handle = owner == 0
                    ? RuntimeServices.AllocateHandle(holder)
                    : RuntimeServices.AllocateDependentHandle(LoadContext.Find(owner).Keeper, holder);
            }
            entry->Allocated = true;
            return entry;
        }

        private static int s_clearing;
        /// <summary>Handles of collected contexts' thread statics, freed outside the collection (<see cref="FreeDeadHandles"/>).</summary>
        private static NativeList s_deadHandles;

        /// <summary>On the reclaimer thread: frees what <see cref="ClearThreadStatics"/> dropped during a collection.</summary>
        public static void FreeDeadHandles()
        {
            ulong flags = Arch.X64.Cpu.ReadRflags();
            Arch.X64.Cpu.DisableInterrupts();         // a collection appends with the world stopped: take the list whole
            NativeList dead = s_deadHandles;
            s_deadHandles = default;
            if ((flags & 0x200) != 0)
                Arch.X64.Cpu.EnableInterrupts();
            for (int i = 0; i < dead.Count; i++)
                RuntimeServices.FreeHandle((void**)dead[i]);
            dead.Release();
        }

        /// <summary>With the world stopped: drops the thread statics of context <paramref name="id"/> on every thread.</summary>
        public static void ClearThreadStatics(int id)
        {
            s_clearing = id;
            // The native heap's kernel lock is taken under the thread list's spinlock: hold it first, as the lock order has it.
            InterruptGuard guard = InterruptGuard.Enter();
            Scheduler.ForEachThread(&ClearThreadStatics);
            guard.Exit();
        }

        private static void ClearThreadStatics(ThreadControlBlock* thread)
        {
            var block = (ThreadStaticsBlock*)thread->AppThreadStatics;
            if (block == null)
                return;
            for (int i = 0; i < block->Capacity; i++)
            {
                ThreadStaticsEntry* entry = &ThreadStaticsBlock.Entries(block)[i];
                if (entry->Allocated && s_threadStaticOwners[i] == s_clearing)
                {
                    if (entry->NonGCBase != null)
                        NativeHeap.FreeAligned(entry->NonGCBase);
                    if (entry->Handle != null)
                        s_deadHandles.Add((nint)entry->Handle);
                    *entry = default;
                }
            }
        }

        /// <summary>Frees the current thread's thread statics; it runs no more app code.</summary>
        public static void ReleaseThreadStatics()
        {
            ThreadControlBlock* thread = Scheduler.Current;
            var block = (ThreadStaticsBlock*)thread->AppThreadStatics;
            if (block == null)
                return;
            thread->AppThreadStatics = null;
            for (int i = 0; i < block->Capacity; i++)
            {
                ThreadStaticsEntry* entry = &ThreadStaticsBlock.Entries(block)[i];
                if (entry->NonGCBase != null)
                    NativeHeap.FreeAligned(entry->NonGCBase);
                if (entry->Handle != null)
                    RuntimeServices.FreeHandle(entry->Handle);
            }
            NativeHeap.Free(block);
        }
    }
}
