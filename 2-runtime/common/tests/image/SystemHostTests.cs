using System.Collections.Generic;
using OsNet.Kernel.Execution;

namespace OsNet.Kernel.Testing
{
    /// <summary>
    /// The system host under test: started in the background on first need, without its shell, so tests that need the
    /// host's services (the disk, the network) can run apps; its self-tests (drivers, interrupt lines, the network) report here.
    /// </summary>
    internal static unsafe class SystemHostTests
    {
        /// <summary>
        /// No shell; the network configured before the host reports started, its resolver asking the host-side test DNS
        /// server (common/tools/qemu (EchoServer) on the echo port + 1, reached as 10.0.2.2). The self-tests run on the kernel
        /// command line's <c>test</c> flag and report through OsNetHost_TestResult. No apps from <see cref="NoStartApps"/>, and
        /// no network supervision (Remote-Diagnostics-Plan.md A7): a short host the tests measure needs no probes.
        /// </summary>
        private const string Options = "Shell.Enabled=false Network.WaitForAddress=true Network.Dns.Server=10.0.2.2 Network.Dns.Port=5556 Recovery.Enabled=false " + NoStartApps;

        /// <summary>
        /// Empties the image's <c>Apps.Start</c> for a host the tests start (the host's configuration takes a key's last
        /// value): a reloaded suites boot keeps its entry's <c>Apps.Start=admin</c> (Remote-Diagnostics-Plan.md A5), and the
        /// admin service, with a client reading it, skewed the memory the tests measure (<c>ee.unload_reclaims</c>).
        /// </summary>
        public const string NoStartApps = "Apps.Start=";

        private static bool s_started;
        /// <summary>The host's self-tests ran in this boot: a host started again (after the scripted shell test) skips them.</summary>
        private static bool s_selfTested;

        public static void Register(ref TestRun run) => run.Run("host.self_tests", &SelfTests);

        /// <summary>Starts the host if it is not running; a failure to start fails the calling test.</summary>
        public static void Ensure()
        {
            if (s_started)
                return;
            s_started = true;
            SystemHost.StartInBackground(s_selfTested ? Options + " SelfTests=false" : Options);
            s_selfTested = true;
            Assert.True(SystemHost.WaitStarted(180_000), "the system host started");
        }

        /// <summary>
        /// Waits for the background host's self-tests, if it runs: they run apps (isolated ones among them) beside the
        /// calling test, whose memory measurements they would skew. <c>host.self_tests</c> checks their results.
        /// </summary>
        public static void WaitSelfTests()
        {
            if (s_started)
                SystemHost.WaitTestResults(120_000);
        }

        /// <summary>After the last test: the background host, if one runs, stops as at shutdown (it writes its code cache).</summary>
        public static void StopAtEnd()
        {
            if (!s_started)
                return;
            s_started = false;
            SystemHost.StopBackground();
        }

        /// <summary>Stops the background host, if one runs.</summary>
        public static void Stop()
        {
            if (!s_started)
                return;
            s_started = false;
            Assert.Equal(0, (ulong)SystemHost.StopBackground(), "the background host stops on request with exit code 0");
        }

        private static void SelfTests()
        {
            Ensure();
            List<(string Name, bool Passed)> results = SystemHost.WaitTestResults(120_000);
            Assert.True(results.Count != 0, "the host ran its self-tests");
            foreach ((string name, bool passed) in results)
            {
                Diagnostics.Log.WriteLine("    " + name + (passed ? " ok" : " FAILED"));
                Assert.True(passed, name);
            }
        }

        /// <summary>Runs a command line through the host's app manager, which finds apps on the data disk as the host's shell does.</summary>
        public static int RunThroughAppManager(string commandLine)
        {
            Ensure();
            var run = (delegate*<void*, int>)ExecutionEngine.Compile("OsNet.Host", "OsNet.Host.Apps", "AppManager", "RunForNucleus");
            return run(AppObjects.NewString(commandLine));
        }
    }
}
