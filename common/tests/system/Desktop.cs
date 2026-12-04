using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using OsNet.GpuHarness;

namespace OsNet.SystemTest
{
    /// <summary>
    /// The desktop tier (Desktop-Plan.md DT5, DT6, DT8; <c>dotnet build -t:DesktopTest</c>): the desktop-mirror image under
    /// Venus, booted into the desktop, driven by headless Chromium through the mirror (the viewer's DOM names what the
    /// guest shows; <see cref="Mirror.Steps"/> compares the guest's VNC frame with it) and by the guest's keyboard, and read
    /// through VNC where a pixel says it best. The machine reboots its ISO on a reboot, with the data disk's writes kept.
    /// </summary>
    internal static partial class Desktop
    {
        private const int Width = 1280, Height = 800;
        private const string Shown = ".page:not(.hidden)", Frame = ".page:not(.hidden) iframe";

        private static readonly (int, int, int) DarkSurface = (0x1B, 0x1F, 0x22), DarkBackground = (0x12, 0x15, 0x17),
            LightSurface = (0xEC, 0xEE, 0xED), LightBackground = (0xFA, 0xFB, 0xFA), WarnLine = (0xFE, 0xF3, 0xC7);

        [GeneratedRegex(@"desktop: first frame presented, [\d.]+ ms on the app thread, (\d+) ms after boot")]
        private static partial Regex FirstFrame();

        /// <param name="parts">The parts to run: <c>apps</c> (DT5's and DT6's steps, a reboot among them); all when null.</param>
        public static void Run(Machine machine, int mirrorPort, string fonts, string captures, string parts, List<string> failures)
        {
            string browser = ChromiumPage.Find();
            if (browser == null)
            {
                failures.Add("no Chromium on the PATH (chromium-browser, chromium or google-chrome)");
                return;
            }
            bool Runs(string part) => parts == null || parts.Split(',').Contains(part);
            if (WaitForFirstFrame(machine, 0) == null)
            {
                failures.Add("the desktop the image starts presented no frame");
                return;
            }
            Console.WriteLine($"system-test: desktop: first frame {BootToFirstFrame(machine, 0)} ms after boot");
            var tier = new Tier(machine, browser, fonts, captures, $"http://127.0.0.1:{mirrorPort}/", failures);
            try
            {
                if (Runs("apps"))
                    tier.Apps();
            }
            finally
            {
                tier.Dispose();
            }
        }

        /// <summary>The desktop's first frame's line read whole, after <paramref name="from"/>; null when it never came.</summary>
        private static string WaitForFirstFrame(Machine machine, int from)
        {
            byte[] marker = "desktop: first frame presented"u8.ToArray();
            if (machine.ReadUntil(marker, start: from) == null)
                return null;
            return machine.ReadUntil(" ms after boot"u8.ToArray(), start: machine.Transcript.IndexOf(marker, from));
        }

        /// <summary>The desktop's first frame after boot, in ms, from the log after <paramref name="from"/>; null without it.</summary>
        private static int? BootToFirstFrame(Machine machine, int from)
        {
            Match first = FirstFrame().Match(machine.Transcript.Utf8(from));
            return first.Success ? int.Parse(first.Groups[1].Value, CultureInfo.InvariantCulture) : null;
        }

        private sealed class Tier(Machine machine, string browser, string fonts, string captures, string url, List<string> failures) : IDisposable
        {
            private ChromiumPage _viewer;
            private Mirror.Steps _steps;

            /// <summary>A viewer on the desktop, fresh: after a reboot the old one's connection is gone.</summary>
            private void Connect()
            {
                _viewer?.Dispose();
                _viewer = ChromiumPage.Launch(browser, Path.Combine(machine.Work, "chromium"), fonts, Width, Height);
                _steps = new Mirror.Steps(machine, _viewer, captures, failures);
                _viewer.Navigate(url);
                if (!_viewer.WaitFor("document.querySelectorAll('.tab').length >= 1 && document.querySelector('aside.sidebar')", TimeSpan.FromSeconds(30)))
                    failures.Add("the viewer never showed the desktop");
            }

            /// <summary>A shell command over serial, its output holding <paramref name="expected"/>; the output, or null.</summary>
            private string Shell(string command, string expected)
            {
                (string output, _) = machine.Shell(command);
                if (output == null || !output.Contains(expected, StringComparison.Ordinal))
                {
                    failures.Add($"'{command}': no {Text.Quote(expected)} in {Text.Quote(output ?? "(no prompt)")}");
                    return null;
                }
                return output;
            }

            /// <summary>The guest's pixel at (x, y) through VNC against <paramref name="expected"/>, within 2 per channel.</summary>
            private void Pixel(string what, int x, int y, (int, int, int) expected)
            {
                (int, int, int) got = Screen.VncPixel(machine, x, y);
                Console.WriteLine($"system-test: desktop: {what}: ({x}, {y}) is {got}");
                if (Screen.MaxDifference(got, expected) > 2)
                    failures.Add($"{what}: ({x}, {y}) is {got}, not {expected}");
            }

            /// <summary>A script's value in the shown view's document, as text.</summary>
            private string InView(string expression)
                => _viewer.Evaluate($"(() => {{ const d = document.querySelector('{Frame}')?.contentDocument; return d ? String({expression}) : null; }})()")?.GetValue<string>();

            /// <summary>Rows of the guest's screen, through VNC, that hold a run of 40 pixels of <paramref name="colour"/> (a marked log line's band).</summary>
            private int BandRows((int, int, int) colour)
            {
                Image screen = Vnc.Framebuffer(machine);
                int rows = 0;
                for (int y = 0; y < screen.Height; y++)
                {
                    int run = 0;
                    for (int x = 240; x < screen.Width && run < 40; x++)
                        run = Screen.MaxDifference(Screen.At(screen, x, y), colour) <= 2 ? run + 1 : 0;
                    rows += run >= 40 ? 1 : 0;
                }
                return rows;
            }

            /// <summary>
            /// DT5's and DT6's steps (Tech-Debt S146): System Monitor lists the apps with their metrics, stops one, shows the
            /// system's information and a fresh log line; Settings changes the theme and the scale, the desktop and an open view
            /// follow, and the values survive a reboot.
            /// </summary>
            public void Apps()
            {
                Connect();
                Shell("settings reset desktop.theme", "desktop.theme");
                Shell("settings reset display.scale", "display.scale");

                // System Monitor, opened by the sidebar's apps widget at its apps page: an os.net app started from the shell
                // listed with its metrics, then stopped from its row.
                Shell("start busy 300 1 4 600", "started busy");
                _steps.Check("the apps widget opens System Monitor", () => _steps.Click("aside .widget.apps"), "desktop: view system-monitor opened in tab 1",
                    $"document.querySelector('{Frame}')?.contentDocument?.querySelector('.apps .row[data-app]')");
                if (!_viewer.WaitFor($"[...document.querySelector('{Frame}').contentDocument.querySelectorAll('.apps .row[data-app]')].some(r => r.querySelector('.name').textContent.startsWith('busy'))",
                        TimeSpan.FromSeconds(15)))
                {
                    failures.Add("System Monitor: busy not listed");
                    return;
                }
                string busy = InView("[...d.querySelectorAll('.apps .row[data-app]')].find(r => r.querySelector('.name').textContent.startsWith('busy')).getAttribute('data-app')");
                string Cell(string name) => InView($"d.querySelector('.apps .row[data-app=\"{busy}\"] .{name}').textContent");
                string row = string.Join(", ", new[] { "state", "age", "cpu", "time", "threads", "fds", "alloc" }.Select(c => $"{c} {Cell(c)}"));
                Console.WriteLine($"system-test: desktop: System Monitor lists busy ({busy}): {row}");
                if (Cell("state") != "running" || Cell("alloc") is null or "" or "0 B" || Cell("time") is null or "")
                    failures.Add($"System Monitor: busy's row lacks its metrics: {row}");
                string count = InView("d.querySelectorAll('.apps .row[data-app]').length");
                if (count == null || int.Parse(count, CultureInfo.InvariantCulture) < 3)
                    failures.Add($"System Monitor: {count} apps listed, not admin, desktop and busy");
                _steps.Check("busy stopped from its row", () => _steps.ClickIn(Frame, $".apps .row[data-app=\"{busy}\"] .stop"), $"system-monitor: stopped busy ({busy}) with",
                    $"!document.querySelector('{Frame}').contentDocument.querySelector('.apps .row[data-app=\"{busy}\"]')");

                // Its system page: the hardware and software the host reports.
                _steps.Check("System Monitor's system page", () => _steps.ClickIn(Frame, ".section[data-section=system]"), null,
                    $"document.querySelector('{Frame}').contentDocument.querySelector('.cpu-model')?.textContent.length > 0");
                string model = InView("d.querySelector('.cpu-model').textContent"), text = InView("d.body.textContent") ?? "";
                Console.WriteLine($"system-test: desktop: System Monitor's system page: processor {Text.Quote(model ?? "")}");
                foreach (string expected in new[] { ".NET 11", "virtio-net", "virtio-gpu" })
                {
                    if (!text.Contains(expected, StringComparison.Ordinal))
                        failures.Add($"System Monitor's system page: no {Text.Quote(expected)}");
                }

                // Its log, errors only: a warning written now appears as a marked line, seen through VNC as one more band.
                // The log's lines are not compared with the viewer's: the monospace lines are 14 px apart natively and a fraction
                // less in Chromium, so a page of them drifts apart by a few pixels (Blazor Native's line height of a face).
                _steps.Check("System Monitor's log page", () => _steps.ClickIn(Frame, ".section[data-section=log]"), null,
                    $"document.querySelector('{Frame}').contentDocument.querySelector('.log .line')", agree: false);
                _steps.ClickIn(Frame, ".errors-only input");
                Thread.Sleep(1500);
                int before = BandRows(WarnLine);
                string mark = $"desktop tier mark {Environment.TickCount64 % 100000}";
                Shell($"log warn {mark}", "");
                _steps.Check("a fresh warning in the log", null, null,
                    $"[...document.querySelector('{Frame}').contentDocument.querySelectorAll('.log .line.warn')].some(l => l.textContent.includes('{mark}'))", agree: false);
                int after = BandRows(WarnLine);
                Console.WriteLine($"system-test: desktop: the log's warning bands through VNC: {before} rows before the line, {after} after");
                if (after <= before)
                    failures.Add($"System Monitor's log: the fresh warning shows no new band through VNC ({before} rows before, {after} after)");

                // Settings, in a second tab: the light theme restyles the desktop and both views; 150 % rescales the desktop.
                _steps.Check("a second tab", () => _steps.Click(".new-tab"), "desktop: tab 2 opened (home), 2 tabs",
                    "document.querySelectorAll('.tab').length === 2");
                _steps.Check("Settings opened from home", () => _steps.Click($"{Shown} .tile[data-app=system-settings]"), "desktop: view system-settings opened in tab 2",
                    $"document.querySelector('{Frame}')?.contentDocument?.querySelector('[data-key=\"desktop.theme\"] .choice')");
                Pixel("the sidebar, dark", 150, 780, DarkSurface);
                // From here the frames are not compared: a viewer's frames keep the theme sheet (/theme.css) as they first
                // fetched it, dark, while the guest's views follow it (Blazor Native's mirror); the pixels say what the guest shows.
                _steps.Check("the light theme chosen in Settings", () => _steps.ClickIn(Frame, "[data-key=\"desktop.theme\"] .choice[data-value=light]"), "desktop: theme light",
                    $"document.querySelector('{Frame}').contentDocument.querySelector('[data-key=\"desktop.theme\"] .choice.chosen')?.getAttribute('data-value') === 'light'", agree: false);
                Pixel("the sidebar, light", 150, 780, LightSurface);
                Pixel("Settings' own page, light", 1200, 780, LightBackground);
                Console.WriteLine($"system-test: desktop: the viewer's Settings frame after the switch: body {InView("getComputedStyle(d.body).backgroundColor")}, "
                    + $"sheets {InView("[...d.querySelectorAll('link[rel=stylesheet],style')].map(e => e.href || ('style ' + e.textContent.length)).join(' ')")}, "
                    + $"color-scheme dark {InView("d.defaultView.matchMedia('(prefers-color-scheme: dark)').matches")}");
                _steps.Check("System Monitor's tab, light too", () => _steps.Click(".tab:nth-child(1)"), "desktop: tab 1 shown (1 of 2",
                    "document.querySelectorAll('.tab')[0].classList.contains('active')", agree: false);
                Pixel("System Monitor's page, light", 760, 790, LightBackground);
                _steps.Check("Settings' tab again", () => _steps.Click(".tab:nth-child(2)"), "desktop: tab 2 shown (2 of 2",
                    "document.querySelectorAll('.tab')[1].classList.contains('active')", agree: false);
                int scaled = machine.Transcript.Length;
                _steps.ClickIn(Frame, "[data-key=\"display.scale\"] .choice[data-value=\"150\"]");
                if (machine.ReadUntil("display: scale 150 %"u8.ToArray(), start: scaled) == null)
                    failures.Add("Settings: 150 % chosen, no 'display: scale 150 %'");
                Thread.Sleep(1500);
                // At 150 % the sidebar's 232 CSS px are 348 pixels: x 300 is the sidebar, x 400 the page beside it.
                machine.InputEvents(Input.Key("ctrl", true), Input.Key("t", true));
                machine.InputEvents(Input.Key("t", false), Input.Key("ctrl", false));
                Thread.Sleep(1500);
                Pixel("the sidebar at 150 %", 300, 780, LightSurface);
                Pixel("home beside it at 150 %", 400, 780, LightBackground);
                Shell("settings", "desktop.theme");

                // Across a reboot: the store's file read back, the desktop light at 150 % from its first frame.
                int reboot = machine.Transcript.Length;
                machine.Send("reboot");
                if (WaitForFirstFrame(machine, reboot) == null)
                {
                    failures.Add("after the reboot: the desktop presented no frame");
                    return;
                }
                string boot = machine.Transcript.Utf8(reboot);
                foreach (string line in new[] { " read from /disk/config/settings.conf", "display: scale 150 %", "desktop: tab 1 opened (home), theme light" })
                {
                    if (!boot.Contains(line, StringComparison.Ordinal))
                        failures.Add($"after the reboot: no {Text.Quote(line)}");
                }
                Console.WriteLine($"system-test: desktop: after the reboot, first frame {BootToFirstFrame(machine, reboot)} ms after boot");
                machine.ReadUntil(Machine.Prompt, start: reboot);
                Thread.Sleep(1500);
                Pixel("the sidebar at 150 % after the reboot", 300, 780, LightSurface);
                Pixel("home at 150 % after the reboot", 400, 780, LightBackground);
                Shell("settings reset desktop.theme", "desktop.theme");
                Shell("settings reset display.scale", "display.scale");
                Thread.Sleep(1500);
                Pixel("the sidebar, dark and at 100 % again", 300, 780, DarkBackground);
            }

            public void Dispose() => _viewer?.Dispose();
        }
    }
}
