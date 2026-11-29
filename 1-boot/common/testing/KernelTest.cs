using OsNet.Kernel.Diagnostics;

namespace OsNet.Kernel.Testing
{
    /// <summary>
    /// In-kernel test runner: each test is a static method; assertions record failures and let the test continue.
    /// A kernel exception escaping a test fails it; an app exception escaping one still panics (no kernel catch matches it).
    /// </summary>
    /// <remarks>
    /// Output lines (<c>[test] name ... ok|FAILED</c> and the summary) are for humans; the host learns the
    /// verdict from the QEMU exit code.
    /// </remarks>
    internal unsafe struct TestRun
    {
        public int Passed;
        public int Failed;

        /// <summary>
        /// <c>tests=prefix</c> on the kernel command line runs only the tests whose names start with it. Measurements
        /// (<c>bench.</c>) run only when the prefix names them.
        /// </summary>
        private static readonly string s_filter = Boot.CommandLine.Option("tests");

        /// <summary>Whether <paramref name="name"/> starts with one of the filter's comma-separated prefixes.</summary>
        private static bool Selected(string name)
        {
            foreach (string prefix in s_filter.Split(','))
            {
                if (name.StartsWith(prefix, System.StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        public void Run(string name, delegate*<void> test)
        {
            if (s_filter != null && !Selected(name))
                return;
            if (name.StartsWith("bench.", System.StringComparison.Ordinal) && (s_filter == null || !s_filter.StartsWith("bench", System.StringComparison.Ordinal)))
                return;
            int failuresBefore = Assert.FailureCount;
            Log.Write("[test] ");
            Log.Write(name);
            Log.WriteLine(" ...");
            TestWatchdog.Enter(name);
            ulong started = Time.Tsc.NanosecondsSinceBoot;
            try
            {
                test();
            }
            catch (System.Exception e)
            {
                Assert.True(false, "unhandled " + e.GetType().Name + ": " + e.Message);
            }
            ulong milliseconds = (Time.Tsc.NanosecondsSinceBoot - started) / 1_000_000;
            TestWatchdog.Leave();
            if (Assert.FailureCount == failuresBefore)
            {
                Passed++;
                Log.Write("[test] ");
                Log.Write(name);
                Log.Write(" ok (");
                Log.WriteDecimal(milliseconds);
                Log.WriteLine(" ms)");
            }
            else
            {
                Failed++;
                Log.Write("[test] ");
                Log.Write(name);
                Log.WriteLine(" FAILED");
            }
        }

        /// <summary>No failures, and at least one test ran: a <c>tests=</c> prefix that matches nothing is a mistake.</summary>
        public readonly bool Succeeded => Failed == 0 && Passed != 0;

        public void WriteSummary()
        {
            Log.Write("[test] summary: ");
            Log.WriteDecimal((ulong)Passed);
            Log.Write(" passed, ");
            Log.WriteDecimal((ulong)Failed);
            Log.WriteLine(" failed");
            Log.Write("[test] memory: reserve beside the GC heap at its fullest ");
            Log.WriteDecimal(Memory.PhysicalMemory.LowestFreeBytes / 1024);
            Log.Write(" KiB free; GC heap ");
            Log.WriteDecimal(Runtime.GcHeap.Bytes / 1024);
            Log.Write(" KiB, ");
            Log.WriteDecimal(Runtime.GcEnvironment.BytesInUse / 1024);
            Log.WriteLine(" KiB in use");
            if (Passed + Failed == 0)
                Log.WriteLine("[test] no test matched tests=" + s_filter);
        }
    }

    internal static class Assert
    {
        private static int s_failures;

        public static int FailureCount => s_failures;

        public static void True(bool condition, string what)
        {
            if (!condition)
                Fail(what);
        }

        public static void False(bool condition, string what) => True(!condition, what);

        public static void Equal(ulong expected, ulong actual, string what)
        {
            if (expected == actual)
                return;
            Fail(what);
            Log.Write("        expected ");
            Log.WriteHex(expected);
            Log.Write(", actual ");
            Log.WriteHex(actual);
            Log.WriteChar('\n');
        }

        public static void InRange(ulong low, ulong high, ulong actual, string what)
        {
            if (actual >= low && actual <= high)
                return;
            Fail(what);
            Log.Write("        expected [");
            Log.WriteDecimal(low);
            Log.Write(", ");
            Log.WriteDecimal(high);
            Log.Write("], actual ");
            Log.WriteDecimal(actual);
            Log.WriteChar('\n');
        }

        private static void Fail(string what)
        {
            s_failures++;
            Log.Write("    assertion failed: ");
            Log.WriteLine(what);
        }
    }
}
