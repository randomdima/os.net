using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using OsNet.GpuHarness;
using static OsNet.SystemTest.Input;

namespace OsNet.SystemTest
{
    /// <summary>The steps' hooks that drive the guest's input (QMP) and wait on, or check, its console.</summary>
    internal static class Interaction
    {
        private static void Sleep(double seconds) => Thread.Sleep(TimeSpan.FromSeconds(seconds));

        /// <summary>Each key pressed in order, then released in reverse.</summary>
        private static void Press(Machine machine, params string[] names)
        {
            machine.InputEvents(names.Select(n => Key(n, true)));
            machine.InputEvents(names.Reverse().Select(n => Key(n, false)));
        }

        /// <summary>Each key pressed and released before the next.</summary>
        private static void Tap(Machine machine, string name)
        {
            machine.InputEvents(Key(name, true));
            machine.InputEvents(Key(name, false));
        }

        private static void ClickAt(Machine machine, int x, int y, int width = 1280, int height = 800)
        {
            machine.InputEvents(MoveTo(x, y, width, height));
            machine.InputEvents(Button("left", true));
            machine.InputEvents(Button("left", false));
        }

        /// <summary>An action: the tablet to screen pixel (x, y) (QEMU's absolute axes span 0-32767) and a left click there.</summary>
        public static Hook ClickAt(int x, int y, int width = 1280, int height = 800) => machine =>
        {
            try
            {
                ClickAt(machine, x, y, width, height);
            }
            catch (Exception e) when (Channels.Failed(e))
            {
                return [$"QMP input: {e.Message}"];
            }
            return [];
        };

        /// <summary>
        /// An action on htmlview showing 08-states.html at 1280x800 (Interaction-Plan.md U3.1): through VNC, the card's
        /// padding turns its hover colour when the tablet moves onto it, and the button its :active colour while the left
        /// button is held over it; then a click is released there.
        /// </summary>
        public static List<string> CheckStatesVnc(Machine machine)
        {
            void Move(int x, int y, params JsonObject[] events)
            {
                machine.InputEvents([.. MoveTo(x, y), .. events]);
                Sleep(0.5);                                             // a frame is drawn on change, at the display's rate
            }

            var checks = new List<(string, (int, int), (int, int, int))>();
            var found = new List<(int, int, int)>();
            try
            {
                Sleep(0.5);
                checks.Add(("card at rest", (250, 25), (0xFF, 0xFF, 0xFF)));
                found.Add(Screen.VncPixel(machine, 250, 25));
                Move(20, 20);
                checks.Add(("card hovered", (250, 25), (0xEE, 0xF4, 0xFB)));
                found.Add(Screen.VncPixel(machine, 250, 25));
                Move(40, 62);
                checks.Add(("button hovered", (35, 62), (0x25, 0x5A, 0x88)));
                found.Add(Screen.VncPixel(machine, 35, 62));
                Move(40, 62, Button("left", true));
                checks.Add(("button held", (35, 62), (0x1B, 0x42, 0x66)));
                found.Add(Screen.VncPixel(machine, 35, 62));
                Move(40, 62, Button("left", false));
            }
            catch (Exception e) when (Channels.Failed(e))
            {
                return [$"states: {e.Message}"];
            }
            return Screen.JudgePixels(checks, found);
        }

        /// <summary>
        /// An action on htmlview showing 08-states.html (Interaction-Plan.md U3.2): Tab focuses its link and Enter follows
        /// it, Alt+Left comes back, and a click on the link with the tablet follows it again; each load is awaited in the output.
        /// </summary>
        public static List<string> NavigateByKeysAndClick(Machine machine)
        {
            int start = machine.Transcript.LastIndexOf("first frame presented"u8.ToArray());

            void Loaded(string page, int count)
            {
                byte[] marker = Encoding.UTF8.GetBytes($"htmlview: loaded /disk/pages/{page}");
                double deadline = Clock.Seconds + 20;
                while (machine.Transcript.Count(marker, start) < count)
                {
                    if (Clock.Seconds > deadline || machine.ReadUntil("\n"u8.ToArray(), start: machine.Transcript.Length) == null)
                        throw new InvalidOperationException($"no {Text.Quote(marker)} ({count})");
                }
            }

            try
            {
                Press(machine, "tab");
                Press(machine, "ret");
                Loaded("01-boxes.html", 1);
                Press(machine, "alt", "left");
                Loaded("08-states.html", 1);
                ClickAt(machine, 60, 188);
                Loaded("01-boxes.html", 2);
            }
            catch (Exception e) when (Channels.Failed(e))
            {
                return [$"navigation: {e.Message}"];
            }
            return [];
        }

        /// <summary>
        /// An action on htmlview showing 09-scroll.html at 1280x800 (Interaction-Plan.md U3.3), read back through VNC: a
        /// wheel notch over the list moves it 60 px (a pixel that was on the third row is on the fourth), and End with the
        /// pointer off the list scrolls the page to its green end.
        /// </summary>
        public static List<string> CheckScrollVnc(Machine machine)
        {
            void Events(params JsonObject[] items)
            {
                machine.InputEvents(items);
                Sleep(0.5);
            }

            var checks = new List<(string, (int, int), (int, int, int))>();
            var found = new List<(int, int, int)>();
            try
            {
                Sleep(0.5);
                // The list's content starts at y 57; row k (33 px with its border) is odd-coloured for even k. y 125 is 2 px
                // into the third row, and 60 px further down is the fourth.
                checks.Add(("third row", (200, 125), (0xEE, 0xF4, 0xFB)));
                checks.Add(("page middle", (600, 750), (0xF4, 0xF5, 0xF7)));
                found.Add(Screen.VncPixel(machine, 200, 125));
                found.Add(Screen.VncPixel(machine, 600, 750));
                Events(MoveTo(200, 125));
                Events(Button("wheel-down", true), Button("wheel-down", false));
                checks.Add(("fourth row after a notch", (200, 125), (0xFF, 0xFF, 0xFF)));
                found.Add(Screen.VncPixel(machine, 200, 125));
                Events(MoveTo(900, 600));
                Events(Key("end", true), Key("end", false));
                checks.Add(("the end after End", (600, 750), (0x16, 0xA3, 0x4A)));
                found.Add(Screen.VncPixel(machine, 600, 750));
            }
            catch (Exception e) when (Channels.Failed(e))
            {
                return [$"scroll: {e.Message}"];
            }
            return Screen.JudgePixels(checks, found);
        }

        /// <summary>
        /// An action on htmlview showing 10-forms.html at 1280x800 (Interaction-Plan.md U3.4): a click on the checkbox
        /// fills it (its :checked style, read back through VNC), and a click on the "Large" label checks its radio button.
        /// </summary>
        public static List<string> CheckFormsVnc(Machine machine)
        {
            (int, int, int) before, after;
            try
            {
                Sleep(0.5);
                before = Screen.VncPixel(machine, 24, 174);
                ClickAt(machine, 24, 174);
                Sleep(0.5);
                after = Screen.VncPixel(machine, 24, 174);
                ClickAt(machine, 120, 202);
                Sleep(0.5);
            }
            catch (Exception e) when (Channels.Failed(e))
            {
                return [$"forms: {e.Message}"];
            }
            Console.WriteLine($"system-test: checkbox at (24, 174): {before}, then {after}");
            if (before != (0xFF, 0xFF, 0xFF) || Screen.MaxDifference(after, (0x2E, 0x6D, 0xA4)) > 2)
                return [$"checkbox: {before} then {after}, expected white then (46, 109, 164)"];
            return [];
        }

        /// <summary>
        /// An action on htmlview showing 10-forms.html (Interaction-Plan.md U3.5): a click at the end of the Name field,
        /// " Jr" typed on the virtio keyboard, and Tab, which commits the edit (htmlview prints the change).
        /// </summary>
        public static List<string> TypeIntoField(Machine machine)
        {
            try
            {
                Sleep(0.5);
                ClickAt(machine, 285, 29);
                foreach (string[] names in new[] { new[] { "spc" }, ["shift", "j"], ["r"], ["tab"] })
                    Press(machine, names);
                Sleep(0.5);
            }
            catch (Exception e) when (Channels.Failed(e))
            {
                return [$"typing: {e.Message}"];
            }
            return [];
        }

        /// <summary>
        /// An action on the settings sample (Components-Plan.md U4.1, or its Razor twin of U4.4), by keyboard only: Tab and
        /// Space switch the dark theme on, three Tabs and Space make the text larger, Tab into the name (its text selected)
        /// and "Ann" typed over it, Tab and Enter save. Then the page's background is the dark theme's, read back through VNC.
        /// </summary>
        public static Hook DriveSettings(string app = "settings") => machine =>
        {
            Image screen;
            try
            {
                Sleep(0.5);
                foreach (string[] names in new[] { new[] { "tab" }, ["spc"], ["tab"], ["tab"], ["tab"], ["spc"], ["tab"], ["shift", "a"], ["n"], ["n"], ["tab"], ["ret"] })
                    Press(machine, names);
                Sleep(0.5);
                screen = Vnc.Framebuffer(machine);
            }
            catch (Exception e) when (Channels.Failed(e))
            {
                return [$"{app}: {e.Message}"];
            }
            (int, int, int) background = Screen.At(screen, 5, 5);
            Console.WriteLine($"system-test: {app} background at (5, 5): {background}");
            return background == (0x11, 0x18, 0x27) ? [] : [$"{app}: the background is {background}, not the dark theme's (17, 24, 39)"];
        };

        /// <summary>
        /// An action on the tasklist sample (Components-Plan.md U4.2), by keyboard: a task typed into the new-task field and
        /// added with Enter, "bu" typed into the filter (the list is made anew as it is typed), and the first shown task's ×
        /// pressed. Then, for input-to-presented latency (U4.5), the filter is reached again and a "y" typed and deleted ten
        /// times, each key 120 ms after the last, so every one gets a frame of its own.
        /// </summary>
        public static List<string> DriveTasks(Machine machine)
        {
            try
            {
                Sleep(0.5);
                foreach (string name in new[] { "tab", "b", "u", "y", "spc", "m", "i", "l", "k", "ret", "tab", "tab", "b", "u", "tab", "ret" })
                    Tap(machine, name);
                Sleep(0.3);
                foreach (string name in new[] { "tab", "tab", "tab" }.Concat(Enumerable.Repeat(new[] { "y", "backspace" }, 10).SelectMany(k => k)))
                {
                    Tap(machine, name);
                    Sleep(0.12);
                }
                Sleep(0.5);
            }
            catch (Exception e) when (Channels.Failed(e))
            {
                return [$"tasks: {e.Message}"];
            }
            return [];
        }

        /// <summary>
        /// A walk through Blazor Native's apps/UiDemo by keyboard: Tab to the tab strip, the arrows through all six tabs and
        /// Home back, 4 to the widgets; there the first switch toggled with Space, a toast shown with Enter (and read through
        /// VNC in the bottom right corner), the dialog opened with Enter and closed with Escape.
        /// </summary>
        public static List<string> DriveUiDemo(Machine machine)
        {
            void Keys(params string[] names)
            {
                foreach (string name in names)
                {
                    Tap(machine, name);
                    Sleep(0.15);
                }
            }

            Image screen;
            try
            {
                Sleep(0.5);
                Keys("tab", "right", "right", "right", "right", "right", "home", "4");
                Sleep(0.3);
                Keys("tab", "tab", "tab", "tab", "spc");                   // past the three accordion headers to the first switch
                Keys("tab", "tab", "tab", "tab", "tab", "tab", "ret");     // the other switches, the two sliders, then Show a toast
                Sleep(0.6);
                screen = Vnc.Framebuffer(machine);
                Keys("tab", "ret");
                Sleep(0.4);
                Keys("esc");
                Sleep(0.4);
            }
            catch (Exception e) when (Channels.Failed(e))
            {
                return [$"uidemo: {e.Message}"];
            }
            var failures = new List<string>();
            foreach ((string name, (int x, int y), (int, int, int) expected) in new[] { ("header", (5, 5), (0x11, 0x18, 0x27)), ("toast", (1280 - 30, 800 - 24), (0x11, 0x18, 0x27)) })
            {
                (int, int, int) got = Screen.At(screen, x, y);
                Console.WriteLine($"system-test: uidemo {name} at ({x}, {y}): {got}");
                if (got != expected)
                    failures.Add($"uidemo: the {name} at ({x}, {y}) is {got}, not {expected}");
            }
            return failures;
        }

        /// <summary>
        /// An action on the system UI (System-UI-Plan.md U5.2), by keyboard: Tab into the filter, "hello" and Enter start
        /// hello (which ends by itself); the filter emptied, "greets" and Enter start greetserver; Tab past its launch button
        /// to its Stop, and Enter stops it. The terminal (U5.4) runs "run hello" and shows hello's output. Settings (U5.5):
        /// the light theme, the keyboard layouts de and us. Then (U5.3) "triangle 3" takes the screen from the desktop and
        /// gives it back when it ends, read through VNC; Ctrl+Alt+Backspace takes it from the desktop, and the console is shown.
        /// </summary>
        public static List<string> DriveDesktop(Machine machine)
        {
            void Keys(params string[] names)
            {
                foreach (string name in names)
                    Tap(machine, name);
            }

            try
            {
                Sleep(0.5);
                Keys("tab", "h", "e", "l", "l", "o", "ret");
                Sleep(2);
                Keys([.. Enumerable.Repeat("backspace", 5), "g", "r", "e", "e", "t", "s", "ret"]);
                Sleep(2);
                Keys("tab", "tab", "tab", "ret");                  // past the command field (tabindex 2) and the launch button
                Sleep(2);
                // U5.4: the terminal (tabindex 2) runs a command and an app, whose output it shows.
                Keys("tab", "tab", "r", "u", "n", "spc", "h", "e", "l", "l", "o", "ret");
                Sleep(2);
                for (int i = 0; i < 5; i++)                         // bursts of about 30 lines, for the frame timings
                {
                    Keys("h", "e", "l", "p", "ret");
                    Sleep(0.5);
                }
                // U5.5: from the command field, past greetserver's launch button to the light theme (Space), then the keyboard
                // layouts de and us (Enter each); then status ticks alone for a while.
                Keys("tab", "tab", "spc", "tab", "ret", "tab", "ret");
                Sleep(5);
                // U5.3: the screen handed to a Vulkan sample, which ends by itself and gives it back; then Ctrl+Alt+Backspace
                // takes it from the desktop, and the console is shown. Tab passes the six scale buttons, then wraps from the
                // last control to the filter.
                Keys([.. Enumerable.Repeat("tab", 8), "t", "r", "i", "a", "n", "g", "l", "e", "spc", "3", "ret"]);
                Sleep(7);
                Image screen = Vnc.Framebuffer(machine);
                (int, int, int) header = Screen.At(screen, 5, 5);
                Console.WriteLine($"system-test: desktop header at (5, 5) after the sample: {header}");
                machine.InputEvents(Key("ctrl", true), Key("alt", true), Key("backspace", true));
                machine.InputEvents(Key("backspace", false), Key("alt", false), Key("ctrl", false));
                Sleep(2);
                List<string> failures = header == (0xE2, 0xE8, 0xF0) ? []
                    : [$"desktop: (5, 5) is {header} after the sample, not the light theme's header (226, 232, 240)"];
                return [.. failures, .. Screen.CheckConsoleVnc(1280, 800)(machine)];
            }
            catch (Exception e) when (Channels.Failed(e))
            {
                return [$"desktop: {e.Message}"];
            }
        }

        /// <summary>Before a step: <paramref name="marker"/> in the console after <paramref name="since"/> (a background app's readiness).</summary>
        public static Hook WaitFor(string marker, string since) => machine =>
        {
            int start = machine.Transcript.LastIndexOf(Encoding.ASCII.GetBytes(since));
            return machine.ReadUntil(Encoding.ASCII.GetBytes(marker), start: Math.Max(start, 0)) != null ? [] : [$"no {Text.Quote(marker)}"];
        };

        /// <summary>After a step: a background app's output from <paramref name="since"/> to <paramref name="until"/> holds each of <paramref name="lines"/>.</summary>
        public static Hook ExpectLines(string since, string until, params string[] lines) => machine =>
        {
            int start = Math.Max(machine.Transcript.LastIndexOf(Encoding.ASCII.GetBytes(since)), 0);
            if (machine.ReadUntil(Encoding.ASCII.GetBytes(until), start: start) == null)
                return [$"no {Text.Quote(until)}"];
            string output = machine.Transcript.Utf8(start);
            return lines.Where(line => !output.Contains(line, StringComparison.Ordinal)).Select(line => $"no {Text.Quote(line)}").ToList();
        };

        /// <summary>Before a step: the tablet to (16384, 8192), the mouse by (5, -3), a click, the wheel down, a, then Shift+a.</summary>
        public static List<string> InjectVirtioInput(Machine machine)
        {
            // Each device reports on a thread of its own, so events of two devices have no order: the next waits for the last.
            void Arrived(string line)
            {
                int start = Math.Max(machine.Transcript.LastIndexOf("started inputecho"u8.ToArray()), 0);
                if (machine.ReadUntil(Encoding.ASCII.GetBytes(line), start: start) == null)
                    throw new InvalidOperationException($"no {Text.Quote(line)}");
            }

            try
            {
                machine.InputEvents(Abs("x", 16384), Abs("y", 8192));
                Arrived("inputecho: PointerMove 640,200");
                machine.InputEvents(Rel("x", 5), Rel("y", -3));
                Arrived("inputecho: PointerMove 645,197");
                machine.InputEvents(Button("left", true));
                machine.InputEvents(Button("left", false));
                machine.InputEvents(Button("wheel-down", true), Button("wheel-down", false));
                foreach (JsonObject single in new[] { Key("a", true), Key("a", false), Key("shift", true), Key("a", true), Key("a", false), Key("shift", false) })
                    machine.InputEvents(single);
            }
            catch (Exception e) when (Channels.Failed(e))
            {
                return [$"QMP input: {e.Message}"];
            }
            return [];
        }

        /// <summary>
        /// Before a step: a key, relative and absolute motion, a button and the wheel, through QMP. The key is Shift: without
        /// a virtio keyboard it reaches the PS/2 one, and a printing key would land in the line the step types over serial.
        /// </summary>
        public static List<string> InjectInputProbe(Machine machine)
        {
            try
            {
                machine.InputEvents(Key("shift", true), Key("shift", false));
                machine.InputEvents(Rel("x", 5), Rel("y", -3));
                machine.InputEvents(Abs("x", 16384), Abs("y", 8192), Button("left", true), Button("left", false),
                                    Button("wheel-down", true), Button("wheel-down", false));
            }
            catch (Exception e) when (Channels.Failed(e))
            {
                return [$"QMP input: {e.Message}"];
            }
            return [];
        }

        /// <summary>Before a step: the screen at width x height, asked for through VNC (as a resized window would) if it is not.</summary>
        public static Hook EnsureMode(int width, int height) => machine =>
        {
            (string output, List<string> failures) = machine.Shell("gpu");
            if (failures.Count > 0 || output == null)
                return failures.Count > 0 ? failures : ["no prompt after `gpu`"];
            if (output.Contains($"display 0 asks for {width}x{height}", StringComparison.Ordinal))
                return [];
            (output, failures) = machine.Shell("gpu wait-mode 20", "gpu: waiting for a mode change"u8.ToArray(), Vnc.Resize(width, height));
            if (failures.Count == 0 && (output == null || !output.Contains($"gpu: mode {width}x{height} after", StringComparison.Ordinal)))
                failures = [$"the screen did not change to {width}x{height}"];
            return failures;
        };

        /// <summary>Before a measuring step, with the guest idle at the prompt: how busy the host's GPU and CPUs are without it.</summary>
        public static List<string> MeasureHostLoad(Machine machine)
        {
            machine.Load = machine.HostLoad.Measure();
            Console.WriteLine($"system-test: host load before the step: GPU {machine.Load["gpu_busy_percent"]?.ToString() ?? "-"}% busy, CPUs {machine.Load["cpu_percent"]}%");
            return [];
        }
    }
}
