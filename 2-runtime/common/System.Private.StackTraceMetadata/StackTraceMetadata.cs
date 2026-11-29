using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Internal.Runtime.Augments;

namespace Internal.StackTraceMetadata
{
    /// <summary>Method names for stack frames, from the os.net execution engine (OsNetApps_DescribeMethod).</summary>
    internal sealed unsafe class EngineStackTraceMetadata : StackTraceMetadataCallbacks
    {
        private const int StackCapacity = 1024;

        [DllImport("osnet", EntryPoint = "OsNetApps_DescribeMethod")]
        private static extern int DescribeMethod(IntPtr address, char* buffer, int capacity);

        /// <remarks>No line numbers: the engine has no debug information for IL yet.</remarks>
        public override string TryGetMethodStackFrameInfo(IntPtr methodStartAddress, int offset, bool needsFileInfo, out string owningType,
            out string genericArgs, out string methodSignature, out bool isStackTraceHidden, out string fileName, out int lineNumber)
        {
            owningType = null;
            genericArgs = null;
            methodSignature = null;
            isStackTraceHidden = false;
            fileName = null;
            lineNumber = 0;

            char* stackBuffer = stackalloc char[StackCapacity];
            int length = DescribeMethod(methodStartAddress, stackBuffer, StackCapacity);
            if (length == 0)
                return null;
            ReadOnlySpan<char> description;
            if (length <= StackCapacity)
            {
                description = new ReadOnlySpan<char>(stackBuffer, length);
            }
            else
            {
                var heapBuffer = new char[length];
                fixed (char* buffer = heapBuffer)
                    length = DescribeMethod(methodStartAddress, buffer, heapBuffer.Length);
                description = heapBuffer.AsSpan(0, Math.Min(length, heapBuffer.Length));
            }
            int typeEnd = description.IndexOf('\n');
            int nameEnd = typeEnd + 1 + description.Slice(typeEnd + 1).IndexOf('\n');
            owningType = new string(description.Slice(0, typeEnd));
            methodSignature = new string(description.Slice(nameEnd + 1));
            return new string(description.Slice(typeEnd + 1, nameEnd - typeEnd - 1));
        }

        public override DiagnosticMethodInfo TryGetDiagnosticMethodInfoFromStartAddress(IntPtr methodStartAddress) => null;
    }
}

namespace Internal.Runtime.CompilerHelpers
{
    /// <summary>Run by the execution engine at app-domain creation, as ILC's startup code runs library initializers.</summary>
    public static class LibraryInitializer
    {
        public static void InitializeLibrary() => RuntimeAugments.InitializeStackTraceMetadataSupport(new Internal.StackTraceMetadata.EngineStackTraceMetadata());
    }
}
