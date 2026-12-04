using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;

namespace OsNet.Qemu
{
    /// <summary>Boots an os.net image in QEMU, interactively or as a test run. See <see cref="Usage"/>.</summary>
    public static partial class Program
    {
        private const string Usage = """
            Boots an os.net image in QEMU (Build-Plan.md M10).

                dotnet run --project common/tools/qemu -- [options] [image.iso]

              --image=NAME         an image by name (common/images/NAME.json, or a definition's path; Build-Plan.md M17):
                                   built first with `dotnet build -p:Image=NAME` (--no-build: as last built), then
                                   booted on the machine its definition names, which the options below override
              --uefi              OVMF instead of SeaBIOS ($OVMF overrides where it is found)
              --gpu=2d|venus       virtio-vga, or virtio-gpu-gl with Venus (--hostmem=SIZE, default 1G); standard VGA otherwise;
                                   --size=WxH: the virtio display's preferred mode (QEMU's 1280x800 otherwise)
              --smp=N              CPUs (4)
              --disk=FILE          the data disk; with no image, build/osnet-disk.img
              --gdb                start paused, with the GDB stub on :1234
              --tcg                QEMU's emulator even where KVM is usable
              --headless           (interactive) no window: the screen on VNC localhost:5900, as without a gtk display
              --device             the device-like machine (Hardware-Plan.md §4): UEFI, 16 CPUs, 24 GiB, no serial
                                   port, no i8042, no disk (the image brings its own as a RAM disk), virtio-net for
                                   the device's NIC, 2560x1440; --smp overrides the CPUs
              --test               headless; the run passes when the guest does what --expect says (exit 0), fails on
                                   its isa-debug-exit failure status or the timeout; the guest's disk writes are
                                   dropped unless --keep-disk-writes
              --expect=poweroff|reboot|prompt
                                   (test) poweroff (the default): the guest powers off through ACPI; reboot: it resets
                                   (under -no-reboot QEMU then exits); prompt: the host's shell prompt shows on the
                                   screen and the guest is still up 30 s later (with --device, beside the boot's
                                   and the host's log lines, the DHCP lease and /disk mounted; "input" typed on the
                                   USB keyboard answered, the tablet moved through QMP counting reports; "start web"
                                   typed, after which 4-apps/web/Web answers HTTP through a port forwarded to the
                                   guest's 8080; and the admin service,
                                   4-apps/web/Admin, answering every route through a port forwarded to its 8081)
              --remote=CLIENT --swap=APP1,APP2
                                   (test, --device --expect=prompt) after the admin service's check, the client
                                   (osnet-remote.dll) drives the machine: status, exec, put and get, log --follow,
                                   and the app swap, run APP1 then APP2 (two builds of one app) with no reboot
              --loop=CLIENT [--loops=N] [--target=HOST[:PORT]] [--gpu-image=DIR] [--part=suites|gpu]
                                   the device tier's gate (Remote-Diagnostics-Plan.md A5): `osnet-remote test` N times
                                   (3), each suites run passed and confirmed, then one that fails on purpose and must
                                   be left on trial until the machine's own image is back. Against --target, the device,
                                   with no QEMU; otherwise (--device --test) on the device-like machine booted here,
                                   whose resets reboot the image, once its admin service listens; with
                                   --gpu-image=DIR (build/reload/device-gpu), then the GPU part (GPU-Device-Plan.md
                                   R13b), which skips without an AMD GPU; --part=suites|gpu runs one part only
              --timeout=SECONDS    (test) the guest's NMI dump, then QEMU is killed (60)
              --log=FILE           (test) the serial output, also to FILE; with --device, the screen's text as the
                                   runner last read it
              --symbols=ELF        (test) after a failure, the log's raw frames named from ELF
              --echo=PORT          the network tests' echo, DNS and HTTP server on 127.0.0.1:PORT-PORT+2 while QEMU runs
                                   (the test image's is 5555)
              --symbolize=LOG      boots nothing: names the raw frames (`in 0x…`, `at 0x…`) of LOG from --symbols=ELF

            With no image, build/osnet-run.iso, which `dotnet build` makes (with --device, build/osnet-device.iso, which
            `dotnet build -p:Image=device` makes). An interactive run gives QEMU the terminal for the
            serial console and forwards 127.0.0.1:$OSNET_HTTP_PORT (8080) to the guest's 8080, where `run httpd` listens,
            and 127.0.0.1:$OSNET_ADMIN_PORT (8081) to the admin service's 8081, and 127.0.0.1:$OSNET_MIRROR_PORT (8082)
            to the desktop's web mirror (Desktop-Plan.md DT7: --image=desktop-mirror, then http://127.0.0.1:8082/).
            """;

        /// <summary>isa-debug-exit: QEMU's status is (value &lt;&lt; 1) | 1; the value is OsNet.Kernel.Platform.QemuDebugExit's.</summary>
        private const int GuestFailed = 35, TimedOut = 124;

        /// <summary>QEMU's exit status after SIGSEGV, as .NET reports a death by signal N: 128 + N.</summary>
        private const int KilledBySegfault = 128 + 11;

        /// <summary>How long the host must stay up, prompt on screen, for --expect=prompt.</summary>
        private const double StayUpSeconds = 30;

        /// <summary>The host's shell prompt (3-system's ShellSession), as the screen reads back: trailing spaces cut.</summary>
        private const string Prompt = "os.net>";

        /// <summary>
        /// What the host's terminal must show beside the prompt on a machine without serial, where the screen is the log
        /// (Hardware-Plan.md H1): a nucleus line from before it took the screen, a host line logged after, and the DHCP
        /// lease from QEMU's user network, the line the device's screen shows for its own (H3).
        /// </summary>
        private static readonly string[] ScreenOnlyLog = ["os.net: boot ok", "OsNet.Host.ShellService: Shell ready",
            "OsNet.Host.NetworkService: net0: 10.0.2.15/24 via DHCP, gateway 10.0.2.2"];

        /// <summary>
        /// Typed on the device-like machine's USB keyboard once the prompt shows (Hardware-Plan.md H2), and what its answer
        /// must show: the shell's answer to it (log lines may land between the prompt and the echo), and the hub, keyboard,
        /// mouse and tablet it lists, found by the host's xHCI driver and read in report protocol through their report
        /// descriptors (Tech-Debt S89), with the keyboard's LED report, sent as it attached, taken.
        /// </summary>
        private const string TypedCommand = "input";
        private static readonly string[] TypedAnswer = ["input: ", "hub, ", ", keyboard (report protocol), ", ", 1 LED reports\n",
            ", mouse (report protocol), ", ", tablet (report protocol), ", TabletMovedLine];

        /// <summary>
        /// Before typing, the tablet is moved through QMP (only it takes absolute motion), so its line must count reports:
        /// a report-protocol device that delivers, not only one that enumerated.
        /// </summary>
        private const string TabletMovedLine = "tablet (report protocol), N reports with N above 0";

        [GeneratedRegex(@"tablet \(report protocol\), [1-9][0-9]* reports")]
        private static partial Regex TabletMoved();

        /// <summary>
        /// Typed next on the device-like machine (Hardware-Plan.md H4): an ASP.NET Core app from <c>/disk</c>, which the
        /// image brings as a RAM disk; once the screen shows it listening, the runner asks it for its page through the
        /// port forwarded to the guest's 8080, giving it <see cref="WebSeconds"/> from the prompt.
        /// </summary>
        private const string WebCommand = "start web";
        private static readonly string[] WebLog = ["OsNet.Host.StorageService: /disk is the FAT32 file system on disk0", "web: listening on port 8080"];
        private const string WebPage = "Hello from ASP.NET Core on os.net";
        private const double WebSeconds = 180;

        /// <summary>The admin service (Remote-Diagnostics-Plan.md A1), which the device image's host starts at boot: once it listens, <see cref="AdminCheck"/>.</summary>
        private static readonly string AdminLog = $"admin: listening on port {QemuMachine.GuestAdminPort}";

        [GeneratedRegex(@"admin: listening on port [0-9]+ \([^)]*\)")]
        private static partial Regex AdminListening();

        [GeneratedRegex(@"^\[test\] summary: [0-9]+ passed, 0 failed", RegexOptions.Multiline)]
        private static partial Regex TestsPassed();

        /// <summary>What on the screen of a machine without serial ends its run as failed at once.</summary>
        [GeneratedRegex(@"os\.net: kernel suites FAILED|os\.net: PANIC|\[test\] watchdog:|os\.net: still on after ACPI S5|os\.net: no ACPI S5")]
        private static partial Regex ScreenFailure();

        public static int Main(string[] argv)
        {
            Dictionary<string, string> options = [];
            string image = null;
            foreach (string arg in argv)
            {
                if (!arg.StartsWith("--", StringComparison.Ordinal))
                {
                    image = arg;
                    continue;
                }
                int equals = arg.IndexOf('=', StringComparison.Ordinal);
                options[equals < 0 ? arg[2..] : arg[2..equals]] = equals < 0 ? "" : arg[(equals + 1)..];
            }
            if (options.ContainsKey("help"))
            {
                Console.Write(Usage);
                return 0;
            }
            if (options.TryGetValue("image", out string named))
            {
                if (image != null || named.Length == 0)
                {
                    Console.Error.WriteLine(image != null ? "qemu: --image=NAME or an ISO, not both" : "qemu: --image=NAME");
                    return 2;
                }
                string root = RepositoryRoot();
                if (!options.ContainsKey("no-build") && NamedImage.Build(root, named, Console.Out) != 0)
                    return 2;
                NamedImage definition;
                try
                {
                    definition = NamedImage.Read(root, named);
                }
                catch (FileNotFoundException e)
                {
                    Console.Error.WriteLine($"qemu: {e.Message}");
                    return 2;
                }
                image = definition.Iso;
                ApplyMachine(definition, options);
                if (definition.DataDisk == "attached" && !options.ContainsKey("device"))
                    options.TryAdd("disk", Path.Combine(root, "build/osnet-disk.img"));
                options.Remove("image");
                options.Remove("no-build");
            }
            string[] known = ["test", "uefi", "gdb", "smp", "timeout", "log", "symbols", "disk", "keep-disk-writes", "gpu", "hostmem", "tcg", "echo", "symbolize", "device", "expect", "remote", "swap",
                "loop", "loops", "target", "headless", "size", "gpu-image", "part"];
            string unknown = options.Keys.FirstOrDefault(k => !known.Contains(k));
            string gpuOption = options.GetValueOrDefault("gpu");
            string expect = options.GetValueOrDefault("expect", "poweroff");
            bool device = options.ContainsKey("device");
            string loopClient = options.GetValueOrDefault("loop");
            bool loopsValid = int.TryParse(options.GetValueOrDefault("loops", "3"), CultureInfo.InvariantCulture, out int loops) && loops >= 1;
            string invalid = unknown != null ? $"unknown option --{unknown}"
                : gpuOption is not (null or "2d" or "venus") ? $"--gpu={gpuOption}: 2d or venus"
                : expect is not ("poweroff" or "reboot" or "prompt") ? $"--expect={expect}: poweroff, reboot or prompt"
                : device && (gpuOption != null || options.ContainsKey("disk") || options.ContainsKey("echo")) ? "--device takes no --gpu, --disk or --echo"
                : options.ContainsKey("remote") && options.GetValueOrDefault("swap")?.Split(',').Length != 2 ? "--remote needs --swap=APP1,APP2"
                : options.ContainsKey("target") && loopClient == null ? "--target is for --loop"
                : loopClient != null && !options.ContainsKey("target") && !(device && options.ContainsKey("test")) ? "--loop needs --target=HOST, or --device --test"
                : !loopsValid ? "--loops=N: a count"
                : options.GetValueOrDefault("part") is not (null or "" or "suites" or "gpu") ? "--part=suites|gpu"
                : options.GetValueOrDefault("part") == "gpu" && !options.ContainsKey("gpu-image") ? "--part=gpu needs --gpu-image=DIR"
                : null;
            if (invalid != null)
            {
                Console.Error.WriteLine($"qemu: {invalid}");
                Console.Error.Write(Usage);
                return 2;
            }
            if (options.TryGetValue("symbolize", out string symbolize))
            {
                if (!options.TryGetValue("symbols", out string symbols))
                {
                    Console.Error.WriteLine("qemu: --symbolize needs --symbols=ELF");
                    return 2;
                }
                foreach (string line in Symbolizer.Symbolize(File.ReadAllText(symbolize), symbols))
                    Console.WriteLine(line);
                return 0;
            }
            DeviceLoop Loop(RemoteClient client)
            {
                string part = options.GetValueOrDefault("part");
                DeviceGpuChecks gpuChecks = options.TryGetValue("gpu-image", out string gpuImage) && part != "suites"
                    ? new DeviceGpuChecks(client, gpuImage, Path.Combine(RepositoryRoot(), "build/device-gpu")) : null;
                return new DeviceLoop(client, loops, gpuChecks, suites: part != "gpu");
            }
            if (options.TryGetValue("target", out string target))
                return LoopVerdict(Loop(new RemoteClient(loopClient, target)).Run(Console.Out));

            bool test = options.ContainsKey("test");
            string disk = options.GetValueOrDefault("disk");
            if (image == null)
            {
                string root = RepositoryRoot();
                image = Path.Combine(root, device ? "build/osnet-device.iso" : "build/osnet-run.iso");
                if (!device)
                    disk ??= Path.Combine(root, "build/osnet-disk.img");
            }
            if (!File.Exists(image))
            {
                Console.Error.WriteLine($"qemu: no {image} (dotnet build makes it)");
                return 2;
            }

            Gpu gpu = gpuOption switch { "2d" => Gpu.TwoD, "venus" => Gpu.Venus, _ => Gpu.Standard };
            bool forwards = test && device && (expect == "prompt" || loopClient != null);
            int[] freePorts = forwards ? FreePorts(2) : [];
            var machine = new QemuMachine
            {
                Image = image,
                Device = device,
                Memory = device ? QemuMachine.DeviceMemory : "512M",
                Smp = options.GetValueOrDefault("smp", device ? QemuMachine.DeviceSmp : "4"),
                Uefi = device || options.ContainsKey("uefi"),
                Gpu = gpu,
                HostMem = options.GetValueOrDefault("hostmem", "1G"),
                DisplaySize = options.GetValueOrDefault("size"),
                Disk = disk,
                KeepDiskWrites = !test || options.ContainsKey("keep-disk-writes"),
                HttpPort = !test ? int.Parse(Environment.GetEnvironmentVariable("OSNET_HTTP_PORT") ?? "8080", CultureInfo.InvariantCulture)
                    : forwards ? freePorts[0] : 0,
                AdminPort = !test ? int.Parse(Environment.GetEnvironmentVariable("OSNET_ADMIN_PORT") ?? $"{QemuMachine.GuestAdminPort}", CultureInfo.InvariantCulture)
                    : forwards ? freePorts[1] : 0,
                MirrorPort = !test ? int.Parse(Environment.GetEnvironmentVariable("OSNET_MIRROR_PORT") ?? $"{QemuMachine.GuestMirrorPort}", CultureInfo.InvariantCulture) : 0,
                Tcg = options.ContainsKey("tcg"),
                Reboots = loopClient != null,         // a trial that ends resets into the image, as on the device
            };
            List<string> args;
            try
            {
                args = machine.Arguments();
            }
            catch (InvalidOperationException e)
            {
                Console.Error.WriteLine($"qemu: {e.Message}");
                return 2;
            }
            if (options.ContainsKey("gdb"))
                args.AddRange(["-s", "-S"]);
            string log = options.GetValueOrDefault("log");
            if (device)
                log ??= Path.ChangeExtension(image, ".screen.log");         // no serial port: the screen is the log
            else if (log != null)
                args.AddRange(["-chardev", $"stdio,id=serial0,logfile={log},signal=on", "-serial", "chardev:serial0"]);
            else
                args.AddRange(["-serial", "stdio"]);

            using EchoServer echo = options.TryGetValue("echo", out string port) ? EchoServer.Start(int.Parse(port, CultureInfo.InvariantCulture), Console.Out) : null;
            return loopClient != null ? RunLoop(machine, args, options, log, Loop(new RemoteClient(loopClient, machine.AdminPort)))
                : test ? RunTest(machine, args, options, log, expect) : RunInteractive(gpu, args, options.ContainsKey("headless"));
        }

        /// <summary>
        /// The device tier's gate on the device-like machine: boots it, waits until its admin service listens (failing at
        /// once on a panic or a failed verdict on the screen), runs <paramref name="loop"/> through the forwarded port, and
        /// keeps the screen's last reading in <paramref name="log"/>.
        /// </summary>
        private static int RunLoop(QemuMachine machine, List<string> args, Dictionary<string, string> options, string log, DeviceLoop loop)
        {
            string stem = Path.ChangeExtension(machine.Image, null);
            string monitorPath = stem + ".monitor", screenDump = stem + ".screen.ppm";
            args.AddRange(["-display", "none", "-monitor", $"unix:{monitorPath},server=on,wait=off", "-d", "guest_errors,cpu_reset", "-D", stem + ".qemu.log"]);
            double timeout = double.Parse(options.GetValueOrDefault("timeout", "3600"), CultureInfo.InvariantCulture);
            var screen = new ScreenText(Path.Combine(RepositoryRoot(), "common/third_party/fonts/terminus/ter-v16n.psf"));
            using var monitor = new HumanMonitor(monitorPath);
            string screenText = null, failure = null;
            using (Process qemu = Start(args))
            {
                var clock = Stopwatch.StartNew();
                while (failure == null)
                {
                    if (qemu.WaitForExit(TimeSpan.FromSeconds(2)))
                    {
                        failure = $"QEMU exited ({qemu.ExitCode}) before the admin service listened";
                        break;
                    }
                    screenText = ReadScreen(monitor, screen, screenDump) ?? screenText;
                    if (ScreenFailure().Match(screenText ?? "") is { Success: true } shown)
                        failure = $"the screen shows \"{shown.Value}\"";
                    else if (screenText?.Contains(AdminLog, StringComparison.Ordinal) == true)
                    {
                        Console.WriteLine($"qemu: the device-like machine's admin service listens, {clock.Elapsed.TotalSeconds:F1} s after QEMU started");
                        failure = loop.Run(Console.Out) ?? "";
                    }
                    else if (clock.Elapsed.TotalSeconds >= timeout)
                        failure = $"no \"{AdminLog}\" on the screen within {timeout} s";
                }
                if (!qemu.HasExited)
                {
                    screenText = ReadScreen(monitor, screen, screenDump) ?? screenText;
                    KillAndWait(qemu);
                }
            }
            File.Delete(monitorPath);
            if (screenText != null)
                File.WriteAllText(log, screenText);
            if (failure.Length == 0)
            {
                Console.WriteLine("qemu: PASS (the device loop)");
                return 0;
            }
            Console.WriteLine($"qemu: FAIL (the device loop: {failure})");
            if (screenText != null)
                Console.Write($"qemu: the screen, last read (also {log}):\n{screenText}");
            return 1;
        }

        /// <summary>The verdict of a loop against the device: <paramref name="failure"/> is null when it held.</summary>
        private static int LoopVerdict(string failure)
        {
            Console.WriteLine(failure == null ? "device-loop: PASS" : $"device-loop: FAIL ({failure})");
            return failure == null ? 0 : 1;
        }

        /// <summary>QEMU in this terminal: its serial console on stdio, its window (or VNC), its exit status.</summary>
        private static int RunInteractive(Gpu gpu, List<string> args, bool headless)
        {
            // A QEMU without its GUI modules (e.g. Fedora's qemu-system-x86-core alone, as in a Toolbx) falls back to VNC silently.
            string displays = Capture([QemuMachine.Program, "-display", "help"]);
            if (headless || !displays.Split('\n').Any(line => line.Trim() is "gtk" or "sdl"))
            {
                Console.Error.WriteLine(headless ? "qemu: headless; screen on VNC localhost:5900, serial console here"
                    : "qemu: no gtk/sdl display in this QEMU (install qemu-ui-gtk); screen on VNC localhost:5900, serial console here");
                args.AddRange(["-display", gpu == Gpu.Venus ? "egl-headless" : "none", "-vnc", "127.0.0.1:0"]);
            }
            else if (gpu == Gpu.Venus)
                args.AddRange(["-display", "gtk,gl=on"]);
            // Ctrl+C is QEMU's to handle (its serial chardev's signal=on quits it); this process waits for it.
            using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, context => context.Cancel = true);
            using Process qemu = Start(args);
            qemu.WaitForExit();
            return qemu.ExitCode;
        }

        /// <summary>
        /// A headless run, judged by how it ends: the shutdown QEMU's QMP reports (an ACPI power-off, a reset), the guest's
        /// isa-debug-exit failure status, or on a machine without serial what its screen shows. At the timeout an NMI
        /// makes every CPU print its state and every thread's stack (Tech-Debt T20) before QEMU is killed; a failed run's
        /// raw frames are then named.
        /// </summary>
        private static int RunTest(QemuMachine machine, List<string> args, Dictionary<string, string> options, string log, string expect)
        {
            string stem = Path.ChangeExtension(machine.Image, null);
            string monitorPath = stem + ".monitor", qmpPath = stem + ".qmp", screenDump = stem + ".screen.ppm";
            args.AddRange(["-display", machine.Gpu == Gpu.Venus ? "egl-headless" : "none",
                           "-monitor", $"unix:{monitorPath},server=on,wait=off", "-qmp", $"unix:{qmpPath},server=on,wait=off",
                           "-d", "guest_errors,cpu_reset", "-D", stem + ".qemu.log"]);
            double timeout = double.Parse(options.GetValueOrDefault("timeout", "60"), CultureInfo.InvariantCulture);
            ScreenText screen = machine.Device || expect == "prompt"
                ? new ScreenText(Path.Combine(RepositoryRoot(), "common/third_party/fonts/terminus/ter-v16n.psf")) : null;
            var qmp = new Qmp(qmpPath);
            using var monitor = new HumanMonitor(monitorPath);
            string screenText = null, screenFailure = null, missingLog = null, webError = null, webBody = null, webFailure = null;
            string adminListening = null, adminFailure = null;
            bool stayedUp = false, typed = false, webStarted = false, adminChecked = false;
            string[] required = machine.Device ? [.. ScreenOnlyLog, .. TypedAnswer, .. WebLog, AdminLog] : [];
            var seen = new HashSet<string>();        // across readings: the screen holds only its last 45 rows

            int status;
            using (Process qemu = Start(args))
            {
                try
                {
                    qmp.Connect(TimeSpan.FromSeconds(10));
                }
                catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or System.Text.Json.JsonException)
                {
                    Console.WriteLine($"qemu: QMP: {e.Message}");
                }
                var clock = Stopwatch.StartNew();
                double promptSeenAt = -1;
                while (true)
                {
                    double wait = screen != null ? 2 : Math.Max(timeout - clock.Elapsed.TotalSeconds, 0);
                    if (qemu.WaitForExit(TimeSpan.FromSeconds(wait)))
                    {
                        status = qemu.ExitCode;
                        break;
                    }
                    if (screen != null)
                    {
                        screenText = ReadScreen(monitor, screen, screenDump) ?? screenText;
                        seen.UnionWith(required.Where(line => screenText?.Contains(line, StringComparison.Ordinal) == true));
                        if (screenText != null && TabletMoved().IsMatch(screenText))
                            seen.Add(TabletMovedLine);
                        adminListening ??= AdminListening().Match(screenText ?? "") is { Success: true } listening ? listening.Value : null;
                        Match failure = ScreenFailure().Match(screenText ?? "");
                        if (failure.Success)
                        {
                            screenFailure = failure.Value;
                            Thread.Sleep(3000);                 // the rest of the report
                            screenText = ReadScreen(monitor, screen, screenDump) ?? screenText;
                            KillAndWait(qemu);
                            status = GuestFailed;
                            break;
                        }
                        if (expect == "prompt" && screenText != null && screenText.Contains(Prompt, StringComparison.Ordinal))
                        {
                            if (promptSeenAt < 0)
                                promptSeenAt = clock.Elapsed.TotalSeconds;
                            else if (machine.Device && !typed)
                                typed = MoveTablet(qmp) && Type(monitor, TypedCommand);
                            else if (machine.Device && !webStarted)
                                webStarted = Type(monitor, WebCommand);
                            else if (machine.Device && webBody == null && seen.Contains(WebLog[^1]))
                                webBody = AskWeb(machine.HttpPort, out webError);
                            else if (machine.Device && !adminChecked && webBody != null && seen.Contains(AdminLog))
                            {
                                using var admin = new AdminCheck(machine.AdminPort);
                                adminFailure = admin.Run(command => Type(monitor, command), () => ReadScreen(monitor, screen, screenDump),
                                    () => DumpScreen(monitor, screenDump), screen, Console.Out);
                                if (adminFailure == null && options.TryGetValue("remote", out string client))
                                {
                                    var remote = new RemoteCheck(client, machine.AdminPort, options["swap"].Split(','), stem + ".remote-check.bin", screen);
                                    adminFailure = remote.Run(Console.Out) is { } remoteFailure ? "osnet-remote: " + remoteFailure : null;
                                }
                                adminChecked = true;
                            }
                            double upSeconds = clock.Elapsed.TotalSeconds - promptSeenAt;
                            bool webDone = !machine.Device || adminChecked || upSeconds >= WebSeconds;
                            if (upSeconds >= StayUpSeconds && webDone)
                            {
                                missingLog = required.FirstOrDefault(line => !seen.Contains(line));
                                if (machine.Device && webBody?.Contains(WebPage, StringComparison.Ordinal) != true)
                                    webFailure = webError ?? Text(webBody);
                                if (machine.Device && !adminChecked)
                                    adminFailure ??= "not checked: it never listened, or the web page never came";
                                stayedUp = missingLog == null && webFailure == null && adminFailure == null;
                                KillAndWait(qemu);
                                status = 0;
                                break;
                            }
                        }
                    }
                    if (clock.Elapsed.TotalSeconds >= timeout)
                    {
                        try
                        {
                            monitor.Command("nmi");
                        }
                        catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException)
                        {
                            Console.WriteLine($"qemu: nmi: {e.Message}");
                        }
                        if (!qemu.WaitForExit(TimeSpan.FromSeconds(10)))     // the dump goes out over serial at 115200 baud
                        {
                            if (screen != null)
                                screenText = ReadScreen(monitor, screen, screenDump) ?? screenText;
                            KillAndWait(qemu);
                        }
                        status = TimedOut;
                        break;
                    }
                }
            }
            string reason = qmp.ShutdownReason();
            File.Delete(monitorPath);
            File.Delete(qmpPath);
            if (machine.Device && screenText != null)
                File.WriteAllText(log, screenText);

            string transcript = log != null && File.Exists(log) ? File.ReadAllText(log) : "";
            string expectedReason = expect == "reboot" ? "guest-reset" : "guest-shutdown";
            // Host Mesa's GL driver crashes destroying QEMU's virgl context at exit once the device was reset (Tech-Debt T14):
            // a Venus run that powered off, or whose log shows the kernel's own verdict passed, is judged by that.
            bool passed = stayedUp || status == 0 && reason == expectedReason;
            if (!passed && machine.Gpu == Gpu.Venus && status == KilledBySegfault && (reason == expectedReason || TestsPassed().IsMatch(transcript)))
            {
                Console.WriteLine("qemu: QEMU crashed at exit (SIGSEGV) after the guest finished: the known virgl teardown crash");
                passed = true;
            }
            if (webBody != null)
                Console.WriteLine($"qemu: GET / on the guest's 8080: {Text(webBody)}");
            if (adminListening != null)
                Console.WriteLine($"qemu: the screen showed \"{adminListening}\"");
            Console.WriteLine(passed ? $"qemu: PASS ({(stayedUp ? $"up {StayUpSeconds:F0} s with the prompt on screen" : reason)})"
                : screenFailure != null ? $"qemu: FAIL (the screen shows \"{screenFailure}\")"
                : missingLog != null ? $"qemu: FAIL (the prompt, but no \"{missingLog}\" on the screen)"
                : webFailure != null ? $"qemu: FAIL (GET / on the guest's 8080 did not show \"{WebPage}\": {webFailure})"
                : adminFailure != null ? $"qemu: FAIL (the admin service: {adminFailure})"
                : status switch
                {
                    GuestFailed => "qemu: FAIL (kernel reported failure)",
                    TimedOut => $"qemu: FAIL (timeout after {timeout}s)",
                    _ => $"qemu: FAIL (exit status {status}, QEMU's shutdown reason {reason ?? "unknown"}; expected {expectedReason})",
                });
            if (machine.Device && screenText != null && !passed)
                Console.Write($"qemu: the screen, last read (also {log}):\n{screenText}");
            if (passed)
                return 0;
            if (options.TryGetValue("symbols", out string elf) && Symbolizer.HasFrames(transcript))
            {
                Console.WriteLine("symbolised stack:");
                foreach (string line in Symbolizer.Symbolize(transcript, elf))
                    Console.WriteLine(line);
            }
            return 1;
        }

        /// <summary>The guest's tablet to the screen's middle (QEMU's absolute axes run 0..32767); false if QMP would not.</summary>
        private static bool MoveTablet(Qmp qmp)
        {
            JsonObject Axis(string axis) => new() { ["type"] = "abs", ["data"] = new JsonObject { ["axis"] = axis, ["value"] = 16384 } };
            try
            {
                qmp.Execute("input-send-event", new JsonObject { ["events"] = new JsonArray(Axis("x"), Axis("y")) });
                return true;
            }
            catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or InvalidOperationException)
            {
                Console.WriteLine($"qemu: QMP input-send-event: {e.Message}");
                return false;
            }
        }

        /// <summary>Types <paramref name="text"/> (lower-case letters and spaces) and Enter on the guest's keyboard; false if the monitor would not.</summary>
        private static bool Type(HumanMonitor monitor, string text)
        {
            try
            {
                foreach (char c in text)
                    monitor.Command(c == ' ' ? "sendkey spc" : $"sendkey {c}");
                monitor.Command("sendkey ret");
                return true;
            }
            catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException)
            {
                return false;
            }
        }

        /// <summary>GET / from the guest's 8080 through <paramref name="port"/> on 127.0.0.1: the body, or null and why.</summary>
        private static string AskWeb(int port, out string error)
        {
            using var client = new System.Net.Http.HttpClient(new System.Net.Http.SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(30) };
            try
            {
                error = null;
                return client.GetStringAsync($"http://127.0.0.1:{port}/").GetAwaiter().GetResult();
            }
            catch (Exception e) when (e is System.Net.Http.HttpRequestException or System.Threading.Tasks.TaskCanceledException)
            {
                error = e.Message;
                return null;
            }
        }

        private static string Text(string body) => body == null ? "no answer" : $"\"{body.Trim()}\"";

        /// <summary><paramref name="count"/> different TCP ports on 127.0.0.1 that nothing listens on now.</summary>
        private static int[] FreePorts(int count)
        {
            var listeners = Enumerable.Range(0, count).Select(_ => new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0)).ToArray();
            try
            {
                foreach (var listener in listeners)
                    listener.Start();
                return listeners.Select(listener => ((System.Net.IPEndPoint)listener.LocalEndpoint).Port).ToArray();
            }
            finally
            {
                foreach (var listener in listeners)
                    listener.Dispose();
            }
        }

        /// <summary>The screen's text through a screendump; null if QEMU could not make one (it is exiting).</summary>
        private static string ReadScreen(HumanMonitor monitor, ScreenText screen, string dump)
            => DumpScreen(monitor, dump) is { } image ? screen.Read(image) : null;

        /// <summary>The screen's pixels through a screendump; null if QEMU could not make one (it is exiting).</summary>
        private static PngImage DumpScreen(HumanMonitor monitor, string dump)
        {
            try
            {
                File.Delete(dump);
                monitor.Command($"screendump {dump}");
                return File.Exists(dump) ? PngImage.ReadPpm(dump) : null;
            }
            catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or FormatException)
            {
                return null;
            }
        }

        private static void KillAndWait(Process qemu)
        {
            qemu.Kill();
            qemu.WaitForExit();
        }

        /// <summary>QEMU with this process's standard input, output and error.</summary>
        private static Process Start(List<string> args)
        {
            var start = new ProcessStartInfo(QemuMachine.Program) { UseShellExecute = false };
            foreach (string arg in args)
                start.ArgumentList.Add(arg);
            return Process.Start(start);
        }

        private static string Capture(string[] command)
        {
            var start = new ProcessStartInfo(command[0]) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string arg in command[1..])
                start.ArgumentList.Add(arg);
            using Process process = Process.Start(start);
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return output;
        }

        /// <summary>The checkout this program was built in: the nearest folder above it with OsNet.proj, else the current one.</summary>
        /// <summary>The definition's machine (firmware, gpu, size, smp, device) as options, where the command line gives none.</summary>
        private static void ApplyMachine(NamedImage definition, Dictionary<string, string> options)
        {
            if (definition.MachineSetting("device") == "true")
                options.TryAdd("device", "");
            if (definition.MachineSetting("firmware") == "uefi")
                options.TryAdd("uefi", "");
            string gpu = definition.MachineSetting("gpu");
            if (gpu is "2d" or "venus" && !options.ContainsKey("device"))
                options.TryAdd("gpu", gpu);
            if (definition.MachineSetting("size") is { } size)
                options.TryAdd("size", size);
            if (definition.MachineSetting("smp") is { } smp)
                options.TryAdd("smp", smp);
        }

        private static string RepositoryRoot()
        {
            for (string dir = AppContext.BaseDirectory; dir != null; dir = Path.GetDirectoryName(dir.TrimEnd('/')))
            {
                if (File.Exists(Path.Combine(dir, "OsNet.proj")))
                    return dir;
            }
            return Directory.GetCurrentDirectory();
        }
    }
}
