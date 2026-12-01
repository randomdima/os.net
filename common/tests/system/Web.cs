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
        private static readonly string HttpLoadPath = Path.Combine(Paths.Root, "build/host/HttpLoad/Release/net11.0/http-load.dll");

        public static bool HttpLoadBuilt => File.Exists(HttpLoadPath);

        /// <summary>A client with connections of its own: no proxy (the forward is on loopback), 120 s to answer.</summary>
        private static HttpClient Client(int maxConnections = int.MaxValue) =>
            new(new SocketsHttpHandler { UseProxy = false, MaxConnectionsPerServer = maxConnections }) { Timeout = TimeSpan.FromSeconds(120) };

        private static readonly HttpClient Shared = Client();

        /// <summary>Sends a request; connection failures and timeouts are IOException, as the body's read failures are.</summary>
        private static HttpResponseMessage Send(HttpClient client, HttpRequestMessage request)
        {
            try
            {
                return client.Send(request);
            }
            catch (HttpRequestException e)
            {
                throw new IOException(e.Message, e);
            }
            catch (TaskCanceledException e)
            {
                throw new IOException($"{request.RequestUri}: no answer in {client.Timeout.TotalSeconds} s", e);
            }
        }

        private static byte[] Body(HttpResponseMessage response)
        {
            var body = new MemoryStream();
            response.Content.ReadAsStream().CopyTo(body);
            return body.ToArray();
        }

        /// <summary>A GET on a connection of its own; an error status is IOException with the body's start.</summary>
        public static string HttpGet(int hostPort, string path)
        {
            double started = Clock.Seconds;
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{hostPort}{path}");
            request.Headers.ConnectionClose = true;
            using HttpResponseMessage response = Send(Shared, request);
            byte[] body = Body(response);
            int status = (int)response.StatusCode;
            if (status >= 400)
                throw new IOException($"HTTP {status} {response.ReasonPhrase} after {Clock.Seconds - started:F1} s, body {Text.Quote(Encoding.UTF8.GetString(body, 0, Math.Min(body.Length, 500)))}");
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
                catch (IOException e)
                {
                    failures.Add($"GET {path}: {e.Message}");
                    continue;
                }
                Console.WriteLine($"system-test: GET {path} -> {Text.Quote(body.Trim())}");
                if (!body.Contains($"Hello from os.net httpd: {path}", StringComparison.Ordinal))
                    failures.Add($"GET {path}: unexpected body {Text.Quote(body)}");
            }
            try
            {
                HttpGet(machine.HostPort, "/quit");
            }
            catch (IOException e)
            {
                failures.Add($"GET /quit: {e.Message}");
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
                catch (IOException e)
                {
                    failures.Add($"GET {path}: {e.Message}");
                    continue;
                }
                Console.WriteLine($"system-test: GET {path} -> {Text.Quote(body.Trim())}");
                if (!body.Contains(expected, StringComparison.Ordinal))
                    failures.Add($"GET {path}: unexpected body {Text.Quote(body)}");
            }
            try
            {
                string body = HttpGet(machine.HostPort, "/quit");
                if (body != "stopping")
                    failures.Add($"GET /quit: unexpected body {Text.Quote(body)}");
            }
            catch (IOException e)
            {
                failures.Add($"GET /quit: {e.Message}");
            }
            return failures;
        }

        /// <summary>A GET on a kept-alive connection: anything but 200 fails.</summary>
        private static byte[] Get(HttpClient connection, int hostPort, string path = "/")
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{hostPort}{path}");
            using HttpResponseMessage response = Send(connection, request);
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
                    double started = Clock.Seconds;
                    Get(connection, hostPort);
                    first = Clock.Seconds - started;
                    for (int i = 0; i < 20; i++)                 // tier-up and warm caches before timing
                        Get(connection, hostPort);
                    for (int i = 0; i < sequential; i++)
                    {
                        started = Clock.Seconds;
                        Get(connection, hostPort);
                        times.Add((Clock.Seconds - started) * 1000);
                    }
                }
                times.Sort();
                double median = times.Count % 2 == 1 ? times[times.Count / 2] : (times[times.Count / 2 - 1] + times[times.Count / 2]) / 2;
                Console.WriteLine($"system-test: bench: http first request {first * 1000:F0} ms; sequential median {median:F2} ms,"
                                  + $" p90 {times[times.Count * 9 / 10]:F2} ms over {sequential}");

                var counts = new int[connections];
                var errors = new List<string>();
                double stopAt = Clock.Seconds + seconds;

                void Worker(int index)
                {
                    try
                    {
                        using HttpClient c = Client(1);
                        while (Clock.Seconds < stopAt)
                        {
                            Get(c, hostPort, "/json");
                            counts[index]++;
                        }
                    }
                    catch (IOException e)
                    {
                        lock (errors)
                            errors.Add(e.Message);
                    }
                    catch (Exception e)
                    {
                        Console.Error.WriteLine($"Exception in thread worker {index}: {e}");
                    }
                }

                Thread[] threads = Enumerable.Range(0, connections).Select(i => new Thread(() => Worker(i))).ToArray();
                double begun = Clock.Seconds;
                foreach (Thread t in threads)
                    t.Start();
                foreach (Thread t in threads)
                    t.Join();
                double elapsed = Clock.Seconds - begun;
                Console.WriteLine($"system-test: bench: http {counts.Sum() / elapsed:F0} requests/s over {connections} connections for {elapsed:F1} s");
                if (errors.Count > 0)
                    return [$"concurrent GET: {errors[0]}"];
                if (quit)
                    HttpGet(hostPort, "/quit");
            }
            catch (IOException e)
            {
                return [$"web bench: {e.Message}"];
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
                $"--seconds={seconds}", $"--warmup={warmup}",
            };
            if (rate is int r && r != 0)
                command.Add($"--rate={r}");
            ProcessResult result = Subprocess.Run(command, seconds + warmup + 120);
            string line = result.Stdout.Split('\n').FirstOrDefault(l => l.StartsWith("http-load: GET", StringComparison.Ordinal));
            if (result.ExitCode != 0 || line == null)
            {
                string both = (result.Stdout + result.Stderr).Trim();
                throw new IOException($"http-load: {both[Math.Max(0, both.Length - 300)..]}");
            }

            double Find(string pattern)
            {
                Match match = Regex.Match(line, pattern);
                if (!match.Success)
                    throw new FormatException($"no {pattern} in {Text.Quote(line)}");
                return double.Parse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture);
            }

            return new LoadResult(line, Find(@": ([\d.]+) requests/s"), Find(@"p50 ([\d.]+) ms"), Find(@"p90 ([\d.]+) ms"), Find(@"p99 ([\d.]+) ms"),
                                  Find(@"p99\.9 ([\d.]+) ms"), Find(@"max ([\d.]+) ms"), Find(@"(\d+) requests,"), Find(@"client CPU ([\d.]+)%"));
        }

        /// <summary>The nucleus's counters through the host shell's `cpu`: busy ms on all CPUs, switches, wake IPIs, timer interrupts; zeros without it.</summary>
        public static (double Busy, double Switches, double WakeIpis, double TimerInterrupts) GuestCpu(Machine machine)
        {
            (string output, _) = machine.Shell("cpu");
            string line = (output ?? "").Split('\n').FirstOrDefault(l => l.Contains("cpu: ", StringComparison.Ordinal) && l.Contains(" busy ", StringComparison.Ordinal));
            if (line == null)
                return (0.0, 0.0, 0.0, 0.0);                   // an image without the command: no guest figures
            var counts = new Dictionary<string, double>();
            foreach (string part in line.Split("cpu: ", 2)[1].Split(',').Skip(3))
            {
                string field = part.Trim();
                int space = field.LastIndexOf(' ');
                if (space < 0)
                    throw new FormatException($"no value in {Text.Quote(field)}");
                counts[field[..space]] = double.Parse(field[(space + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture);
            }
            double busy = double.Parse(line.Split(" busy ", 2)[1].Split(" ms", 2)[0], NumberStyles.Float, CultureInfo.InvariantCulture);
            return (busy, counts["switches"], counts["wake IPIs"], counts["timer interrupts"]);
        }

        /// <summary>User and system time of the QEMU process (every vCPU and I/O thread) on the host.</summary>
        public static double QemuCpuSeconds(Machine machine)
        {
            string stat = File.ReadAllText($"/proc/{machine.QemuPid}/stat");
            string[] fields = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return (long.Parse(fields[11], CultureInfo.InvariantCulture) + long.Parse(fields[12], CultureInfo.InvariantCulture)) / (double)Native.ClockTicksPerSecond;
        }

        /// <summary>What a load run throws: the client or the request failing or timing out, or a result line it cannot read.</summary>
        private static bool LoadFailure(Exception e) => e is IOException or TimeoutException or FormatException or OverflowException;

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
                double started = Clock.Seconds;
                HttpGet(machine.HostPort, "/");
                Console.WriteLine($"system-test: bench: http first request {(Clock.Seconds - started) * 1000:F0} ms");
                HttpLoad(machine, connections: 8, seconds: 5, warmup: 0);                      // tier-up and warm caches
                (double busyBefore, _, _, double timerBefore) = GuestCpu(machine);
                double hostBefore = QemuCpuSeconds(machine);
                Thread.Sleep(5000);
                double hostAfter = QemuCpuSeconds(machine);
                (double busyAfter, _, _, double timerAfter) = GuestCpu(machine);
                Console.WriteLine($"system-test: bench: idle (web listening) 5 s: guest busy {(busyAfter - busyBefore) / 5:F1} ms/s, "
                                  + $"QEMU host CPU {(hostAfter - hostBefore) * 1000 / 5:F1} ms/s, {(timerAfter - timerBefore) / 5:F0} timer interrupts/s");
                LoadResult one = HttpLoad(machine, connections: 1, seconds: 5);
                Console.WriteLine($"system-test: bench: http sequential p50 {one.P50:F3} ms, p90 {one.P90:F3} ms, p99 {one.P99:F3} ms, "
                                  + $"{one.RequestsS:F0} requests/s");
                foreach ((string name, int connections, int? rate) in new (string, int, int?)[] { ("closed loop, 8 connections", 8, null), ("5000 requests/s, 8 connections", 8, 5000) })
                {
                    (double busy0, double switches0, double ipis0, _) = GuestCpu(machine);
                    double host0 = QemuCpuSeconds(machine);
                    LoadResult r = HttpLoad(machine, connections, 10, rate);
                    double host1 = QemuCpuSeconds(machine);
                    (double busy1, double switches1, double ipis1, _) = GuestCpu(machine);
                    // The two `cpu` commands and the warm-up second around the measured window add a little guest CPU time.
                    double requests = Math.Max(r.Requests, 1);
                    Console.WriteLine($"system-test: bench: http {name}: {r.RequestsS:F0} requests/s, p50 {r.P50:F3} ms, p90 {r.P90:F3} ms, "
                                      + $"p99 {r.P99:F3} ms, p99.9 {r.P999:F3} ms, max {r.Max:F3} ms; guest busy "
                                      + $"{(busy1 - busy0) * 1000 / requests:F1} us/request, QEMU host CPU {(host1 - host0) * 1e6 / requests:F1} us/request, "
                                      + $"{(switches1 - switches0) / requests:F2} switches and {(ipis1 - ipis0) / requests:F2} wake IPIs per request; "
                                      + $"client CPU {r.ClientCpu:F0}%");
                }
            }
            catch (Exception e) when (LoadFailure(e))
            {
                return [$"web load bench: {e.Message}"];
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
                int? rate = int.Parse(setting.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) is int value and not 0 ? value : null;
                LoadResult r = HttpLoad(machine, connections: 8, seconds: 10, rate: rate, warmup: 0);
                Console.WriteLine($"system-test: bench: http {(rate != null ? $"{rate} requests/s" : "closed loop")}, 8 connections (profiled): {r.RequestsS:F0} requests/s, "
                                  + $"p50 {r.P50:F3} ms, p99 {r.P99:F3} ms");
            }
            catch (Exception e) when (LoadFailure(e))
            {
                return [$"web profile load: {e.Message}"];
            }
            return [];
        }

        /// <summary>Waits for 4-apps/web/Web (started in the background) to answer, then loads it until its code has tiered up.</summary>
        public static List<string> WebWarm(Machine machine, double seconds = 5)
        {
            double giveUpAt = Clock.Seconds + 300;
            while (true)
            {
                try
                {
                    HttpGet(machine.HostPort, "/");
                    break;
                }
                catch (IOException e)
                {
                    if (Clock.Seconds > giveUpAt)
                        return [$"web did not answer: {e.Message}"];
                    Thread.Sleep(500);
                }
            }
            double stopAt = Clock.Seconds + seconds;
            try
            {
                while (Clock.Seconds < stopAt)
                    HttpGet(machine.HostPort, "/json");
            }
            catch (IOException e)
            {
                return [$"web warm-up: {e.Message}"];
            }
            return [];
        }

        public static List<string> WebQuit(Machine machine)
        {
            try
            {
                HttpGet(machine.HostPort, "/quit");
            }
            catch (IOException e)
            {
                return [$"GET /quit: {e.Message}"];
            }
            Thread.Sleep(2000);                     // the app ends and is unloaded before the next step reads the GC's statistics
            return [];
        }
    }
}
