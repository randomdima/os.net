using Internal.TypeSystem;

namespace OsNet.Kernel.Execution
{
    /// <summary>Looks up the trusted universe's CoreLib types and methods the engine needs by name; throws when missing.</summary>
    /// <remarks>Code that may serve an isolated universe asks that universe (<see cref="AppTypeSystemContext.CoreLibType"/>).</remarks>
    internal static class CoreLib
    {
        public static MetadataType Type(string typeNamespace, string name) => ExecutionEngine.Context.CoreLibType(typeNamespace, name);

        public static MethodDesc Method(string typeNamespace, string typeName, string methodName)
            => ExecutionEngine.Context.CoreLibMethod(typeNamespace, typeName, methodName);
    }

    /// <summary>Which type universe a type, method, MethodTable or code address belongs to (OS-Plan.md §3.11).</summary>
    internal static unsafe class Universes
    {
        public static AppTypeSystemContext Of(TypeDesc type) => (AppTypeSystemContext)type.Context;

        public static AppTypeSystemContext Of(MethodDesc method) => (AppTypeSystemContext)method.Context;

        /// <summary>The universe of an engine-built MethodTable; null for the kernel image's own.</summary>
        public static AppTypeSystemContext OfMethodTable(Runtime.MethodTable* methodTable)
            => RuntimeTypes.TryTypeOf(methodTable) is { } type ? Of(type) : null;

        /// <summary>The universe whose JIT-compiled code holds <paramref name="address"/>; null outside the code heap.</summary>
        public static AppTypeSystemContext OfCode(ulong address)
        {
            MethodDesc method = Runtime.Jit.CodeHeap.Contains((void*)address) ? JitFrames.MethodAt(address) : null;
            return method == null ? null : Of(method);
        }

        /// <summary>The universe with id <paramref name="id"/>: 0 the trusted one; null if there is no such live universe.</summary>
        public static AppTypeSystemContext Find(int id)
            => id == 0 ? ExecutionEngine.Context : LoadContext.Find(id) is { IsUniverseRoot: true } root ? root.Universe : null;

        /// <summary>The universe the calling thread was started for.</summary>
        public static AppTypeSystemContext OfCurrentThread() => Find(Threading.Scheduler.Current->UniverseId) ?? ExecutionEngine.Context;
    }
}
