using System;
using Internal.IL;
using Internal.IL.Stubs;
using Internal.TypeSystem;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// Where the app world's thread pool meets the kernel scheduler (Scheduling-Plan.md S2–S4), as JIT-time IL edits of
    /// CoreLib and System.Net.Sockets, which stay unmodified on disk:
    /// <list type="bullet">
    /// <item>the thread procedures of the pool's workers and gate, the timer queue and the socket engine first tell the
    /// kernel their role (<c>OsNet.Runtime.ThreadRoles</c>), and <c>Thread.Sleep</c> announces a sleep;</item>
    /// <item>the pool's one semaphore parks and releases idle workers in the kernel (<c>OsNetApps_PoolPark</c> and
    /// <c>OsNetApps_PoolUnpark</c>), which therefore knows an idle park from a block in user code;</item>
    /// <item><c>ThreadPool.NotifyThreadBlocked</c> reports nothing: the kernel counts every block of a pool worker,
    /// <c>Task.Wait</c>'s included, and <c>ThreadRoles</c>' compensation thread passes the count to the pool.</item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// Methods are matched by owner, name and parameter count against the pinned sources (OS-Plan.md §5.3). A redirect
    /// whose target is missing fails loudly at compilation instead of leaving the pool silently unaware.
    /// </remarks>
    internal static class SchedulingRedirects
    {
        /// <summary>Replacement or wrapped IL for <paramref name="method"/> (whose own IL is <paramref name="il"/>); null to keep it.</summary>
        public static MethodIL TryRedirect(MethodDesc method, MethodIL il)
        {
            if (il == null || method.HasInstantiation || method.OwningType is not MetadataType owner || owner.HasInstantiation)
                return null;
            if (owner.Module == ExecutionEngine.Context.SystemModule)
                return AppRedirect(method, owner) ?? CoreLibRedirect(method, owner, il);
            if (Is(owner, "System.Net.Sockets", "SocketAsyncEngine") && Named(method, "EventLoop", 0)
                && owner.Module.Assembly.GetName().Name == "System.Net.Sockets")
                return Prologue(method, il, "MarkSocketEngine");
            if (Is(owner, "OsNet.Runtime", "ThreadRoles") && owner.Module.Assembly.GetName().Name == "OsNet.Runtime")
                return ThreadRolesBody(method);
            return null;
        }

        private static MethodIL CoreLibRedirect(MethodDesc method, MetadataType owner, MethodIL il)
        {
            MetadataType outer = owner.ContainingType as MetadataType;
            if (!(outer ?? owner).Namespace.StringEquals("System.Threading"))
                return null;
            if (outer != null && outer.Name.StringEquals("PortableThreadPool"))
            {
                if (owner.Name.StringEquals("WorkerThread") && Named(method, "WorkerThreadStart", 0))
                    return Prologue(method, il, "MarkPoolWorker");
                if (owner.Name.StringEquals("GateThread") && Named(method, "GateThreadStart", 0))
                    return Prologue(method, il, "MarkPoolGate");
                return null;
            }
            if (outer != null && outer.Name.StringEquals("WaitSubsystem") && owner.Name.StringEquals("ThreadWaitInfo")
                && Named(method, "Sleep", 2) && method.Signature.IsStatic)
                return Prologue(method, il, "ExpectSleep");
            if (outer != null)
                return null;
            if (owner.Name.StringEquals("TimerQueue") && Named(method, "TimerThread", 0))
                return Prologue(method, il, "MarkTimer");
            if (owner.Name.StringEquals("LowLevelLifoSemaphore"))
            {
                if (Named(method, "Block", 1) && !method.Signature.IsStatic)
                    return Forward(method, "PoolPark");
                if (Named(method, "WakeOne", 0) && !method.Signature.IsStatic)
                    return Forward(method, "PoolUnpark");
                return null;
            }
            if (owner.Name.StringEquals("ThreadPool") && Named(method, "NotifyThreadBlocked", 0) && method.Signature.IsStatic)
            {
                var emitter = new ILEmitter();
                ILCodeStream code = emitter.NewCodeStream();
                code.EmitLdc(0);
                code.Emit(ILOpcode.ret);
                return emitter.Link(method);
            }
            return null;
        }

        /// <summary>
        /// What is per app rather than per process (OS-Plan.md §3.7): <c>AppContext.BaseDirectory</c> is the calling app's
        /// directory, and <c>Environment.FailFast</c> ends the calling app, not the machine (<c>OsNet.Runtime.App</c>).
        /// </summary>
        private static MethodIL AppRedirect(MethodDesc method, MetadataType owner)
        {
            if (owner.ContainingType != null || !owner.Namespace.StringEquals("System") || !method.Signature.IsStatic)
                return null;
            if (owner.Name.StringEquals("AppContext") && Named(method, "get_BaseDirectory", 0))
                return ForwardStatic(method, AppType(), "GetBaseDirectory");
            if (owner.Name.StringEquals("Environment") && method.Name.StringEquals("FailFast") && method.Signature.Length is 1 or 2
                && method.Signature[0].IsString)
                return ForwardStatic(method, AppType(), method.Signature.Length == 1 ? "FailFast" : "FailFastWithException");
            return null;
        }

        private static MetadataType AppType()
            => ExecutionEngine.Context.LoadModule("OsNet.Runtime", throwIfNotFound: false)
                ?.GetType("OsNet.Runtime"u8, "App"u8, throwIfNotFound: false) as MetadataType
               ?? throw Missing("OsNet.Runtime.App");

        /// <summary>A static method's body as a call of <paramref name="type"/>.<paramref name="target"/> with its arguments.</summary>
        private static MethodIL ForwardStatic(MethodDesc method, MetadataType type, string target)
        {
            MethodDesc callee = Required(type, target, method.Signature.Length);
            var emitter = new ILEmitter();
            ILCodeStream code = emitter.NewCodeStream();
            for (int i = 0; i < method.Signature.Length; i++)
                code.EmitLdArg(i);
            code.Emit(ILOpcode.call, emitter.NewToken(callee));
            code.Emit(ILOpcode.ret);
            return emitter.Link(method);
        }

        /// <summary>Bodies the engine gives <c>ThreadRoles</c>' placeholders: calls into CoreLib internals.</summary>
        private static MethodIL ThreadRolesBody(MethodDesc method)
        {
            bool blocked = Named(method, "NotifyBlocked", 0);
            if (blocked || Named(method, "NotifyUnblocked", 0))
            {
                MetadataType pool = CoreLib.Type("System.Threading", "PortableThreadPool");
                FieldDesc instance = pool.GetField("ThreadPoolInstance"u8) ?? throw Missing("PortableThreadPool.ThreadPoolInstance");
                MethodDesc notify = Required(pool, blocked ? "NotifyThreadBlocked" : "NotifyThreadUnblocked", 0);
                var emitter = new ILEmitter();
                ILCodeStream code = emitter.NewCodeStream();
                code.Emit(ILOpcode.ldsfld, emitter.NewToken(instance));
                code.Emit(ILOpcode.call, emitter.NewToken(notify));
                code.Emit(ILOpcode.ret);
                return emitter.Link(method);
            }
            if (Named(method, "MarkPoolThread", 1))
            {
                MethodDesc setter = Required(CoreLib.Type("System.Threading", "Thread"), "set_IsThreadPoolThread", 1);
                var emitter = new ILEmitter();
                ILCodeStream code = emitter.NewCodeStream();
                code.EmitLdArg(0);
                code.EmitLdc(1);
                code.Emit(ILOpcode.call, emitter.NewToken(setter));
                code.Emit(ILOpcode.ret);
                return emitter.Link(method);
            }
            return null;
        }

        /// <summary>An instance method's body as a call of <c>ThreadRoles.<paramref name="target"/></c> with its arguments (not <c>this</c>).</summary>
        private static MethodIL Forward(MethodDesc method, string target)
        {
            MethodDesc callee = Required(ThreadRoles(), target, method.Signature.Length);
            var emitter = new ILEmitter();
            ILCodeStream code = emitter.NewCodeStream();
            for (int i = 1; i <= method.Signature.Length; i++)
                code.EmitLdArg(i);
            code.Emit(ILOpcode.call, emitter.NewToken(callee));
            code.Emit(ILOpcode.ret);
            return emitter.Link(method);
        }

        private static MethodIL Prologue(MethodDesc method, MethodIL il, string hook)
            => new PrologueMethodIL(il, Required(ThreadRoles(), hook, 0));

        private static MetadataType ThreadRoles()
            => ExecutionEngine.Context.LoadModule("OsNet.Runtime", throwIfNotFound: false)
                ?.GetType("OsNet.Runtime"u8, "ThreadRoles"u8, throwIfNotFound: false) as MetadataType
               ?? throw Missing("OsNet.Runtime.ThreadRoles");

        private static MethodDesc Required(MetadataType type, string name, int parameters)
        {
            foreach (MethodDesc candidate in type.GetMethods())
            {
                if (Named(candidate, name, parameters))
                    return candidate;
            }
            throw Missing(type.ToString() + "." + name);
        }

        private static Exception Missing(string what) => new MissingMemberException("scheduling redirect: no " + what + " (OS-Plan.md §5.3)");

        private static bool Is(MetadataType type, string ns, string name) => type.Namespace.StringEquals(ns) && type.Name.StringEquals(name);

        private static bool Named(MethodDesc method, string name, int parameters)
            => method.Signature.Length == parameters && method.Name.StringEquals(name);

        /// <summary>
        /// A method's own IL behind one prepended call of a static, parameterless, void method. Branches are relative, so
        /// only exception regions move.
        /// </summary>
        private sealed class PrologueMethodIL : MethodIL
        {
            private const int HookToken = 0x7F00_0001;      // no metadata table has this tag
            private const int PrologueBytes = 5;

            private readonly MethodIL _original;
            private readonly MethodDesc _hook;
            private byte[] _bytes;

            public PrologueMethodIL(MethodIL original, MethodDesc hook)
            {
                _original = original;
                _hook = hook;
            }

            public override MethodDesc OwningMethod => _original.OwningMethod;
            public override int MaxStack => _original.MaxStack;
            public override bool IsInitLocals => _original.IsInitLocals;
            public override LocalVariableDefinition[] GetLocals() => _original.GetLocals();

            public override byte[] GetILBytes()
            {
                if (_bytes != null)
                    return _bytes;
                byte[] body = _original.GetILBytes();
                var bytes = new byte[PrologueBytes + body.Length];
                bytes[0] = (byte)ILOpcode.call;
                BitConverter.TryWriteBytes(new Span<byte>(bytes, 1, 4), HookToken);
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
    }
}
