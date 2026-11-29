using Internal.TypeSystem;
using OsNet.Kernel.Runtime;

namespace OsNet.Kernel.Execution
{
    /// <summary>Objects of the app world made by the kernel: strings, and instances built with their default constructor.</summary>
    /// <remarks>
    /// Results are raw object pointers. Until app code stores them, they are reachable only from the caller's stack
    /// and registers, which the GC scans conservatively.
    /// </remarks>
    internal static unsafe class AppObjects
    {
        public static void* NewString(string text) => NewString(ExecutionEngine.Context, text);

        public static void* NewString(AppTypeSystemContext universe, string text)
        {
            MethodTable* stringType = RuntimeTypes.Get(universe.GetWellKnownType(WellKnownType.String));
            byte* str = (byte*)GcHeap.NewArrayUnchecked(stringType, text.Length);
            char* chars = (char*)(str + sizeof(void*) + sizeof(int));     // after the MethodTable pointer and Length
            for (int i = 0; i < text.Length; i++)
                chars[i] = text[i];
            return str;
        }

        /// <summary>A new app-world exception of CoreLib type <paramref name="typeNamespace"/>.<paramref name="typeName"/>, made with its (string message) constructor.</summary>
        public static void* NewException(AppTypeSystemContext universe, string typeNamespace, string typeName, string message)
        {
            MetadataType type = universe.CoreLibType(typeNamespace, typeName);
            TypeSystemContext context = type.Context;
            var signature = new MethodSignature(MethodSignatureFlags.None, 0, context.GetWellKnownType(WellKnownType.Void),
                [context.GetWellKnownType(WellKnownType.String)]);
            MethodDesc constructor = type.GetMethod(".ctor"u8, signature)
                ?? throw new System.MissingMethodException(type.ToString(), ".ctor(string)");
            void* obj = GcHeap.AllocatePinned(RuntimeTypes.Get(type));
            ((delegate*<void*, void*, void>)MethodEntryPoints.Code(constructor))(obj, NewString(universe, message));
            return obj;
        }

        /// <summary>A new <paramref name="type"/>, run through its parameterless constructor (JIT-compiled app code).</summary>
        public static void* New(MetadataType type)
        {
            MethodDesc constructor = type.GetDefaultConstructor()
                ?? throw new System.MissingMethodException(type.ToString(), ".ctor");
            void* obj = GcHeap.AllocatePinned(RuntimeTypes.Get(type));
            ((delegate*<void*, void>)MethodEntryPoints.Code(constructor))(obj);
            return obj;
        }
    }
}
