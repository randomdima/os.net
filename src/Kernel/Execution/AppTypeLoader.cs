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
            if (method.OwningType is not MetadataType owner || !owner.Namespace.StringEquals("Internal.Runtime.TypeLoader"))
                return null;
            if (owner.Name.StringEquals("CanonicallyEquivalentEntryLocator") && method.Name.StringEquals("IsCanonicallyEquivalent"))
                return ExactEquivalenceIL(method, owner);
            if (!owner.Name.StringEquals("TypeLoaderEnvironment"))
                return null;
            if (method.Signature.IsStatic)
            {
                if (method.Name.StringEquals("TryGetNamedTypeForMetadata") && method.Signature.Length == 2)
                    return NamedTypeForMetadataIL(method);
                if (method.Name.StringEquals("TryGetMethodInvokeMetadata") && method.Signature.Length == 4)
                    return MethodInvokeMetadataIL(method, owner);
                return null;
            }
            if (method.Name.StringEquals("CanInstantiationsShareCode") && method.Signature.Length == 3)
                return ExactInstantiationsIL(method);
            string name = Array.Find(s_redirected, candidate => method.Name.StringEquals(candidate));
            if (name == null)
                return null;
            MethodDesc target = TypeServicesMethod(name);
            if (target == null || target.Signature.Length != method.Signature.Length)
                return null;

            var emitter = new ILEmitter();
            ILCodeStream code = emitter.NewCodeStream();
            for (int i = 1; i <= method.Signature.Length; i++)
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
            MethodDesc target = TypeServicesMethod("TryGetNamedTypeForMetadata");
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
        /// <c>static bool TryGetMethodInvokeMetadata(declaringType, QMethodDefinition method, instantiation, out metadata)</c>:
        /// first <c>TypeServices.PrepareGenericMethodInvoke(declaringType, method._handle, instantiation)</c>, which
        /// lists a generic method instantiation in the invoke map (ILC would have listed the ones it compiled), then
        /// the type loader's own lookup, <c>TryGetMethodInvokeMetadataFromInvokeMap(reader, declaringType, handle,
        /// instantiation, out metadata)</c>.
        /// </summary>
        private static MethodIL MethodInvokeMetadataIL(MethodDesc method, MetadataType environment)
        {
            TypeDesc qMethod = method.Signature[1];
            FieldDesc handleField = qMethod.GetField("_handle"u8);
            MethodDesc reader = qMethod.GetMethod("get_NativeFormatReader"u8, null);
            MethodDesc handle = qMethod.GetMethod("get_NativeFormatHandle"u8, null);
            MethodDesc lookup = environment.GetMethod("TryGetMethodInvokeMetadataFromInvokeMap"u8, null);
            MethodDesc prepare = TypeServicesMethod("PrepareGenericMethodInvoke");
            if (handleField == null || reader == null || handle == null || lookup == null || prepare == null)
                return null;
            var emitter = new ILEmitter();
            ILCodeStream code = emitter.NewCodeStream();
            code.EmitLdArg(0);
            code.EmitLdArga(1);
            code.Emit(ILOpcode.ldfld, emitter.NewToken(handleField));
            code.EmitLdArg(2);
            code.Emit(ILOpcode.call, emitter.NewToken(prepare));
            code.EmitLdArga(1);
            code.Emit(ILOpcode.call, emitter.NewToken(reader));
            code.EmitLdArg(0);
            code.EmitLdArga(1);
            code.Emit(ILOpcode.call, emitter.NewToken(handle));
            code.EmitLdArg(2);
            code.EmitLdArg(3);
            code.Emit(ILOpcode.call, emitter.NewToken(lookup));
            code.Emit(ILOpcode.ret);
            return emitter.Link(method);
        }

        /// <summary><c>CanInstantiationsShareCode(first, second, kind)</c> as exact equality (<c>TypeServices</c>): nothing is shared.</summary>
        private static MethodIL ExactInstantiationsIL(MethodDesc method)
        {
            MethodDesc target = TypeServicesMethod("CanInstantiationsShareCode");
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

        /// <summary>OsNetApps_AddGenericMethodInvokeEntry (<see cref="AppReflection.AddGenericMethodInvokeEntry"/>): 1 if listed.</summary>
        public static int AddGenericMethodInvokeEntry(MethodTable* declaringType, int methodHandle, MethodTable** instantiation, int count)
            => AppReflection.AddGenericMethodInvokeEntry(declaringType, (uint)methodHandle, instantiation, count) ? 1 : 0;

        private static MethodDesc TypeServicesMethod(string name)
            => (ExecutionEngine.Context.LoadModule("OsNet.Runtime", throwIfNotFound: false)
                ?.GetType("OsNet.Runtime"u8, "TypeServices"u8, throwIfNotFound: false) as MetadataType)
                ?.GetMethod(System.Text.Encoding.UTF8.GetBytes(name), null);

        /// <summary>OsNetApps_TypeForMetadata: the MethodTable for a type definition in reflection metadata, or null.</summary>
        public static MethodTable* TypeForMetadata(int handle) => AppReflection.TypeForMetadata((uint)handle);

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
