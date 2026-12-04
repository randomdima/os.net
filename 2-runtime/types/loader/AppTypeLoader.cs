using System;
using Internal.IL;
using Internal.IL.Stubs;
using Internal.TypeSystem;
using MethodTable = OsNet.Kernel.Runtime.MethodTable;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// Types made at run time for the app world, and NativeAOT's type loader adjusted to a world without shared
    /// generic code. The type loader would build types from template
    /// MethodTables that ILC emits and os.net does not have, and would duplicate types the engine already built;
    /// instead its construction entry points compile to calls into <c>OsNet.Runtime.TypeServices</c>, which asks
    /// the engine (<see cref="MakeType"/>, <see cref="MakeGenericType"/>) for the one MethodTable of each type.
    /// </summary>
    internal static unsafe class AppTypeLoader
    {
        private static readonly string[] s_redirected =
        {
            "TryGetArrayTypeForElementType",
            "TryGetPointerTypeForTargetType",
            "TryGetByRefTypeForTargetType",
            "TryGetConstructedGenericTypeForComponents",
        };

        /// <summary>
        /// IL for <c>TypeLoaderEnvironment</c>'s type construction methods: forwards the arguments (not <c>this</c>)
        /// to the <c>TypeServices</c> method of the same name and shape. For <c>TryGetNamedTypeForMetadata</c>, passes the
        /// metadata handle on (<see cref="TypeForMetadata"/>). Null for every other method.
        /// </summary>
        public static MethodIL TryGetRedirectedIL(MethodDesc method)
        {
            if (method.OwningType is not MetadataType owner)
                return null;
            if (owner.Namespace.StringEquals("Internal.Reflection.Execution") && owner.Name.StringEquals("ExecutionEnvironmentImplementation"))
            {
                if (method.Name.StringEquals("TryGetMethodForOriginalLdFtnResult") && method.Signature.Length == 4)
                    return MethodForAddressIL(method, "TryGetMethodForAddress");
                if (method.Name.StringEquals("TryGetMethodForStartAddress") && method.Signature.Length == 3)
                    return MethodForAddressIL(method, "TryGetMethodForStartAddress");
                return null;
            }
            if (owner.Name.StringEquals("UnificationKey") && method.Name.StringEquals("Equals") && method.Signature.Length == 1 && method.Signature[0] == owner
                && owner.ContainingType is MetadataType { Name: var keyOwner, Namespace: var keyNamespace }
                && keyOwner.StringEquals("NativeFormatRuntimeNamedTypeInfo") && keyNamespace.StringEquals("System.Reflection.Runtime.TypeInfos.NativeFormat"))
                return NamedTypeKeyEqualsIL(method, owner);
            if (owner.Name.StringEquals("RuntimeAssemblyInfo") && owner.Namespace.StringEquals("System.Reflection.Runtime.Assemblies")
                && method.Name.StringEquals("GetTypeCoreCaseSensitive") && method.Signature.Length == 1)
                return UncachedTypeByNameIL(method, owner);
            if (!owner.Namespace.StringEquals("Internal.Runtime.TypeLoader"))
                return null;
            if (owner.Name.StringEquals("CanonicallyEquivalentEntryLocator") && method.Name.StringEquals("IsCanonicallyEquivalent"))
                return ExactEquivalenceIL(method, owner);
            if (owner.Name.StringEquals("ModuleList") && method.Name.StringEquals("EnumerateModules") && method.Signature.IsStatic && method.Signature.Length == 0)
                return EnumerateModulesIL(method, owner);
            if (!owner.Name.StringEquals("TypeLoaderEnvironment"))
                return null;
            if (method.Signature.IsStatic)
            {
                if (method.Name.StringEquals("TryGetNamedTypeForMetadata") && method.Signature.Length == 2)
                    return NamedTypeForMetadataIL(method);
                if (method.Name.StringEquals("TryGetMethodInvokeMetadata") && method.Signature.Length == 4)
                    return MethodInvokeMetadataIL(method, owner);
                if (method.Name.StringEquals("TryGetMetadataForNamedType") && method.Signature.Length == 2)
                    return MetadataForNamedTypeIL(method);
                if (method.Name.StringEquals("TryGetFieldAccessMetadataFromFieldAccessMap") && method.Signature.Length == 3)
                    return FieldAccessMetadataIL(method);
                if (method.Name.StringEquals("GetStaticClassConstructionContext") && method.Signature.Length == 1)
                    return ForwardArgumentsIL(method, TypeServicesMethod(Universes.Of(method), "StaticClassConstructionContext"));
                return null;
            }
            if (method.Name.StringEquals("CanInstantiationsShareCode") && method.Signature.Length == 3)
                return ExactInstantiationsIL(method);
            if (method.Name.StringEquals("TryGetNonGcStaticFieldData") && method.Signature.Length == 1)
                return ForwardArgumentsIL(method, TypeServicesMethod(Universes.Of(method), "NonGCStaticBase"));
            if (method.Name.StringEquals("TryGetGcStaticFieldData") && method.Signature.Length == 1)
                return ForwardArgumentsIL(method, TypeServicesMethod(Universes.Of(method), "GCStaticSlot"));
            if (method.Name.StringEquals("TryGetDefaultConstructorForType") && method.Signature.Length == 1
                && method.Signature[0] is MetadataType { Name: var parameterName } && parameterName.StringEquals("RuntimeTypeHandle"))
                return ForwardArgumentsIL(method, TypeServicesMethod(Universes.Of(method), "DefaultConstructor"));
            string name = Array.Find(s_redirected, candidate => method.Name.StringEquals(candidate));
            if (name == null)
                return null;
            return ForwardArgumentsIL(method, TypeServicesMethod(Universes.Of(method), name));
        }

        /// <summary>IL for a method that passes its arguments (not <c>this</c>) to the static <paramref name="target"/> and returns its result.</summary>
        private static MethodIL ForwardArgumentsIL(MethodDesc method, MethodDesc target)
        {
            if (target == null || target.Signature.Length != method.Signature.Length)
                return null;
            var emitter = new ILEmitter();
            ILCodeStream code = emitter.NewCodeStream();
            int first = method.Signature.IsStatic ? 0 : 1;
            for (int i = first; i < first + method.Signature.Length; i++)
                code.EmitLdArg(i);
            code.Emit(ILOpcode.call, emitter.NewToken(target));
            code.Emit(ILOpcode.ret);
            return emitter.Link(method);
        }

        /// <summary>
        /// <c>CanonicallyEquivalentEntryLocator.IsCanonicallyEquivalent(other)</c> as <c>_typeToFind.Equals(other)</c>.
        /// Mapping-table entries name exact types here (every instantiation is compiled on its own); matching them
        /// up to canonical form, as for ILC's shared code, would pick another instantiation's entry, e.g. invoke
        /// <c>Foo&lt;string&gt;</c>'s constructor for a <c>Foo&lt;List&lt;string&gt;&gt;</c>.
        /// </summary>
        /// <summary>
        /// <c>NativeFormatRuntimeNamedTypeInfo.UnificationKey.Equals(UnificationKey)</c> comparing the type handle too
        /// (Tech-Debt C34, S33). Upstream unifies a named type by metadata reader and handle alone, and only asserts that the
        /// handles agree: NativeAOT has one type per definition. On os.net an app run again gets new MethodTables for the
        /// same definitions, and without the handle in the key, reflection would serve the new run the old run's type,
        /// with its MethodTable and code, which are freed once its context is reclaimed.
        /// </summary>
        private static MethodIL NamedTypeKeyEqualsIL(MethodDesc method, MetadataType key)
        {
            FieldDesc reader = key.GetField("<Reader>k__BackingField"u8);
            FieldDesc definition = key.GetField("<TypeDefinitionHandle>k__BackingField"u8);
            FieldDesc typeHandle = key.GetField("<TypeHandle>k__BackingField"u8);
            if (reader == null || definition == null || typeHandle == null)
                return null;
            TypeDesc boolean = method.Context.GetWellKnownType(WellKnownType.Boolean);
            MethodDesc definitionEquals = definition.FieldType.GetMethod("Equals"u8, new MethodSignature(MethodSignatureFlags.None, 0, boolean, [definition.FieldType]));
            MethodDesc handleEquals = typeHandle.FieldType.GetMethod("Equals"u8, new MethodSignature(MethodSignatureFlags.None, 0, boolean, [typeHandle.FieldType]));
            if (definitionEquals == null || handleEquals == null)
                return null;
            var emitter = new ILEmitter();
            ILCodeStream code = emitter.NewCodeStream();
            ILCodeLabel different = emitter.NewCodeLabel();
            foreach ((FieldDesc field, MethodDesc equals) in new[] { (definition, definitionEquals), (typeHandle, handleEquals) })
            {
                code.EmitLdArg(0);
                code.Emit(ILOpcode.ldflda, emitter.NewToken(field));
                code.EmitLdArga(1);
                code.Emit(ILOpcode.ldfld, emitter.NewToken(field));
                code.Emit(ILOpcode.call, emitter.NewToken(equals));
                code.Emit(ILOpcode.brfalse, different);
            }
            code.EmitLdArg(0);
            code.Emit(ILOpcode.ldfld, emitter.NewToken(reader));
            code.EmitLdArga(1);
            code.Emit(ILOpcode.ldfld, emitter.NewToken(reader));
            code.Emit(ILOpcode.ceq);
            code.Emit(ILOpcode.ret);
            code.EmitLabel(different);
            code.EmitLdc(0);
            code.Emit(ILOpcode.ret);
            return emitter.Link(method);
        }

        /// <summary>
        /// <c>RuntimeAssemblyInfo.GetTypeCoreCaseSensitive(string)</c> as <c>UncachedGetTypeCoreCaseSensitive(string)</c>
        /// (Type.GetType, Assembly.GetType). Upstream caches each assembly's types by name for the process; on os.net an app
        /// run again would be served the old run's type by name, whose MethodTable and code are freed once its context is
        /// reclaimed. The named-type unifier still caches each run's types (<see cref="NamedTypeKeyEqualsIL"/>).
        /// </summary>
        private static MethodIL UncachedTypeByNameIL(MethodDesc method, MetadataType assembly)
        {
            MethodDesc uncached = assembly.GetMethod("UncachedGetTypeCoreCaseSensitive"u8, method.Signature);
            if (uncached == null)
                return null;
            var emitter = new ILEmitter();
            ILCodeStream code = emitter.NewCodeStream();
            code.EmitLdArg(0);
            code.EmitLdArg(1);
            code.Emit(ILOpcode.callvirt, emitter.NewToken(uncached));
            code.Emit(ILOpcode.ret);
            return emitter.Link(method);
        }

        /// <summary>
        /// <c>static NativeFormatModuleInfoEnumerable ModuleList.EnumerateModules()</c> bringing the module list up to the
        /// universe's resource modules first (<see cref="AppResources.Sync"/>), then as upstream:
        /// <code>
        /// ModuleList list = Instance;
        /// TypeServices.SyncModules();
        /// return new NativeFormatModuleInfoEnumerable(list._loadedModuleMap, default(TypeManagerHandle));
        /// </code>
        /// </summary>
        private static MethodIL EnumerateModulesIL(MethodDesc method, MetadataType moduleList)
        {
            MethodDesc instance = moduleList.GetMethod("get_Instance"u8, null);
            FieldDesc loadedMap = moduleList.GetField("_loadedModuleMap"u8);
            MethodDesc enumerable = (method.Signature.ReturnType as MetadataType)?.GetMethod(".ctor"u8, null);
            MethodDesc sync = TypeServicesMethod(Universes.Of(method), "SyncModules");
            if (instance == null || loadedMap == null || enumerable == null || enumerable.Signature.Length != 2 || sync == null)
                return null;
            var emitter = new ILEmitter();
            ILCodeStream code = emitter.NewCodeStream();
            Internal.IL.Stubs.ILLocalVariable noPreference = emitter.NewLocal(enumerable.Signature[1]);
            code.Emit(ILOpcode.call, emitter.NewToken(instance));
            code.Emit(ILOpcode.call, emitter.NewToken(sync));
            code.Emit(ILOpcode.ldfld, emitter.NewToken(loadedMap));
            code.EmitLdLoca(noPreference);
            code.Emit(ILOpcode.initobj, emitter.NewToken(enumerable.Signature[1]));
            code.EmitLdLoc(noPreference);
            code.Emit(ILOpcode.newobj, emitter.NewToken(enumerable));
            code.Emit(ILOpcode.ret);
            return emitter.Link(method);
        }

        private static MethodIL ExactEquivalenceIL(MethodDesc method, MetadataType locator)
        {
            FieldDesc typeToFind = locator.GetField("_typeToFind"u8);
            if (typeToFind == null || method.Signature.Length != 1)
                return null;
            TypeDesc handleType = typeToFind.FieldType;
            MethodDesc equals = handleType.GetMethod("Equals"u8,
                new MethodSignature(MethodSignatureFlags.None, 0, method.Context.GetWellKnownType(WellKnownType.Boolean), [handleType]));
            if (equals == null)
                return null;
            var emitter = new ILEmitter();
            ILCodeStream code = emitter.NewCodeStream();
            code.EmitLdArg(0);
            code.Emit(ILOpcode.ldflda, emitter.NewToken(typeToFind));
            code.EmitLdArg(1);
            code.Emit(ILOpcode.call, emitter.NewToken(equals));
            code.Emit(ILOpcode.ret);
            return emitter.Link(method);
        }

        /// <summary>
        /// <c>static bool TryGetNamedTypeForMetadata(QTypeDefinition, out RuntimeTypeHandle)</c> as
        /// <c>TypeServices.TryGetNamedTypeForMetadata(definition._handle, out handle)</c>: the image has one metadata
        /// reader, so the handle alone names the type.
        /// </summary>
        private static MethodIL NamedTypeForMetadataIL(MethodDesc method)
        {
            FieldDesc handleField = method.Signature[0].GetField("_handle"u8);
            MethodDesc target = TypeServicesMethod(Universes.Of(method), "TryGetNamedTypeForMetadata");
            if (handleField == null || target == null)
                return null;
            var emitter = new ILEmitter();
            ILCodeStream code = emitter.NewCodeStream();
            code.EmitLdArga(0);
            code.Emit(ILOpcode.ldfld, emitter.NewToken(handleField));
            code.EmitLdArg(1);
            code.Emit(ILOpcode.call, emitter.NewToken(target));
            code.Emit(ILOpcode.ret);
            return emitter.Link(method);
        }

        /// <summary>
        /// <c>static bool TryGetMetadataForNamedType(RuntimeTypeHandle, out QTypeDefinition)</c> from the engine, which
        /// knows each type's metadata handle (<see cref="AppReflection.MetadataHandleOf"/>), instead of ILC's TypeMap:
        /// <code>
        /// int handle = TypeServices.MetadataHandleForType(type);
        /// definition = default;
        /// if (handle == 0) return false;
        /// definition._reader = ModuleList.Instance.GetMetadataReaderForModule(RuntimeAugments.GetModuleFromTypeHandle(type));
        /// definition._handle = handle;
        /// return true;
        /// </code>
        /// </summary>
        private static MethodIL MetadataForNamedTypeIL(MethodDesc method)
        {
            var definition = (MetadataType)((ByRefType)method.Signature[1]).ParameterType;
            FieldDesc readerField = definition.GetField("_reader"u8);
            FieldDesc handleField = definition.GetField("_handle"u8);
            var moduleList = (MetadataType)((MetadataType)method.OwningType).Module.GetType("Internal.Runtime.TypeLoader"u8, "ModuleList"u8, throwIfNotFound: false);
            MethodDesc instance = moduleList?.GetMethod("get_Instance"u8, null);
            MethodDesc readerForModule = moduleList?.GetMethod("GetMetadataReaderForModule"u8, null);
            MethodDesc moduleOfType = Universes.Of(method).CoreLibType("Internal.Runtime.Augments", "RuntimeAugments").GetMethod("GetModuleFromTypeHandle"u8, null);
            MethodDesc handleOf = TypeServicesMethod(Universes.Of(method), "MetadataHandleForType");
            if (readerField == null || handleField == null || instance == null || readerForModule == null || moduleOfType == null || handleOf == null)
                return null;
            var emitter = new ILEmitter();
            ILCodeStream code = emitter.NewCodeStream();
            Internal.IL.Stubs.ILLocalVariable handle = emitter.NewLocal(method.Context.GetWellKnownType(WellKnownType.Int32));
            ILCodeLabel found = emitter.NewCodeLabel();
            code.EmitLdArg(1);
            code.Emit(ILOpcode.initobj, emitter.NewToken(definition));
            code.EmitLdArg(0);
            code.Emit(ILOpcode.call, emitter.NewToken(handleOf));
            code.EmitStLoc(handle);
            code.EmitLdLoc(handle);
            code.Emit(ILOpcode.brtrue, found);
            code.EmitLdc(0);
            code.Emit(ILOpcode.ret);
            code.EmitLabel(found);
            code.EmitLdArg(1);
            code.Emit(ILOpcode.call, emitter.NewToken(instance));
            code.EmitLdArg(0);
            code.Emit(ILOpcode.call, emitter.NewToken(moduleOfType));
            code.Emit(ILOpcode.callvirt, emitter.NewToken(readerForModule));
            code.Emit(ILOpcode.stfld, emitter.NewToken(readerField));
            code.EmitLdArg(1);
            code.EmitLdLoc(handle);
            code.Emit(ILOpcode.stfld, emitter.NewToken(handleField));
            code.EmitLdc(1);
            code.Emit(ILOpcode.ret);
            return emitter.Link(method);
        }

        /// <summary>
        /// <c>bool TryGetMethodForOriginalLdFtnResult(IntPtr address, ref RuntimeTypeHandle declaringType, out
        /// QMethodDefinition method, out RuntimeTypeHandle[] instantiation)</c> (Delegate.Method), and
        /// <c>TryGetMethodForStartAddress</c> (the same without the instantiation; stack frames), from the engine, which
        /// maps every entry point and code address back to its method, instead of a reverse index of ILC's InvokeMap:
        /// <code>
        /// method = default;
        /// if (!TypeServices.lookup(address, ref declaringType, out int handle[, out instantiation])) return false;
        /// method = QMethodDefinition.FromObjectAndInt(ModuleList.Instance.GetMetadataReaderForModule(
        ///     RuntimeAugments.GetModuleFromTypeHandle(declaringType)), handle);
        /// return true;
        /// </code>
        /// </summary>
        private static MethodIL MethodForAddressIL(MethodDesc method, string lookupName)
        {
            var qMethod = (MetadataType)((ByRefType)method.Signature[2]).ParameterType;
            var typeHandle = (MetadataType)((ByRefType)method.Signature[1]).ParameterType;
            MethodDesc fromObjectAndInt = qMethod.GetMethod("FromObjectAndInt"u8, null);
            var moduleList = (MetadataType)Universes.Of(method).LoadModule("System.Private.TypeLoader", throwIfNotFound: false)
                ?.GetType("Internal.Runtime.TypeLoader"u8, "ModuleList"u8, throwIfNotFound: false);
            MethodDesc instance = moduleList?.GetMethod("get_Instance"u8, null);
            MethodDesc readerForModule = moduleList?.GetMethod("GetMetadataReaderForModule"u8, null);
            MethodDesc moduleOfType = Universes.Of(method).CoreLibType("Internal.Runtime.Augments", "RuntimeAugments").GetMethod("GetModuleFromTypeHandle"u8, null);
            MethodDesc lookup = TypeServicesMethod(Universes.Of(method), lookupName);
            if (fromObjectAndInt == null || instance == null || readerForModule == null || moduleOfType == null || lookup == null)
                return null;
            var emitter = new ILEmitter();
            ILCodeStream code = emitter.NewCodeStream();
            Internal.IL.Stubs.ILLocalVariable handle = emitter.NewLocal(method.Context.GetWellKnownType(WellKnownType.Int32));
            ILCodeLabel found = emitter.NewCodeLabel();
            code.EmitLdArg(3);
            code.Emit(ILOpcode.initobj, emitter.NewToken(qMethod));
            code.EmitLdArg(1);
            code.EmitLdArg(2);
            code.EmitLdLoca(handle);
            if (method.Signature.Length == 4)
                code.EmitLdArg(4);
            code.Emit(ILOpcode.call, emitter.NewToken(lookup));
            code.Emit(ILOpcode.brtrue, found);
            code.EmitLdc(0);
            code.Emit(ILOpcode.ret);
            code.EmitLabel(found);
            code.EmitLdArg(3);
            code.Emit(ILOpcode.call, emitter.NewToken(instance));
            code.EmitLdArg(2);
            code.Emit(ILOpcode.ldobj, emitter.NewToken(typeHandle));
            code.Emit(ILOpcode.call, emitter.NewToken(moduleOfType));
            code.Emit(ILOpcode.callvirt, emitter.NewToken(readerForModule));
            code.EmitLdLoc(handle);
            code.Emit(ILOpcode.call, emitter.NewToken(fromObjectAndInt));
            code.Emit(ILOpcode.stobj, emitter.NewToken(qMethod));
            code.EmitLdc(1);
            code.Emit(ILOpcode.ret);
            return emitter.Link(method);
        }

        /// <summary>
        /// <c>static bool TryGetFieldAccessMetadataFromFieldAccessMap(RuntimeTypeHandle declaringType, FieldHandle field,
        /// out FieldAccessMetadata metadata)</c> from the engine (<see cref="AppReflection.FieldAccess"/>) instead of ILC's
        /// FieldAccessMap:
        /// <code>
        /// metadata = default;
        /// if (!TypeServices.TryGetFieldAccess(declaringType, field._value, out IntPtr cookie, out int flags, out int offset))
        ///     return false;
        /// metadata.MappingTableModule = RuntimeAugments.GetModuleFromTypeHandle(declaringType);
        /// metadata.Cookie = cookie; metadata.Flags = flags; metadata.Offset = offset;
        /// return true;
        /// </code>
        /// </summary>
        private static MethodIL FieldAccessMetadataIL(MethodDesc method)
        {
            TypeDesc fieldHandle = method.Signature[1];
            var metadataType = (MetadataType)((ByRefType)method.Signature[2]).ParameterType;
            FieldDesc valueField = fieldHandle.GetField("_value"u8);
            FieldDesc moduleField = metadataType.GetField("MappingTableModule"u8);
            FieldDesc cookieField = metadataType.GetField("Cookie"u8);
            FieldDesc flagsField = metadataType.GetField("Flags"u8);
            FieldDesc offsetField = metadataType.GetField("Offset"u8);
            MethodDesc moduleOfType = Universes.Of(method).CoreLibType("Internal.Runtime.Augments", "RuntimeAugments").GetMethod("GetModuleFromTypeHandle"u8, null);
            MethodDesc lookup = TypeServicesMethod(Universes.Of(method), "TryGetFieldAccess");
            if (valueField == null || moduleField == null || cookieField == null || flagsField == null || offsetField == null
                || moduleOfType == null || lookup == null)
                return null;
            TypeSystemContext context = method.Context;
            var emitter = new ILEmitter();
            ILCodeStream code = emitter.NewCodeStream();
            Internal.IL.Stubs.ILLocalVariable cookie = emitter.NewLocal(context.GetWellKnownType(WellKnownType.IntPtr));
            Internal.IL.Stubs.ILLocalVariable flags = emitter.NewLocal(context.GetWellKnownType(WellKnownType.Int32));
            Internal.IL.Stubs.ILLocalVariable offset = emitter.NewLocal(context.GetWellKnownType(WellKnownType.Int32));
            ILCodeLabel found = emitter.NewCodeLabel();
            code.EmitLdArg(2);
            code.Emit(ILOpcode.initobj, emitter.NewToken(metadataType));
            code.EmitLdArg(0);
            code.EmitLdArga(1);
            code.Emit(ILOpcode.ldfld, emitter.NewToken(valueField));
            code.EmitLdLoca(cookie);
            code.EmitLdLoca(flags);
            code.EmitLdLoca(offset);
            code.Emit(ILOpcode.call, emitter.NewToken(lookup));
            code.Emit(ILOpcode.brtrue, found);
            code.EmitLdc(0);
            code.Emit(ILOpcode.ret);
            code.EmitLabel(found);
            code.EmitLdArg(2);
            code.EmitLdArg(0);
            code.Emit(ILOpcode.call, emitter.NewToken(moduleOfType));
            code.Emit(ILOpcode.stfld, emitter.NewToken(moduleField));
            code.EmitLdArg(2);
            code.EmitLdLoc(cookie);
            code.Emit(ILOpcode.stfld, emitter.NewToken(cookieField));
            code.EmitLdArg(2);
            code.EmitLdLoc(flags);
            code.Emit(ILOpcode.stfld, emitter.NewToken(flagsField));
            code.EmitLdArg(2);
            code.EmitLdLoc(offset);
            code.Emit(ILOpcode.stfld, emitter.NewToken(offsetField));
            code.EmitLdc(1);
            code.Emit(ILOpcode.ret);
            return emitter.Link(method);
        }

        /// <summary>
        /// <c>static bool TryGetMethodInvokeMetadata(RuntimeTypeHandle declaringType, QMethodDefinition method,
        /// RuntimeTypeHandle[] instantiation, out MethodInvokeMetadata metadata)</c> from the engine
        /// (<see cref="AppReflection.MethodInvoke"/>) instead of ILC's InvokeMap:
        /// <code>
        /// metadata = default;
        /// if (!TypeServices.TryGetMethodInvoke(declaringType, method._handle, instantiation, out IntPtr entry, out uint thunk, out int flags))
        ///     return false;
        /// metadata.MappingTableModule = ModuleList.Instance.GetModuleInfoByHandle(RuntimeAugments.GetModuleFromTypeHandle(declaringType));
        /// metadata.MethodEntryPoint = metadata.RawMethodEntryPoint = entry;
        /// metadata.DynamicInvokeCookie = thunk;
        /// metadata.InvokeTableFlags = flags;
        /// return true;
        /// </code>
        /// </summary>
        private static MethodIL MethodInvokeMetadataIL(MethodDesc method, MetadataType environment)
        {
            TypeDesc qMethod = method.Signature[1];
            var metadataType = (MetadataType)((ByRefType)method.Signature[3]).ParameterType;
            FieldDesc handleField = qMethod.GetField("_handle"u8);
            FieldDesc moduleField = metadataType.GetField("MappingTableModule"u8);
            FieldDesc entryField = metadataType.GetField("MethodEntryPoint"u8);
            FieldDesc rawEntryField = metadataType.GetField("RawMethodEntryPoint"u8);
            FieldDesc cookieField = metadataType.GetField("DynamicInvokeCookie"u8);
            FieldDesc flagsField = metadataType.GetField("InvokeTableFlags"u8);
            var moduleList = (MetadataType)environment.Module.GetType("Internal.Runtime.TypeLoader"u8, "ModuleList"u8, throwIfNotFound: false);
            MethodDesc instance = moduleList?.GetMethod("get_Instance"u8, null);
            MethodDesc moduleInfo = moduleList?.GetMethod("GetModuleInfoByHandle"u8, null);
            MethodDesc moduleOfType = Universes.Of(method).CoreLibType("Internal.Runtime.Augments", "RuntimeAugments").GetMethod("GetModuleFromTypeHandle"u8, null);
            MethodDesc lookup = TypeServicesMethod(Universes.Of(method), "TryGetMethodInvoke");
            if (handleField == null || moduleField == null || entryField == null || rawEntryField == null || cookieField == null
                || flagsField == null || instance == null || moduleInfo == null || moduleOfType == null || lookup == null)
                return null;
            TypeSystemContext context = method.Context;
            var emitter = new ILEmitter();
            ILCodeStream code = emitter.NewCodeStream();
            Internal.IL.Stubs.ILLocalVariable entry = emitter.NewLocal(context.GetWellKnownType(WellKnownType.IntPtr));
            Internal.IL.Stubs.ILLocalVariable thunk = emitter.NewLocal(context.GetWellKnownType(WellKnownType.UInt32));
            Internal.IL.Stubs.ILLocalVariable flags = emitter.NewLocal(context.GetWellKnownType(WellKnownType.Int32));
            ILCodeLabel found = emitter.NewCodeLabel();
            code.EmitLdArg(3);
            code.Emit(ILOpcode.initobj, emitter.NewToken(metadataType));
            code.EmitLdArg(0);
            code.EmitLdArga(1);
            code.Emit(ILOpcode.ldfld, emitter.NewToken(handleField));
            code.EmitLdArg(2);
            code.EmitLdLoca(entry);
            code.EmitLdLoca(thunk);
            code.EmitLdLoca(flags);
            code.Emit(ILOpcode.call, emitter.NewToken(lookup));
            code.Emit(ILOpcode.brtrue, found);
            code.EmitLdc(0);
            code.Emit(ILOpcode.ret);
            code.EmitLabel(found);
            code.EmitLdArg(3);
            code.Emit(ILOpcode.call, emitter.NewToken(instance));
            code.EmitLdArg(0);
            code.Emit(ILOpcode.call, emitter.NewToken(moduleOfType));
            code.Emit(ILOpcode.callvirt, emitter.NewToken(moduleInfo));
            code.Emit(ILOpcode.stfld, emitter.NewToken(moduleField));
            code.EmitLdArg(3);
            code.EmitLdLoc(entry);
            code.Emit(ILOpcode.stfld, emitter.NewToken(entryField));
            code.EmitLdArg(3);
            code.EmitLdLoc(entry);
            code.Emit(ILOpcode.stfld, emitter.NewToken(rawEntryField));
            code.EmitLdArg(3);
            code.EmitLdLoc(thunk);
            code.Emit(ILOpcode.stfld, emitter.NewToken(cookieField));
            code.EmitLdArg(3);
            code.EmitLdLoc(flags);
            code.Emit(ILOpcode.stfld, emitter.NewToken(flagsField));
            code.EmitLdc(1);
            code.Emit(ILOpcode.ret);
            return emitter.Link(method);
        }

        /// <summary><c>CanInstantiationsShareCode(first, second, kind)</c> as exact equality (<c>TypeServices</c>): nothing is shared.</summary>
        private static MethodIL ExactInstantiationsIL(MethodDesc method)
        {
            MethodDesc target = TypeServicesMethod(Universes.Of(method), "CanInstantiationsShareCode");
            if (target == null)
                return null;
            var emitter = new ILEmitter();
            ILCodeStream code = emitter.NewCodeStream();
            code.EmitLdArg(1);
            code.EmitLdArg(2);
            code.Emit(ILOpcode.call, emitter.NewToken(target));
            code.Emit(ILOpcode.ret);
            return emitter.Link(method);
        }

        /// <summary>OsNetApps_MethodInvoke (<see cref="AppReflection.MethodInvoke"/>): 1 if the method can be invoked.</summary>
        public static int MethodInvoke(MethodTable* declaringType, int methodHandle, MethodTable** instantiation, int count, void** entryPoint, uint* invokeThunk, int* flags)
            => AppReflection.MethodInvoke(declaringType, (uint)methodHandle, instantiation, count, entryPoint, invokeThunk, flags) ? 1 : 0;

        private static MethodDesc TypeServicesMethod(AppTypeSystemContext universe, string name)
            => universe.OsNetRuntimeType("TypeServices")?.GetMethod(System.Text.Encoding.UTF8.GetBytes(name), null);

        /// <summary>OsNetApps_MethodForAddress (<see cref="AppReflection.MethodForAddress"/>).</summary>
        public static int MethodForAddress(void* address, int typeDefinition, MethodTable** declaringType, int* methodHandle, MethodTable** instantiation, int capacity)
            => AppReflection.MethodForAddress(address, typeDefinition != 0, declaringType, methodHandle, instantiation, capacity);

        /// <summary>OsNetApps_FieldAccess (<see cref="AppReflection.FieldAccess"/>): 1 if reflection can access the field.</summary>
        public static int FieldAccess(MethodTable* declaringType, int fieldHandle, void** cookie, int* flags, int* offset)
            => AppReflection.FieldAccess(declaringType, (uint)fieldHandle, cookie, flags, offset) ? 1 : 0;

        /// <summary>
        /// OsNetApps_StaticsView: <paramref name="kind"/> 0 the class construction context (null without a class
        /// constructor), 1 the non-GC statics base, 2 the slot holding the GC statics object.
        /// </summary>
        public static void* StaticsView(MethodTable* type, int kind)
        {
            if (RuntimeTypes.TypeOf(type) is not MetadataType metadataType)
                return null;
            Statics.GetReflectionView(metadataType, out void* context, out void* nonGCBase, out void* gcSlot);
            return kind switch { 0 => context, 1 => nonGCBase, _ => gcSlot };
        }

        /// <summary>OsNetApps_MetadataForType: the reflection metadata handle of a type definition's MethodTable, or 0.</summary>
        public static int MetadataForType(MethodTable* type) => (int)AppReflection.MetadataHandleOf(type);

        /// <summary>OsNetApps_DefaultConstructor: what Activator calls to construct an instance (<see cref="AppReflection.DefaultConstructor"/>).</summary>
        public static void* DefaultConstructor(MethodTable* type) => AppReflection.DefaultConstructor(type);

        /// <summary>
        /// OsNetApps_TypeForMetadata: the MethodTable for a type definition in reflection metadata, or null; of several loaded
        /// copies of its assembly, <paramref name="preferred"/>'s (the flow's contextual reflection context, 0 for none).
        /// </summary>
        public static MethodTable* TypeForMetadata(int handle, int preferred) => AppReflection.TypeForMetadata(ExecutionEngine.Context, (uint)handle, preferred);

        /// <summary>OsNetApps_StaticsInUse: 1 if the type's statics exist and its class constructor ran (reading them by reflection changes nothing).</summary>
        public static int StaticsInUse(MethodTable* methodTable)
            => RuntimeTypes.TryTypeOf(methodTable) is { } type && Statics.InUse(type) ? 1 : 0;

        /// <summary>OsNetApps_CollectibleTypeObject (<see cref="RuntimeTypes.CollectibleTypeObject"/>).</summary>
        public static void* CollectibleTypeObject(MethodTable* methodTable) => RuntimeTypes.CollectibleTypeObject(methodTable);

        /// <summary>OsNetApps_TypeForMetadata as an isolated universe's code binds it.</summary>
        public static MethodTable* TypeForMetadataIsolated(int handle, int preferred) => AppReflection.TypeForMetadata(Universes.OfCurrentThread(), (uint)handle, 0);

        /// <summary>OsNetApps_MakeType: the array (kind 1: single-dimensional, 2: rank-dimensional), pointer (3) or byref (4) type of a component; null if it cannot exist.</summary>
        public static MethodTable* MakeType(MethodTable* component, int kind, int rank)
        {
            TypeDesc type = RuntimeTypes.TypeOf(component);
            if (type == null)
                return null;
            try
            {
                TypeDesc made = kind switch
                {
                    1 => type.MakeArrayType(),
                    2 => type.MakeArrayType(rank),
                    3 => type.MakePointerType(),
                    4 => type.MakeByRefType(),
                    _ => null,
                };
                return made == null ? null : RuntimeTypes.Get(made);
            }
            catch (TypeSystemException)
            {
                return null;
            }
        }

        /// <summary>OsNetApps_MakeGenericType: a generic type definition instantiated over <paramref name="count"/> arguments; null if that fails.</summary>
        public static MethodTable* MakeGenericType(MethodTable* definition, MethodTable** arguments, int count)
        {
            if (RuntimeTypes.TypeOf(definition) is not MetadataType generic || !generic.IsGenericDefinition || generic.Instantiation.Length != count)
                return null;
            var instantiation = new TypeDesc[count];
            for (int i = 0; i < count; i++)
            {
                instantiation[i] = RuntimeTypes.TypeOf(arguments[i]);
                if (instantiation[i] == null)
                    return null;
            }
            try
            {
                return RuntimeTypes.Get(generic.MakeInstantiatedType(instantiation));
            }
            catch (TypeSystemException)
            {
                return null;
            }
        }
    }
}
