using OsNet.Kernel.Diagnostics;

namespace OsNet.Kernel.Testing
{
    /// <summary>
    /// In-kernel test runner: each test is a static method; assertions record failures and let the test
    /// continue, because the kernel world has no exceptions yet.
    /// </summary>
    /// <remarks>
    /// Output lines (<c>[test] name ... ok|FAILED</c> and the summary) are parsed by nothing but humans for
    /// now; the framed serial protocol of OS-Plan.md §9 replaces them once tests outgrow a log.
    /// </remarks>
    internal unsafe struct TestRun
    {
        public int Passed;
        public int Failed;

        /// <summary><c>tests=prefix</c> on the kernel command line runs only the tests whose names start with it.</summary>
        private static readonly string s_filter = Boot.CommandLine.Option("tests");

        public void Run(string name, delegate*<void> test)
        {
            if (s_filter != null && !name.StartsWith(s_filter, System.StringComparison.Ordinal))
                return;
            int failuresBefore = Assert.FailureCount;
            Log.Write("[test] ");
            Log.Write(name);
            Log.WriteLine(" ...");
            TestWatchdog.Enter(name);
            ulong started = Time.Tsc.NanosecondsSinceBoot;
            test();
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

        public void WriteSummary()
        {
            Log.Write("[test] summary: ");
            Log.WriteDecimal((ulong)Passed);
            Log.Write(" passed, ");
            Log.WriteDecimal((ulong)Failed);
            Log.WriteLine(" failed");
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
