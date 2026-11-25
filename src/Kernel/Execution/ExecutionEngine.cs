using System;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace OsNet.Kernel.Execution
{
    /// <summary>Runs IL apps from the ramdisk (OS-Plan.md M4). One app domain, created on first use, for now.</summary>
    internal static unsafe class ExecutionEngine
    {
        private static AppTypeSystemContext s_context;

        public static AppTypeSystemContext Context => s_context ??= new AppTypeSystemContext();

        /// <summary>Runs <c>static int Main()</c> or <c>static void Main()</c> of <paramref name="appName"/><c>.dll</c>.</summary>
        /// <returns>The exit code: Main's result, or 0 for a void Main.</returns>
        public static int Run(string appName)
        {
            EcmaModule module = Context.LoadModule(appName, throwIfNotFound: true);
            MethodDesc main = module.EntryPoint ?? throw new BadImageFormatException(appName + " has no entry point");
            MethodSignature signature = main.Signature;
            if (signature.Length != 0)
                throw new NotSupportedException("Main(string[]) is not supported yet");
            void* code = MethodEntryPoints.Code(main);
            if (signature.ReturnType.IsVoid)
            {
                ((delegate*<void>)code)();
                return 0;
            }
            return ((delegate*<int>)code)();
        }

        /// <summary>The compiled code of <paramref name="typeName"/>.<paramref name="methodName"/> in an app; for tests and diagnostics.</summary>
        public static void* Compile(string appName, string typeNamespace, string typeName, string methodName)
        {
            EcmaModule module = Context.LoadModule(appName, throwIfNotFound: true);
            var type = (MetadataType)module.GetType(System.Text.Encoding.UTF8.GetBytes(typeNamespace), System.Text.Encoding.UTF8.GetBytes(typeName));
            MethodDesc method = type.GetMethod(System.Text.Encoding.UTF8.GetBytes(methodName), null)
                ?? throw new MissingMethodException(typeName, methodName);
            return MethodEntryPoints.Code(method);
        }
    }
}
