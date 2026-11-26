using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Internal.Runtime.Augments;

namespace Internal.StackTraceMetadata
{
    /// <summary>Method names for stack frames, from the os.net execution engine (OsNetApps_DescribeMethod).</summary>
    internal sealed unsafe class EngineStackTraceMetadata : StackTraceMetadataCallbacks
    {
        private const int Capacity = 1024;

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

            char* buffer = stackalloc char[Capacity];
            int length = DescribeMethod(methodStartAddress, buffer, Capacity);
            if (length == 0)
                return null;
            var description = new ReadOnlySpan<char>(buffer, length);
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
