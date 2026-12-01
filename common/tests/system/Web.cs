using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OsNet.GpuHarness;

namespace OsNet.SystemTest
{
    /// <summary>The guest's web apps through QEMU's port forward: their pages, and their latency and throughput.</summary>
    internal static class Web
    {
        private static readonly string HttpLoadPath = Path.Combine(Paths.Root, "build/bin/HttpLoad/Release/net11.0/http-load.dll");

        public static bool HttpLoadBuilt => File.Exists(HttpLoadPath);

        /// <summary>A client of its own connection(s), as urllib's and http.client's were: no proxy, 120 s to answer.</summary>
        private static HttpClient Client(int maxConnections = int.MaxValue) =>
            new(new SocketsHttpHandler { UseProxy = false, MaxConnectionsPerServer = maxConnections }) { Timeout = TimeSpan.FromSeconds(120) };

        private static readonly HttpClient Shared = Client();

        /// <summary>Sends a request; connection failures and timeouts are IOException (Python's OSError).</summary>
        private static HttpResponseMessage Send(HttpClient client, HttpRequestMessage request, bool urllib)
        {
            try
            {
                return client.Send(request);
            }
            catch (HttpRequestException e)
            {
                string reason = e.InnerException != null ? Py.Describe(e.InnerException) : e.Message;
                throw new IOException(urllib ? $"<urlopen error {reason}>" : reason, e);
            }
            catch (TaskCanceledException e)
            {
                throw new IOException("timed out", e);
            }
        }

        private static byte[] Body(HttpResponseMessage response)
        {
            var body = new MemoryStream();
            response.Content.ReadAsStream().CopyTo(body);
            return body.ToArray();
        }

        /// <summary>urlopen: a GET on a connection of its own; an error status is IOException with the body's start.</summary>
        public static string HttpGet(int hostPort, string path)
        {
            double started = Py.Monotonic();
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{hostPort}{path}");
            request.Headers.ConnectionClose = true;
            using HttpResponseMessage response = Send(Shared, request, urllib: true);
            byte[] body = Body(response);
            int status = (int)response.StatusCode;
            if (status >= 400)
                throw new IOException($"HTTP Error {status}: {response.ReasonPhrase} after {Py.Fixed(Py.Monotonic() - started, 1)} s, body {Py.Repr(body.AsSpan(0, Math.Min(body.Length, 500)))}");
            return Encoding.UTF8.GetString(body);
        }

        /// <summary>Host to guest through QEMU's port forward: two pages, then /quit ends the app.</summary>
        public static List<string> QueryHttpd(Machine machine)
        {
            var failures = new List<string>();
            foreach (string path in new[] { "/", "/status" })
            {
                string body;
                try
                {
                    body = HttpGet(machine.HostPort, path);
                }
                catch (Exception e) when (Py.IsOSError(e))
                {
                    failures.Add($"GET {path}: {Py.Describe(e)}");
                    continue;
                }
                Console.WriteLine($"system-test: GET {path} -> {Py.Repr(Py.Strip(body))}");
                if (!body.Contains($"Hello from os.net httpd: {path}", StringComparison.Ordinal))
                    failures.Add($"GET {path}: unexpected body {Py.Repr(body)}");
            }
            try
            {
                HttpGet(machine.HostPort, "/quit");
            }
            catch (Exception e) when (Py.IsOSError(e))
            {
                failures.Add($"GET /quit: {Py.Describe(e)}");
            }
            return failures;
        }

        /// <summary>ASP.NET Core (4-apps/web/Web) through the port forward: the root page, JSON, then /quit stops the host.</summary>
        public static List<string> QueryWeb(Machine machine)
        {
            var failures = new List<string>();
            foreach ((string path, string expected) in new[] { ("/", "Hello from ASP.NET Core on os.net (request 1"), ("/json", "\"os\":\"os.net\"") })
            {
                string body;
                try
                {
                    body = HttpGet(machine.HostPort, path);
                }
                catch (Exception e) when (Py.IsOSError(e))
                {
                    failures.Add($"GET {path}: {Py.Describe(e)}");
                    continue;
                }
                Console.WriteLine($"system-test: GET {path} -> {Py.Repr(Py.Strip(body))}");
                if (!body.Contains(expected, StringComparison.Ordinal))
                    failures.Add($"GET {path}: unexpected body {Py.Repr(body)}");
            }
            try
            {
                string body = HttpGet(machine.HostPort, "/quit");
                if (body != "stopping")
                    failures.Add($"GET /quit: unexpected body {Py.Repr(body)}");
            }
            catch (Exception e) when (Py.IsOSError(e))
            {
                failures.Add($"GET /quit: {Py.Describe(e)}");
            }
            return failures;
        }

        /// <summary>http.client's GET on a kept-alive connection: anything but 200 fails.</summary>
        private static byte[] Get(HttpClient connection, int hostPort, string path = "/")
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{hostPort}{path}");
            using HttpResponseMessage response = Send(connection, request, urllib: false);
            byte[] body = Body(response);
            if ((int)response.StatusCode != 200)
                throw new IOException($"GET {path}: status {(int)response.StatusCode}");
            return body;
        }

        /// <summary>
        /// The client without 3-system/io/network/tools/HttpLoad: latency of requests one at a time on a kept-alive
        /// connection, then throughput of several at once; then /quit ends the app unless not to.
        /// </summary>
        public static List<string> WebBench(Machine machine, int sequential = 200, int connections = 8, double seconds = 10, bool quit = true)
        {
            int hostPort = machine.HostPort;
            try
            {
                var times = new List<double>();
                double first;
                using (HttpClient connection = Client(1))
                {
                    double started = Py.Monotonic();
                    Get(connection, hostPort);
                    first = Py.Monotonic() - started;
                    for (int i = 0; i < 20; i++)                 // tier-up and warm caches before timing
                        Get(connection, hostPort);
                    for (int i = 0; i < sequential; i++)
                    {
                        started = Py.Monotonic();
                        Get(connection, hostPort);
                        times.Add((Py.Monotonic() - started) * 1000);
                    }
                }
                times.Sort();
                double median = times.Count % 2 == 1 ? times[times.Count / 2] : (times[times.Count / 2 - 1] + times[times.Count / 2]) / 2;
                Console.WriteLine($"system-test: bench: http first request {Py.Fixed(first * 1000, 0)} ms; sequential median {Py.Fixed(median, 2)} ms,"
                                  + $" p90 {Py.Fixed(times[times.Count * 9 / 10], 2)} ms over {sequential}");

                var counts = new int[connections];
                var errors = new List<string>();
                double stopAt = Py.Monotonic() + seconds;

                void Worker(int index)
                {
                    try
                    {
                        using HttpClient c = Client(1);
                        while (Py.Monotonic() < stopAt)
                        {
                            Get(c, hostPort, "/json");
                            counts[index]++;
                        }
                    }
                    catch (Exception e) when (Py.IsOSError(e))
                    {
                        lock (errors)
                            errors.Add(Py.Describe(e));
                    }
                    catch (Exception e)
                    {
                        Console.Error.WriteLine($"Exception in thread worker {index}: {e}");
                    }
                }

                Thread[] threads = Enumerable.Range(0, connections).Select(i => new Thread(() => Worker(i))).ToArray();
                double begun = Py.Monotonic();
                foreach (Thread t in threads)
                    t.Start();
                foreach (Thread t in threads)
                    t.Join();
                double elapsed = Py.Monotonic() - begun;
                Console.WriteLine($"system-test: bench: http {Py.Fixed(counts.Sum() / elapsed, 0)} requests/s over {connections} connections for {Py.Fixed(elapsed, 1)} s");
                if (errors.Count > 0)
                    return [$"concurrent GET: {errors[0]}"];
                if (quit)
                    HttpGet(hostPort, "/quit");
            }
            catch (Exception e) when (Py.IsOSError(e))
            {
                return [$"web bench: {Py.Describe(e)}"];
            }
            return [];
        }

        /// <summary>3-system/io/network/tools/HttpLoad's result line, parsed: requests/s, latency percentiles and max in ms, requests, client CPU %.</summary>
        public sealed record LoadResult(string Line, double RequestsS, double P50, double P90, double P99, double P999, double Max, double Requests, double ClientCpu);

        /// <summary>3-system/io/network/tools/HttpLoad against 4-apps/web/Web.</summary>
        public static LoadResult HttpLoad(Machine machine, int connections, double seconds, int? rate = null, double warmup = 1, string path = "/json")
        {
            var command = new List<string>
            {
                "dotnet", HttpLoadPath, $"--port={machine.HostPort}", $"--path={path}", $"--connections={connections}",
                $"--seconds={Number(seconds)}", $"--warmup={Number(warmup)}",
            };
            if (rate is int r && r != 0)
                command.Add($"--rate={r}");
            ProcessResult result = Subprocess.Run(command, seconds + warmup + 120);
            string line = Py.SplitLines(result.Stdout).FirstOrDefault(l => l.StartsWith("http-load: GET", StringComparison.Ordinal));
            if (result.ExitCode != 0 || line == null)
            {
                string both = Py.Strip(result.Stdout + result.Stderr);
                throw new IOException($"http-load: {both[Math.Max(0, both.Length - 300)..]}");
            }

            double Find(string pattern)
            {
                Match match = Regex.Match(line, pattern);
                if (!match.Success)
                    throw new FormatException("'NoneType' object has no attribute 'group'");
                return double.Parse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture);
            }

            return new LoadResult(line, Find(@": ([\d.]+) requests/s"), Find(@"p50 ([\d.]+) ms"), Find(@"p90 ([\d.]+) ms"), Find(@"p99 ([\d.]+) ms"),
                                  Find(@"p99\.9 ([\d.]+) ms"), Find(@"max ([\d.]+) ms"), Find(@"(\d+) requests,"), Find(@"client CPU ([\d.]+)%"));
        }

        /// <summary>str() of an option Python passed as int or float.</summary>
        private static string Number(double value) => value == Math.Floor(value) ? Py.Int((long)value) : Py.Float(value);

        /// <summary>The nucleus's counters through the host shell's `cpu`: busy ms on all CPUs, switches, wake IPIs, timer interrupts; zeros without it.</summary>
        public static (double Busy, double Switches, double WakeIpis, double TimerInterrupts) GuestCpu(Machine machine)
        {
            (string output, _) = machine.Shell("cpu");
            string line = Py.SplitLines(output ?? "").FirstOrDefault(l => l.Contains("cpu: ", StringComparison.Ordinal) && l.Contains(" busy ", StringComparison.Ordinal));
            if (line == null)
                return (0.0, 0.0, 0.0, 0.0);                   // an image without the command: no guest figures
            var counts = new Dictionary<string, double>();
            foreach (string part in line.Split("cpu: ", 2)[1].Split(',').Skip(3))
            {
                string field = Py.Strip(part);
                int space = field.LastIndexOf(' ');
                if (space < 0)
                    throw new FormatException("not enough values to unpack (expected 2, got 1)");
                counts[field[..space]] = double.Parse(field[(space + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture);
            }
            double busy = double.Parse(line.Split(" busy ", 2)[1].Split(" ms", 2)[0], NumberStyles.Float, CultureInfo.InvariantCulture);
            return (busy, counts["switches"], counts["wake IPIs"], counts["timer interrupts"]);
        }

        /// <summary>User and system time of the QEMU process (every vCPU and I/O thread) on the host.</summary>
        public static double QemuCpuSeconds(Machine machine)
        {
            string stat = File.ReadAllText($"/proc/{machine.QemuPid}/stat");
            string[] fields = Py.Split(stat[(stat.LastIndexOf(')') + 1)..]);
            return (long.Parse(fields[11], CultureInfo.InvariantCulture) + long.Parse(fields[12], CultureInfo.InvariantCulture)) / (double)Native.ClockTicksPerSecond;
        }

        private static bool LoadFailure(Exception e) => Py.IsOSError(e) || Py.IsValueError(e) || e is TimeoutException;

        /// <summary>
        /// 4-apps/web/Web (started in the background) under 3-system/io/network/tools/HttpLoad (Runtime-Perf-Plan.md R35):
        /// the first request after it listens, latency one request at a time, then eight connections in a closed loop and a
        /// fixed 5,000 requests/s, each with the guest's busy CPU time and QEMU's host CPU time per request.
        /// </summary>
        public static List<string> WebLoadBench(Machine machine)
        {
            if (machine.ReadUntil("web: listening on port"u8.ToArray(), start: machine.Transcript.LastIndexOf("started web"u8.ToArray())) == null)
                return ["web did not start listening"];
            try
            {
                double started = Py.Monotonic();
                HttpGet(machine.HostPort, "/");
                Console.WriteLine($"system-test: bench: http first request {Py.Fixed((Py.Monotonic() - started) * 1000, 0)} ms");
                HttpLoad(machine, connections: 8, seconds: 5, warmup: 0);                      // tier-up and warm caches
                (double busyBefore, _, _, double timerBefore) = GuestCpu(machine);
                double hostBefore = QemuCpuSeconds(machine);
                Thread.Sleep(5000);
                double hostAfter = QemuCpuSeconds(machine);
                (double busyAfter, _, _, double timerAfter) = GuestCpu(machine);
                Console.WriteLine($"system-test: bench: idle (web listening) 5 s: guest busy {Py.Fixed((busyAfter - busyBefore) / 5, 1)} ms/s, "
                                  + $"QEMU host CPU {Py.Fixed((hostAfter - hostBefore) * 1000 / 5, 1)} ms/s, {Py.Fixed((timerAfter - timerBefore) / 5, 0)} timer interrupts/s");
                LoadResult one = HttpLoad(machine, connections: 1, seconds: 5);
                Console.WriteLine($"system-test: bench: http sequential p50 {Py.Fixed(one.P50, 3)} ms, p90 {Py.Fixed(one.P90, 3)} ms, p99 {Py.Fixed(one.P99, 3)} ms, "
                                  + $"{Py.Fixed(one.RequestsS, 0)} requests/s");
                foreach ((string name, int connections, int? rate) in new (string, int, int?)[] { ("closed loop, 8 connections", 8, null), ("5000 requests/s, 8 connections", 8, 5000) })
                {
                    (double busy0, double switches0, double ipis0, _) = GuestCpu(machine);
                    double host0 = QemuCpuSeconds(machine);
                    LoadResult r = HttpLoad(machine, connections, 10, rate);
                    double host1 = QemuCpuSeconds(machine);
                    (double busy1, double switches1, double ipis1, _) = GuestCpu(machine);
                    // The two `cpu` commands and the warm-up second around the measured window add a little guest CPU time.
                    double requests = Math.Max(r.Requests, 1);
                    Console.WriteLine($"system-test: bench: http {name}: {Py.Fixed(r.RequestsS, 0)} requests/s, p50 {Py.Fixed(r.P50, 3)} ms, p90 {Py.Fixed(r.P90, 3)} ms, "
                                      + $"p99 {Py.Fixed(r.P99, 3)} ms, p99.9 {Py.Fixed(r.P999, 3)} ms, max {Py.Fixed(r.Max, 3)} ms; guest busy "
                                      + $"{Py.Fixed((busy1 - busy0) * 1000 / requests, 1)} us/request, QEMU host CPU {Py.Fixed((host1 - host0) * 1e6 / requests, 1)} us/request, "
                                      + $"{Py.Fixed((switches1 - switches0) / requests, 2)} switches and {Py.Fixed((ipis1 - ipis0) / requests, 2)} wake IPIs per request; "
                                      + $"client CPU {Py.Fixed(r.ClientCpu, 0)}%");
                }
            }
            catch (Exception e) when (LoadFailure(e))
            {
                return [$"web load bench: {Py.Describe(e)}"];
            }
            return [];
        }

        /// <summary>The profiled window's load: 3-system/io/network/tools/HttpLoad's closed loop when built, else the built-in client.</summary>
        public static List<string> WebProfileLoad(Machine machine)
        {
            if (!HttpLoadBuilt)
                return WebBench(machine, quit: false);
            try
            {
                // e.g. 5000: an offered load instead of a closed loop
                string setting = Environment.GetEnvironmentVariable("OSNET_PROFILE_RATE") ?? "0";
                int? rate = int.Parse(Py.Strip(setting), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) is int value and not 0 ? value : null;
                LoadResult r = HttpLoad(machine, connections: 8, seconds: 10, rate: rate, warmup: 0);
                Console.WriteLine($"system-test: bench: http {(rate != null ? $"{rate} requests/s" : "closed loop")}, 8 connections (profiled): {Py.Fixed(r.RequestsS, 0)} requests/s, "
                                  + $"p50 {Py.Fixed(r.P50, 3)} ms, p99 {Py.Fixed(r.P99, 3)} ms");
            }
            catch (Exception e) when (LoadFailure(e))
            {
                return [$"web profile load: {Py.Describe(e)}"];
            }
            return [];
        }

        /// <summary>Waits for 4-apps/web/Web (started in the background) to answer, then loads it until its code has tiered up.</summary>
        public static List<string> WebWarm(Machine machine, double seconds = 5)
        {
            double giveUpAt = Py.Monotonic() + 300;
            while (true)
            {
                try
                {
                    HttpGet(machine.HostPort, "/");
                    break;
                }
                catch (Exception e) when (Py.IsOSError(e))
                {
                    if (Py.Monotonic() > giveUpAt)
                        return [$"web did not answer: {Py.Describe(e)}"];
                    Thread.Sleep(500);
                }
            }
            double stopAt = Py.Monotonic() + seconds;
            try
            {
                while (Py.Monotonic() < stopAt)
                    HttpGet(machine.HostPort, "/json");
            }
            catch (Exception e) when (Py.IsOSError(e))
            {
                return [$"web warm-up: {Py.Describe(e)}"];
            }
            return [];
        }

        public static List<string> WebQuit(Machine machine)
        {
            try
            {
                HttpGet(machine.HostPort, "/quit");
            }
            catch (Exception e) when (Py.IsOSError(e))
            {
                return [$"GET /quit: {Py.Describe(e)}"];
            }
            Thread.Sleep(2000);                     // the app ends and is unloaded before the next step reads the GC's statistics
            return [];
        }
    }
}
