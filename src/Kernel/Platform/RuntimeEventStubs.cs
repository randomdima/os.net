using System.Runtime;

namespace OsNet.Kernel.Platform
{
    /// <summary>
    /// Runtime event hooks the app CoreLib calls (NativeAOT's EventPipe glue). os.net has no event tracing, so they
    /// do nothing.
    /// </summary>
    internal static unsafe class RuntimeEventStubs
    {
        [RuntimeExport("NativeRuntimeEventSource_LogExceptionThrown")]
        private static void LogExceptionThrown(char* exceptionTypeName, char* exceptionMessage, nint faultingIP, int hresult) { }
    }
}
