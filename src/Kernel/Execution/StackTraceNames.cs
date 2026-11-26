using System.Text;
using Internal.TypeSystem;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// Names of JIT-compiled methods for the app world's stack traces (os.net's System.Private.StackTraceMetadata),
    /// from the engine's record of what it compiled where: always exact, even for code compiled after the first trace.
    /// </summary>
    internal static unsafe class StackTraceNames
    {
        /// <summary>
        /// OsNetApps_DescribeMethod: "owning type\nmethod name\nparameter types" for the method whose code contains
        /// <paramref name="address"/>, into <paramref name="buffer"/>; 0 if the address is not JIT-compiled code.
        /// </summary>
        /// <returns>The description's full length: when over <paramref name="capacity"/>, only a prefix was written.</returns>
        public static int Describe(nint address, char* buffer, int capacity)
        {
            MethodDesc method = JitFrames.MethodAt((ulong)address);
            if (method == null)
                return 0;
            var text = new StringBuilder();
            AppendType(text, method.OwningType);
            text.Append('\n').Append(method.GetName());
            if (method.HasInstantiation)
                AppendInstantiation(text, method.Instantiation);
            text.Append('\n');
            AppendParameters(text, method.Signature);
            int length = text.Length < capacity ? text.Length : capacity;
            for (int i = 0; i < length; i++)
                buffer[i] = text[i];
            return text.Length;
        }

        /// <summary>As .NET prints types in stack traces: Namespace.Outer+Inner, generic arguments in brackets.</summary>
        private static void AppendType(StringBuilder text, TypeDesc type)
        {
            switch (type)
            {
                case ArrayType array:
                    AppendType(text, array.ElementType);
                    text.Append('[').Append(',', array.Rank - 1).Append(']');
                    return;
                case ByRefType byRef:
                    AppendType(text, byRef.ParameterType);
                    text.Append('&');
                    return;
                case FunctionPointerType functionPointer:
                    text.Append("delegate*<");
                    for (int i = 0; i < functionPointer.Signature.Length; i++)
                    {
                        AppendType(text, functionPointer.Signature[i]);
                        text.Append(", ");
                    }
                    AppendType(text, functionPointer.Signature.ReturnType);
                    text.Append('>');
                    return;
                case PointerType pointer:
                    AppendType(text, pointer.ParameterType);
                    text.Append('*');
                    return;
                case MetadataType metadataType:
                    if (metadataType.ContainingType != null)
                    {
                        AppendType(text, metadataType.ContainingType.GetTypeDefinition());
                        text.Append('+');
                    }
                    else if (!metadataType.Namespace.IsEmpty)
                    {
                        text.Append(metadataType.GetNamespace()).Append('.');
                    }
                    text.Append(metadataType.GetName());
                    if (metadataType.HasInstantiation && !metadataType.IsGenericDefinition)
                        AppendInstantiation(text, metadataType.Instantiation);
                    return;
                default:
                    text.Append(type.ToString());
                    return;
            }
        }

        private static void AppendParameters(StringBuilder text, MethodSignature signature)
        {
            for (int i = 0; i < signature.Length; i++)
            {
                if (i != 0)
                    text.Append(", ");
                AppendType(text, signature[i]);
            }
        }

        private static void AppendInstantiation(StringBuilder text, Instantiation instantiation)
        {
            text.Append('[');
            for (int i = 0; i < instantiation.Length; i++)
            {
                if (i != 0)
                    text.Append(',');
                AppendType(text, instantiation[i]);
            }
            text.Append(']');
        }
    }
}
