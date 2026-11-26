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
    /// Class constructors run on first use through the static-base helpers (<see cref="NonGCStaticBase"/>,
    /// <see cref="GCStaticBase"/>, <see cref="InitClass"/>), which JIT-compiled code calls when
    /// <see cref="JitHost"/> reports that a type still needs initialization. A thread that re-enters a
    /// constructor it is running sees the type as initialized (ECMA-335 II.10.5.3.3); other threads wait.
    /// </remarks>
    internal static unsafe class Statics
    {
        private enum InitState
        {
            NotStarted,
            Running,
            Done,
        }

        private sealed unsafe class TypeStatics
        {
            public MetadataType Type;
            public byte* NonGCBase;
            public byte* GCBase;
            public InitState State;
            public ThreadControlBlock* RunningThread;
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
            ThreadControlBlock* thread = Scheduler.Current;
            while (true)
            {
                lock (s_lock)
                {
                    if (statics.State == InitState.Done)
                        return;
                    if (statics.State == InitState.Running && statics.RunningThread == thread)
                        return;
                    if (statics.State == InitState.NotStarted)
                    {
                        statics.State = InitState.Running;
                        statics.RunningThread = thread;
                        break;
                    }
                }
                Scheduler.Yield();
            }

            MethodDesc constructor = type.GetStaticConstructor();
            ((delegate*<void>)MethodEntryPoints.Code(constructor))();
            lock (s_lock)
                statics.State = InitState.Done;
        }

        private static TypeStatics Get(MetadataType type)
        {
            lock (s_lock)
            {
                if (s_types.TryGetValue(type, out TypeStatics statics))
                    return statics;
                if (type.HasInstantiation)
                    throw new NotSupportedException("statics of generic types are not supported yet: " + type.ToString());
                statics = new TypeStatics { Type = type };
                int nonGCSize = type.NonGCStaticFieldSize.AsInt;
                if (nonGCSize != 0)
                {
                    statics.NonGCBase = (byte*)NativeHeap.AllocateAligned((ulong)type.NonGCStaticFieldAlignment.AsInt, (ulong)nonGCSize);
                    new Span<byte>(statics.NonGCBase, nonGCSize).Clear();
                }
                if (type.GCStaticFieldSize.AsInt != 0)
                {
                    void* holder = GcHeap.AllocatePinned(RuntimeTypes.GCStaticsHolder(type));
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
    }
}
