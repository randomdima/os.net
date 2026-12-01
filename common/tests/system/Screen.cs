using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using OsNet.GpuHarness;

namespace OsNet.SystemTest
{
    /// <summary>Checks of what the guest shows: through QEMU's screendump, or its VNC server on a GL scanout.</summary>
    internal static class Screen
    {
        private static readonly (int, int, int) ConsoleForeground = (0xD0, 0xD0, 0xD0);       // OsNet.Drivers.Display.TextScreen's colours
        private static readonly (int, int, int) ConsoleBackground = (0x10, 0x14, 0x18);
        private static readonly (int, int, int)[] ColourBars =
            [(255, 255, 255), (255, 255, 0), (0, 255, 255), (0, 255, 0), (255, 0, 255), (255, 0, 0), (0, 0, 255), (0, 0, 0)];

        // 4-apps/graphics/raster/Triangle's background, and the colour at the screen's centre: the triangle turns about it, so
        // its corners' weights there, and the colour, stay (red 3/7, green and blue 2/7 each).
        private static readonly (int, int, int) TriangleBackground = (0x0D, 0x0D, 0x1A);
        private static readonly (int, int, int) TriangleCentre = (109, 73, 73);

        /// <summary>What Python's hooks caught: OSError, RuntimeError (a QMP error) and ValueError.</summary>
        public static bool Caught(Exception e) => Py.IsOSError(e) || e is InvalidOperationException || Py.IsValueError(e);

        public static (int, int, int) At(Image image, int x, int y)
        {
            int at = (y * image.Width + x) * 3;
            return (image.Pixels[at], image.Pixels[at + 1], image.Pixels[at + 2]);
        }

        public static int MaxDifference((int, int, int) a, (int, int, int) b) =>
            Math.Max(Math.Abs(a.Item1 - b.Item1), Math.Max(Math.Abs(a.Item2 - b.Item2), Math.Abs(a.Item3 - b.Item3)));

        /// <summary>The guest's screen through QEMU's monitor.</summary>
        public static Image Screendump(Machine machine)
        {
            string path = Path.Combine(machine.Work, "screen.ppm");
            if (File.Exists(path))
                File.Delete(path);
            string reply = machine.MonitorCommand($"screendump {path}");
            if (!File.Exists(path))
                throw new IOException($"no screen dump: {Py.Repr(Py.SplitLines(Py.Strip(reply)).TakeLast(2))}");
            try
            {
                return Images.ReadPpm(path);
            }
            catch (FormatException e)
            {
                throw new IOException($"screendump: {e.Message}", e);
            }
        }

        /// <summary>Every 7th pixel's count of the console's background and text colours.</summary>
        private static (int Sampled, int Background, int Foreground) SampleConsole(byte[] pixels)
        {
            const int stride = 3 * 7;
            int foreground = 0, background = 0;
            for (int i = 0; i + 3 <= pixels.Length; i += stride)
            {
                (int, int, int) pixel = (pixels[i], pixels[i + 1], pixels[i + 2]);
                if (pixel == ConsoleForeground)
                    foreground++;
                if (pixel == ConsoleBackground)
                    background++;
            }
            return (pixels.Length / stride, background, foreground);
        }

        private static List<string> JudgeConsole(Image screen, int width, int height, string through)
        {
            (int sampled, int background, int foreground) = SampleConsole(screen.Pixels);
            Console.WriteLine($"system-test: screen {screen.Width}x{screen.Height}{through}: {background * 100 / sampled}% background, "
                              + $"{Py.Float(foreground * 1000 / sampled / 10.0)}% text");
            var failures = new List<string>();
            if (screen.Width != width || screen.Height != height)
                failures.Add($"screen is {screen.Width}x{screen.Height}, expected {width}x{height}");
            if (background < sampled / 2 || foreground == 0)
                failures.Add("the screen does not look like the console");
            return failures;
        }

        /// <summary>The screen has the console's size and colours: mostly background, with text in the foreground colour.</summary>
        public static Hook CheckConsole(int width, int height) => machine =>
        {
            Image screen;
            try
            {
                screen = Screendump(machine);
            }
            catch (Exception e) when (Py.IsOSError(e))
            {
                return [$"screendump: {Py.Describe(e)}"];
            }
            return JudgeConsole(screen, width, height, "");
        };

        /// <summary>As CheckConsole, through VNC: the console is shown again on a GL scanout.</summary>
        public static Hook CheckConsoleVnc(int width, int height) => machine =>
        {
            Image screen;
            try
            {
                screen = Vnc.Framebuffer(machine);
            }
            catch (Exception e) when (Py.IsOSError(e))
            {
                return [$"VNC: {Py.Describe(e)}"];
            }
            return JudgeConsole(screen, width, height, " through VNC");
        };

        /// <summary>The colour bars `gpu pattern` shows, sampled in the middle of each bar.</summary>
        public static List<string> CheckPattern(Machine machine)
        {
            Image screen;
            try
            {
                screen = Screendump(machine);
            }
            catch (Exception e) when (Py.IsOSError(e))
            {
                return [$"screendump: {Py.Describe(e)}"];
            }
            var failures = new List<string>();
            for (int i = 0; i < ColourBars.Length; i++)
            {
                int x = (2 * i + 1) * screen.Width / (2 * ColourBars.Length);
                (int, int, int) found = At(screen, x, screen.Height / 2);
                if (found != ColourBars[i])
                    failures.Add($"bar {i} at x={x}: {found}, expected {ColourBars[i]}");
            }
            Console.WriteLine($"system-test: colour bars on the {screen.Width}x{screen.Height} screen: {(failures.Count == 0 ? "ok" : "wrong")}");
            return failures;
        }

        /// <summary>The arrow the host shows at the pointer, as QEMU's VNC server got it: 64x64, its hot spot at the tip.</summary>
        public static List<string> CheckCursorVnc(Machine machine)
        {
            var cursor = new VncCursor();
            try
            {
                Vnc.Framebuffer(machine, cursor);
            }
            catch (Exception e) when (Py.IsOSError(e))
            {
                return [$"VNC: {Py.Describe(e)}"];
            }
            if (!cursor.Received)
                return ["VNC: no cursor image"];
            var found = (cursor.HotX, cursor.HotY, cursor.Width, cursor.Height, cursor.Pixel(0, 0), cursor.Pixel(1, 2), cursor.Pixel(40, 40));
            var expected = (0, 0, 64, 64, 0xFF000000u, 0xFFFFFFFFu, 0u);
            Console.WriteLine($"system-test: cursor on VNC: hot spot {found.HotX},{found.HotY}, {found.Width}x{found.Height}: {(found == expected ? "ok" : "wrong")}");
            return found == expected ? [] : [$"VNC cursor (hot x, hot y, width, height, tip, inside, outside) {found}, expected {expected}"];
        }

        /// <summary>The turning triangle as the display shows it (a swapchain image scanned out in place): background in the corners, its mix in the centre.</summary>
        public static List<string> CheckTriangleOnScreen(Machine machine)
        {
            Thread.Sleep(1000);                                         // past the first frames
            Image screen;
            try
            {
                screen = Vnc.Framebuffer(machine);
            }
            catch (Exception e) when (Py.IsOSError(e))
            {
                return [$"VNC: {Py.Describe(e)}"];
            }
            int w = screen.Width, h = screen.Height;
            var failures = new List<string>();
            foreach ((int x, int y) corner in new[] { (0, 0), (w - 1, 0), (0, h - 1), (w - 1, h - 1) })
            {
                (int, int, int) found = At(screen, corner.x, corner.y);
                if (MaxDifference(found, TriangleBackground) > 2)
                    failures.Add($"corner {corner} is {found}, not the background {TriangleBackground}");
            }
            (int, int, int) centre = At(screen, w / 2, h / 2);
            if (MaxDifference(centre, TriangleCentre) > 12)
                failures.Add($"the centre is {centre}, not the triangle's mix {TriangleCentre}");
            Console.WriteLine($"system-test: the screen through VNC, {w}x{h}: centre {centre}, corner {At(screen, 0, 0)}: {(failures.Count == 0 ? "the triangle" : "wrong")}");
            return failures;
        }

        /// <summary>The checks of a pixel series against what was expected, each within 2 of every channel.</summary>
        public static List<string> JudgePixels(IReadOnlyList<(string What, (int, int) At, (int, int, int) Expected)> checks, IReadOnlyList<(int, int, int)> found)
        {
            var failures = new List<string>();
            for (int i = 0; i < Math.Min(checks.Count, found.Count); i++)
            {
                (string what, (int, int) at, (int, int, int) expected) = checks[i];
                Console.WriteLine($"system-test: {what} at {at}: {found[i]}, expected {expected}");
                if (MaxDifference(found[i], expected) > 2)
                    failures.Add($"{what}: pixel {at} is {found[i]}, not {expected}");
            }
            return failures;
        }

        /// <summary>One pixel of the screen through VNC.</summary>
        public static (int, int, int) VncPixel(Machine machine, int x, int y) => At(Vnc.Framebuffer(machine), x, y);

        /// <summary>While a scene is on the screen: the scanout as QEMU's display shows it, kept for comparing after the step.</summary>
        public static Hook CaptureScanout(string scene) => machine =>
        {
            Thread.Sleep(1000);                                         // past the first frames; every frame is the same still
            Image screen;
            try
            {
                screen = Vnc.Framebuffer(machine);
            }
            catch (Exception e) when (Py.IsOSError(e))
            {
                return [$"VNC: {Py.Describe(e)}"];
            }
            using FileStream file = File.Create(Path.Combine(machine.Captures, $"{scene}.scanout.ppm"));
            file.Write(Encoding.ASCII.GetBytes($"P6\n{screen.Width} {screen.Height}\n255\n"));
            file.Write(screen.Pixels);
            return [];
        };

        /// <summary>
        /// After a scene's step: its captures compared with its reference. "scanout" was captured through VNC; the others
        /// are frames the app read back and wrote to the data disk (/disk/harness), copied out of the disk image with mtools.
        /// </summary>
        public static Hook CompareScene(string scene, params string[] kinds) => machine =>
        {
            var failures = new List<string>();
            foreach (string kind in kinds)
            {
                string capture = $"{scene}.{kind}";
                string path = Path.Combine(machine.Captures, capture + ".ppm");
                if (kind != "scanout")
                {
                    if (File.Exists(path))
                        File.Delete(path);
                    ProcessResult copy = Subprocess.Run(["mcopy", "-n", "-o", "-i", machine.Disk, $"::/harness/{capture}.ppm", path]);
                    if (copy.ExitCode != 0)
                    {
                        failures.Add($"{capture}: not copied from the disk: {Py.Strip(copy.Stderr)}");
                        continue;
                    }
                }
                failures.AddRange(ImageComparison.CheckCapture(capture, scene, path, machine.Captures));
            }
            return failures;
        };
    }
}
