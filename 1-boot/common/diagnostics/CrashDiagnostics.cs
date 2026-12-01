using System.Runtime.CompilerServices;

namespace OsNet.Kernel.Diagnostics
{
    /// <summary>
    /// Deliberate faults that exercise the panic path end to end (register dump, stack walk, host-side
    /// symbolisation). Selected with the <c>crash</c> command-line flag: <c>dotnet build -p:Cmdline=crash &amp;&amp; dotnet run --project common/tools/qemu</c>.
    /// </summary>
    internal static unsafe class CrashDiagnostics
    {
        /// <summary>Lowest page of the dynamic region's guard band: never mapped.</summary>
        private const ulong UnmappedAddress = 0xFFFF_FE00_0000_0000;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void PageFaultInNestedCalls() => Outer();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Outer() => Inner(UnmappedAddress);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Inner(ulong address)
        {
            *(ulong*)address = 0xDEAD;
        }
    }
}
