using System;
using System.Collections.Generic;
using ILCompiler;
using Internal.Runtime;
using Internal.TypeSystem;
using OsNet.Kernel.Memory;
using MethodTable = OsNet.Kernel.Runtime.MethodTable;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// MethodTables for app types, built on first use in NativeAOT's format: the layout ILC emits
    /// (<c>EETypeNode</c>), in the dynamic-type variant NativeAOT's type loader uses, with absolute pointers.
    /// The kernel's runtime (allocator, GC, casting, dispatch) then handles app objects like its own.
    /// </summary>
    /// <remarks>
    /// <para>Layout: [GCDesc] header(24) vtable[] interfaces[] typeManager writableData [dispatchMap] [finalizer]
    /// [genericDefinition genericComposition] dynamicTemplate dynamicFlags
    /// (<c>MethodTable.GetFieldOffset</c> in nativeaot/Common/src/Internal/Runtime/MethodTable.cs).</para>
    /// <para>A MethodTable lives as long as its type's load context: a shared type's for good, an app type's in its
    /// context's type memory until the context is unloaded. A type is registered before its references are filled in, so
    /// cycles (String implements IEquatable&lt;String&gt;) resolve to the table under construction.</para>
    /// <para>Not yet: generic dictionaries. Sealed vtables hold only default interface methods.</para>
    /// </remarks>
    internal static unsafe class RuntimeTypes
    {
        private const int HeaderBytes = 24;

        private static readonly Dictionary<TypeDesc, nint> s_methodTables = new Dictionary<TypeDesc, nint>();
        /// <summary>MethodTable to type; read without the lock (compiled code's helpers ask it on every call).</summary>
        private static readonly AddressMap<TypeDesc> s_types = new AddressMap<TypeDesc>();
        private static int s_typeCount;
        private static readonly Dictionary<TypeDesc, MethodDesc[]> s_vtableSlots = new Dictionary<TypeDesc, MethodDesc[]>();
        private static readonly System.Threading.Lock s_lock = new System.Threading.Lock();

        /// <summary>Shared TypeManagerHandle slot for app types: the app domain's run-time type manager (<see cref="AppReflection"/>).</summary>
        private static void** s_typeManagerIndirection;

        public static MethodTable* Get(TypeDesc type)
        {
            lock (s_lock)
            {
                if (s_methodTables.TryGetValue(type, out nint existing))
                    return (MethodTable*)existing;
            }
            LoadContext owner = LoadContext.Of(type);
            owner.BeginUse();
            Runtime.EngineAllocations allocations = Runtime.EngineAllocations.Enter();
            try
            {
                lock (s_lock)
                    return GetLocked(type);
            }
            finally
            {
                allocations.Exit();
                owner.EndUse();
            }
        }

        /// <summary>The MethodTable built for <paramref name="type"/>; 0 if none was.</summary>
        public static nint TryGetExisting(TypeDesc type)
        {
            lock (s_lock)
                return s_methodTables.TryGetValue(type, out nint existing) ? existing : 0;
        }

        /// <summary>Forgets an unloaded context's types; their MethodTables go with its type memory.</summary>
        public static void Forget(TypeDesc[] types)
        {
            var methodTables = new HashSet<nint>();
            lock (s_lock)
            {
                foreach (TypeDesc type in types)
                {
                    if (s_methodTables.Remove(type, out nint methodTable))
                    {
                        methodTables.Add(methodTable);
                        s_typeCount--;
                    }
                    s_vtableSlots.Remove(type);
                }
            }
            s_types.Remove(methodTables);
        }

        /// <summary>The type a MethodTable built here describes.</summary>
        public static TypeDesc TypeOf(MethodTable* methodTable)
            => s_types.Get((nint)methodTable) ?? throw new InvalidOperationException("not an app MethodTable");

        /// <summary>The type a MethodTable built here describes; null for another (the kernel image's).</summary>
        public static TypeDesc TryTypeOf(MethodTable* methodTable) => s_types.Get((nint)methodTable);

        /// <summary>
        /// Forgets what is left of an unloaded isolated universe: vtable layouts computed for its types that never got a
        /// MethodTable. Its MethodTables went with its context (<see cref="Forget"/>).
        /// </summary>
        public static void ForgetUniverse(AppTypeSystemContext universe)
        {
            var methodTables = new HashSet<nint>();
            lock (s_lock)
            {
                var stale = new List<TypeDesc>();
                foreach (TypeDesc type in s_vtableSlots.Keys)
                {
                    if (type.Context == universe)
                        stale.Add(type);
                }
                foreach (TypeDesc type in stale)
                    s_vtableSlots.Remove(type);
                stale.Clear();
                foreach (KeyValuePair<TypeDesc, nint> entry in s_methodTables)
                {
                    if (entry.Key.Context == universe)
                    {
                        stale.Add(entry.Key);
                        methodTables.Add(entry.Value);
                    }
                }
                foreach (TypeDesc type in stale)
                {
                    s_methodTables.Remove(type);
                    s_typeCount--;
                }
            }
            s_types.Remove(methodTables);
        }

        /// <summary>
        /// MethodTable of the object holding <paramref name="type"/>'s GC statics (or one thread's GC thread statics):
        /// no slots, a GCDesc over the static reference fields (ILC's GC static EEType). Field offsets already count
        /// the MethodTable pointer.
        /// </summary>
        public static MethodTable* GCStaticsHolder(MetadataType type, bool threadStatics)
        {
            lock (s_lock)
            {
                GCPointerMap map = threadStatics ? GCPointerMap.FromThreadStaticLayout(type) : GCPointerMap.FromStaticLayout(type);
                int fieldBytes = threadStatics ? type.ThreadGcStaticFieldSize.AsInt : type.GCStaticFieldSize.AsInt;
                int baseSize = Math.Max(3 * sizeof(void*), (sizeof(void*) + fieldBytes + 7) & ~7);
                bool hasPointers = map.NumSeries != 0;
                int gcDescBytes = hasPointers ? (map.NumSeries * 2 + 1) * sizeof(void*) : 0;
                int bytes = gcDescBytes + HeaderBytes + 4 * sizeof(void*);
                LoadContext owner = LoadContext.Of(type);
                byte* block = owner.AllocateTypeMemory((ulong)bytes);
                byte* mt = block + gcDescBytes;
                if (hasPointers)
                {
                    var writer = new GCDescWriter(block, gcDescBytes);
                    GCDescEncoder.EncodeStandardGCDesc(ref writer, map, baseSize, 0);
                }
                // Collectible in a collectible context: a holder kept from outside (a stale stack word) marks the context's
                // keeper as an object of its types does, or the context would go with the holder still live (Tech-Debt C34).
                *(uint*)mt = ((uint)EETypeElementType.Class << (int)EETypeFlags.ElementTypeShift)
                    | (hasPointers ? (uint)EETypeFlags.HasPointersFlag : 0)
                    | (uint)EETypeFlags.IsDynamicTypeFlag
                    | (owner.IsCollectible ? ContextCollector.CollectibleFlag : 0);
                *(uint*)(mt + 4) = (uint)baseSize;
                *(void**)(mt + 8) = null;                               // no base type: not a delegate (ContextCollector.KeeperOf)
                void** cursor = (void**)(mt + HeaderBytes);
                *cursor++ = TypeManagerIndirection();
                *cursor++ = owner.AllocateTypeMemory(16);
                return (MethodTable*)mt;
            }
        }

        /// <summary>Byte offset of <paramref name="method"/>'s vtable slot from the start of the MethodTable.</summary>
        public static int VTableSlotOffset(MethodDesc method)
        {
            lock (s_lock)
            {
                MethodDesc slotDefinition = MetadataVirtualMethodAlgorithm.FindSlotDefiningMethodForVirtualMethod(method);
                MethodDesc[] slots = VirtualSlots(slotDefinition.OwningType.GetClosestDefType());
                int index = Array.IndexOf(slots, slotDefinition);
                if (index < 0)
                    throw new InvalidOperationException("no vtable slot for " + method.ToString());
                return HeaderBytes + index * sizeof(void*);
            }
        }

        private static MethodTable* GetLocked(TypeDesc type)
        {
            if (s_methodTables.TryGetValue(type, out nint existing))
                return (MethodTable*)existing;
            // __Canon itself has one (ILC's CanonicalEETypeNode): runtime code takes typeof(__Canon).
            if ((type.IsCanonicalSubtype(CanonicalFormKind.Any) && !type.IsCanonicalDefinitionType(CanonicalFormKind.Any)) || type.IsRuntimeDeterminedSubtype)
                throw new NotSupportedException("shared generic types have no MethodTable: " + type.ToString());
            return type.IsGenericDefinition ? BuildGenericDefinition(type) : Build(type);
        }

        private static MethodTable* Build(TypeDesc type)
        {
            LoadContext owner = LoadContext.Of(type);
            bool hasInstances = !type.IsInterface && (type.IsDefType || type.IsArray);
            var continuation = type as AsyncContinuationType;
            GCPointerMap continuationMap = continuation != null ? ContinuationLayout.PointerMap(continuation) : default;
            int gcDescBytes = continuation != null ? (continuationMap.NumSeries * 2 + 1) * sizeof(void*)
                : hasInstances ? GCDescEncoder.GetGCDescSize(type) : 0;
            MethodDesc[] slots = type.IsDefType || type.IsArray ? VirtualSlots(type.GetClosestDefType()) : Array.Empty<MethodDesc>();
            int emittedSlots = type.IsInterface ? (HasGenericDictionarySlot(type) ? 1 : 0) : slots.Length;
            DefType[] interfaces = type.IsDefType || type.IsArray ? type.RuntimeInterfaces : Array.Empty<DefType>();
            bool generic = type.HasInstantiation;
            bool finalizable = type.HasFinalizer;
            bool hasDispatchMap = !type.IsInterface && interfaces.Length != 0;
            DefType implementation = type.IsDefType || type.IsArray ? type.GetClosestDefType() : null;
            var sealedSlots = new List<MethodDesc>();
            void* dispatchMap = hasDispatchMap ? BuildDispatchMap(owner, implementation, interfaces, slots, sealedSlots, includeBaseImplementations: type.IsArray) : null;
            bool hasSealedSlots = sealedSlots.Count != 0;

            int optionalSlots = 2 + (hasDispatchMap ? 1 : 0) + (finalizable ? 1 : 0) + (hasSealedSlots ? 1 : 0) + (generic ? 2 : 0) + 2;
            int bytes = gcDescBytes + HeaderBytes + (emittedSlots + interfaces.Length + optionalSlots) * sizeof(void*);
            byte* block = owner.AllocateTypeMemory((ulong)bytes);
            byte* mt = block + gcDescBytes;
            Register(type, mt, owner);

            if (gcDescBytes != 0)
            {
                var writer = new GCDescWriter(block, gcDescBytes);
                if (continuation != null)
                    GCDescEncoder.EncodeStandardGCDesc(ref writer, continuationMap, EETypeBuilderHelpers.ComputeBaseSize(type), 0);
                else
                    GCDescEncoder.EncodeGCDesc(ref writer, type);
            }

            uint flags = EETypeBuilderHelpers.ComputeFlags(type) | (uint)EETypeFlags.IsDynamicTypeFlag;
            // The GC asks ContextCollector about the objects of collectible types: delegates always (their code may be
            // an unloading app's), an unloading context's types (built while the engine works for it).
            // And reflection's objects, which name types by raw handle: a Type keeps its type's context, as in CoreCLR (a
            // Type or MethodInfo cached in a shared library's dictionary is the usual holder).
            bool reflectionType = ContextCollector.HoldsTypeHandles(type);
            if (type.IsDelegate || reflectionType || owner.State == LoadContextState.Unloading)
                flags |= ContextCollector.CollectibleFlag;
            if (hasDispatchMap)
                flags |= (uint)EETypeFlags.HasDispatchMap;
            if (hasSealedSlots)
                flags |= (uint)EETypeFlags.HasSealedVTableEntriesFlag;
            if (type.IsArray)
                flags |= (ushort)((ArrayType)type).ElementType.GetElementSize().AsInt;
            else if (type.IsString)
                flags |= sizeof(char);
            else
                flags |= EETypeBuilderHelpers.ComputeFlagsEx(type);

            *(uint*)mt = flags;
            *(uint*)(mt + 4) = (uint)EETypeBuilderHelpers.ComputeBaseSize(type);
            TypeDesc related = type.IsParameterizedType ? ((ParameterizedType)type).ParameterType : type.BaseType;
            *(MethodTable**)(mt + 8) = related == null ? null : GetLocked(related);
            *(ushort*)(mt + 16) = checked((ushort)emittedSlots);
            *(ushort*)(mt + 18) = checked((ushort)interfaces.Length);
            *(int*)(mt + 20) = type.GetHashCode();

            void** cursor = (void**)(mt + HeaderBytes);
            for (int i = 0; i < emittedSlots; i++)
                *cursor++ = slots[i] == null || type.IsInterface ? null : SlotTarget(implementation, slots[i]);
            for (int i = 0; i < interfaces.Length; i++)
                *cursor++ = GetLocked(interfaces[i]);

            *cursor++ = TypeManagerIndirection();
            *cursor++ = owner.AllocateTypeMemory(16);                    // writable data
            if (hasDispatchMap)
                *cursor++ = dispatchMap;
            if (finalizable)
                *cursor++ = MethodEntryPoints.EntryPoint(type.GetFinalizer());
            if (hasSealedSlots)
                *cursor++ = BuildSealedVTable(owner, sealedSlots);
            if (generic)
            {
                *cursor++ = GetLocked(type.GetTypeDefinition());
                *cursor++ = GenericComposition(owner, type.Instantiation);
            }
            *cursor++ = null;                                           // dynamic template type
            *cursor++ = null;                                           // dynamic type flags
            if (reflectionType)
            {
                ContextCollector.RegisterHandleHolder((MethodTable*)mt);
                if (type is MetadataType { Name: var typeName } runtimeType && typeName.StringEquals("RuntimeType") && owner == ExecutionEngine.Context.Shared
                    && runtimeType.GetField("_pUnderlyingEEType"u8) is { } handleField)
                {
                    s_runtimeTypeHandleOffset = handleField.Offset.AsInt;
                    s_runtimeType = (MethodTable*)mt;
                }
            }
            return (MethodTable*)mt;
        }

        private static void Register(TypeDesc type, byte* mt, LoadContext owner)
        {
            s_methodTables.Add(type, (nint)mt);
            s_types.GetOrAdd((nint)mt, type);
            s_typeCount++;
            owner.Record(type);
        }

        /// <summary>
        /// The MethodTable of an open generic type: kind GenericTypeDefEEType, the parameter count in the base
        /// size field, no slots.
        /// </summary>
        private static MethodTable* BuildGenericDefinition(TypeDesc type)
        {
            bool variance = type.HasVariance;
            int bytes = HeaderBytes + (2 + (variance ? 1 : 0) + 2) * sizeof(void*);
            LoadContext owner = LoadContext.Of(type);
            byte* mt = owner.AllocateTypeMemory((ulong)bytes);
            Register(type, mt, owner);

            *(uint*)mt = EETypeBuilderHelpers.ComputeFlags(type) | (uint)EETypeFlags.IsDynamicTypeFlag;
            *(uint*)(mt + 4) = (uint)type.Instantiation.Length;
            *(int*)(mt + 20) = type.GetHashCode();
            void** cursor = (void**)(mt + HeaderBytes);
            *cursor++ = TypeManagerIndirection();
            *cursor++ = owner.AllocateTypeMemory(16);
            if (variance)
            {
                Instantiation parameters = type.Instantiation;
                byte* varianceInfo = owner.AllocateTypeMemory((ulong)parameters.Length);
                for (int i = 0; i < parameters.Length; i++)
                    varianceInfo[i] = (byte)((GenericParameterDesc)parameters[i]).Variance;
                *cursor++ = varianceInfo;
            }
            return (MethodTable*)mt;
        }

        /// <summary>Index of <paramref name="interfaceMethod"/> among its interface's slots: the slot a dispatch cell names.</summary>
        public static int InterfaceSlot(MethodDesc interfaceMethod)
        {
            lock (s_lock)
            {
                int slot = Array.IndexOf(VirtualSlots((DefType)interfaceMethod.OwningType), interfaceMethod);
                if (slot < 0)
                    throw new InvalidOperationException("no interface slot for " + interfaceMethod.ToString());
                return slot;
            }
        }

        /// <summary>
        /// The map from (interface index, interface slot) to implementation slot that interface dispatch searches, as
        /// ILC's InterfaceDispatchMapNode emits it: { standard, default, static, static default counts } then
        /// { ushort interfaceIndex, interfaceSlot, implSlot } entries, standard before default. A default interface
        /// method's implSlot indexes the sealed vtable (after the vtable's slots), into which it is appended to
        /// <paramref name="sealedSlots"/>; reabstracted and ambiguous (diamond) ones get the special slots.
        /// </summary>
        /// <param name="includeBaseImplementations">
        /// Also map interfaces a base type implements. Arrays need it: the runtime continues an array's search at
        /// the kernel's own System.Array (GetArrayEEType in an in-place runtime), not the app's.
        /// </param>
        private static void* BuildDispatchMap(LoadContext owner, DefType type, DefType[] interfaces, MethodDesc[] vtable, List<MethodDesc> sealedSlots, bool includeBaseImplementations)
        {
            var standard = new List<ushort>();
            var defaults = new List<ushort>();
            for (int interfaceIndex = 0; interfaceIndex < interfaces.Length; interfaceIndex++)
            {
                MethodDesc[] interfaceSlots = VirtualSlots(interfaces[interfaceIndex]);
                for (int interfaceSlot = 0; interfaceSlot < interfaceSlots.Length; interfaceSlot++)
                {
                    MethodDesc declaration = interfaceSlots[interfaceSlot];
                    if (declaration == null || declaration.Signature.IsStatic)
                        continue;
                    MethodDesc implementation = type.ResolveInterfaceMethodToVirtualMethodOnType(declaration);
                    for (DefType baseType = type.BaseType; implementation == null && includeBaseImplementations && baseType != null; baseType = baseType.BaseType)
                        implementation = baseType.ResolveInterfaceMethodToVirtualMethodOnType(declaration);
                    if (implementation != null)
                    {
                        if (!implementation.IsVirtual)
                            continue;
                        int implSlot = Array.IndexOf(vtable, MetadataVirtualMethodAlgorithm.FindSlotDefiningMethodForVirtualMethod(implementation));
                        if (implSlot >= 0)
                            AddEntry(standard, interfaceIndex, interfaceSlot, implSlot);
                        continue;
                    }

                    switch (type.ResolveInterfaceMethodToDefaultImplementationOnType(declaration, out MethodDesc defaultImplementation))
                    {
                        case DefaultInterfaceMethodResolution.DefaultImplementation:
                            AddEntry(defaults, interfaceIndex, interfaceSlot, vtable.Length + sealedSlots.Count);
                            sealedSlots.Add(defaultImplementation);
                            break;
                        case DefaultInterfaceMethodResolution.Reabstraction:
                            AddEntry(defaults, interfaceIndex, interfaceSlot, SpecialSlotReabstraction);
                            break;
                        case DefaultInterfaceMethodResolution.Diamond:
                            AddEntry(defaults, interfaceIndex, interfaceSlot, SpecialSlotDiamond);
                            break;
                    }
                }
            }
            int entries = standard.Count + defaults.Count;
            var map = (ushort*)owner.AllocateTypeMemory((ulong)((4 + Math.Max(entries, 3)) * sizeof(ushort)));
            map[0] = (ushort)(standard.Count / 3);
            map[1] = (ushort)(defaults.Count / 3);
            for (int i = 0; i < standard.Count; i++)
                map[4 + i] = standard[i];
            for (int i = 0; i < defaults.Count; i++)
                map[4 + standard.Count + i] = defaults[i];
            return map;
        }

        /// <summary>SpecialDispatchMapSlot (Common/Internal/Runtime/RuntimeConstants.cs).</summary>
        private const int SpecialSlotDiamond = 0xFFFE;
        private const int SpecialSlotReabstraction = 0xFFFF;

        private static void AddEntry(List<ushort> entries, int interfaceIndex, int interfaceSlot, int implSlot)
        {
            entries.Add(checked((ushort)interfaceIndex));
            entries.Add(checked((ushort)interfaceSlot));
            entries.Add(checked((ushort)implSlot));
        }

        /// <summary>
        /// The sealed vtable: 32-bit pointers relative to each entry (MethodTable.GetSealedVirtualSlot reads them
        /// relative even for dynamic types), so it lives in the code heap, within reach of the entry points.
        /// </summary>
        private static void* BuildSealedVTable(LoadContext owner, List<MethodDesc> methods)
        {
            byte* writable = owner.AllocateCode((ulong)(methods.Count * sizeof(int)), sizeof(int), out byte* table);
            for (int i = 0; i < methods.Count; i++)
            {
                long delta = (long)MethodEntryPoints.EntryPoint(methods[i]) - (long)(table + i * sizeof(int));
                ((int*)writable)[i] = checked((int)delta);
            }
            return table;
        }

        /// <summary>One argument: the argument's MethodTable itself; more: a pointer to a list of them.</summary>
        private static void* GenericComposition(LoadContext owner, Instantiation instantiation)
        {
            if (instantiation.Length == 1)
                return GetLocked(instantiation[0]);
            var list = (MethodTable**)owner.AllocateTypeMemory((ulong)(instantiation.Length * sizeof(void*)));
            for (int i = 0; i < instantiation.Length; i++)
                list[i] = GetLocked(instantiation[i]);
            return list;
        }

        private static void* SlotTarget(DefType implementationType, MethodDesc slot)
        {
            MethodDesc implementation = implementationType.FindVirtualFunctionTargetMethodOnObjectType(slot);
            if (implementation == null || implementation.IsAbstract)
                return null;
            return implementation.OwningType.IsValueType
                ? MethodEntryPoints.UnboxingStub(implementation)
                : MethodEntryPoints.EntryPoint(implementation);
        }

        /// <summary>
        /// The vtable of <paramref name="type"/> as ILC lays it out (EETypeNode.OutputVirtualSlots, VTableSliceNode):
        /// the base type's slots, then a generic dictionary slot if the type has one (null entry), then the slots
        /// the type itself introduces. Generic virtual methods and Object.Finalize get no slot. For an interface
        /// this numbers its methods for dispatch; its MethodTable holds only the dictionary slot.
        /// </summary>
        private static MethodDesc[] VirtualSlots(DefType type)
        {
            if (s_vtableSlots.TryGetValue(type, out MethodDesc[] cached))
                return cached;
            var slots = new List<MethodDesc>();
            if (type.BaseType != null)
                slots.AddRange(VirtualSlots(type.BaseType));
            if (HasGenericDictionarySlot(type))
                slots.Add(null);
            foreach (MethodDesc method in type.EnumAllVirtualSlots())
            {
                if (method.HasInstantiation || method.OwningType != type)
                    continue;
                if (type.IsObject && method.Name.StringEquals("Finalize"))
                    continue;
                slots.Add(method);
            }
            MethodDesc[] result = slots.ToArray();
            s_vtableSlots.Add(type, result);
            return result;
        }

        /// <summary>As ILC (VirtualMethodCallHelper.HasGenericDictionarySlot): generic interfaces always, classes when shared.</summary>
        private static bool HasGenericDictionarySlot(TypeDesc type)
        {
            if (type.IsInterface)
                return type.HasInstantiation;
            return type.HasInstantiation
                && (type.ConvertToCanonForm(CanonicalFormKind.Specific) != type || type.IsCanonicalSubtype(CanonicalFormKind.Any));
        }

        private static void** TypeManagerIndirection()
        {
            if (s_typeManagerIndirection == null)
            {
                s_typeManagerIndirection = (void**)NativeHeap.AllocateZeroed((ulong)sizeof(void*));
                *s_typeManagerIndirection = AppReflection.TypeManager;
            }
            return s_typeManagerIndirection;
        }

        /// <summary>Number of MethodTables built so far, less those of unloaded contexts.</summary>
        public static int Count
        {
            get
            {
                lock (s_lock)
                    return s_typeCount;
            }
        }

        /// <summary>
        /// Whether the app world has created the <c>System.Type</c> of <paramref name="methodTable"/>: CoreLib caches it
        /// in the first word of the MethodTable's writable data (Type.GetTypeFromMethodTable).
        /// </summary>
        public static bool HasTypeObject(nint methodTable)
        {
            void** writableData = WritableData(methodTable);
            return writableData != null && *writableData != null;
        }

        private static void** WritableData(nint methodTable)
        {
            var mt = (byte*)methodTable;
            int slots = *(ushort*)(mt + 16);
            int interfaces = *(ushort*)(mt + 18);
            return *(void***)(mt + HeaderBytes + (slots + interfaces) * sizeof(void*) + sizeof(void*));
        }

        /// <summary>The trusted universe's <c>System.RuntimeType</c> and the offset of its <c>_pUnderlyingEEType</c>.</summary>
        private static MethodTable* s_runtimeType;
        private static int s_runtimeTypeHandleOffset;
        private static readonly System.Threading.Lock s_typeObjectLock = new System.Threading.Lock();

        /// <summary>
        /// OsNetApps_CollectibleTypeObject: the <c>System.Type</c> of a MethodTable in a collectible context, made the first
        /// time on the GC heap (pinned, as CoreLib caches it in the MethodTable's writable data) and rooted by the context's
        /// keeper, instead of on CoreLib's frozen heap: a frozen Type keeps nothing alive, and a Type held after its
        /// context was reclaimed named freed memory. A GC-heap Type keeps its context as any reference to it does in CoreCLR
        /// (ContextCollector's handle holders). Null for a MethodTable that is not a collectible context's.
        /// </summary>
        public static void* CollectibleTypeObject(MethodTable* methodTable)
        {
            if (s_runtimeType == null || TypeHeap.OwnerOf((nint)methodTable) is var owner && owner == 0
                || LoadContext.Find(owner) is not { IsCollectible: true, IsIsolated: false } context)
                return null;
            void** writableData = WritableData((nint)methodTable);
            if (writableData == null)
                return null;
            lock (s_typeObjectLock)
            {
                if (*writableData != null)
                    return *writableData;
                void* type = Runtime.GcHeap.AllocatePinned(s_runtimeType);
                // Runtime bookkeeping, not the app's allocation: CoreLib's frozen Types were never counted, and an
                // allocation-free measurement whose window makes a Type's first use would count it (vkcompute bench).
                Threading.Scheduler.Current->AllocContext.BytesUoh -= s_runtimeType->BaseSize;
                *(MethodTable**)((byte*)type + s_runtimeTypeHandleOffset) = methodTable;
                context.AddStaticRoot(type);
                System.Threading.Interlocked.Exchange(ref *(nint*)writableData, (nint)type);
                return type;
            }
        }

        /// <summary>Every class, struct or interface with a MethodTable so far, other than open generic definitions.</summary>
        public static List<(DefType Type, nint MethodTable)> InstantiatedOrNonGenericTypes()
        {
            var result = new List<(DefType, nint)>();
            lock (s_lock)
            {
                foreach (KeyValuePair<TypeDesc, nint> entry in s_methodTables)
                {
                    if (entry.Key is DefType type && !type.IsGenericDefinition)
                        result.Add((type, entry.Value));
                }
            }
            return result;
        }

        /// <summary>Every type definition (non-generic, or an open generic definition) with a MethodTable so far.</summary>
        public static List<(MetadataType Type, nint MethodTable)> TypeDefinitions()
        {
            var result = new List<(MetadataType, nint)>();
            lock (s_lock)
            {
                foreach (KeyValuePair<TypeDesc, nint> entry in s_methodTables)
                {
                    if (entry.Key.IsTypeDefinition && entry.Key is MetadataType definition)
                        result.Add((definition, entry.Value));
                }
            }
            return result;
        }

        /// <summary>Writes GCDescEncoder output into the bytes just before the MethodTable.</summary>
        private struct GCDescWriter : ITargetBinaryWriter
        {
            private readonly byte* _start;
            private readonly int _capacity;
            private int _count;

            public GCDescWriter(byte* start, int capacity)
            {
                _start = start;
                _capacity = capacity;
                _count = 0;
            }

            public int CountBytes => _count;
            public int TargetPointerSize => sizeof(void*);

            public void EmitNaturalInt(int value)
            {
                if (_count + sizeof(long) > _capacity)
                    throw new InvalidOperationException("GCDesc larger than computed");
                *(long*)(_start + _count) = value;
                _count += sizeof(long);
            }

            public void EmitHalfNaturalInt(short value)
            {
                if (_count + sizeof(int) > _capacity)
                    throw new InvalidOperationException("GCDesc larger than computed");
                *(int*)(_start + _count) = value;
                _count += sizeof(int);
            }
        }
    }
}
