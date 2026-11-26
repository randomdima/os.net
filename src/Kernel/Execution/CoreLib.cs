using System;
using System.Text;
using Internal.TypeSystem;

namespace OsNet.Kernel.Execution
{
    /// <summary>Looks up the app domain's CoreLib types and methods the engine needs by name; throws when missing.</summary>
    internal static class CoreLib
    {
        public static MetadataType Type(string typeNamespace, string name)
            => (MetadataType)ExecutionEngine.Context.SystemModule.GetType(Encoding.UTF8.GetBytes(typeNamespace), Encoding.UTF8.GetBytes(name), throwIfNotFound: true);

        public static MethodDesc Method(string typeNamespace, string typeName, string methodName)
            => Type(typeNamespace, typeName).GetMethod(Encoding.UTF8.GetBytes(methodName), null)
                ?? throw new MissingMethodException(typeNamespace + "." + typeName, methodName);
    }
}
