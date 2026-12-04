using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using OsNet.GpuHarness;
using OsNet.Qemu;
using static OsNet.SystemTest.Input;

namespace OsNet.SystemTest
{
    /// <summary>
    /// The mirror tier (Desktop-Plan.md DT7, <c>dotnet build -t:MirrorTest</c>): the desktop-mirror image boots into the
    /// desktop with <c>remote.mode=mirror</c>, and headless Chromium on the development machine opens it through the port
    /// forwarded to the guest's 8082 and drives it. After each step the guest's VNC frame and the viewer agree: every tab,
    /// the new-tab button, the sidebar, its widgets and the shown page have the same mean colour in both, within
    /// <see cref="RegionTolerance"/>, and few pixels differ overall (text is drawn by two renderers). Also: a malformed
    /// message closes its viewer alone; the remote widget counts viewers; with the mirror on and no viewer, the desktop
    /// draws as many frames as with it off.
    /// </summary>
    internal static partial class Mirror
    {
        private const int Width = 1280, Height = 800;

        /// <summary>The largest difference of a region's mean colour, per channel, that still agrees.</summary>
        private const double RegionTolerance = 10;

        /// <summary>A pixel differs when a channel is off by more than this; at most <see cref="DifferingShare"/> of the frame may.</summary>
        private const int PixelTolerance = 64;
        private const double DifferingShare = 0.03;

        /// <summary>Seconds each of the two frame-count runs lasts.</summary>
        private const int CountSeconds = 12;

        /// <summary>The regions compared, from the viewer's DOM: name and border box in CSS px (= pixels at ratio 1).</summary>
        private const string Regions = """
            (() => { const out = []; const add = (name, e) => { if (!e) return; const r = e.getBoundingClientRect();
                if (r.width >= 6 && r.height >= 6) out.push([name, r.x, r.y, r.width, r.height]); };
              document.querySelectorAll('.tab').forEach((t, i) => add('tab ' + (i + 1) + (t.classList.contains('active') ? ' (shown)' : ''), t));
              add('new-tab', document.querySelector('.new-tab'));
              add('sidebar', document.querySelector('aside.sidebar'));
              document.querySelectorAll('aside .widget').forEach(w => add('widget ' + w.classList[1], w));
              add('page', document.querySelector('.page:not(.hidden)'));
              return JSON.stringify(out); })()
            """;

        /// <summary>A Navigate of 13 bytes whose URL length is 0x80000000 (Desktop-Plan DN1; Blazor Native's WebMirrorTests).</summary>
        private static readonly byte[] MalformedMessage = [0x42, 0x4E, 0x4D, 0x52, 4, 0, 5, 0, 0x80, 0x80, 0x80, 0x80, 0x08];

        [GeneratedRegex(@"desktop: (\d+) frames in")]
        private static partial Regex FramesLine();

        /// <param name="views">Whether Calculator is opened and used as a view (DT3): on unless the tier says otherwise.</param>
        public static void Run(Machine machine, int mirrorPort, string fonts, string captures, bool views, List<string> failures)
        {
            string browser = ChromiumPage.Find();
            if (browser == null)
            {
                failures.Add("no Chromium on the PATH (chromium-browser, chromium or google-chrome)");
                return;
            }
            string url = $"http://127.0.0.1:{mirrorPort}/";

            // The desktop the image started at boot, its mirror by the settings store's mode, at every address listed.
            if (machine.ReadUntil("desktop: first frame presented"u8.ToArray(), start: 0) == null)
            {
                failures.Add("the desktop the image starts presented no frame");
                return;
            }
            string boot = machine.Transcript.Utf8(0);
            foreach (string line in new[] { "desktop: remote: mirror on 0.0.0.0:8082 (the settings store's)", "desktop: web mirror at http://127.0.0.1:8082/ and http://10.0.2.15:8082/" })
            {
                if (!boot.Contains(line, StringComparison.Ordinal))
                    failures.Add($"boot: no {Text.Quote(line)}");
            }

            // With the mirror on and no viewer, the desktop draws what it draws with the mirror off.
            Expect(machine, "stop desktop", "stopped with", failures);
            int? off = Frames(machine, $"run desktop {CountSeconds} --Mirror=off", failures);
            Thread.Sleep(2000);                     // a second start while the first still unloads can fail
            int? on = Frames(machine, $"run desktop {CountSeconds}", failures, "desktop: web mirror at http://127.0.0.1:8082/");
            Console.WriteLine($"system-test: mirror: frames in {CountSeconds} s: {off} with the mirror off, {on} with it on and no viewer");
            if (off is int a && on is int b && Math.Abs(a - b) > Math.Max(2, a / 10))
                failures.Add($"frames: {b} with the mirror on and no viewer against {a} with it off");
            if (failures.Count > 0)
                return;

            Thread.Sleep(2000);
            int started = machine.Transcript.Length;
            machine.Send("start desktop");
            if (machine.ReadUntil("desktop: first frame presented"u8.ToArray(), start: started) == null)
            {
                failures.Add("start desktop: no first frame");
                return;
            }

            using ChromiumPage viewer = ChromiumPage.Launch(browser, Path.Combine(machine.Work, "chromium"), fonts, Width, Height);
            var steps = new Steps(machine, viewer, captures, failures);
            viewer.Navigate(url);
            steps.Check("a viewer opens the desktop", null, "desktop: web mirror: a viewer joined (1 now)",
                "document.querySelectorAll('.tab').length === 1 && document.querySelector('.widget.remote .value')?.textContent === 'mirror · 1 viewer'");

            steps.Check("+ opens a second tab", () => steps.Click(".new-tab"), "desktop: tab 2 opened (home), 2 tabs",
                "document.querySelectorAll('.tab').length === 2 && document.querySelectorAll('.tab')[1].classList.contains('active')");
            steps.Check("the first tab clicked is shown", () => steps.Click(".tab:nth-child(1)"), "desktop: tab 1 shown (1 of 2",
                "document.querySelectorAll('.tab')[0].classList.contains('active')");
            steps.Check("the second tab clicked is shown", () => steps.Click(".tab:nth-child(2)"), "desktop: tab 2 shown (2 of 2",
                "document.querySelectorAll('.tab')[1].classList.contains('active')");
            // Home's centre is below its tiles: the click focuses home itself, where typing filters.
            steps.Check("home filtered by typing", () => { steps.Click(".page:not(.hidden) .home"); viewer.Type("calc"); }, null,
                "document.querySelector('.page:not(.hidden) .query')?.textContent === 'calc' && document.querySelectorAll('.page:not(.hidden) .tile').length === 1");
            if (views)
            {
                steps.Check("Calculator opened from home", () => steps.Click(".page:not(.hidden) .tile[data-app=calculator]"), "desktop: view calculator opened in tab 2",
                    "document.querySelectorAll('.tab')[1].querySelector('.title').textContent === 'Calculator'");
                steps.Calculator();
            }
            steps.Check("the sidebar collapsed", () => steps.Click("aside .toggle"), "desktop: sidebar collapsed",
                "document.querySelector('aside.rail .readouts .remote b')?.textContent === '1' && document.querySelector('aside.rail .readouts .remote .unit')?.textContent === 'viewer'");
            steps.Check("the sidebar expanded", () => steps.Click("aside .toggle"), "desktop: sidebar expanded",
                "!document.querySelector('aside.rail')");

            steps.Malformed(mirrorPort);

            steps.Check("Ctrl+T on the guest's keyboard reaches the viewer", () => steps.Chord("ctrl", "t"), "desktop: tab 3 opened (home), 3 tabs",
                "document.querySelectorAll('.tab').length === 3 && document.querySelectorAll('.tab')[2].classList.contains('active')");
            steps.Check("the second tab closed by its ×", () => steps.Click(".tab:nth-child(2) .close"), "desktop: tab 2 closed",
                "document.querySelectorAll('.tab').length === 2");

            viewer.Dispose();
            if (machine.Exited)
                return;
            if (machine.ReadUntil("desktop: web mirror: a viewer left (0 now)"u8.ToArray(), start: started) == null)
                failures.Add("the viewer's leaving was not seen");
            Expect(machine, "stop desktop", "stopped with", failures);
        }

        private static void Expect(Machine machine, string command, string expected, List<string> failures)
        {
            (string output, _) = machine.Shell(command);
            if (output == null || !output.Contains(expected, StringComparison.Ordinal))
                failures.Add($"'{command}': no {Text.Quote(expected)} in {Text.Quote(output ?? "(no prompt)")}");
        }

        /// <summary>The frames a desktop run drew, from its last line; null, and a failure, without it or <paramref name="also"/>.</summary>
        private static int? Frames(Machine machine, string command, List<string> failures, string also = null)
        {
            (string output, _) = machine.Shell(command);
            Match frames = FramesLine().Match(output ?? "");
            if (!frames.Success || (also != null && !output.Contains(also, StringComparison.Ordinal)))
            {
                failures.Add($"'{command}': no {(frames.Success ? Text.Quote(also) : "frame count")}");
                return null;
            }
            return int.Parse(frames.Groups[1].Value, CultureInfo.InvariantCulture);
        }

        /// <summary>The viewer's steps, each checked in the guest's log, the viewer's DOM and both frames.</summary>
        internal sealed class Steps(Machine machine, ChromiumPage viewer, string captures, List<string> failures)
        {
            private int _count;

            /// <summary>
            /// <paramref name="act"/>, then <paramref name="logged"/> in the guest's log (when given), <paramref name="dom"/> true
            /// in the viewer, and the two frames agreeing unless <paramref name="agree"/> is false; each within 15 s.
            /// </summary>
            public void Check(string step, Action act, string logged, string dom, bool agree = true)
            {
                if (QemuGone(step))
                    return;
                int from = machine.Transcript.Length;
                try
                {
                    act?.Invoke();
                }
                catch (Exception e) when (e is InvalidOperationException or TimeoutException or WebSocketException or IOException)
                {
                    failures.Add($"{step}: {e.Message}");
                    return;
                }
                if (logged != null && machine.ReadUntil(Encoding.UTF8.GetBytes(logged), start: act == null ? 0 : from) == null)
                {
                    failures.Add($"{step}: no {Text.Quote(logged)} in the guest's log");
                    return;
                }
                if (!viewer.WaitFor(dom, TimeSpan.FromSeconds(15)))
                {
                    failures.Add($"{step}: the viewer's DOM never showed {dom}");
                    return;
                }
                if (agree)
                    Agree(step);
            }

            /// <summary>The centre of the first element <paramref name="selector"/> matches, clicked in the viewer.</summary>
            public void Click(string selector)
            {
                string find = JsonValue.Create(selector).ToJsonString();
                if (viewer.Evaluate($"(() => {{ const e = document.querySelector({find}); if (!e) return null; const r = e.getBoundingClientRect(); return [r.x + r.width / 2, r.y + r.height / 2]; }})()")
                    is not JsonArray { Count: 2 } point)
                    throw new InvalidOperationException($"nothing in the viewer matches {selector}");
                viewer.Click(point[0].GetValue<double>(), point[1].GetValue<double>());
            }

            /// <summary>The centre of the first element <paramref name="selector"/> matches in the document of the frame <paramref name="frame"/> matches, clicked in the viewer.</summary>
            public void ClickIn(string frame, string selector)
            {
                string inFrame = JsonValue.Create(frame).ToJsonString(), find = JsonValue.Create(selector).ToJsonString();
                if (viewer.Evaluate($"(() => {{ const f = document.querySelector({inFrame}), e = f && f.contentDocument && f.contentDocument.querySelector({find}); if (!e) return null; const o = f.getBoundingClientRect(), r = e.getBoundingClientRect(); return [o.x + r.x + r.width / 2, o.y + r.y + r.height / 2]; }})()")
                    is not JsonArray { Count: 2 } point)
                    throw new InvalidOperationException($"nothing in the viewer's frame {frame} matches {selector}");
                viewer.Click(point[0].GetValue<double>(), point[1].GetValue<double>());
            }

            /// <summary>A chord on the guest's virtio keyboard, through QMP.</summary>
            public void Chord(params string[] keys)
            {
                machine.InputEvents(keys.Select(k => Key(k, true)));
                machine.InputEvents(keys.Reverse().Select(k => Key(k, false)));
            }

            /// <summary>
            /// Calculator's view: 7 × 6 = clicked in the viewer's frame, 42 in its display. Until views run in the guest
            /// (Desktop-Plan DT3), its view ends as it starts and the tab shows its notice: that is checked instead, and the
            /// computing is reported as owed.
            /// </summary>
            public void Calculator()
            {
                if (QemuGone("Calculator"))
                    return;
                const string Frame = "document.querySelector('.page:not(.hidden) iframe')", Ended = "document.querySelector('.page:not(.hidden) .ended .reopen')";
                if (!viewer.WaitFor($"{Frame}?.contentDocument?.querySelector('.display') || {Ended}", TimeSpan.FromSeconds(30)))
                {
                    failures.Add("Calculator: neither its display nor its notice in the viewer");
                    return;
                }
                if (viewer.Evaluate($"!!{Ended}")?.GetValue<bool>() == true)
                {
                    failures.Add("Calculator: its view ended in the guest; the viewer shows its notice");
                    return;
                }
                foreach (string key in new[] { "7", "*", "6", "=" })
                {
                    string at = viewer.Evaluate($"(() => {{ const f = {Frame}, e = f.contentDocument.querySelector('[data-key=\"{key}\"]'); const o = f.getBoundingClientRect(), r = e.getBoundingClientRect(); return JSON.stringify([o.x + r.x + r.width / 2, o.y + r.y + r.height / 2]); }})()").GetValue<string>();
                    JsonArray point = JsonNode.Parse(at).AsArray();
                    viewer.Click(point[0].GetValue<double>(), point[1].GetValue<double>());
                    Thread.Sleep(150);
                }
                Check("7 × 6 = in Calculator", null, null, $"{Frame}.contentDocument.querySelector('.display').textContent === '42'");
            }

            /// <summary>A second viewer sends a malformed message: it alone is closed, and the widget counts the viewers throughout.</summary>
            public void Malformed(int port)
            {
                if (QemuGone("a malformed viewer"))
                    return;
                using var bad = new ClientWebSocket();
                bad.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{port}");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try
                {
                    bad.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/_blazor-native/mirror"), timeout.Token).GetAwaiter().GetResult();
                }
                catch (Exception e) when (e is WebSocketException or OperationCanceledException)
                {
                    failures.Add($"a second viewer could not connect: {e.Message}");
                    return;
                }
                Check("a second viewer counted", null, "desktop: web mirror: a viewer joined (2 now)",
                    "document.querySelector('.widget.remote .value')?.textContent === 'mirror · 2 viewers'");
                bad.SendAsync(MalformedMessage, WebSocketMessageType.Binary, true, timeout.Token).GetAwaiter().GetResult();
                byte? kind = null;
                var buffer = new byte[1 << 16];
                try
                {
                    while (bad.State == WebSocketState.Open)
                    {
                        WebSocketReceiveResult received = bad.ReceiveAsync(buffer, timeout.Token).GetAwaiter().GetResult();
                        if (received.MessageType == WebSocketMessageType.Close)
                            break;
                        if (received.Count > 6)
                            kind = buffer[6];               // the header's message kind; a close (4) is the last before the socket's
                    }
                }
                catch (Exception e) when (e is WebSocketException or OperationCanceledException)
                {
                    failures.Add($"the malformed viewer was not closed: {e.Message}");
                    return;
                }
                Console.WriteLine($"system-test: mirror: the malformed viewer's last message was kind {kind?.ToString(CultureInfo.InvariantCulture) ?? "none"}, then its socket closed");
                if (kind != 4)
                    failures.Add($"the malformed viewer's last message was kind {kind}, not a close (4)");
                Check("the malformed viewer closed alone", null, "desktop: web mirror: a viewer left (1 now)",
                    "document.querySelector('.widget.remote .value')?.textContent === 'mirror · 1 viewer'");
            }

            private bool _ended;

            /// <summary>Whether QEMU is gone: said once, with its exit status, and every later step skipped.</summary>
            private bool QemuGone(string step)
            {
                if (_ended || !machine.Exited)
                    return _ended;
                _ended = true;
                failures.Add($"{step}: QEMU exited with {machine.Wait(1)?.ToString(CultureInfo.InvariantCulture) ?? "?"}");
                return true;
            }

            /// <summary>Both frames compared, again until they agree or 5 s pass; on failure both are kept in the captures folder.</summary>
            private void Agree(string step)
            {
                _count++;
                string verdict = null;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                Image guest = null;
                PngImage shown = null;
                do
                {
                    Thread.Sleep(500);
                    try
                    {
                        guest = Vnc.Framebuffer(machine);
                    }
                    catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException)
                    {
                        // QEMU's VNC server has reset a connection while the guest was busy: try again.
                        Console.WriteLine($"system-test: mirror: {step}: VNC: {e.Message}");
                        verdict = $"VNC: {e.Message}";
                        if (QemuGone(step))
                            return;
                        continue;
                    }
                    shown = PngImage.DecodePng(viewer.Screenshot());
                    verdict = Compare(guest, shown, JsonNode.Parse(viewer.Evaluate(Regions).GetValue<string>()).AsArray(), out string report);
                    if (verdict == null)
                    {
                        Console.WriteLine($"system-test: mirror: {step}: agree, {report}");
                        return;
                    }
                }
                while (clock.Elapsed < TimeSpan.FromSeconds(5));
                if (guest == null || shown == null)
                {
                    failures.Add($"{step}: {verdict}");
                    return;
                }
                Directory.CreateDirectory(captures);
                string stem = Path.Combine(captures, $"mirror-{_count:D2}");
                WritePpm(stem + ".guest.ppm", guest.Width, guest.Height, guest.Pixels);
                WritePpm(stem + ".viewer.ppm", shown.Width, shown.Height, shown.Rgb);
                failures.Add($"{step}: the guest's frame and the viewer's disagree: {verdict} ({stem}.guest.ppm, .viewer.ppm)");
            }

            private static string Compare(Image guest, PngImage shown, JsonArray regions, out string report)
            {
                report = null;
                if (guest.Width != shown.Width || guest.Height != shown.Height)
                    return $"the guest is {guest.Width}x{guest.Height}, the viewer {shown.Width}x{shown.Height}";
                int differing = 0;
                for (int i = 0; i < guest.Pixels.Length; i += 3)
                {
                    if (Math.Abs(guest.Pixels[i] - shown.Rgb[i]) > PixelTolerance || Math.Abs(guest.Pixels[i + 1] - shown.Rgb[i + 1]) > PixelTolerance
                        || Math.Abs(guest.Pixels[i + 2] - shown.Rgb[i + 2]) > PixelTolerance)
                        differing++;
                }
                double share = differing / (double)(guest.Width * guest.Height);
                (string Name, double Difference) worst = ("none", 0);
                foreach (JsonNode region in regions)
                {
                    string name = region[0].GetValue<string>();
                    int x = (int)region[1].GetValue<double>() + 2, y = (int)region[2].GetValue<double>() + 2;
                    int w = (int)region[3].GetValue<double>() - 4, h = (int)region[4].GetValue<double>() - 4;
                    double difference = Mean(guest.Pixels, guest.Width, guest.Height, x, y, w, h)
                        .Zip(Mean(shown.Rgb, shown.Width, shown.Height, x, y, w, h), (a, b) => Math.Abs(a - b)).Max();
                    if (difference > worst.Difference)
                        worst = (name, difference);
                }
                report = $"{regions.Count} regions, the largest mean difference {worst.Difference:F1} ({worst.Name}), {share:P2} of pixels differ";
                return worst.Difference > RegionTolerance ? $"region {worst.Name}'s mean colours differ by {worst.Difference:F1}; {report}"
                    : share > DifferingShare ? $"{share:P2} of pixels differ; {report}" : null;
            }

            private static double[] Mean(byte[] rgb, int width, int height, int x, int y, int w, int h)
            {
                var sum = new double[3];
                int count = 0;
                for (int row = Math.Max(y, 0); row < Math.Min(y + h, height); row++)
                {
                    for (int column = Math.Max(x, 0); column < Math.Min(x + w, width); column++, count++)
                    {
                        for (int c = 0; c < 3; c++)
                            sum[c] += rgb[(row * width + column) * 3 + c];
                    }
                }
                return [.. sum.Select(s => count == 0 ? 0 : s / count)];
            }

            private static void WritePpm(string path, int width, int height, byte[] rgb)
            {
                using FileStream file = File.Create(path);
                file.Write(Encoding.ASCII.GetBytes($"P6\n{width} {height}\n255\n"));
                file.Write(rgb);
            }
        }
    }
}
