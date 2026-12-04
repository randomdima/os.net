using System;
using System.Collections.Generic;
using System.Reflection.Metadata.Ecma335;
using ILCompiler;
using Internal.Runtime;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Runtime;
using Ecma = System.Reflection.Metadata;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// The app domain's reflection data, in the format ILC emits for a NativeAOT module, served through the blobs of
    /// one run-time type manager that every app MethodTable points to. The app world's own reflection stack
    /// (System.Private.TypeLoader, System.Private.Reflection.Execution) reads it unchanged.
    /// </summary>
    /// <remarks>
    /// <para>EmbeddedMetadata: built with the image (<c>2-runtime/types/tools/MetadataGen</c>, upstream ILC's MetadataTransform over
    /// every assembly in the ramdisk) and read in place from <see cref="MetadataFile"/>, which also maps each
    /// assembly's type definitions to their metadata handles. Without the file, reflection finds no metadata.</para>
    /// <para>ILC's mapping tables (TypeMap, InvokeMap) are not built: they would have to be rebuilt as MethodTables
    /// appear. The type loader's lookups ask the engine instead (<c>AppTypeLoader</c> redirects them): a type's metadata
    /// handle and back (<see cref="MetadataHandleOf"/>, <see cref="TypeForMetadata"/>), Activator's default constructor
    /// (<see cref="DefaultConstructor"/>), method invocation (<see cref="MethodInvoke"/>) and <c>Delegate.Method</c>
    /// (<see cref="MethodForAddress"/>). What remains is CommonFixupsTable (ILC's ExternalReferencesTableNode), holding
    /// the dynamic-invoke thunks reflection calls by index; it only grows, so indices stay valid.</para>
    /// <para>Manifest resources are not this module's: each loaded assembly with resources has a module of its own, with
    /// ILC's ResourceIndex and ResourceData blobs over its resources (<see cref="AppResources"/>).</para>
    /// </remarks>
    internal static unsafe class AppReflection
    {
        public const string MetadataFile = "osnet.metadata";

        private static Modules.TypeManager* s_typeManager;
        private static readonly System.Threading.Lock s_lock = new System.Threading.Lock();

        private static bool s_loaded;
        private static Blob s_metadata;
        private static readonly Dictionary<string, HandleTable> s_handlesByAssembly = new Dictionary<string, HandleTable>();
        private static readonly Dictionary<EcmaModule, HandleTable> s_handles = new Dictionary<EcmaModule, HandleTable>();

        /// <summary>An assembly's metadata handle per TypeDef, MethodDef and FieldDef row (0: none).</summary>
        private struct HandleTable
        {
            /// <summary>The module the handles were made for; a loaded assembly of the same name and another MVID gets none.</summary>
            public Guid Mvid;
            public Blob Types;
            public Blob Methods;
            public Blob Fields;
        }

        private static int* s_fixupTable;
        private static int s_fixupCount;
        private static int s_fixupCapacity;
        private static readonly Dictionary<nint, uint> s_fixupIndices = new Dictionary<nint, uint>();

        private struct Blob
        {
            public byte* Start;
            public uint Length;
        }

        public static Modules.TypeManager* TypeManager
        {
            get
            {
                if (s_typeManager == null)
                {
                    s_typeManager = Modules.CreateDynamic();
                    Modules.DynamicBlobs = &FindBlob;
                }
                return s_typeManager;
            }
        }

        private static byte* FindBlob(Modules.TypeManager* typeManager, uint blobId, uint* length)
        {
            if (typeManager != s_typeManager)
                return AppResources.FindBlob(typeManager, blobId, length);
            Blob blob;
            lock (s_lock)
            {
                EnsureLoaded();
                switch ((ReflectionMapBlob)blobId)
                {
                    case ReflectionMapBlob.EmbeddedMetadata:
                        blob = s_metadata;
                        break;
                    case ReflectionMapBlob.CommonFixupsTable:
                        blob = Fixups;
                        break;
                    default:
                        blob = default;
                        break;
                }
            }
            *length = blob.Length;
            return blob.Start;
        }

        /// <summary>Parses <see cref="MetadataFile"/> (format: 2-runtime/types/tools/MetadataGen/Program.cs).</summary>
        private static void EnsureLoaded()
        {
            if (s_loaded)
                return;
            s_loaded = true;
            Boot.LimineFile* file = Boot.BootModules.Find(MetadataFile);
            if (file == null)
            {
                Log.WriteLine("reflection: no " + MetadataFile + " in the ramdisk; no reflection metadata");
                return;
            }
            byte* cursor = file->Address;
            byte* end = cursor + file->Size;
            if (file->Size < 16 || *(ulong*)cursor != 0x344D_5254_454E_534F)     // "OSNETRM4"
                throw new BadImageFormatException(MetadataFile + ": bad signature");
            cursor += 8;
            int moduleCount = *(int*)cursor;
            cursor += sizeof(int);
            for (int m = 0; m < moduleCount; m++)
            {
                int nameLength = *(ushort*)cursor;
                cursor += sizeof(ushort);
                string name = System.Text.Encoding.UTF8.GetString(cursor, nameLength);
                cursor += nameLength;
                var mvid = new Guid(new ReadOnlySpan<byte>(cursor, 16));
                cursor += 16;
                s_handlesByAssembly[name] = new HandleTable
                {
                    Mvid = mvid,
                    Types = ReadTable(ref cursor),
                    Methods = ReadTable(ref cursor),
                    Fields = ReadTable(ref cursor),
                };
            }
            cursor = file->Address + (((cursor - file->Address) + 15) & ~15);
            uint metadataLength = *(uint*)cursor;
            cursor += sizeof(uint);
            if (cursor + metadataLength > end)
                throw new BadImageFormatException(MetadataFile + ": truncated");
            s_metadata = new Blob { Start = cursor, Length = metadataLength };
        }

        /// <summary>A row count, then a uint32 handle per row.</summary>
        private static Blob ReadTable(ref byte* cursor)
        {
            uint rows = *(uint*)cursor;
            var table = new Blob { Start = cursor + sizeof(uint), Length = rows };
            cursor += sizeof(uint) + rows * sizeof(uint);
            return table;
        }

        /// <summary>
        /// The definition handle tables of <paramref name="module"/>; none for an assembly <see cref="MetadataFile"/> does
        /// not describe, or describes as another build. Under <see cref="s_lock"/>.
        /// </summary>
        /// <remarks>
        /// The tables are by row, so another build's assembly of the same name (a disk app older than the image, Tech-Debt
        /// S103) would read other members' metadata: wrong types, and casts that fail far from the cause. It gets no
        /// reflection metadata instead, as an uploaded app does, and the log says why.
        /// </remarks>
        private static HandleTable HandleTables(EcmaModule module)
        {
            if (!s_handles.TryGetValue(module, out HandleTable tables))
            {
                Ecma.MetadataReader reader = module.MetadataReader;
                string name = reader.GetString(reader.GetAssemblyDefinition().Name);
                if (s_handlesByAssembly.TryGetValue(name, out tables))
                {
                    Guid mvid = reader.GetGuid(reader.GetModuleDefinition().Mvid);
                    if (mvid != tables.Mvid)
                    {
                        Log.WriteLine("reflection: " + name + " (MVID " + mvid.ToString() + ") is not the build " + MetadataFile + " describes ("
                            + tables.Mvid.ToString() + "): no reflection metadata for it; the assembly is of another build than this image");
                        tables = default;
                    }
                }
                s_handles.Add(module, tables);
            }
            return tables;
        }

        private static uint Lookup(Blob table, int row) => row >= 1 && row <= table.Length ? ((uint*)table.Start)[row - 1] : 0;

        /// <summary>Each type definition's metadata handle to its assembly and row; built on first use.</summary>
        private static Dictionary<uint, (string Assembly, int Row)> s_typesByHandle;

        private static Dictionary<uint, (string, int)> TypesByHandle()
        {
            var map = new Dictionary<uint, (string, int)>();
            foreach (KeyValuePair<string, HandleTable> assembly in s_handlesByAssembly)
            {
                for (int row = 1; row <= assembly.Value.Types.Length; row++)
                {
                    uint handle = Lookup(assembly.Value.Types, row);
                    if (handle != 0)
                        map.TryAdd(handle, (assembly.Key, row));
                }
            }
            return map;
        }

        /// <summary>
        /// What reflection needs to invoke the method with metadata handle <paramref name="methodHandle"/> on
        /// <paramref name="declaringType"/>, instantiated over <paramref name="instantiation"/> if generic: its entry point
        /// (an unboxing stub for a value type's instance method), the CommonFixupsTable index of ILC's dynamic-invoke
        /// thunk for its signature, and its InvokeTableFlags. False if the method cannot be invoked by reflection. This
        /// replaces ILC's InvokeMap; the instantiation is compiled on first call.
        /// </summary>
        public static bool MethodInvoke(MethodTable* declaringType, uint methodHandle, MethodTable** instantiation, int count,
            void** entryPoint, uint* invokeThunk, int* flags)
        {
            if (RuntimeTypes.TypeOf(declaringType) is not DefType owner)
                return false;
            // Method records carry no parent, so ILC's metadata shares one record between identical methods of
            // different types: the handle names a method only together with its declaring type.
            MethodDesc definition = null;
            lock (s_lock)
            {
                EnsureLoaded();
                foreach (MethodDesc candidate in ((MetadataType)owner.GetTypeDefinition()).GetMethods())
                {
                    if (HandleOf(candidate) == methodHandle)
                    {
                        definition = candidate;
                        break;
                    }
                }
            }
            if (definition == null || definition.Instantiation.Length != count)
                return false;
            MethodDesc method = owner.HasInstantiation ? owner.FindMethodOnTypeWithMatchingTypicalMethod(definition) : definition;
            if (method == null)
                return false;
            if (count != 0)
            {
                var arguments = new TypeDesc[count];
                for (int i = 0; i < count; i++)
                    arguments[i] = RuntimeTypes.TypeOf(instantiation[i]);
                method = method.MakeInstantiatedMethod(arguments);
            }
            bool virtualCall = method.IsVirtual && !method.IsFinal && !owner.IsValueType && !(owner is MetadataType { IsSealed: true });
            if (!IsInvokable(method, instantiated: count != 0) && !(virtualCall && method.IsAbstract && IsInvokable(method, count != 0, abstractAllowed: true)))
                return false;

            bool unboxing = owner.IsValueType && !method.Signature.IsStatic;
            MethodDesc thunk = Universes.Of(method).GetDynamicInvokeThunk(method.Signature, unboxing);
            *entryPoint = unboxing ? MethodEntryPoints.UnboxingStub(method)
                : virtualCall ? MethodEntryPoints.EntryPoint(VirtualInvokeStubFor(method))
                : MethodEntryPoints.EntryPoint(method);
            void* thunkEntry = MethodEntryPoints.EntryPoint(thunk);
            lock (s_lock)
                *invokeThunk = FixupIndex(thunkEntry);
            var invokeFlags = InvokeTableFlags.HasEntrypoint;
            if (count != 0)
                invokeFlags |= InvokeTableFlags.IsGenericMethod;
            if (method.IsDefaultConstructor)
                invokeFlags |= InvokeTableFlags.IsDefaultConstructor;
            *flags = (int)invokeFlags;
            return true;
        }

        // FieldTableFlags (Internal.Runtime.MappingTableFlags).
        private const int FieldNonGCStatic = 0x01;
        private const int FieldGCStatic = 0x02;
        private const int FieldOffsetEncodedDirectly = 0x20;
        private const int FieldIsInitOnly = 0x80;

        /// <summary>
        /// How reflection reaches the field with metadata handle <paramref name="fieldHandle"/> on
        /// <paramref name="declaringType"/>, as ILC's FieldAccessMap would say: its FieldTableFlags, its offset (from the
        /// object start, or from the type's statics base), and for statics the address the accessor starts from: the
        /// field itself for non-GC statics, the slot holding the GC statics object otherwise. Thread statics: not yet.
        /// </summary>
        public static bool FieldAccess(MethodTable* declaringType, uint fieldHandle, void** cookie, int* flags, int* offset)
        {
            if (RuntimeTypes.TypeOf(declaringType) is not MetadataType owner)
                return false;
            FieldDesc field = null;
            lock (s_lock)
            {
                EnsureLoaded();
                foreach (FieldDesc candidate in ((MetadataType)owner.GetTypeDefinition()).GetFields())
                {
                    if (HandleOf(candidate) == fieldHandle)
                    {
                        field = candidate;
                        break;
                    }
                }
            }
            if (field == null || field.IsLiteral || field.IsThreadStatic)
                return false;
            if (owner is InstantiatedType instantiated)
                field = owner.Context.GetFieldForInstantiatedType(field, instantiated);
            int initOnly = field.IsInitOnly ? FieldIsInitOnly : 0;
            if (!field.IsStatic)
            {
                *flags = FieldOffsetEncodedDirectly | initOnly;
                *offset = field.Offset.AsInt;
                *cookie = null;
                return true;
            }
            if (field.HasRva)
            {
                *flags = FieldNonGCStatic | initOnly;
                *offset = 0;
                *cookie = Statics.FieldAddress(field);
                return true;
            }
            Statics.GetReflectionView(owner, out _, out void* nonGCBase, out void* gcSlot);
            *flags = (field.HasGCStaticBase ? FieldGCStatic : FieldNonGCStatic) | initOnly;
            *offset = field.Offset.AsInt;
            *cookie = field.HasGCStaticBase ? gcSlot : (byte*)nonGCBase + field.Offset.AsInt;
            return true;
        }

        private static readonly Dictionary<MethodDesc, MethodDesc> s_virtualInvokeStubs = new Dictionary<MethodDesc, MethodDesc>();

        private static MethodDesc VirtualInvokeStubFor(MethodDesc method)
        {
            lock (s_lock)
            {
                if (!s_virtualInvokeStubs.TryGetValue(method, out MethodDesc stub))
                {
                    stub = new VirtualInvokeStub(Universes.Of(method).GeneratedAssembly.GetGlobalModuleType(), method);
                    s_virtualInvokeStubs.Add(method, stub);
                }
                return stub;
            }
        }

        /// <summary>
        /// The MethodTable of the type definition with metadata handle <paramref name="handle"/>, built now if no code
        /// has needed it yet; null if the handle names no type. Reflection asks this for types it meets in metadata
        /// (custom attribute types, <c>Type.GetType</c>), which ILC would have compiled into the image. The metadata is the
        /// same for every universe: the type is <paramref name="universe"/>'s, and of several loaded copies of its assembly
        /// the one <see cref="LoadContext.FindLoadedModule"/> chooses for <paramref name="preferred"/>.
        /// </summary>
        public static MethodTable* TypeForMetadata(AppTypeSystemContext universe, uint handle, int preferred = 0)
        {
            (string Assembly, int Row) location;
            lock (s_lock)
            {
                EnsureLoaded();
                s_typesByHandle ??= TypesByHandle();
                if (!s_typesByHandle.TryGetValue(handle, out location))
                    return null;
            }
            EcmaModule module = LoadContext.FindLoadedModule(location.Assembly, universe, preferred);
            if (module == null)
                return null;
            lock (s_lock)
            {
                if (HandleTables(module).Types.Length == 0)
                    return null;
            }
            var type = (MetadataType)module.GetType(MetadataTokens.TypeDefinitionHandle(location.Row));
            return RuntimeTypes.Get(type);
        }

        private static readonly Dictionary<MethodDesc, nint> s_runtimeMethodHandles = new Dictionary<MethodDesc, nint>();

        /// <summary>
        /// The value of <paramref name="method"/>'s <c>RuntimeMethodHandle</c> (what <c>ldtoken</c> yields), laid out as
        /// ILC's RuntimeMethodHandleNode: { owning type's MethodTable, metadata handle, instantiation length, then the
        /// instantiation's MethodTables for an instantiated generic method }. Built once per method; never freed.
        /// </summary>
        public static void* RuntimeMethodHandle(MethodDesc method)
        {
            lock (s_lock)
            {
                if (s_runtimeMethodHandles.TryGetValue(method, out nint existing))
                    return (void*)existing;
                EnsureLoaded();
                uint handle = HandleOf(method);
                Instantiation instantiation = method != method.GetMethodDefinition() ? method.Instantiation : Instantiation.Empty;
                var block = (byte*)LoadContext.Of(method).AllocateNative((ulong)(2 * sizeof(nint) + instantiation.Length * sizeof(nint)));
                *(MethodTable**)block = RuntimeTypes.Get(method.OwningType);
                *(int*)(block + sizeof(nint)) = (int)handle;
                *(int*)(block + sizeof(nint) + sizeof(int)) = instantiation.Length;
                for (int i = 0; i < instantiation.Length; i++)
                    ((MethodTable**)(block + 2 * sizeof(nint)))[i] = RuntimeTypes.Get(instantiation[i]);
                s_runtimeMethodHandles.Add(method, (nint)block);
                return block;
            }
        }

        /// <summary>Forgets what reflection recorded for an unloaded context's modules, methods and fields.</summary>
        public static void Forget(LoadContext context, List<EcmaModule> modules)
        {
            AppResources.Forget(context.Universe, modules);
            lock (s_lock)
            {
                foreach (EcmaModule module in modules)
                    s_handles.Remove(module);
                RemoveOwned(s_runtimeMethodHandles, method => LoadContext.Of(method) == context);
                RemoveOwned(s_runtimeFieldHandles, field => LoadContext.Of(field.OwningType) == context);
                RemoveOwned(s_virtualInvokeStubs, method => LoadContext.Of(method) == context);
            }
        }

        private static void RemoveOwned<TKey, TValue>(Dictionary<TKey, TValue> map, Func<TKey, bool> owned)
        {
            var stale = new List<TKey>();
            foreach (TKey key in map.Keys)
            {
                if (owned(key))
                    stale.Add(key);
            }
            foreach (TKey key in stale)
                map.Remove(key);
        }

        /// <summary>The metadata handle of the type definition <paramref name="methodTable"/> describes; 0 for other types.</summary>
        public static uint MetadataHandleOf(MethodTable* methodTable)
        {
            if (RuntimeTypes.TypeOf(methodTable) is not MetadataType { IsTypeDefinition: true } type)
                return 0;
            lock (s_lock)
            {
                EnsureLoaded();
                return HandleOf(type);
            }
        }

        /// <summary>
        /// The code Activator calls on a new instance of <paramref name="methodTable"/>'s type: its parameterless
        /// constructor (through the unboxing stub for a value type); null if there is none.
        /// </summary>
        public static void* DefaultConstructor(MethodTable* methodTable)
        {
            if (RuntimeTypes.TypeOf(methodTable) is not DefType type || type.IsNullable)
                return null;
            MethodDesc constructor = type.GetDefaultConstructor();
            if (constructor == null || !IsInvokable(constructor))
                return null;
            return type.IsValueType ? MethodEntryPoints.UnboxingStub(constructor) : MethodEntryPoints.EntryPoint(constructor);
        }

        /// <summary>
        /// The method at <paramref name="address"/>, a stable entry point (what <c>ldftn</c> gives a delegate) or the
        /// start of compiled code: its declaring type, metadata handle and method instantiation (up to
        /// <paramref name="capacity"/> arguments). Returns the instantiation's length; -1 if the address is no app
        /// method with reflection metadata.
        /// </summary>
        /// <param name="typeDefinition">Report a generic declaring type's definition (as stack frames do), not its instantiation.</param>
        public static int MethodForAddress(void* address, bool typeDefinition, MethodTable** declaringType, int* methodHandle, MethodTable** instantiation, int capacity)
        {
            MethodDesc method = MethodEntryPoints.MethodAtEntryPoint(address) ?? JitFrames.MethodAt((ulong)address);
            if (method == null || method.IsAsyncVariant() || method.OwningType is not DefType owner)
                return -1;
            uint handle;
            lock (s_lock)
            {
                EnsureLoaded();
                handle = HandleOf(method);
            }
            if (handle == 0)
                return -1;
            *declaringType = RuntimeTypes.Get(typeDefinition ? owner.GetTypeDefinition() : owner);
            *methodHandle = (int)handle;
            Instantiation arguments = method.Instantiation;
            for (int i = 0; i < arguments.Length && i < capacity; i++)
                instantiation[i] = RuntimeTypes.Get(arguments[i]);
            return arguments.Length;
        }

        /// <summary>Metadata handle of a field definition, or 0.</summary>
        private static uint HandleOf(FieldDesc field)
            => field.GetTypicalFieldDefinition() is EcmaField ecmaField
                ? Lookup(HandleTables(ecmaField.Module).Fields, MetadataTokens.GetRowNumber(ecmaField.Handle))
                : 0;

        private static readonly Dictionary<FieldDesc, nint> s_runtimeFieldHandles = new Dictionary<FieldDesc, nint>();

        /// <summary>
        /// The value of <paramref name="field"/>'s <c>RuntimeFieldHandle</c> (what <c>ldtoken</c> yields), laid out as
        /// ILC's RuntimeFieldHandleNode: { owning type's MethodTable, metadata handle }. Built once per field; never freed.
        /// </summary>
        public static void* RuntimeFieldHandle(FieldDesc field)
        {
            lock (s_lock)
            {
                if (s_runtimeFieldHandles.TryGetValue(field, out nint existing))
                    return (void*)existing;
                EnsureLoaded();
                var block = (byte*)LoadContext.Of(field.OwningType).AllocateNative((ulong)(2 * sizeof(nint)));
                *(MethodTable**)block = RuntimeTypes.Get(field.OwningType);
                *(int*)(block + sizeof(nint)) = (int)HandleOf(field);
                s_runtimeFieldHandles.Add(field, (nint)block);
                return block;
            }
        }

        /// <summary>Metadata handle of a type definition, or 0.</summary>
        private static uint HandleOf(MetadataType type)
            => type is EcmaType ecmaType ? Lookup(HandleTables((EcmaModule)ecmaType.Module).Types, MetadataTokens.GetRowNumber(ecmaType.Handle)) : 0;

        /// <summary>Metadata handle of a method definition, or 0.</summary>
        private static uint HandleOf(MethodDesc method)
            => method.GetTypicalMethodDefinition() is EcmaMethod ecmaMethod
                ? Lookup(HandleTables((EcmaModule)ecmaMethod.Module).Methods, MetadataTokens.GetRowNumber(ecmaMethod.Handle))
                : 0;

        /// <summary>
        /// Index of <paramref name="target"/> in CommonFixupsTable, appending it if new. Indices never change, so a
        /// map read before the table grew stays valid with the larger table; the table moves when it grows.
        /// </summary>
        private static uint FixupIndex(void* target)
        {
            if (s_fixupIndices.TryGetValue((nint)target, out uint index))
                return index;
            index = (uint)s_fixupCount;
            if (s_fixupCount == s_fixupCapacity)
            {
                int capacity = Math.Max(1024, s_fixupCapacity * 2);
                var table = (int*)NativeHeap.AllocateZeroed((ulong)(capacity * sizeof(int)));
                if (table == null)
                    throw new OutOfMemoryException();
                for (int i = 0; i < s_fixupCount; i++)
                    table[i] = Relative((byte*)s_fixupTable + i * sizeof(int) + s_fixupTable[i], table + i);
                s_fixupTable = table;
                s_fixupCapacity = capacity;
            }
            s_fixupTable[s_fixupCount] = Relative(target, s_fixupTable + s_fixupCount);
            s_fixupCount++;
            s_fixupIndices.Add((nint)target, index);
            return index;
        }

        /// <summary>A 32-bit pointer relative to <paramref name="field"/> (ExternalReferencesTable.GetAddressFromIndex).</summary>
        private static int Relative(void* target, int* field)
        {
            long delta = (byte*)target - (byte*)field;
            if (delta != (int)delta)
                throw new InvalidOperationException("reflection fixup target out of relative-pointer range");
            return (int)delta;
        }

        private static Blob Fixups => new Blob { Start = (byte*)s_fixupTable, Length = (uint)(s_fixupCount * sizeof(int)) };

        /// <summary>ILC's MetadataManager.IsMethodSupportedInReflectionInvoke, for the kinds of method the map lists.</summary>
        /// <param name="instantiated">An exact generic method instantiation.</param>
        /// <param name="abstractAllowed">An abstract method, invoked virtually (<see cref="VirtualInvokeStub"/>).</param>
        private static bool IsInvokable(MethodDesc method, bool instantiated = false, bool abstractAllowed = false)
        {
            if ((method.HasInstantiation && !instantiated) || (method.IsAbstract && !abstractAllowed) || method.IsFinalizer || method.IsStaticConstructor
                || method.IsPInvoke || method.IsUnmanagedCallersOnly || method.IsAsync)
                return false;
            if (method.IsConstructor && (method.OwningType.IsDelegate || method.OwningType.IsString))
                return false;
            return true;
        }

    }
}
