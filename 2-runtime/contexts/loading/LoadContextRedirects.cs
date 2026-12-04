using System;
using Internal.IL;
using Internal.IL.Stubs;
using Internal.TypeSystem;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// <c>System.Runtime.Loader.AssemblyLoadContext</c> in the trusted universe (Desktop-Plan.md DT3): NativeAOT's CoreLib
    /// stubs its native half (one context, nothing loaded by path), which the engine compiles as calls to
    /// <c>OsNet.Runtime.LoadContexts</c>, so a context app code makes is an engine context of its own
    /// (<see cref="LoadContext.CreateNested"/>). CoreLib stays unmodified on disk.
    /// </summary>
    /// <remarks>Isolated universes keep the stubs (P9 is not designed around).</remarks>
    internal static class LoadContextRedirects
    {
        public static MethodIL TryRedirect(MethodDesc method, MethodIL il)
        {
            if (TypeObjectRedirect(method, il) is { } typeObject)
                return typeObject;
            if (CollectibleRedirect(method, il) is { } collectible)
                return collectible;
            if (TypeInfoHandleRedirect(method, il) is { } typeInfoHandle)
                return typeInfoHandle;
            if (method.HasInstantiation || method.OwningType is not MetadataType owner || owner.Module != owner.Context.SystemModule
                || !owner.Name.StringEquals("AssemblyLoadContext") || !owner.Namespace.StringEquals("System.Runtime.Loader"))
                return null;
            AppTypeSystemContext universe = Universes.Of(method);
            if (universe.IsIsolated)
                return null;
            bool isStatic = method.Signature.IsStatic;
            int count = method.Signature.Length;
            if (isStatic && Named(method, "InitializeAssemblyLoadContext", 3))
                return Forward(method, universe, "Initialize");
            if (isStatic && Named(method, "PrepareForAssemblyLoadContextRelease", 2))
                return Forward(method, universe, "Release");
            if (isStatic && Named(method, "GetLoadContext", 1))
                return Forward(method, universe, "Of");
            if (!isStatic && Named(method, "LoadFromAssemblyPath", 1))
                return Forward(method, universe, "LoadFromPath");
            if (!isStatic && Named(method, "LoadFromAssemblyName", 1) && count == 1)
                return LoadFromNameIL(method, owner, universe);
            return null;
        }

        /// <summary>
        /// <c>Type.GetTypeFromMethodTableSlow(MethodTable*)</c>, which makes a MethodTable's <c>Type</c> on CoreLib's frozen
        /// heap, first asks <c>TypeServices.CollectibleTypeObject</c>, which makes a collectible context's on the GC heap
        /// (<see cref="RuntimeTypes.CollectibleTypeObject"/>):
        /// <code>object made = TypeServices.CollectibleTypeObject(pMT); if (made != null) return made; …</code>
        /// </summary>
        private static MethodIL TypeObjectRedirect(MethodDesc method, MethodIL il)
        {
            if (il == null || method.HasInstantiation || !method.Signature.IsStatic || method.Signature.Length != 1
                || method.OwningType is not MetadataType { Name: var name, Namespace: var ns } owner || owner.Module != owner.Context.SystemModule
                || !name.StringEquals("Type") || !ns.StringEquals("System") || !method.Name.StringEquals("GetTypeFromMethodTableSlow"))
                return null;
            AppTypeSystemContext universe = Universes.Of(method);
            if (universe.IsIsolated)
                return null;
            MetadataType services = universe.OsNetRuntimeType("TypeServices") ?? throw Missing("OsNet.Runtime.TypeServices");
            return new EarlyReturnMethodIL(il, Required(services, "CollectibleTypeObject", 1));
        }

        /// <summary>
        /// <c>RuntimeType(RuntimeTypeInfo)</c>, the Type of a type with no MethodTable (a generic parameter, a definition),
        /// holds its type info by a strong handle, which in NativeAOT leaks harmlessly: here the info names an app's methods
        /// and types, which then never unload. The handle is made weak and the Type keeps the info in a conditional weak
        /// table instead, so the two live together:
        /// <code>base(); _runtimeTypeInfoHandle = RuntimeImports.RhHandleAlloc(runtimeTypeInfo, GCHandleType.Weak); TypeServices.KeepTypeInfo(this, runtimeTypeInfo);</code>
        /// </summary>
        private static MethodIL TypeInfoHandleRedirect(MethodDesc method, MethodIL il)
        {
            if (il == null || !method.IsConstructor || method.Signature.Length != 1 || method.Signature[0] is not MetadataType { Name: var parameter }
                || !parameter.StringEquals("RuntimeTypeInfo") || method.OwningType is not MetadataType { Name: var name, Namespace: var ns } owner
                || owner.Module != owner.Context.SystemModule || !name.StringEquals("RuntimeType") || !ns.StringEquals("System"))
                return null;
            AppTypeSystemContext universe = Universes.Of(method);
            if (universe.IsIsolated)
                return null;
            MethodDesc baseConstructor = null;
            foreach (MethodDesc candidate in ((MetadataType)owner.BaseType).GetMethods())
            {
                if (candidate.IsConstructor && candidate.Signature.Length == 0 && !candidate.Signature.IsStatic)
                    baseConstructor = candidate;
            }
            if (baseConstructor == null)
                throw Missing("TypeInfo()");
            FieldDesc handle = owner.GetField("_runtimeTypeInfoHandle"u8) ?? throw Missing("RuntimeType._runtimeTypeInfoHandle");
            MethodDesc allocate = Required(universe.CoreLibType("System.Runtime", "RuntimeImports"), "RhHandleAlloc", 2);
            MethodDesc keep = Required(universe.OsNetRuntimeType("TypeServices") ?? throw Missing("OsNet.Runtime.TypeServices"), "KeepTypeInfo", 2);
            var emitter = new ILEmitter();
            ILCodeStream code = emitter.NewCodeStream();
            code.EmitLdArg(0);
            code.Emit(ILOpcode.call, emitter.NewToken(baseConstructor));
            code.EmitLdArg(0);
            code.EmitLdArg(1);
            code.EmitLdc(0);                                        // GCHandleType.Weak
            code.Emit(ILOpcode.call, emitter.NewToken(allocate));
            code.Emit(ILOpcode.stfld, emitter.NewToken(handle));
            code.EmitLdArg(0);
            code.EmitLdArg(1);
            code.Emit(ILOpcode.call, emitter.NewToken(keep));
            code.Emit(ILOpcode.ret);
            return emitter.Link(method);
        }

        /// <summary>
        /// <c>IsCollectible</c> of reflection's assemblies, types and members, which NativeAOT's CoreLib answers false
        /// (nothing unloads there): on os.net an app's types and those of a context it made are collectible, and libraries
        /// that keep what they learn about a type (DependencyInjection's <c>ActivatorUtilities</c>) keep a collectible one's
        /// weakly. A type asks the engine (<c>TypeServices.IsCollectible</c>), a member its declaring type, an assembly
        /// <c>LoadContexts.IsCollectible</c>.
        /// </summary>
        private static MethodIL CollectibleRedirect(MethodDesc method, MethodIL il)
        {
            if (il == null || method.Signature.IsStatic || method.Signature.Length != 0 || !method.Name.StringEquals("get_IsCollectible")
                || method.OwningType is not MetadataType { Name: var name } owner || owner.Module != owner.Context.SystemModule)
                return null;
            AppTypeSystemContext universe = Universes.Of(method);
            if (universe.IsIsolated)
                return null;
            var emitter = new ILEmitter();
            ILCodeStream code = emitter.NewCodeStream();
            if (name.StringEquals("RuntimeType"))
            {
                MethodDesc handle = owner.GetMethod("ToMethodTableMayBeNull"u8, null) ?? throw Missing("RuntimeType.ToMethodTableMayBeNull");
                code.EmitLdArg(0);
                code.Emit(ILOpcode.call, emitter.NewToken(handle));
                code.Emit(ILOpcode.call, emitter.NewToken(Required(universe.OsNetRuntimeType("TypeServices") ?? throw Missing("OsNet.Runtime.TypeServices"), "IsCollectible", 1)));
                code.Emit(ILOpcode.ret);
                return emitter.Link(method);
            }
            if (name.StringEquals("RuntimeAssemblyInfo"))
            {
                code.EmitLdArg(0);
                code.Emit(ILOpcode.call, emitter.NewToken(Required(Contexts(universe), "IsCollectible", 1)));
                code.Emit(ILOpcode.ret);
                return emitter.Link(method);
            }
            if (!(name.StringEquals("RuntimeConstructorInfo") || name.StringEquals("RuntimeEventInfo") || name.StringEquals("RuntimeMethodInfo")
                || name.StringEquals("RuntimeFieldInfo") || name.StringEquals("RuntimePropertyInfo")))
                return null;
            MetadataType memberInfo = universe.CoreLibType("System.Reflection", "MemberInfo");
            MetadataType type = universe.CoreLibType("System", "Type");
            MethodDesc declaring = memberInfo.GetMethod("get_DeclaringType"u8, null) ?? throw Missing("MemberInfo.DeclaringType");
            MethodDesc collectible = type.GetMethod("get_IsCollectible"u8, null) ?? memberInfo.GetMethod("get_IsCollectible"u8, null)
                ?? throw Missing("MemberInfo.IsCollectible");
            ILCodeLabel none = emitter.NewCodeLabel();
            code.EmitLdArg(0);
            code.Emit(ILOpcode.callvirt, emitter.NewToken(declaring));
            code.Emit(ILOpcode.dup);
            code.Emit(ILOpcode.brfalse, none);
            code.Emit(ILOpcode.callvirt, emitter.NewToken(collectible));
            code.Emit(ILOpcode.ret);
            code.EmitLabel(none);
            code.Emit(ILOpcode.pop);
            code.EmitLdc(0);
            code.Emit(ILOpcode.ret);
            return emitter.Link(method);
        }

        /// <summary>
        /// A static method's own IL behind <c>ldarg.0; call HOOK; dup; brfalse.s +1; ret; pop</c>: the hook's non-null result
        /// is returned, else the method runs as before. Branches are relative, so only exception regions move.
        /// </summary>
        private sealed class EarlyReturnMethodIL : MethodIL
        {
            private const int HookToken = 0x7F00_0002;      // no metadata table has this tag
            private const int PrologueBytes = 11;

            private readonly MethodIL _original;
            private readonly MethodDesc _hook;
            private byte[] _bytes;

            public EarlyReturnMethodIL(MethodIL original, MethodDesc hook) => (_original, _hook) = (original, hook);

            public override MethodDesc OwningMethod => _original.OwningMethod;
            public override int MaxStack => Math.Max(_original.MaxStack, 2);
            public override bool IsInitLocals => _original.IsInitLocals;
            public override LocalVariableDefinition[] GetLocals() => _original.GetLocals();

            public override byte[] GetILBytes()
            {
                if (_bytes != null)
                    return _bytes;
                byte[] body = _original.GetILBytes();
                var bytes = new byte[PrologueBytes + body.Length];
                bytes[0] = (byte)ILOpcode.ldarg_0;
                bytes[1] = (byte)ILOpcode.call;
                BitConverter.TryWriteBytes(new Span<byte>(bytes, 2, 4), HookToken);
                bytes[6] = (byte)ILOpcode.dup;
                bytes[7] = (byte)ILOpcode.brfalse_s;
                bytes[8] = 1;
                bytes[9] = (byte)ILOpcode.ret;
                bytes[10] = (byte)ILOpcode.pop;
                Array.Copy(body, 0, bytes, PrologueBytes, body.Length);
                return _bytes = bytes;
            }

            public override ILExceptionRegion[] GetExceptionRegions()
            {
                ILExceptionRegion[] regions = _original.GetExceptionRegions();
                var moved = new ILExceptionRegion[regions.Length];
                for (int i = 0; i < regions.Length; i++)
                {
                    ILExceptionRegion r = regions[i];
                    moved[i] = new ILExceptionRegion(r.Kind, r.TryOffset + PrologueBytes, r.TryLength, r.HandlerOffset + PrologueBytes,
                        r.HandlerLength, r.ClassToken, r.Kind == ILExceptionRegionKind.Filter ? r.FilterOffset + PrologueBytes : r.FilterOffset);
                }
                return moved;
            }

            public override object GetObject(int token, NotFoundBehavior notFoundBehavior = NotFoundBehavior.Throw)
                => token == HookToken ? _hook : _original.GetObject(token, notFoundBehavior);
        }

        /// <summary>The method's arguments (<c>this</c> first) passed to the static <c>LoadContexts.<paramref name="target"/></c>.</summary>
        private static MethodIL Forward(MethodDesc method, AppTypeSystemContext universe, string target)
        {
            int arguments = method.Signature.Length + (method.Signature.IsStatic ? 0 : 1);
            MethodDesc callee = Required(Contexts(universe), target, arguments);
            var emitter = new ILEmitter();
            ILCodeStream code = emitter.NewCodeStream();
            for (int i = 0; i < arguments; i++)
                code.EmitLdArg(i);
            code.Emit(ILOpcode.call, emitter.NewToken(callee));
            code.Emit(ILOpcode.ret);
            return emitter.Link(method);
        }

        /// <summary>
        /// <c>Assembly LoadFromAssemblyName(AssemblyName name)</c> as CoreCLR orders it, with os.net's binding:
        /// <code>
        /// return LoadContexts.Bound(this, name) ?? this.Load(name) ?? LoadContexts.Fallback(this, name);
        /// </code>
        /// </summary>
        private static MethodIL LoadFromNameIL(MethodDesc method, MetadataType owner, AppTypeSystemContext universe)
        {
            MetadataType contexts = Contexts(universe);
            MethodDesc bound = Required(contexts, "Bound", 2);
            MethodDesc fallback = Required(contexts, "Fallback", 2);
            MethodDesc load = null;
            foreach (MethodDesc candidate in owner.GetMethods())
            {
                if (Named(candidate, "Load", 1) && !candidate.Signature.IsStatic && candidate.IsVirtual)
                    load = candidate;
            }
            if (load == null)
                throw Missing("AssemblyLoadContext.Load");
            var emitter = new ILEmitter();
            ILCodeStream code = emitter.NewCodeStream();
            ILCodeLabel done = emitter.NewCodeLabel();
            code.EmitLdArg(0);
            code.EmitLdArg(1);
            code.Emit(ILOpcode.call, emitter.NewToken(bound));
            code.Emit(ILOpcode.dup);
            code.Emit(ILOpcode.brtrue, done);
            code.Emit(ILOpcode.pop);
            code.EmitLdArg(0);
            code.EmitLdArg(1);
            code.Emit(ILOpcode.callvirt, emitter.NewToken(load));
            code.Emit(ILOpcode.dup);
            code.Emit(ILOpcode.brtrue, done);
            code.Emit(ILOpcode.pop);
            code.EmitLdArg(0);
            code.EmitLdArg(1);
            code.Emit(ILOpcode.call, emitter.NewToken(fallback));
            code.EmitLabel(done);
            code.Emit(ILOpcode.ret);
            return emitter.Link(method);
        }

        private static MetadataType Contexts(AppTypeSystemContext universe)
            => universe.OsNetRuntimeType("LoadContexts") ?? throw Missing("OsNet.Runtime.LoadContexts");

        private static MethodDesc Required(MetadataType type, string name, int parameters)
        {
            foreach (MethodDesc candidate in type.GetMethods())
            {
                if (Named(candidate, name, parameters))
                    return candidate;
            }
            throw Missing(type.ToString() + "." + name);
        }

        private static Exception Missing(string what) => new MissingMemberException("load context redirect: no " + what);

        private static bool Named(MethodDesc method, string name, int parameters)
            => method.Signature.Length == parameters && method.Name.StringEquals(name);
    }
}
