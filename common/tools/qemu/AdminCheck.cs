using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace OsNet.Qemu
{
    /// <summary>
    /// The admin service's check on the device-like machine (Remote-Diagnostics-Plan.md A1, A2, 4-apps/web/Admin): every
    /// route called through the forwarded port; a line logged after subscribing to the live log arrives, with neither a
    /// gap nor a repeat across a reconnect at its cursor; <c>status</c> run remotely answers in the console's form; the
    /// page is served; the WebSocket shell answers; and the errors-only log holds a warning and three exceptions provoked
    /// through the shell, with their stacks, and not an information line; and <c>/screen</c> is what QEMU's screendump
    /// shows (GPU-Device-Plan.md R0).
    /// </summary>
    public sealed partial class AdminCheck(int port) : IDisposable
    {
        private static readonly TimeSpan StreamTimeout = TimeSpan.FromSeconds(30);
        private readonly int _port = port;

        private readonly HttpClient _client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
            Timeout = TimeSpan.FromSeconds(60),
        };

        /// <summary>The shell's <c>status</c> line (3-system's ShellSession.ShowStatus), as the screen reads it back.</summary>
        [GeneratedRegex(@"^ *up [0-9]+ ms, [0-9]+ CPUs, busy .*$", RegexOptions.Multiline)]
        private static partial Regex StatusLine();

        [GeneratedRegex("[0-9]+")]
        private static partial Regex Number();

        public void Dispose() => _client.Dispose();

        /// <summary>
        /// Runs the check; <paramref name="type"/> types a command on the guest's keyboard, <paramref name="readScreen"/>
        /// reads its screen's text and <paramref name="dumpScreen"/> its pixels (QEMU's screendump), which
        /// <paramref name="text"/> reads text from.
        /// </summary>
        /// <returns>Null when every part held; otherwise the first that did not.</returns>
        public string Run(Func<string, bool> type, Func<string> readScreen, Func<PngImage> dumpScreen, ScreenText text, TextWriter report)
        {
            try
            {
                string failure = CheckStatus(report) ?? CheckLog() ?? CheckLiveLog(report) ?? CheckStatusForm(type, readScreen, report)
                    ?? CheckPage(report) ?? CheckErrors(report) ?? CheckShellSocket(report) ?? CheckScreen(dumpScreen, text, report);
                type("echo admin checked");         // the stacks logged above scroll the console's prompt, which the run waits for, off the screen
                return failure;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException or IOException
                or System.Net.WebSockets.WebSocketException)
            {
                return $"{e.GetType().Name}: {e.Message}";
            }
        }

        private string CheckStatus(TextWriter report)
        {
            using HttpResponseMessage response = _client.GetAsync("status").GetAwaiter().GetResult();
            string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
                return $"GET /status: {(int)response.StatusCode} {body.Trim()}";
            using JsonDocument status = JsonDocument.Parse(body);
            JsonElement root = status.RootElement;
            string bootId = root.GetProperty("bootId").GetString();
            string header = response.Headers.TryGetValues("X-Boot-Id", out IEnumerable<string> values) ? values.First() : null;
            int cpus = root.GetProperty("cpu").GetProperty("count").GetInt32();
            string address = root.GetProperty("network").GetProperty("address").GetString();
            int devices = root.GetProperty("devices").GetArrayLength();
            bool admin = root.GetProperty("apps").EnumerateArray()
                .Any(app => app.GetProperty("name").GetString() == "admin" && app.GetProperty("state").GetString() == "Running");
            JsonElement image = root.GetProperty("image");
            string build = image.GetProperty("build").GetString();
            report.WriteLine($"qemu: admin: GET /status: boot {bootId}, {cpus} CPUs, up {root.GetProperty("uptimeMs").GetInt64()} ms, " +
                $"{devices} devices, address {address}, {root.GetProperty("apps").GetArrayLength()} apps, image {image.GetProperty("kind").GetString()} build {build}");
            return bootId is not { Length: 32 } || !bootId.All(Uri.IsHexDigit) ? $"GET /status: boot ID \"{bootId}\""
                : header != bootId ? $"GET /status: X-Boot-Id \"{header}\" is not the boot ID"
                : cpus <= 0 ? "GET /status: no CPUs"
                : address == null ? "GET /status: no network address"
                : devices == 0 ? "GET /status: no devices"
                : !admin ? "GET /status: the admin app is not listed as running"
                : image.GetProperty("kind").GetString() != "golden" || build is not { Length: 16 } || image.GetProperty("trial").GetProperty("state").GetString() != "none"
                    ? $"GET /status: the ISO's own boot reports image {image.GetRawText()}, not golden with a build ID and no trial"
                : root.GetProperty("gc").GetProperty("lines").GetArrayLength() == 0 ? "GET /status: no gc lines"
                : root.GetProperty("log").GetProperty("end").GetInt64() <= 0 ? "GET /status: no log end"
                : null;
        }

        /// <summary>The page for a browser, naming the routes it uses; the routes as text for curl, at <c>/</c> and <c>/api</c>.</summary>
        private string CheckPage(TextWriter report)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "");
            request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,*/*;q=0.8");
            using HttpResponseMessage response = _client.Send(request);
            string page = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            string type = response.Content.Headers.ContentType?.MediaType;
            string[] routes = ["/status", "/log/live", "/shell/ws"];
            report.WriteLine($"qemu: admin: GET / as a browser: {(int)response.StatusCode} {type}, {page.Length} characters");
            if (!response.IsSuccessStatusCode || type != "text/html" || !page.Contains("<title>os.net admin</title>", StringComparison.Ordinal))
                return $"GET / as a browser: {(int)response.StatusCode} {type}, not the admin page";
            if (routes.FirstOrDefault(route => !page.Contains(route, StringComparison.Ordinal)) is { } missing)
                return $"GET / as a browser: the page does not use {missing}";
            if (!page.Contains("No authentication", StringComparison.Ordinal))
                return "GET / as a browser: the page does not say it has no authentication";
            foreach (string path in new[] { "", "api" })
            {
                string usage = _client.GetStringAsync(path).GetAwaiter().GetResult();
                if (!usage.Contains("GET  /status", StringComparison.Ordinal) || !usage.Contains("/shell/ws", StringComparison.Ordinal))
                    return $"GET /{path} with curl's Accept: not the routes";
            }
            return null;
        }

        /// <summary>One session over the WebSocket: its banner and prompt, <c>status</c> answered in the console's form, the session ended by closing the socket.</summary>
        private string CheckShellSocket(TextWriter report)
        {
            using var timeout = new CancellationTokenSource(StreamTimeout);
            using var socket = new System.Net.WebSockets.ClientWebSocket();
            socket.ConnectAsync(new Uri($"ws://127.0.0.1:{_port}/shell/ws"), timeout.Token).GetAwaiter().GetResult();
            var output = new StringBuilder();
            if (!Receive(socket, output, text => text.EndsWith("os.net> ", StringComparison.Ordinal), timeout.Token))
                return $"/shell/ws: no prompt, only \"{output.ToString().Trim()}\"";
            int answerAt = output.Length;
            socket.SendAsync(Encoding.UTF8.GetBytes("status"), System.Net.WebSockets.WebSocketMessageType.Text, true, timeout.Token).GetAwaiter().GetResult();
            if (!Receive(socket, output, text => text.Length > answerAt && text.EndsWith("os.net> ", StringComparison.Ordinal), timeout.Token))
                return $"/shell/ws: no answer to status, only \"{output.ToString()[answerAt..].Trim()}\"";
            string answer = output.ToString()[answerAt..^"os.net> ".Length].TrimEnd('\n');
            report.WriteLine($"qemu: admin: /shell/ws status: {answer.Trim()}");
            if (!StatusLine().IsMatch(answer))
                return $"/shell/ws: status answered \"{answer}\"";
            socket.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "done", timeout.Token).GetAwaiter().GetResult();
            return null;
        }

        /// <summary>
        /// <c>/screen</c> (GPU-Device-Plan.md R0) against QEMU's own screendump of the same moment, pixel for pixel: whole
        /// and scaled down by 2. A dump and a capture may straddle a line the console draws, so each pair is tried again
        /// after a pause until they agree. Then the PNG must read as the console's text, the previous capture's log line
        /// on it, and a scale out of range is refused.
        /// </summary>
        private string CheckScreen(Func<PngImage> dumpScreen, ScreenText text, TextWriter report)
        {
            const int Attempts = 8;
            foreach (int scale in new[] { 1, 2 })
            {
                int differing = -2;
                for (int attempt = 1; attempt <= Attempts && differing != 0; attempt++)
                {
                    Thread.Sleep(500);                      // the last capture's log line, drawn
                    PngImage dump = dumpScreen();
                    if (dump == null)
                        return "QEMU made no screendump";
                    (PngImage shot, string screen, string timing, string failure) = Fetch(scale);
                    if (failure != null)
                        return failure;
                    PngImage expected = scale == 1 ? dump : dump.ScaledDown(scale);
                    differing = shot.Differences(expected);
                    report.WriteLine($"qemu: admin: GET /screen{(scale == 1 ? "" : $"?scale={scale}")}: {shot.Width}x{shot.Height}, {screen}; {timing}; " +
                        (differing == 0 ? "the same as QEMU's screendump" : $"{differing} pixels differ from QEMU's screendump ({expected.Width}x{expected.Height})"));
                    if (differing < 0)
                        return $"GET /screen: {shot.Width}x{shot.Height}, the screendump {expected.Width}x{expected.Height}";
                }
                if (differing != 0)
                    return $"GET /screen{(scale == 1 ? "" : $"?scale={scale}")}: never the same as QEMU's screendump in {Attempts} tries ({differing} pixels differ)";
            }
            Thread.Sleep(500);
            (PngImage last, _, _, string error) = Fetch(1);
            if (error != null)
                return error;
            string lines = text.Read(last);
            const string logged = "admin: screen: 2560x1440, the console on the firmware framebuffer, scaled down 2 times to 1280x720: read in ";
            if (!lines.Contains(logged, StringComparison.Ordinal))
                return $"GET /screen: the console's text on it lacks \"{logged}\": {lines.Trim().Split('\n')[^1]}";
            using HttpResponseMessage refused = _client.GetAsync("screen?scale=9").GetAwaiter().GetResult();
            return refused.StatusCode == System.Net.HttpStatusCode.BadRequest ? null : $"GET /screen?scale=9: {(int)refused.StatusCode}, not 400";
        }

        private (PngImage Image, string Screen, string Timing, string Failure) Fetch(int scale)
        {
            using HttpResponseMessage response = _client.GetAsync(scale == 1 ? "screen" : $"screen?scale={scale}").GetAwaiter().GetResult();
            byte[] body = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "image/png")
                return (null, null, null, $"GET /screen: {(int)response.StatusCode} {response.Content.Headers.ContentType?.MediaType} {Encoding.UTF8.GetString(body).Trim()}");
            string Header(string name) => response.Headers.TryGetValues(name, out IEnumerable<string> values) ? string.Join(", ", values) : "(none)";
            try
            {
                return (PngImage.DecodePng(body), Header("X-Screen"), $"{body.Length / 1024} KiB, {Header("Server-Timing")}", null);
            }
            catch (Exception e) when (e is FormatException or InvalidDataException)
            {
                return (null, null, null, $"GET /screen: {e.Message}");
            }
        }

        /// <summary>Reads the socket's messages into <paramref name="output"/> until <paramref name="done"/> holds for all read; false if the socket closed first.</summary>
        private static bool Receive(System.Net.WebSockets.ClientWebSocket socket, StringBuilder output, Func<string, bool> done, CancellationToken cancellationToken)
        {
            byte[] buffer = new byte[16 * 1024];
            while (!done(output.ToString()))
            {
                System.Net.WebSockets.WebSocketReceiveResult received = socket.ReceiveAsync(buffer, cancellationToken).GetAwaiter().GetResult();
                if (received.MessageType == System.Net.WebSockets.WebSocketMessageType.Close)
                    return false;
                output.Append(Encoding.UTF8.GetString(buffer, 0, received.Count));
            }
            return true;
        }

        /// <summary>
        /// Through the shell: a line logged at <c>info</c> and one at <c>warn</c>, an app whose <c>Main</c> throws, one whose
        /// thread throws, and a session that fails (<c>crash</c>). The errors-only log, read and live, holds the warning and
        /// each exception with its stack, and not the information line; <c>/status</c> counts them.
        /// </summary>
        private string CheckErrors(TextWriter report)
        {
            string token = Guid.NewGuid().ToString("N")[..12];
            long from = ReadLog(0).End;
            foreach (string command in new[] { $"log info {token}-info\nlog warn {token}-warn", "run fault", "run fault thread", "crash" })
            {
                using var content = new StringContent(command);
                using HttpResponseMessage response = _client.PostAsync("shell", content).GetAwaiter().GetResult();
                string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (!response.IsSuccessStatusCode)
                    return $"POST /shell {command}: {(int)response.StatusCode} \"{body.Trim()}\"";
            }
            string all = ReadLog(from).Text;
            if (!all.Contains($"info: shell: {token}-info\n", StringComparison.Ordinal))
                return $"GET /log: no \"info: shell: {token}-info\" after log info";
            using HttpResponseMessage errorsResponse = _client.GetAsync($"log?errors&from={from}").GetAwaiter().GetResult();
            string errors = errorsResponse.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            string[] expected =
            [
                $"warn: shell: {token}-warn\n",
                "Unhandled exception: System.InvalidOperationException: deliberate failure\n   at OsNet.Apps.Fault.Program.Fail(",
                "of app fault: System.InvalidOperationException: deliberate failure\n   at OsNet.Apps.Fault.Program.Fail(",
                "A shell session failed\nSystem.InvalidOperationException: shell crash requested\n   at OsNet.Host.ShellSession.",
            ];
            report.WriteLine($"qemu: admin: GET /log?errors from {from}: {errors.Length} characters of {all.Length}, " +
                $"{expected.Count(entry => errors.Contains(entry, StringComparison.Ordinal))} of {expected.Length} entries expected");
            if (!errorsResponse.IsSuccessStatusCode)
                return $"GET /log?errors: {(int)errorsResponse.StatusCode} {errors.Trim()}";
            if (expected.FirstOrDefault(entry => !errors.Contains(entry, StringComparison.Ordinal)) is { } missing)
                return $"GET /log?errors: no \"{missing.Split('\n')[0]}\" with its stack";
            if (errors.Contains($"{token}-info", StringComparison.Ordinal))
                return "GET /log?errors: holds the info line";
            using (var stream = new EventStream(_client, $"log/live?errors&from={from}", null))
            {
                if (!stream.ReadUntil($"warn: shell: {token}-warn", out string live, out _))
                    return $"GET /log/live?errors: no \"warn: shell: {token}-warn\" within {StreamTimeout.TotalSeconds:F0} s";
                if (live.Contains($"{token}-info", StringComparison.Ordinal))
                    return "GET /log/live?errors: holds the info line";
            }
            using HttpResponseMessage statusResponse = _client.GetAsync("status").GetAwaiter().GetResult();
            using JsonDocument status = JsonDocument.Parse(statusResponse.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            JsonElement counts = status.RootElement.GetProperty("log").GetProperty("errors");
            int warn = counts.GetProperty("warn").GetInt32(), fail = counts.GetProperty("fail").GetInt32();
            report.WriteLine($"qemu: admin: GET /status: {warn} warn, {fail} fail, {counts.GetProperty("crit").GetInt32()} crit in the log");
            return warn < 1 || fail < 3 ? $"GET /status: {warn} warn and {fail} fail counted, fewer than provoked" : null;
        }

        private string CheckLog()
        {
            (string text, long start, long end, long missed) = ReadLog(0);
            if (end - start != text.Length)
                return $"GET /log: X-Log-Start {start} and X-Log-End {end} for {text.Length} characters";
            if (!text.Contains("admin: listening on port", StringComparison.Ordinal))
                return "GET /log: no \"admin: listening on port\"";
            (string after, long afterStart, _, long afterMissed) = ReadLog(end);
            return afterStart != end || afterMissed != 0 || after.Length > 4096
                ? $"GET /log?from={end}: started at {afterStart}, {afterMissed} missed, {after.Length} characters" : null;
        }

        /// <summary>Subscribes, logs a line, reconnects at the last event's id with a line logged between, and compares both streams with the history.</summary>
        private string CheckLiveLog(TextWriter report)
        {
            string token = Guid.NewGuid().ToString("N")[..12];
            long from = ReadLog(0).End;
            string first, second;
            long resumeAt;
            using (var stream = new EventStream(_client, $"log/live?from={from}", null))
            {
                if (Shell($"echo {token}-a") is { } failure)
                    return failure;
                if (!stream.ReadUntil($"admin: shell: echo {token}-a", out first, out resumeAt))
                    return $"GET /log/live: no \"admin: shell: echo {token}-a\" within {StreamTimeout.TotalSeconds:F0} s";
            }
            if (Shell($"echo {token}-b") is { } between)
                return between;
            using (var stream = new EventStream(_client, "log/live", resumeAt.ToString()))
            {
                if (Shell($"echo {token}-c") is { } failure)
                    return failure;
                if (!stream.ReadUntil($"admin: shell: echo {token}-c", out second, out _))
                    return $"GET /log/live with Last-Event-ID {resumeAt}: no \"admin: shell: echo {token}-c\" within {StreamTimeout.TotalSeconds:F0} s";
            }
            string streamed = first + second;
            string history = ReadLog(from).Text.Replace("\r", "");
            int[] counts = new[] { "a", "b", "c" }.Select(mark => Regex.Matches(streamed, $"admin: shell: echo {token}-{mark}\n").Count).ToArray();
            report.WriteLine($"qemu: admin: GET /log/live from {from}, reconnected at {resumeAt}: {streamed.Length} characters, the marks {string.Join("/", counts)} times");
            return !history.StartsWith(streamed, StringComparison.Ordinal) ? "GET /log/live: the two streams are not the history from where the first began"
                : counts.Any(count => count != 1) ? $"GET /log/live: the marks a, b, c came {string.Join(", ", counts)} times, not once each"
                : null;
        }

        /// <summary><c>status</c> through POST /shell, then typed on the console: the same line once numbers are set aside.</summary>
        private string CheckStatusForm(Func<string, bool> type, Func<string> readScreen, TextWriter report)
        {
            using var content = new StringContent("status");
            using HttpResponseMessage response = _client.PostAsync("shell", content).GetAwaiter().GetResult();
            string remote = response.Content.ReadAsStringAsync().GetAwaiter().GetResult().TrimEnd('\n');
            if (!response.IsSuccessStatusCode || !StatusLine().IsMatch(remote))
                return $"POST /shell status: \"{remote}\"";
            if (!type("status"))
                return "status could not be typed";
            string console = null;
            for (var clock = System.Diagnostics.Stopwatch.StartNew(); console == null && clock.Elapsed < StreamTimeout; Thread.Sleep(1000))
                console = Unwrapped(readScreen() ?? "");
            report.WriteLine($"qemu: admin: status remotely: {remote.Trim()}");
            report.WriteLine($"qemu: admin: status on the console: {console?.Trim() ?? "(none)"}");
            return console == null ? "status typed on the console showed no answer"
                : Form(console) != Form(remote) ? "status remotely is not in the console's form"
                : null;
        }

        private static string Form(string line) => Number().Replace(line.Trim(), "N");

        /// <summary>The screen's last <c>status</c> line, with the rows it wrapped onto (rows as wide as the screen's widest continue); null if none.</summary>
        private static string Unwrapped(string screen)
        {
            string[] rows = screen.Split('\n');
            int width = rows.Max(row => row.Length);
            int first = Array.FindLastIndex(rows, row => StatusLine().IsMatch(row));
            if (first < 0)
                return null;
            var line = new StringBuilder(rows[first]);
            for (int row = first; rows[row].Length == width && row + 1 < rows.Length; row++)
                line.Append(rows[row + 1]);
            return line.ToString();
        }

        /// <summary>One command line through POST /shell, whose answer must be what <c>echo</c> prints.</summary>
        private string Shell(string command)
        {
            using var content = new StringContent(command);
            using HttpResponseMessage response = _client.PostAsync("shell", content).GetAwaiter().GetResult();
            string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            string expected = command["echo ".Length..] + "\n";
            return response.IsSuccessStatusCode && body == expected ? null : $"POST /shell {command}: {(int)response.StatusCode} \"{body.Trim()}\"";
        }

        private (string Text, long Start, long End, long Missed) ReadLog(long from)
        {
            using HttpResponseMessage response = _client.GetAsync($"log?from={from}").GetAwaiter().GetResult();
            response.EnsureSuccessStatusCode();
            string text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            long Header(string name) => long.Parse(response.Headers.GetValues(name).First(), System.Globalization.CultureInfo.InvariantCulture);
            return (text, Header("X-Log-Start"), Header("X-Log-End"), Header("X-Log-Missed"));
        }

        /// <summary>A Server-Sent Events stream, read as the log's text it carries: each event's lines, each ended by a newline.</summary>
        private sealed class EventStream : IDisposable
        {
            private readonly CancellationTokenSource _timeout = new CancellationTokenSource(StreamTimeout);
            private readonly HttpResponseMessage _response;
            private readonly StreamReader _reader;

            public EventStream(HttpClient client, string path, string lastEventId)
            {
                var request = new HttpRequestMessage(HttpMethod.Get, path);
                if (lastEventId != null)
                    request.Headers.Add("Last-Event-ID", lastEventId);
                _response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, _timeout.Token).GetAwaiter().GetResult();
                _response.EnsureSuccessStatusCode();
                _reader = new StreamReader(_response.Content.ReadAsStream(_timeout.Token));
            }

            /// <summary>Reads events until one carries <paramref name="mark"/>; the text up to and including it, and its id.</summary>
            public bool ReadUntil(string mark, out string text, out long lastId)
            {
                var all = new StringBuilder();
                var data = new StringBuilder();
                string kind = null;
                lastId = -1;
                text = "";
                try
                {
                    while (_reader.ReadLineAsync(_timeout.Token).AsTask().GetAwaiter().GetResult() is { } line)
                    {
                        if (line.Length == 0)
                        {
                            bool lines = kind is null or "warn" or "fail" or "crit";        // the others: boot, missed, reset
                            if (lines && data.Length > 0)
                                all.Append(data);
                            bool found = lines && data.ToString().Contains(mark + "\n", StringComparison.Ordinal);
                            data.Clear();
                            kind = null;
                            if (found)
                            {
                                text = all.ToString();
                                return true;
                            }
                        }
                        else if (line.StartsWith("data: ", StringComparison.Ordinal))
                            data.Append(line, 6, line.Length - 6).Append('\n');
                        else if (line.StartsWith("id: ", StringComparison.Ordinal))
                            lastId = long.Parse(line.AsSpan(4), System.Globalization.CultureInfo.InvariantCulture);
                        else if (line.StartsWith("event: ", StringComparison.Ordinal))
                            kind = line[7..];
                    }
                }
                catch (OperationCanceledException)
                {
                }
                text = all.ToString();
                return false;
            }

            public void Dispose()
            {
                _reader?.Dispose();
                _response.Dispose();
                _timeout.Dispose();
            }
        }
    }
}
