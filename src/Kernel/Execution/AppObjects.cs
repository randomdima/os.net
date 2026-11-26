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
        public static void* NewString(string text)
        {
            MethodTable* stringType = RuntimeTypes.Get(ExecutionEngine.Context.GetWellKnownType(WellKnownType.String));
            byte* str = (byte*)GcHeap.NewArrayUnchecked(stringType, text.Length);
            char* chars = (char*)(str + sizeof(void*) + sizeof(int));     // after the MethodTable pointer and Length
            for (int i = 0; i < text.Length; i++)
                chars[i] = text[i];
            return str;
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
