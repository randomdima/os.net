using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace OsNet.Tools.HttpLoad
{
    /// <summary>
    /// http-load --port=N [--host=127.0.0.1] [--path=/json] [--connections=8] [--seconds=10] [--warmup=2] [--rate=R]
    ///
    /// Keeps each connection busy with GET requests (closed loop), or with --rate paces all of them together at R requests
    /// per second (open loop: a request's latency counts from when it was due, so a stalled server is not hidden by the
    /// client waiting for it). Prints one result line: throughput, latency percentiles, the client's own CPU.
    /// </summary>
    internal static class Program
    {
        private static int Main(string[] args)
        {
            var options = new Dictionary<string, string>();
            foreach (string arg in args)
            {
                if (!arg.StartsWith("--", StringComparison.Ordinal))
                    return Usage();
                int equals = arg.IndexOf('=');
                options[equals < 0 ? arg[2..] : arg[2..equals]] = equals < 0 ? "1" : arg[(equals + 1)..];
            }
            if (!options.TryGetValue("port", out string port))
                return Usage();
            string host = options.GetValueOrDefault("host", "127.0.0.1");
            string path = options.GetValueOrDefault("path", "/json");
            int connections = int.Parse(options.GetValueOrDefault("connections", "8"), CultureInfo.InvariantCulture);
            double seconds = double.Parse(options.GetValueOrDefault("seconds", "10"), CultureInfo.InvariantCulture);
            double warmup = double.Parse(options.GetValueOrDefault("warmup", "2"), CultureInfo.InvariantCulture);
            double rate = double.Parse(options.GetValueOrDefault("rate", "0"), CultureInfo.InvariantCulture);
            var endpoint = new IPEndPoint(IPAddress.Parse(host), int.Parse(port, CultureInfo.InvariantCulture));
            byte[] request = Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: {host}\r\n\r\n");

            var runs = new Connection[connections];
            for (int i = 0; i < connections; i++)
                runs[i] = new Connection(endpoint, request, rate > 0 ? connections / rate : 0, i);
            long start = Stopwatch.GetTimestamp();
            long measureFrom = start + (long)(warmup * Stopwatch.Frequency);
            long stopAt = measureFrom + (long)(seconds * Stopwatch.Frequency);
            TimeSpan cpuBefore = TimeSpan.Zero;
            var threads = new Thread[connections];
            for (int i = 0; i < connections; i++)
            {
                Connection run = runs[i];
                threads[i] = new Thread(() => run.Run(start, measureFrom, stopAt)) { IsBackground = true };
                threads[i].Start();
            }
            Thread.Sleep(TimeSpan.FromSeconds(warmup));
            cpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
            foreach (Thread thread in threads)
                thread.Join();
            double cpuSeconds = (Process.GetCurrentProcess().TotalProcessorTime - cpuBefore).TotalSeconds;

            var latencies = new List<long>();
            string error = null;
            foreach (Connection run in runs)
            {
                latencies.AddRange(run.Latencies);
                error ??= run.Error;
            }
            latencies.Sort();
            double ms(double q) => latencies.Count == 0 ? 0
                : latencies[Math.Min(latencies.Count - 1, (int)(q * latencies.Count))] * 1000.0 / Stopwatch.Frequency;
            string mode = rate > 0 ? FormattableString.Invariant($"{rate:F0} requests/s offered") : "closed loop";
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"http-load: GET {path}, {connections} connections, {mode}, {seconds:F1} s: {latencies.Count / seconds:F0} requests/s, p50 {ms(0.5):F3} ms, p90 {ms(0.9):F3} ms, p99 {ms(0.99):F3} ms, p99.9 {ms(0.999):F3} ms, max {ms(1.0):F3} ms, {latencies.Count} requests, client CPU {cpuSeconds / seconds * 100:F0}% of a core"));
            if (error != null)
            {
                Console.WriteLine("http-load: error: " + error);
                return 1;
            }
            return 0;
        }

        private static int Usage()
        {
            Console.Error.WriteLine("usage: http-load --port=N [--host=A] [--path=/json] [--connections=8] [--seconds=10] [--warmup=2] [--rate=R]");
            return 2;
        }

        /// <summary>The last stretch before a paced request is spun: the kernel's timer slack is about this much.</summary>
        private const long SpinNanoseconds = 60_000;

        private struct Timespec
        {
            public long Seconds;
            public long Nanoseconds;
        }

        [DllImport("libc", EntryPoint = "nanosleep")]
        private static extern unsafe int NanoSleep(Timespec* request, Timespec* remaining);

        /// <summary>Thread.Sleep has millisecond granularity; paced requests are hundreds of microseconds apart.</summary>
        private static unsafe void Sleep(long nanoseconds)
        {
            var request = new Timespec { Seconds = nanoseconds / 1_000_000_000, Nanoseconds = nanoseconds % 1_000_000_000 };
            NanoSleep(&request, null);
        }

        private sealed class Connection
        {
            private readonly IPEndPoint _endpoint;
            private readonly byte[] _request;
            private readonly long _intervalTicks;
            private readonly long _offsetTicks;
            private readonly byte[] _buffer = new byte[64 * 1024];
            private int _start, _end;
            private Socket _socket;

            public readonly List<long> Latencies = new List<long>(1 << 20);
            public string Error;

            public Connection(IPEndPoint endpoint, byte[] request, double intervalSeconds, int index)
            {
                _endpoint = endpoint;
                _request = request;
                _intervalTicks = (long)(intervalSeconds * Stopwatch.Frequency);
                _offsetTicks = index == 0 ? 0 : _intervalTicks * index / Math.Max(1, index + 1);
            }

            public void Run(long start, long measureFrom, long stopAt)
            {
                try
                {
                    _socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    _socket.Connect(_endpoint);
                    long due = start + _offsetTicks;
                    while (true)
                    {
                        long now = Stopwatch.GetTimestamp();
                        if (_intervalTicks > 0)
                        {
                            while (now < due)
                            {
                                long remainingNs = (due - now) * 1_000_000_000 / Stopwatch.Frequency;
                                if (remainingNs > SpinNanoseconds)
                                    Sleep(remainingNs - SpinNanoseconds);
                                else
                                    Thread.SpinWait(20);
                                now = Stopwatch.GetTimestamp();
                            }
                        }
                        else
                        {
                            due = now;
                        }
                        if (due >= stopAt)
                            break;
                        _socket.Send(_request);
                        ReadResponse();
                        long done = Stopwatch.GetTimestamp();
                        if (due >= measureFrom)
                            Latencies.Add(done - due);
                        due += _intervalTicks;
                    }
                    _socket.Close();
                }
                catch (Exception e) when (e is SocketException or InvalidOperationException)
                {
                    Error = e.Message;
                }
            }

            private void ReadResponse()
            {
                int headerEnd;
                while ((headerEnd = Find("\r\n\r\n"u8)) < 0)
                    Fill();
                string headers = Encoding.ASCII.GetString(_buffer, _start, headerEnd - _start);
                if (!headers.StartsWith("HTTP/1.1 200", StringComparison.Ordinal))
                    throw new InvalidOperationException("response: " + headers.Split('\r')[0]);
                _start = headerEnd + 4;
                int length = HeaderValue(headers, "content-length:");
                if (length >= 0)
                {
                    Skip(length);
                    return;
                }
                while (true)                                    // chunked
                {
                    int lineEnd;
                    while ((lineEnd = Find("\r\n"u8)) < 0)
                        Fill();
                    int size = int.Parse(Encoding.ASCII.GetString(_buffer, _start, lineEnd - _start).Split(';')[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    _start = lineEnd + 2;
                    Skip(size + 2);
                    if (size == 0)
                        return;
                }
            }

            private static int HeaderValue(string headers, string name)
            {
                foreach (string line in headers.Split("\r\n"))
                {
                    if (line.StartsWith(name, StringComparison.OrdinalIgnoreCase))
                        return int.Parse(line.AsSpan(name.Length).Trim(), CultureInfo.InvariantCulture);
                }
                return -1;
            }

            private int Find(ReadOnlySpan<byte> marker)
            {
                int at = _buffer.AsSpan(_start, _end - _start).IndexOf(marker);
                return at < 0 ? -1 : _start + at;
            }

            private void Skip(int count)
            {
                while (_end - _start < count)
                {
                    count -= _end - _start;
                    _start = _end;
                    Fill();
                }
                _start += count;
            }

            private void Fill()
            {
                if (_start == _end)
                    _start = _end = 0;
                else if (_end == _buffer.Length)
                {
                    Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
                    _end -= _start;
                    _start = 0;
                }
                int read = _socket.Receive(_buffer, _end, _buffer.Length - _end, SocketFlags.None);
                if (read == 0)
                    throw new InvalidOperationException("the server closed the connection");
                _end += read;
            }
        }
    }
}
