using System;
using System.Collections.Generic;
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
    /// Generic code is never shared, so each exact instantiation simply has its own statics.
    /// Class constructors run on first use through the static-base helpers (<see cref="NonGCStaticBase"/>,
    /// <see cref="GCStaticBase"/>, <see cref="InitClass"/>), which JIT-compiled code calls when
    /// <see cref="JitHost"/> reports that a type still needs initialization. A thread that re-enters a
    /// constructor it is running sees the type as initialized (ECMA-335 II.10.5.3.3); other threads wait.
    /// Unlike CoreCLR, the first caller sees the constructor's exception itself, not wrapped; later ones get
    /// TypeInitializationException. Cross-thread initialization cycles still wait forever.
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
            public InitState State;
            public ulong RunningThread;
        }

        private static readonly Dictionary<TypeDesc, TypeStatics> s_types = new Dictionary<TypeDesc, TypeStatics>();
        private static readonly System.Threading.Lock s_lock = new System.Threading.Lock();

        /// <summary>The address of a static field's storage; allocates the type's statics, does not initialize them.</summary>
        public static byte* FieldAddress(FieldDesc field)
        {
            if (field.HasRva)
                return RvaData(field);
            TypeStatics statics = Get((MetadataType)field.OwningType);
            return (field.HasGCStaticBase ? statics.GCBase : statics.NonGCBase) + field.Offset.AsInt;
        }

        /// <summary>Whether code touching <paramref name="type"/>'s statics must first make sure its constructor ran.</summary>
        public static bool NeedsInitialization(TypeDesc type)
        {
            if (!type.HasStaticConstructor)
                return false;
            lock (s_lock)
                return !s_types.TryGetValue(type, out TypeStatics statics) || statics.State != InitState.Done;
        }

        /// <summary>Runs <paramref name="type"/>'s class constructor unless it ran or is running on this thread.</summary>
        public static void EnsureInitialized(TypeDesc type)
        {
            if (!type.HasStaticConstructor)
                return;
            TypeStatics statics = Get((MetadataType)type);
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
                    AppClassLibrary.Throw("System", "TypeInitializationException", "The type initializer for '" + type.ToString() + "' threw an exception.");
                Scheduler.Yield();
            }

            // The constructor's own exception, an app object, passes on to the caller; a finally sees it without
            // having to catch an app-world type.
            bool completed = false;
            try
            {
                ((delegate*<void>)MethodEntryPoints.Code(type.GetStaticConstructor()))();
                completed = true;
            }
            finally
            {
                lock (s_lock)
                    statics.State = completed ? InitState.Done : InitState.Failed;
            }
        }

        private static TypeStatics Get(MetadataType type)
        {
            lock (s_lock)
            {
                if (s_types.TryGetValue(type, out TypeStatics statics))
                    return statics;
                statics = new TypeStatics { Type = type };
                int nonGCSize = type.NonGCStaticFieldSize.AsInt;
                if (nonGCSize != 0)
                {
                    statics.NonGCBase = (byte*)NativeHeap.AllocateAligned((ulong)type.NonGCStaticFieldAlignment.AsInt, (ulong)nonGCSize);
                    new Span<byte>(statics.NonGCBase, nonGCSize).Clear();
                }
                if (type.GCStaticFieldSize.AsInt != 0)
                {
                    void* holder = GcHeap.AllocatePinned(RuntimeTypes.GCStaticsHolder(type, threadStatics: false));
                    RuntimeServices.AllocateHandle(holder);
                    statics.GCBase = (byte*)holder;
                }
                s_types.Add(type, statics);
                return statics;
            }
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

        public static byte* NonGCStaticBase(MethodTable* type)
        {
            TypeDesc typeDesc = RuntimeTypes.TypeOf(type);
            EnsureInitialized(typeDesc);
            return Get((MetadataType)typeDesc).NonGCBase;
        }

        public static byte* GCStaticBase(MethodTable* type)
        {
            TypeDesc typeDesc = RuntimeTypes.TypeOf(type);
            EnsureInitialized(typeDesc);
            return Get((MetadataType)typeDesc).GCBase;
        }

        public static void InitClass(MethodTable* type) => EnsureInitialized(RuntimeTypes.TypeOf(type));

        // ---- thread statics: per thread and type, allocated on the thread's first access ----

        private sealed unsafe class ThreadStatics
        {
            public byte* NonGCBase;
            public byte* GCBase;
        }

        /// <summary>Keyed by thread id, never by TCB address: control blocks of exited threads are reused.</summary>
        private static readonly Dictionary<(ulong Thread, TypeDesc Type), ThreadStatics> s_threadStatics = new Dictionary<(ulong, TypeDesc), ThreadStatics>();

        public static byte* NonGCThreadStaticBase(MethodTable* type) => CurrentThreadStatics(type).NonGCBase;

        public static byte* GCThreadStaticBase(MethodTable* type) => CurrentThreadStatics(type).GCBase;

        /// <remarks>Storage is never reclaimed when a thread exits (no thread-exit hook into the engine yet).</remarks>
        private static ThreadStatics CurrentThreadStatics(MethodTable* methodTable)
        {
            var type = (MetadataType)RuntimeTypes.TypeOf(methodTable);
            EnsureInitialized(type);
            var key = (Scheduler.Current->Id, (TypeDesc)type);
            lock (s_lock)
            {
                if (s_threadStatics.TryGetValue(key, out ThreadStatics statics))
                    return statics;
                statics = new ThreadStatics();
                int nonGCSize = type.ThreadNonGcStaticFieldSize.AsInt;
                if (nonGCSize != 0)
                {
                    statics.NonGCBase = (byte*)NativeHeap.AllocateAligned((ulong)type.ThreadNonGcStaticFieldAlignment.AsInt, (ulong)nonGCSize);
                    new Span<byte>(statics.NonGCBase, nonGCSize).Clear();
                }
                if (type.ThreadGcStaticFieldSize.AsInt != 0)
                {
                    void* holder = GcHeap.AllocatePinned(RuntimeTypes.GCStaticsHolder(type, threadStatics: true));
                    RuntimeServices.AllocateHandle(holder);
                    statics.GCBase = (byte*)holder;
                }
                s_threadStatics.Add(key, statics);
                return statics;
            }
        }
    }
}
