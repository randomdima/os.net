using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OsNet.Remote
{
    /// <summary>A failure with the exit code it ends the client with (<see cref="ExitCodes"/>).</summary>
    internal sealed class RemoteFailure(int exitCode, string message) : Exception(message)
    {
        public int ExitCode { get; } = exitCode;
    }

    /// <summary>The client's exit codes, the same for every command.</summary>
    internal static class ExitCodes
    {
        public const int Ok = 0;

        /// <summary>The machine answered, and said no: a shell command's failure line, an app's exit code other than 0, a refused path, an awaited log line that never came.</summary>
        public const int Failed = 1;

        public const int Usage = 2;

        /// <summary>No answer, a connection lost, or a transfer whose checksum did not match.</summary>
        public const int Transport = 3;
    }

    /// <summary>One file written by <c>PUT /files/PATH</c>, as the machine and this side counted it.</summary>
    /// <param name="Writing">The machine's time in its file system, the rest being the body's transfer; null from an admin service older than it.</param>
    internal sealed record Upload(string Path, long Bytes, string Sha256, TimeSpan Elapsed, TimeSpan? Writing)
    {
        public double MebibytesPerSecond => Bytes / 1048576.0 / Math.Max(Elapsed.TotalSeconds, 1e-6);
    }

    /// <summary>The admin service's routes (4-apps/web/Admin; Remote-Diagnostics-Plan.md A1 and A3) over HTTP.</summary>
    internal sealed class AdminClient : IDisposable
    {
        public const int DefaultPort = 8081;

        private readonly HttpClient _http;

        /// <param name="device"><c>HOST[:PORT]</c> or an <c>http://</c> URL.</param>
        /// <param name="freshConnections">
        /// A connection per request: across a reload, a kept connection belongs to the old boot, and a request sent on it
        /// waits until the new boot's network stack resets it.
        /// </param>
        public AdminClient(string device, bool freshConnections = false)
        {
            string url = device.Contains("://", StringComparison.Ordinal) ? device : "http://" + device;
            if (!Uri.TryCreate(url.TrimEnd('/') + "/", UriKind.Absolute, out Uri address) || address.Scheme != Uri.UriSchemeHttp)
                throw new RemoteFailure(ExitCodes.Usage, $"{device}: not HOST[:PORT]");
            string authority = url[(url.IndexOf("://", StringComparison.Ordinal) + 3)..].Split('/')[0];
            if (!authority.Contains(':', StringComparison.Ordinal))
                address = new UriBuilder(address) { Port = DefaultPort }.Uri;
            Address = address;
            var handler = new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(10) };
            if (freshConnections)
                handler.PooledConnectionLifetime = TimeSpan.Zero;
            _http = new HttpClient(handler)
            {
                BaseAddress = address,
                Timeout = Timeout.InfiniteTimeSpan,         // streams run as long as they run; callers bound the rest
            };
        }

        public Uri Address { get; }

        public void Dispose() => _http.Dispose();

        /// <summary><c>GET /status</c>: its JSON, whose <c>bootId</c> is the boot's.</summary>
        public async Task<JsonDocument> StatusAsync(CancellationToken cancellationToken)
        {
            using HttpResponseMessage response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, "status"), cancellationToken);
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        }

        /// <summary>The boot ID the service answers <c>GET /</c> with; throws when it does not answer.</summary>
        public async Task<string> BootIdAsync(CancellationToken cancellationToken)
        {
            using HttpResponseMessage response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, ""), cancellationToken);
            return BootId(response);
        }

        public static string BootId(HttpResponseMessage response)
            => response.Headers.TryGetValues("X-Boot-Id", out IEnumerable<string> values) ? values.First() : null;

        /// <summary>
        /// <c>GET /log?from=N</c>: the history's text from <paramref name="from"/> (the oldest kept when null), where it
        /// started and ends; with <paramref name="errorsOnly"/>, only the errors' entries as the service recognises them.
        /// </summary>
        public async Task<(string Text, long Start, long End)> ReadLogAsync(long? from, bool errorsOnly, CancellationToken cancellationToken)
        {
            string query = string.Join('&', new[] { from is { } position ? $"from={position}" : null, errorsOnly ? "errors" : null }.Where(part => part != null));
            using HttpResponseMessage response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, query.Length == 0 ? "log" : $"log?{query}"), cancellationToken);
            string text = await response.Content.ReadAsStringAsync(cancellationToken);
            return (text, Header(response, "X-Log-Start"), Header(response, "X-Log-End"));
        }

        /// <summary>
        /// <c>GET /log/live</c>, its headers read: from <paramref name="lastEventId"/> when given (as <c>Last-Event-ID</c>),
        /// else from <paramref name="from"/>, else from what is logged next; with <paramref name="errorsOnly"/>, only the
        /// errors' entries, as events named <c>warn</c>, <c>fail</c> or <c>crit</c>.
        /// </summary>
        public Task<HttpResponseMessage> OpenLiveLogAsync(long? from, long? lastEventId, bool errorsOnly, CancellationToken cancellationToken)
        {
            string query = string.Join('&', new[] { lastEventId == null && from is { } position ? $"from={position}" : null, errorsOnly ? "errors" : null }
                .Where(part => part != null));
            var request = new HttpRequestMessage(HttpMethod.Get, query.Length == 0 ? "log/live" : $"log/live?{query}");
            if (lastEventId is { } id)
                request.Headers.Add("Last-Event-ID", id.ToString(CultureInfo.InvariantCulture));
            return SendAsync(request, cancellationToken);
        }

        /// <summary>
        /// <c>POST /shell</c>: <paramref name="commands"/> in one session, their output handed to <paramref name="output"/>
        /// as it arrives. Returns the whole output.
        /// </summary>
        public Task<string> ShellAsync(IEnumerable<string> commands, Action<string> output, CancellationToken cancellationToken)
            => PostLinesAsync("shell", commands, output, cancellationToken);

        /// <summary><c>POST /input</c>: the virtual HID's event lines, injected in order; their answers as <see cref="ShellAsync"/>'s.</summary>
        public Task<string> InputAsync(IEnumerable<string> events, Action<string> output, CancellationToken cancellationToken)
            => PostLinesAsync("input", events, output, cancellationToken);

        private async Task<string> PostLinesAsync(string route, IEnumerable<string> lines, Action<string> output, CancellationToken cancellationToken)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, route) { Content = new StringContent(string.Join('\n', lines), Encoding.UTF8) };
            using HttpResponseMessage response = await SendAsync(request, cancellationToken);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellationToken), Encoding.UTF8);
            var all = new StringBuilder();
            char[] buffer = new char[4096];
            int read;
            while ((read = await reader.ReadAsync(buffer, cancellationToken)) > 0)
            {
                var piece = new string(buffer, 0, read);
                all.Append(piece);
                output(piece);
            }
            return all.ToString();
        }

        /// <summary><c>PUT /files/PATH</c> of <paramref name="local"/>; checked against the SHA-256 computed here.</summary>
        public async Task<Upload> PutAsync(string local, string remote, CancellationToken cancellationToken)
        {
            string expected;
            long length;
            await using (FileStream file = File.OpenRead(local))
            {
                length = file.Length;
                expected = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellationToken));
            }
            var clock = Stopwatch.StartNew();
            await using FileStream body = File.OpenRead(local);
            var content = new StreamContent(body, 256 * 1024);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            content.Headers.ContentLength = length;
            using HttpResponseMessage response = await SendAsync(new HttpRequestMessage(HttpMethod.Put, FilesPath(remote)) { Content = content }, cancellationToken);
            using JsonDocument answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            clock.Stop();
            long bytes = answer.RootElement.GetProperty("bytes").GetInt64();
            string sha256 = answer.RootElement.GetProperty("sha256").GetString();
            if (bytes != length || sha256 != expected)
                throw new RemoteFailure(ExitCodes.Transport, $"{remote}: the machine wrote {bytes} bytes with SHA-256 {sha256}; sent {length} bytes with {expected}");
            TimeSpan? writing = answer.RootElement.TryGetProperty("writeMilliseconds", out JsonElement written)
                ? TimeSpan.FromMilliseconds(written.GetInt64()) : null;
            return new Upload(remote, bytes, sha256, clock.Elapsed, writing);
        }

        /// <summary><c>GET /files/PATH</c> into <paramref name="destination"/>; the bytes copied.</summary>
        public async Task<long> GetAsync(string remote, Stream destination, CancellationToken cancellationToken)
        {
            using HttpResponseMessage response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, FilesPath(remote)), cancellationToken);
            await using Stream body = await response.Content.ReadAsStreamAsync(cancellationToken);
            long before = destination.CanSeek ? destination.Position : 0;
            await body.CopyToAsync(destination, cancellationToken);
            return destination.CanSeek ? destination.Position - before : -1;
        }

        /// <summary><c>GET /files/PATH</c> as text; null when the machine has no such file (404).</summary>
        public async Task<string> ReadTextOrNullAsync(string remote, CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, FilesPath(remote));
            using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                return null;
            string text = await response.Content.ReadAsStringAsync(cancellationToken);
            return response.IsSuccessStatusCode ? text
                : throw new RemoteFailure(ExitCodes.Failed, $"GET /{request.RequestUri}: {(int)response.StatusCode} {text.Trim()}");
        }

        /// <summary>The SHA-256 of the machine's <paramref name="remote"/>, read with <c>GET /files/PATH</c> and hashed here; null when it has no such file.</summary>
        public async Task<string> Sha256OrNullAsync(string remote, CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, FilesPath(remote));
            using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                return null;
            if (!response.IsSuccessStatusCode)
                throw new RemoteFailure(ExitCodes.Failed, $"GET /{request.RequestUri}: {(int)response.StatusCode} {(await response.Content.ReadAsStringAsync(cancellationToken)).Trim()}");
            await using Stream body = await response.Content.ReadAsStreamAsync(cancellationToken);
            return Convert.ToHexStringLower(await SHA256.HashDataAsync(body, cancellationToken));
        }

        /// <summary>Whether <paramref name="remote"/> can be read: <c>GET /files/PATH</c> answered 200.</summary>
        public async Task<bool> ExistsAsync(string remote, CancellationToken cancellationToken)
        {
            using HttpResponseMessage response = await _http.SendAsync(new HttpRequestMessage(HttpMethod.Get, FilesPath(remote)), HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            return response.IsSuccessStatusCode;
        }

        /// <summary><c>DELETE /files/PATH</c>.</summary>
        public async Task DeleteAsync(string remote, CancellationToken cancellationToken)
        {
            using HttpResponseMessage response = await SendAsync(new HttpRequestMessage(HttpMethod.Delete, FilesPath(remote)), cancellationToken);
        }

        /// <summary>
        /// <c>GET /screen?scale=N</c> (GPU-Device-Plan.md R0): the PNG, its <c>X-Screen</c> (size and what was shown) and
        /// <c>Server-Timing</c> (the machine's read and encoding).
        /// </summary>
        public async Task<(byte[] Png, string Screen, string Timing)> ScreenAsync(int scale, CancellationToken cancellationToken)
        {
            using HttpResponseMessage response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, scale == 1 ? "screen" : $"screen?scale={scale}"), cancellationToken);
            byte[] png = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            return (png, Optional(response, "X-Screen"), Optional(response, "Server-Timing"));

            static string Optional(HttpResponseMessage response, string name)
                => response.Headers.TryGetValues(name, out IEnumerable<string> values) ? string.Join(", ", values) : null;
        }

        /// <summary>The route for the machine's <paramref name="path"/> (absolute), each part escaped.</summary>
        private static string FilesPath(string path)
            => "files/" + string.Join('/', path.TrimStart('/').Split('/').Select(Uri.EscapeDataString));

        /// <summary>Sends with the headers read; an answer other than 2xx is the machine's refusal, with its text.</summary>
        private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.IsSuccessStatusCode)
                return response;
            string text = (await response.Content.ReadAsStringAsync(cancellationToken)).Trim();
            response.Dispose();
            throw new RemoteFailure(ExitCodes.Failed, $"{request.Method} /{request.RequestUri}: {(int)response.StatusCode} {text}");
        }

        private static long Header(HttpResponseMessage response, string name)
            => long.Parse(response.Headers.GetValues(name).First(), CultureInfo.InvariantCulture);
    }
}
