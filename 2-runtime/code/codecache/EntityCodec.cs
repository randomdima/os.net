using System;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using ILCompiler;
using Internal.Text;
using Internal.IL.Stubs;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace OsNet.Kernel.Execution.Caching
{
    /// <summary>The modules a cache unit names entities in, by index.</summary>
    internal interface IModuleTable
    {
        /// <exception cref="NotEncodableException">The module cannot be named here.</exception>
        int IndexOf(EcmaModule module);

        /// <exception cref="CacheFormatException">No such module, or it is not the one the unit was made with.</exception>
        EcmaModule ModuleAt(int index);

        /// <summary>The type universe the unit's entities are named in (OS-Plan.md D43): every module here is of it.</summary>
        AppTypeSystemContext Universe { get; }
    }

    /// <summary>
    /// Names types, methods and fields by module and metadata token, and the engine's synthetic methods by what they are
    /// made from, so a later boot finds the same entities in its own type system.
    /// </summary>
    /// <remarks>Anything else (reflection stubs, canonical forms) throws <see cref="NotEncodableException"/>.</remarks>
    internal static class EntityCodec
    {
        private const byte TypeDefinition = 1, TypeInstantiated = 2, TypeSzArray = 3, TypeMdArray = 4, TypeByRef = 5,
            TypePointer = 6, TypeFunctionPointer = 7, TypeContinuation = 8;

        private const byte MethodDefinition = 1, MethodOnInstantiatedType = 2, MethodInstantiated = 3, MethodArray = 4,
            MethodAsyncVariant = 5, MethodReturnDropping = 6, MethodResumptionStub = 7, MethodSynthetic = 8;

        private const byte FieldDefinition = 1, FieldOnInstantiatedType = 2;

        // ---- writing ----

        public static void WriteType(ByteWriter output, IModuleTable modules, TypeDesc type)
        {
            switch (type)
            {
                case EcmaType ecma:
                    output.Byte(TypeDefinition);
                    output.Unsigned((ulong)modules.IndexOf(ecma.Module));
                    output.Unsigned((ulong)MetadataTokens.GetToken(ecma.Handle));
                    return;
                case InstantiatedType instantiated:
                    output.Byte(TypeInstantiated);
                    WriteType(output, modules, instantiated.GetTypeDefinition());
                    WriteInstantiation(output, modules, instantiated.Instantiation);
                    return;
                case ArrayType array:
                    output.Byte(array.IsSzArray ? TypeSzArray : TypeMdArray);
                    WriteType(output, modules, array.ElementType);
                    if (!array.IsSzArray)
                        output.Unsigned((ulong)array.Rank);
                    return;
                case ByRefType byRef:
                    output.Byte(TypeByRef);
                    WriteType(output, modules, byRef.ParameterType);
                    return;
                case PointerType pointer:
                    output.Byte(TypePointer);
                    WriteType(output, modules, pointer.ParameterType);
                    return;
                case FunctionPointerType functionPointer:
                    output.Byte(TypeFunctionPointer);
                    WriteSignature(output, modules, functionPointer.Signature);
                    return;
                case AsyncContinuationType continuation:
                {
                    output.Byte(TypeContinuation);
                    GCPointerMap map = continuation.PointerMap;
                    output.Unsigned((ulong)map.Size);
                    for (int i = 0; i < map.Size; i++)
                    {
                        if (map[i])
                            output.Unsigned((ulong)i + 1);
                    }
                    output.Unsigned(0);
                    return;
                }
                default:
                    throw new NotEncodableException("type " + type.ToString());
            }
        }

        public static void WriteMethod(ByteWriter output, IModuleTable modules, MethodDesc method)
        {
            switch (method)
            {
                case EcmaMethod ecma:
                    output.Byte(MethodDefinition);
                    output.Unsigned((ulong)modules.IndexOf(ecma.Module));
                    output.Unsigned((ulong)MetadataTokens.GetToken(ecma.Handle));
                    return;
                case MethodForInstantiatedType onInstantiated:
                    output.Byte(MethodOnInstantiatedType);
                    WriteType(output, modules, onInstantiated.OwningType);
                    WriteMethod(output, modules, onInstantiated.GetTypicalMethodDefinition());
                    return;
                case InstantiatedMethod instantiated:
                    output.Byte(MethodInstantiated);
                    WriteMethod(output, modules, instantiated.GetMethodDefinition());
                    WriteInstantiation(output, modules, instantiated.Instantiation);
                    return;
                case ArrayMethod arrayMethod:
                    output.Byte(MethodArray);
                    WriteType(output, modules, arrayMethod.OwningType);
                    output.Unsigned((ulong)arrayMethod.Kind);
                    return;
                case AsyncMethodVariant:
                    output.Byte(MethodAsyncVariant);
                    WriteMethod(output, modules, modules.Universe.GetTargetOfAsyncVariantMethod(method));
                    return;
                case ReturnDroppingAsyncThunk:
                    output.Byte(MethodReturnDropping);
                    WriteMethod(output, modules, modules.Universe.GetTargetOfReturnDroppingThunk(method));
                    return;
                case AsyncResumptionStub stub when stub.OwningType == modules.Universe.GeneratedAssembly.GetGlobalModuleType():
                    output.Byte(MethodResumptionStub);
                    WriteMethod(output, modules, stub.TargetMethod);
                    return;
                default:
                    // A synthetic method of a type definition (delegate thunks, __GetFieldHelper), found again by name.
                    if (method.OwningType is EcmaType owner && FindSynthetic(owner, method.Name) == method)
                    {
                        output.Byte(MethodSynthetic);
                        WriteType(output, modules, owner);
                        output.String(method.GetName());
                        return;
                    }
                    throw new NotEncodableException("method " + method.ToString());
            }
        }

        public static void WriteField(ByteWriter output, IModuleTable modules, FieldDesc field)
        {
            switch (field)
            {
                case EcmaField ecma:
                    output.Byte(FieldDefinition);
                    output.Unsigned((ulong)modules.IndexOf(ecma.Module));
                    output.Unsigned((ulong)MetadataTokens.GetToken(ecma.Handle));
                    return;
                case FieldForInstantiatedType onInstantiated:
                    output.Byte(FieldOnInstantiatedType);
                    WriteType(output, modules, onInstantiated.OwningType);
                    WriteField(output, modules, onInstantiated.GetTypicalFieldDefinition());
                    return;
                default:
                    throw new NotEncodableException("field " + field.ToString());
            }
        }

        private static void WriteInstantiation(ByteWriter output, IModuleTable modules, Instantiation instantiation)
        {
            output.Unsigned((ulong)instantiation.Length);
            foreach (TypeDesc argument in instantiation)
                WriteType(output, modules, argument);
        }

        private static void WriteSignature(ByteWriter output, IModuleTable modules, MethodSignature signature)
        {
            if (signature.HasEmbeddedSignatureData)
                throw new NotEncodableException("signature with modifiers");
            output.Unsigned((ulong)signature.Flags);
            output.Unsigned((ulong)signature.GenericParameterCount);
            WriteType(output, modules, signature.ReturnType);
            output.Unsigned((ulong)signature.Length);
            for (int i = 0; i < signature.Length; i++)
                WriteType(output, modules, signature[i]);
        }

        private static MethodDesc FindSynthetic(EcmaType owner, Utf8Span name)
        {
            foreach (MethodDesc candidate in owner.GetAllMethods())
            {
                if (candidate is not EcmaMethod && candidate.Name == name)
                    return candidate;
            }
            return null;
        }

        // ---- reading ----

        public static TypeDesc ReadType(ref ByteReader input, IModuleTable modules)
        {
            byte tag = input.Byte();
            switch (tag)
            {
                case TypeDefinition:
                    return Definition<TypeDesc>(ref input, modules);
                case TypeInstantiated:
                    return modules.Universe.GetInstantiatedType((MetadataType)ReadType(ref input, modules), ReadInstantiation(ref input, modules));
                case TypeSzArray:
                    return modules.Universe.GetArrayType(ReadType(ref input, modules));
                case TypeMdArray:
                {
                    TypeDesc element = ReadType(ref input, modules);
                    return modules.Universe.GetArrayType(element, input.Count(32));
                }
                case TypeByRef:
                    return modules.Universe.GetByRefType(ReadType(ref input, modules));
                case TypePointer:
                    return modules.Universe.GetPointerType(ReadType(ref input, modules));
                case TypeFunctionPointer:
                    return modules.Universe.GetFunctionPointerType(ReadSignature(ref input, modules));
                case TypeContinuation:
                {
                    int cells = input.Count(1 << 20);
                    var builder = new GCPointerMapBuilder(cells * sizeof(long), sizeof(long));
                    for (int cell = input.Count(cells); cell != 0; cell = input.Count(cells))
                        builder.MarkGCPointer((cell - 1) * sizeof(long));
                    return modules.Universe.GetContinuationType(builder.ToGCMap());
                }
                default:
                    throw new CacheFormatException("bad type tag " + tag.ToString());
            }
        }

        public static MethodDesc ReadMethod(ref ByteReader input, IModuleTable modules)
        {
            byte tag = input.Byte();
            switch (tag)
            {
                case MethodDefinition:
                    return Definition<MethodDesc>(ref input, modules);
                case MethodOnInstantiatedType:
                {
                    var owner = (InstantiatedType)ReadType(ref input, modules);
                    return modules.Universe.GetMethodForInstantiatedType(ReadMethod(ref input, modules), owner);
                }
                case MethodInstantiated:
                {
                    MethodDesc definition = ReadMethod(ref input, modules);
                    return modules.Universe.GetInstantiatedMethod(definition, ReadInstantiation(ref input, modules));
                }
                case MethodArray:
                {
                    var array = (ArrayType)ReadType(ref input, modules);
                    return array.GetArrayMethod((ArrayMethodKind)input.Count(64));
                }
                case MethodAsyncVariant:
                    return modules.Universe.GetAsyncVariantMethod(ReadMethod(ref input, modules));
                case MethodReturnDropping:
                    return modules.Universe.GetReturnDroppingAsyncVariantMethod(ReadMethod(ref input, modules));
                case MethodResumptionStub:
                    return modules.Universe.GetAsyncResumptionStub(ReadMethod(ref input, modules), modules.Universe.GeneratedAssembly.GetGlobalModuleType());
                case MethodSynthetic:
                {
                    var owner = (EcmaType)ReadType(ref input, modules);
                    byte[] name = System.Text.Encoding.UTF8.GetBytes(input.String());
                    return FindSynthetic(owner, new Utf8Span(name)) ?? throw new CacheFormatException("no synthetic method " + owner.ToString());
                }
                default:
                    throw new CacheFormatException("bad method tag " + tag.ToString());
            }
        }

        public static FieldDesc ReadField(ref ByteReader input, IModuleTable modules)
        {
            byte tag = input.Byte();
            switch (tag)
            {
                case FieldDefinition:
                    return Definition<FieldDesc>(ref input, modules);
                case FieldOnInstantiatedType:
                {
                    var owner = (InstantiatedType)ReadType(ref input, modules);
                    return modules.Universe.GetFieldForInstantiatedType(ReadField(ref input, modules), owner);
                }
                default:
                    throw new CacheFormatException("bad field tag " + tag.ToString());
            }
        }

        private static T Definition<T>(ref ByteReader input, IModuleTable modules) where T : class
        {
            EcmaModule module = modules.ModuleAt(input.Count(int.MaxValue));
            int token = (int)input.Unsigned();
            return module.GetObject(MetadataTokens.EntityHandle(token), NotFoundBehavior.ReturnNull) as T
                ?? throw new CacheFormatException("no " + typeof(T).Name + " 0x" + token.ToString("x") + " in " + module.ToString());
        }

        private static Instantiation ReadInstantiation(ref ByteReader input, IModuleTable modules)
        {
            var arguments = new TypeDesc[input.Count(64)];
            for (int i = 0; i < arguments.Length; i++)
                arguments[i] = ReadType(ref input, modules);
            return new Instantiation(arguments);
        }

        private static MethodSignature ReadSignature(ref ByteReader input, IModuleTable modules)
        {
            var flags = (MethodSignatureFlags)input.Unsigned();
            int genericParameters = input.Count(64);
            TypeDesc returnType = ReadType(ref input, modules);
            var parameters = new TypeDesc[input.Count(1024)];
            for (int i = 0; i < parameters.Length; i++)
                parameters[i] = ReadType(ref input, modules);
            return new MethodSignature(flags, genericParameters, returnType, parameters);
        }
    }
}
