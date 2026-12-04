using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;

namespace OsNet.SystemTest
{
    /// <summary>
    /// One page of headless Chromium on the development machine, driven over the DevTools protocol (Desktop-Plan.md DT7):
    /// navigated, evaluated, clicked and shot at 1280×800 CSS px and ratio 1, the guest desktop's size at 100 %. Text renders
    /// with the guest's own fonts, unhinted and greyscale as Blazor Native draws them (its harness's settings, its
    /// <c>HeadlessChromium</c>), so the viewer's pixels can be set beside the guest's.
    /// </summary>
    internal sealed class ChromiumPage : IDisposable
    {
        private static readonly string[] Flags =
        [
            "--headless=new", "--no-sandbox", "--disable-gpu", "--hide-scrollbars", "--no-first-run", "--disable-extensions",
            "--font-render-hinting=none", "--disable-font-subpixel-positioning", "--disable-lcd-text",
            "--force-device-scale-factor=1", "--force-color-profile=srgb",
        ];

        private readonly Process _browser;
        private readonly ClientWebSocket _socket = new ClientWebSocket();
        private readonly List<string> _log = [];
        private int _id;

        private ChromiumPage(Process browser) => _browser = browser;

        /// <summary>Chromium on the PATH (chromium-browser, chromium, google-chrome), or null.</summary>
        public static string Find()
            => new[] { "chromium-browser", "chromium", "google-chrome" }
                .SelectMany(name => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                    .Select(folder => Path.Combine(folder, name)))
                .FirstOrDefault(File.Exists);

        /// <summary>A blank page of <paramref name="width"/>×<paramref name="height"/> CSS px; its profile and font settings in <paramref name="work"/>, its fonts those in <paramref name="fonts"/> alone.</summary>
        public static ChromiumPage Launch(string browser, string work, string fonts, int width, int height)
        {
            Directory.CreateDirectory(Path.Combine(work, "profile", "Default"));
            // Unstyled text is Liberation Sans, as in Blazor Native.
            File.WriteAllText(Path.Combine(work, "profile", "Default", "Preferences"), """
                {"webkit": {"webprefs": {"fonts": {"standard": {"Zyyy": "Liberation Sans"}, "sansserif": {"Zyyy": "Liberation Sans"},
                 "serif": {"Zyyy": "Liberation Sans"}, "fixed": {"Zyyy": "Liberation Mono"}}, "default_font_size": 16, "default_fixed_font_size": 16}}}
                """);
            string fontsConfig = Path.Combine(work, "fonts.conf");
            File.WriteAllText(fontsConfig, $"""
                <?xml version="1.0"?>
                <!DOCTYPE fontconfig SYSTEM "fonts.dtd">
                <fontconfig>
                  <dir>{fonts}</dir>
                  <cachedir>{Path.Combine(work, "fontcache")}</cachedir>
                  <alias><family>sans-serif</family><prefer><family>Liberation Sans</family></prefer></alias>
                  <alias><family>serif</family><prefer><family>Liberation Sans</family></prefer></alias>
                  <alias><family>monospace</family><prefer><family>Liberation Mono</family></prefer></alias>
                  <alias><family>system-ui</family><prefer><family>Liberation Sans</family></prefer></alias>
                  <match target="pattern">
                    <edit name="hinting" mode="assign"><bool>false</bool></edit>
                    <edit name="hintstyle" mode="assign"><const>hintnone</const></edit>
                    <edit name="antialias" mode="assign"><bool>true</bool></edit>
                    <edit name="rgba" mode="assign"><const>none</const></edit>
                  </match>
                </fontconfig>

                """);
            var start = new ProcessStartInfo(browser) { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string argument in (string[])[.. Flags, $"--user-data-dir={Path.Combine(work, "profile")}", $"--window-size={width},{height}",
                         "--remote-debugging-port=0", "about:blank"])
                start.ArgumentList.Add(argument);
            start.Environment["FONTCONFIG_FILE"] = fontsConfig;
            var page = new ChromiumPage(Process.Start(start));
            using var listening = new ManualResetEventSlim();
            string endpoint = null;
            page._browser.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null)
                    return;
                lock (page._log)
                    page._log.Add(e.Data);
                const string Prefix = "DevTools listening on ";
                if (e.Data.StartsWith(Prefix, StringComparison.Ordinal))
                {
                    endpoint = e.Data[Prefix.Length..].Trim();
                    listening.Set();
                }
            };
            page._browser.OutputDataReceived += (_, _) => { };
            page._browser.BeginErrorReadLine();
            page._browser.BeginOutputReadLine();
            try
            {
                if (!listening.Wait(TimeSpan.FromSeconds(60)))
                    throw new TimeoutException($"Chromium did not open its DevTools endpoint within 60 s: {page.Log()}");
                using var http = new HttpClient();
                JsonArray targets = JsonNode.Parse(http.GetStringAsync($"http://{new Uri(endpoint).Authority}/json/list").GetAwaiter().GetResult()).AsArray();
                string pageSocket = targets.First(t => t["type"]?.GetValue<string>() == "page")["webSocketDebuggerUrl"].GetValue<string>();
                page._socket.Options.KeepAliveInterval = TimeSpan.Zero;
                page._socket.ConnectAsync(new Uri(pageSocket), CancellationToken.None).GetAwaiter().GetResult();
                page.Send("Emulation.setDeviceMetricsOverride", new JsonObject { ["width"] = width, ["height"] = height, ["deviceScaleFactor"] = 1, ["mobile"] = false });
                page.Send("Emulation.setFocusEmulationEnabled", new JsonObject { ["enabled"] = true });
                return page;
            }
            catch
            {
                page.Dispose();
                throw;
            }
        }

        /// <summary>What Chromium wrote to its error stream, its last lines.</summary>
        public string Log()
        {
            lock (_log)
                return string.Join('\n', _log.TakeLast(20));
        }

        /// <summary>Sends a command and returns its result; events that come before it are passed over.</summary>
        public JsonNode Send(string method, JsonObject parameters = null)
        {
            int id = ++_id;
            var message = new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters ?? new JsonObject() };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            _socket.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, timeout.Token).GetAwaiter().GetResult();
            var buffer = new byte[1 << 16];
            while (true)
            {
                using var received = new MemoryStream();
                WebSocketReceiveResult part;
                do
                {
                    part = _socket.ReceiveAsync(buffer, timeout.Token).GetAwaiter().GetResult();
                    if (part.MessageType == WebSocketMessageType.Close)
                        throw new InvalidOperationException($"Chromium closed its DevTools connection: {Log()}");
                    received.Write(buffer, 0, part.Count);
                }
                while (!part.EndOfMessage);
                JsonNode reply = JsonNode.Parse(received.ToArray());
                if (reply["id"]?.GetValue<int>() != id)
                    continue;
                if (reply["error"] is { } error)
                    throw new InvalidOperationException($"{method}: {error.ToJsonString()}");
                return reply["result"];
            }
        }

        public void Navigate(string url)
        {
            Send("Page.navigate", new JsonObject { ["url"] = url });
            if (!WaitFor("document.readyState === 'complete' && location.href !== 'about:blank'", TimeSpan.FromSeconds(60)))
                throw new TimeoutException($"{url} did not load within 60 s");
        }

        /// <summary>The value of a script expression, a promise awaited; null for undefined.</summary>
        public JsonNode Evaluate(string expression)
        {
            JsonNode result = Send("Runtime.evaluate", new JsonObject { ["expression"] = expression, ["returnByValue"] = true, ["awaitPromise"] = true });
            if (result["exceptionDetails"] is { } exception)
                throw new InvalidOperationException($"{expression}: {exception.ToJsonString()}");
            return result["result"]?["value"];
        }

        /// <summary>Whether <paramref name="condition"/> became true within <paramref name="timeout"/>, polled every 100 ms.</summary>
        public bool WaitFor(string condition, TimeSpan timeout)
        {
            var clock = Stopwatch.StartNew();
            do
            {
                if (Evaluate($"!!({condition})")?.GetValue<bool>() == true)
                    return true;
                Thread.Sleep(100);
            }
            while (clock.Elapsed < timeout);
            return false;
        }

        /// <summary>The viewport as a PNG.</summary>
        public byte[] Screenshot() => Convert.FromBase64String(Send("Page.captureScreenshot", new JsonObject { ["format"] = "png" })["data"].GetValue<string>());

        /// <summary>A primary-button click at a point in CSS px, through Chromium's input path.</summary>
        public void Click(double x, double y)
        {
            foreach (string type in (string[])["mouseMoved", "mousePressed", "mouseReleased"])
            {
                var parameters = new JsonObject { ["type"] = type, ["x"] = x, ["y"] = y };
                if (type != "mouseMoved")
                    (parameters["button"], parameters["clickCount"]) = ("left", 1);
                Send("Input.dispatchMouseEvent", parameters);
            }
        }

        /// <summary>Types <paramref name="text"/> to the focused element, a key with its character at a time.</summary>
        public void Type(string text)
        {
            foreach (char c in text)
            {
                string character = c.ToString();
                Send("Input.dispatchKeyEvent", new JsonObject { ["type"] = "keyDown", ["key"] = character, ["text"] = character });
                Send("Input.dispatchKeyEvent", new JsonObject { ["type"] = "keyUp", ["key"] = character });
            }
        }

        public void Dispose()
        {
            _socket.Dispose();
            try
            {
                if (!_browser.HasExited)
                    _browser.Kill(entireProcessTree: true);
                _browser.WaitForExit(10_000);
            }
            catch (InvalidOperationException)
            {
            }
            _browser.Dispose();
        }
    }
}
