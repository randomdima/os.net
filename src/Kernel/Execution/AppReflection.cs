using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection.Metadata.Ecma335;
using Internal.NativeFormat;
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
    /// <para>EmbeddedMetadata: built with the image (<c>tools/MetadataGen</c>, upstream ILC's MetadataTransform over
    /// every assembly in the ramdisk) and read in place from <see cref="MetadataFile"/>, which also maps each
    /// assembly's type definitions to their metadata handles. Without the file, reflection finds no metadata.</para>
    /// <para>TypeMap and InvokeMap (ILC's TypeMetadataMapNode and ReflectionInvokeMapNode) cover the MethodTables built
    /// so far; they are rebuilt when there are new ones. Both index CommonFixupsTable (ILC's
    /// ExternalReferencesTableNode), which only grows, so indices stay valid. Superseded blobs are not freed: a reader may
    /// still be walking them.</para>
    /// </remarks>
    internal static unsafe class AppReflection
    {
        public const string MetadataFile = "osnet.metadata";

        private static Modules.TypeManager* s_typeManager;
        private static readonly System.Threading.Lock s_lock = new System.Threading.Lock();

        private static bool s_loaded;
        private static Blob s_metadata;
        private static readonly Dictionary<string, (Blob Types, Blob Methods)> s_handlesByAssembly = new Dictionary<string, (Blob, Blob)>();
        private static readonly Dictionary<EcmaModule, (Blob Types, Blob Methods)> s_handles = new Dictionary<EcmaModule, (Blob, Blob)>();

        private static int* s_fixupTable;
        private static int s_fixupCount;
        private static int s_fixupCapacity;
        private static readonly Dictionary<nint, uint> s_fixupIndices = new Dictionary<nint, uint>();

        private static int s_typeMapTypeCount = -1;
        private static Blob s_typeMap;
        private static int s_invokeMapTypeCount = -1;
        /// <summary>Entries were added outside the type scan (generic method instantiations).</summary>
        private static bool s_invokeMapHasNewEntries;
        private static Blob s_invokeMap;
        private static readonly Dictionary<TypeDesc, List<InvokeEntry>> s_invokeEntries = new Dictionary<TypeDesc, List<InvokeEntry>>();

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
            Blob blob;
            lock (s_lock)
            {
                EnsureLoaded();
                switch ((ReflectionMapBlob)blobId)
                {
                    case ReflectionMapBlob.EmbeddedMetadata:
                        blob = s_metadata;
                        break;
                    case ReflectionMapBlob.TypeMap:
                        EnsureTypeMap();
                        blob = s_typeMap;
                        break;
                    case ReflectionMapBlob.InvokeMap:
                        EnsureInvokeMap();
                        blob = s_invokeMap;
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

        /// <summary>Parses <see cref="MetadataFile"/> (format: tools/MetadataGen/Program.cs).</summary>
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
            if (file->Size < 16 || *(ulong*)cursor != 0x324D_5254_454E_534F)     // "OSNETRM2"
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
                uint typeRows = *(uint*)cursor;
                cursor += sizeof(uint);
                var types = new Blob { Start = cursor, Length = typeRows };
                cursor += typeRows * sizeof(uint);
                uint methodRows = *(uint*)cursor;
                cursor += sizeof(uint);
                var methods = new Blob { Start = cursor, Length = methodRows };
                cursor += methodRows * sizeof(uint);
                s_handlesByAssembly[name] = (types, methods);
            }
            cursor = file->Address + (((cursor - file->Address) + 15) & ~15);
            uint metadataLength = *(uint*)cursor;
            cursor += sizeof(uint);
            if (cursor + metadataLength > end)
                throw new BadImageFormatException(MetadataFile + ": truncated");
            s_metadata = new Blob { Start = cursor, Length = metadataLength };
        }

        /// <summary>The type and method definition handle tables of <paramref name="module"/>.</summary>
        private static (Blob Types, Blob Methods) HandleTables(EcmaModule module)
        {
            if (!s_handles.TryGetValue(module, out (Blob, Blob) tables))
            {
                Ecma.MetadataReader reader = module.MetadataReader;
                s_handlesByAssembly.TryGetValue(reader.GetString(reader.GetAssemblyDefinition().Name), out tables);
                s_handles.Add(module, tables);
            }
            return tables;
        }

        private static uint Lookup(Blob table, int row) => row >= 1 && row <= table.Length ? ((uint*)table.Start)[row - 1] : 0;

        /// <summary>Each type and method definition's metadata handle to its assembly and row; built on first use.</summary>
        private static Dictionary<uint, (string Assembly, int Row)> s_typesByHandle;
        private static Dictionary<uint, (string Assembly, int Row)> s_methodsByHandle;

        private static Dictionary<uint, (string, int)> ReverseMap(bool methods)
        {
            var map = new Dictionary<uint, (string, int)>();
            foreach (KeyValuePair<string, (Blob Types, Blob Methods)> assembly in s_handlesByAssembly)
            {
                Blob table = methods ? assembly.Value.Methods : assembly.Value.Types;
                for (int row = 1; row <= table.Length; row++)
                {
                    uint handle = Lookup(table, row);
                    if (handle != 0)
                        map.TryAdd(handle, (assembly.Key, row));
                }
            }
            return map;
        }

        /// <summary>
        /// Lists <paramref name="declaringType"/>'s generic method with metadata handle <paramref name="methodHandle"/>,
        /// instantiated over <paramref name="instantiation"/>, in the invoke map, so MakeGenericMethod(...).Invoke
        /// finds it; the instantiation is compiled on first call. False if the method or instantiation is invalid.
        /// </summary>
        public static bool AddGenericMethodInvokeEntry(MethodTable* declaringType, uint methodHandle, MethodTable** instantiation, int count)
        {
            (string Assembly, int Row) location;
            lock (s_lock)
            {
                EnsureLoaded();
                s_methodsByHandle ??= ReverseMap(methods: true);
                if (!s_methodsByHandle.TryGetValue(methodHandle, out location))
                    return false;
            }
            if (RuntimeTypes.TypeOf(declaringType) is not DefType owner)
                return false;
            EcmaModule module = ExecutionEngine.Context.LoadModule(location.Assembly, throwIfNotFound: false);
            if (module == null)
                return false;
            MethodDesc definition = module.GetMethod(MetadataTokens.MethodDefinitionHandle(location.Row));
            if (!definition.HasInstantiation || definition.Instantiation.Length != count)
                return false;
            var arguments = new TypeDesc[count];
            for (int i = 0; i < count; i++)
            {
                arguments[i] = RuntimeTypes.TypeOf(instantiation[i]);
                if (arguments[i] == null)
                    return false;
            }
            MethodDesc onOwner = owner.HasInstantiation ? owner.FindMethodOnTypeWithMatchingTypicalMethod(definition) : definition;
            MethodDesc method = onOwner.MakeInstantiatedMethod(arguments);
            if (!IsInvokable(method, instantiated: true))
                return false;

            lock (s_lock)
            {
                if (!s_invokeEntries.TryGetValue(owner, out List<InvokeEntry> entries))
                {
                    entries = new List<InvokeEntry>();
                    s_invokeEntries.Add(owner, entries);
                }
                var argumentIndices = new uint[count];
                for (int i = 0; i < count; i++)
                    argumentIndices[i] = FixupIndex(instantiation[i]);
                foreach (InvokeEntry existing in entries)
                {
                    if (existing.MethodInstantiation != null && existing.MethodHandleOffset == (methodHandle & MetadataOffsetMask)
                        && existing.MethodInstantiation.AsSpan().SequenceEqual(argumentIndices))
                        return true;
                }
                bool unboxing = owner.IsValueType && !method.Signature.IsStatic;
                MethodDesc thunk = ExecutionEngine.Context.GetDynamicInvokeThunk(method.Signature, unboxing);
                entries.Add(new InvokeEntry
                {
                    MethodInstantiation = argumentIndices,
                    Flags = InvokeTableFlags.HasEntrypoint | InvokeTableFlags.IsGenericMethod,
                    MethodHandleOffset = methodHandle & MetadataOffsetMask,
                    DeclaringType = FixupIndex(declaringType),
                    EntryPoint = FixupIndex(unboxing ? MethodEntryPoints.UnboxingStub(method) : MethodEntryPoints.EntryPoint(method)),
                    InvokeThunk = FixupIndex(MethodEntryPoints.EntryPoint(thunk)),
                    Hash = (uint)owner.ConvertToCanonForm(CanonicalFormKind.Specific).GetHashCode(),
                });
                s_invokeMapTypeCount = -1;          // rebuilt on the next lookup
                s_invokeMapHasNewEntries = true;
            }
            return true;
        }

        /// <summary>
        /// The MethodTable of the type definition with metadata handle <paramref name="handle"/>, built now if no code
        /// has needed it yet; null if the handle names no type. Reflection asks this for types it meets in metadata
        /// (custom attribute types, <c>Type.GetType</c>), which ILC would have compiled into the image.
        /// </summary>
        public static MethodTable* TypeForMetadata(uint handle)
        {
            (string Assembly, int Row) location;
            lock (s_lock)
            {
                EnsureLoaded();
                s_typesByHandle ??= ReverseMap(methods: false);
                if (!s_typesByHandle.TryGetValue(handle, out location))
                    return null;
            }
            EcmaModule module = ExecutionEngine.Context.LoadModule(location.Assembly, throwIfNotFound: false);
            if (module == null)
                return null;
            var type = (MetadataType)module.GetType(MetadataTokens.TypeDefinitionHandle(location.Row));
            return RuntimeTypes.Get(type);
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

        /// <summary>TypeMap: type definition MethodTable to TypeDefinition handle (ILC's TypeMetadataMapNode).</summary>
        private static void EnsureTypeMap()
        {
            int typeCount = RuntimeTypes.Count;
            if (typeCount == s_typeMapTypeCount || s_metadata.Start == null)
                return;
            s_typeMapTypeCount = typeCount;

            var writer = new NativeWriter();
            var hashtable = new VertexHashtable();
            Section section = writer.NewSection();
            section.Place(hashtable);
            foreach ((MetadataType type, nint methodTable) in RuntimeTypes.TypeDefinitions())
            {
                uint handle = HandleOf(type);
                if (handle == 0)
                    continue;
                Vertex entry = writer.GetTuple(writer.GetUnsignedConstant(FixupIndex((void*)methodTable)), writer.GetUnsignedConstant(handle));
                hashtable.Append((uint)type.GetHashCode(), section.Place(entry));
            }
            s_typeMap = Save(writer);
        }

        /// <summary>
        /// InvokeMap (ILC's ReflectionInvokeMapNode): per invokable method of each type in <see cref="InvokableTypes"/>, its
        /// flags, Method handle (offset part), declaring type, entry point and dynamic invoke thunk, hashed by the
        /// declaring type's canonical form. Methods of a type are listed once, when the type is first seen.
        /// </summary>
        /// <remarks>
        /// Not listed yet: generic methods (entries per instantiation), and virtual-invoke info, so invoking a virtual
        /// method through a base MethodInfo calls the declared implementation.
        /// </remarks>
        private static void EnsureInvokeMap()
        {
            int typeCount = RuntimeTypes.Count;
            if (typeCount == s_invokeMapTypeCount || s_metadata.Start == null)
                return;
            s_invokeMapTypeCount = typeCount;
            int newEntries = 0;

            foreach ((DefType type, nint methodTable) in InvokableTypes())
            {
                if (s_invokeEntries.ContainsKey(type))
                    continue;
                var entries = new List<InvokeEntry>();
                s_invokeEntries.Add(type, entries);
                if (type.IsNullable || HandleOf((MetadataType)type.GetTypeDefinition()) == 0)
                    continue;
                foreach (MethodDesc method in type.GetMethods())
                {
                    if (!IsInvokable(method))
                        continue;
                    uint handle = HandleOf(method);
                    if (handle == 0)
                        continue;
                    bool unboxing = type.IsValueType && !method.Signature.IsStatic;
                    MethodDesc thunk = ExecutionEngine.Context.GetDynamicInvokeThunk(method.Signature, unboxing);
                    var flags = InvokeTableFlags.HasEntrypoint;
                    if (method.IsDefaultConstructor)
                        flags |= InvokeTableFlags.IsDefaultConstructor;
                    entries.Add(new InvokeEntry
                    {
                        Flags = flags,
                        MethodHandleOffset = handle & MetadataOffsetMask,
                        DeclaringType = FixupIndex((void*)methodTable),
                        EntryPoint = FixupIndex(unboxing ? MethodEntryPoints.UnboxingStub(method) : MethodEntryPoints.EntryPoint(method)),
                        InvokeThunk = FixupIndex(MethodEntryPoints.EntryPoint(thunk)),
                        Hash = (uint)type.ConvertToCanonForm(CanonicalFormKind.Specific).GetHashCode(),
                    });
                    newEntries++;
                }
            }

            if (newEntries == 0 && s_invokeMap.Start != null && !s_invokeMapHasNewEntries)
                return;
            s_invokeMapHasNewEntries = false;
            var writer = new NativeWriter();
            var hashtable = new VertexHashtable();
            Section section = writer.NewSection();
            section.Place(hashtable);
            foreach (List<InvokeEntry> entries in s_invokeEntries.Values)
            {
                foreach (InvokeEntry e in entries)
                {
                    Vertex vertex = writer.GetUnsignedConstant((uint)e.Flags);
                    vertex = writer.GetTuple(vertex, writer.GetUnsignedConstant(e.MethodHandleOffset));
                    vertex = writer.GetTuple(vertex, writer.GetUnsignedConstant(e.DeclaringType));
                    vertex = writer.GetTuple(vertex, writer.GetUnsignedConstant(e.EntryPoint));
                    vertex = writer.GetTuple(vertex, writer.GetUnsignedConstant(e.InvokeThunk));
                    if (e.MethodInstantiation != null)
                    {
                        vertex = writer.GetTuple(vertex, writer.GetUnsignedConstant((uint)e.MethodInstantiation.Length));
                        foreach (uint argument in e.MethodInstantiation)
                            vertex = writer.GetTuple(vertex, writer.GetUnsignedConstant(argument));
                    }
                    hashtable.Append(e.Hash, section.Place(vertex));
                }
            }
            s_invokeMap = Save(writer);
        }

        /// <summary>
        /// The types whose methods the invoke map lists: those the app has a <c>System.Type</c> for (member reflection
        /// starts from one), and their base types (inherited members). ILC lists only reflection-rooted methods too;
        /// listing every method of every type costs minutes without hardware virtualisation.
        /// </summary>
        private static List<(DefType Type, nint MethodTable)> InvokableTypes()
        {
            var result = new List<(DefType, nint)>();
            var included = new HashSet<TypeDesc>();
            foreach ((DefType type, nint methodTable) in RuntimeTypes.InstantiatedOrNonGenericTypes())
            {
                if (!RuntimeTypes.HasTypeObject(methodTable))
                    continue;
                for (DefType current = type; current != null && included.Add(current); current = current.BaseType)
                    result.Add((current, (nint)RuntimeTypes.Get(current)));
            }
            return result;
        }

        /// <summary>ILC's MetadataManager.IsMethodSupportedInReflectionInvoke, for the kinds of method the map lists.</summary>
        /// <param name="instantiated">An exact generic method instantiation, listed on request (<see cref="AddGenericMethodInvokeEntry"/>).</param>
        private static bool IsInvokable(MethodDesc method, bool instantiated = false)
        {
            if ((method.HasInstantiation && !instantiated) || method.IsAbstract || method.IsFinalizer || method.IsStaticConstructor
                || method.IsPInvoke || method.IsUnmanagedCallersOnly || method.IsAsync)
                return false;
            if (method.IsConstructor && (method.OwningType.IsDelegate || method.OwningType.IsString))
                return false;
            return true;
        }

        /// <summary>The offset part of a metadata handle (ILC's MetadataManager.MetadataOffsetMask).</summary>
        private const uint MetadataOffsetMask = 0x01FF_FFFF;

        private struct InvokeEntry
        {
            /// <summary>For a generic method instantiation: its type arguments' fixup indices.</summary>
            public uint[] MethodInstantiation;
            public InvokeTableFlags Flags;
            public uint MethodHandleOffset;
            public uint DeclaringType;
            public uint EntryPoint;
            public uint InvokeThunk;
            public uint Hash;
        }

        private static Blob Save(NativeWriter writer)
        {
            var stream = new MemoryStream();
            writer.Save(stream);
            return Copy(stream.GetBuffer(), (int)stream.Length);
        }

        private static Blob Copy(byte[] bytes, int length)
        {
            var start = (byte*)NativeHeap.Allocate((ulong)Math.Max(length, 1));
            if (start == null)
                throw new OutOfMemoryException();
            for (int i = 0; i < length; i++)
                start[i] = bytes[i];
            return new Blob { Start = start, Length = (uint)length };
        }
    }
}
