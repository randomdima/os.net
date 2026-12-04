using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using OsNet.GpuHarness;
using OsNet.Qemu;

namespace OsNet.SystemTest
{
    /// <summary>
    /// Boots the normal os.net image and drives its shells over serial (OS-Plan.md section 7, system tests). See
    /// <see cref="Usage"/> for the options and what each mode checks.
    /// </summary>
    internal static class Program
    {
        private const string Usage = """
            Boots the normal os.net image and drives its shells over serial (OS-Plan.md section 7, system tests).

                system-test <image.iso> [--uefi] [--smp=N] [--timeout=SECONDS] [--log=FILE] [--disk=FILE] [--keep-disk-writes]
                            [--only=COMMAND,...] [--bench [--profile]] [--isolation-bench] [--gpu] [--venus[=HOSTMEM]] [--commands=CMD;CMD...]
                            [--pcap=FILE] [--capture=DIR] [--echo=PORT] [--memory=SIZE] [--reload[=a6|a7|a8|a10] --remote=CLIENT] [--venus --mirror[=views] [--fonts=DIR]]
                            [--venus --desktop[=PART,...] [--fonts=DIR]]

            Boot reaches the system host's shell. Each step sends a command at a prompt and checks the reply; the steps
            crash the host's shell until the host gives up, drive the nucleus's recovery shell, start the host again from
            there, and power off through the host. --only runs just the steps whose command starts with one of the given
            prefixes (for iterating on one step). The run passes only if every check holds and `poweroff` powers the guest off
            through ACPI (QMP's SHUTDOWN reason guest-shutdown).

            --keep-disk-writes lets the guest change the disk image (by default its writes are discarded): a later run then starts
            with what this one left, such as the host's JIT code cache. --pcap records the guest's network traffic. --echo runs the network tests' echo server (common/tools/qemu) on 127.0.0.1:PORT-PORT+2 while QEMU runs. --bench measures instead (`dotnet build -t:NetBench`, with --echo=5555): boot time to the host's shell, `net bench`
            against the echo server, and HTTP latency and throughput of 4-apps/web/Web through the port forward; with --profile, the nucleus's
            sampling profiler covers 4-apps/web/Web's warmed-up load instead (`dotnet build -t:NetBench -p:Profile=1`; common/tools/profile-report/profile-report.cs reads the log). --isolation-bench
            measures isolated apps (OS-Plan.md P9): start times of the same app trusted and isolated, and the per-call cost of a
            copying proxy against a forwarding one; the nucleus log has each universe's memory as it is unloaded. --gpu boots with
            virtio-vga instead of the standard VGA and checks the virtio-gpu driver (GPU-Plan.md V1): the console and a test image
            on its scanout through QEMU's screendump, the cursor, a mode change requested through QEMU's VNC server as a resized
            client window would, and present timings (`dotnet build -t:GpuTest`). --venus boots with virtio-gpu-gl (blob resources, Venus,
            a host-visible region of HOSTMEM, default 1G; egl-headless) and checks the 3D plumbing (GPU-Plan.md V2): capsets, a
            Venus round trip, a blob written and read back through its mapping, submission timings, the Vulkan samples against the
            CPU, the demos with their first frames checked, the Vulkan timings (GPU-Plan.md V3), a swapchain's frames on the screen
            (V4), and that a restarted host finds no context or blob left (`dotnet build -t:VenusTest`; needs KVM and a host GPU). It also
            runs the GPU harness (V5, 4-apps/graphics/tests/harness): each scene at the harness's screen size, compared with its reference
            image as the app read it back off screen and from its swapchain (the apps write them to the data disk, so the run keeps
            the disk's writes) and as the scanout shows it; and the run's measurements, written to build/gpu-harness/measured.json
            with the host's load before each, judged against 4-apps/graphics/tests/harness/gpu-baseline.json. It exits 77 (skipped) when the device offers
            no Venus capset. --reload runs the reload tier instead of the steps (Remote-Diagnostics-Plan.md A4; Reload.cs) on an image
            whose data disk holds reload images, with resets rebooting the ISO (`dotnet build -t:ReloadTest`); part of it is driven
            by osnet-remote (CLIENT, its .dll) through a forward to the admin service, with the images the build left in the
            ISO's folder under reload/; --reload=a6 runs only its resets and the previous boot's log after each, --reload=a7 only its recovery layers (Remote-Diagnostics-Plan.md A7), --reload=a8 only osnet-remote ensure from the ISO's boot (A8), --reload=a10 only the NMI check's reset of every CPU stopped (A10)
            (Remote-Diagnostics-Plan.md A6), with --uefi under OVMF. --venus --mirror runs the mirror tier instead (Desktop-Plan.md
            DT7; Mirror.cs, `dotnet build -t:MirrorTest`) on the desktop-mirror image: headless Chromium on this machine drives the
            desktop through a port forwarded to the guest's 8082, the guest's VNC frame and the viewer compared after each step;
            --fonts=DIR gives Chromium the guest's fonts (build/data-disk/apps/fonts); =views also opens Calculator from the viewer
            and computes in its view (once views run in the guest, Desktop-Plan.md DT3). --venus --desktop runs the desktop tier
            instead (Desktop-Plan.md DT5, DT6, DT8; Desktop.cs, `dotnet build -t:DesktopTest`) on the desktop-mirror image, driven
            through a viewer in headless Chromium, the guest's keyboard and the shell, read through VNC, the machine rebooting
            its ISO on a reboot with the disk's writes kept; PART names parts to run (apps). --memory sets the
            guest's RAM (QEMU's size syntax, default 512M).

            """;

        /// <summary>QEMU's exit status after SIGSEGV, as .NET reports a death by signal N: 128 + N.</summary>
        private const int KilledBySegfault = 128 + 11;

        /// <summary>The prefixes of output lines that carry measurements, echoed for the log reader.</summary>
        private static readonly string[] MeasuredPrefixes =
        [
            "diskbench: ", "netbench: ", "gc: ", "greetclient: ", "gpu: bench: ", "vkcompute bench: ", "vkcompute memory: ", "mandelbrot: frame ",
            "text3d: frame ", "triangle: frame ", "cubes: frame ", "textures: frame ", "vulkan: swapchain ",
        ];

        private static Machine machine;

        private static int Main(string[] argv)
        {
            try
            {
                return Run(argv);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"system-test: {e}");
                return 1;
            }
            finally
            {
                machine?.Kill();
            }
        }

        /// <summary>QEMU's size suffixes (M, G, T) as MiB; null stays null.</summary>
        private static long? Mebibytes(string size)
        {
            if (size == null)
                return null;
            char unit = char.ToUpperInvariant(size[^1]);
            long scale = unit switch { 'M' => 1, 'G' => 1024, 'T' => 1024 * 1024, _ => 0 };
            return scale != 0 ? long.Parse(size[..^1], CultureInfo.InvariantCulture) * scale : long.Parse(size, CultureInfo.InvariantCulture) >> 20;
        }

        /// <summary>A port on 127.0.0.1 that nothing listens on now, for a forward into the guest.</summary>
        private static int FreePort()
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            return ((IPEndPoint)probe.LocalEndPoint).Port;
        }

        private static int Run(string[] argv)
        {
            List<string> args = argv.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToList();
            var options = new Dictionary<string, string>();
            foreach (string a in argv.Where(a => a.StartsWith("--", StringComparison.Ordinal)))
            {
                int equals = a.IndexOf('=', StringComparison.Ordinal);
                options[equals < 0 ? a[2..] : a[2..equals]] = equals < 0 ? "1" : a[(equals + 1)..];
            }
            if (args.Count != 1)
            {
                Console.WriteLine(Usage);
                return 2;
            }
            double timeout = double.Parse(options.GetValueOrDefault("timeout", "120"), NumberStyles.Float, CultureInfo.InvariantCulture);
            string smp = options.GetValueOrDefault("smp", "4");
            string hostmem = options.TryGetValue("venus", out string venus) ? venus : null;
            hostmem = hostmem == "1" ? "1G" : hostmem;
            bool gpu = options.ContainsKey("gpu");

            string work = Directory.CreateTempSubdirectory("osnet-system-test-").FullName;
            string monitorPath = Path.Combine(work, "monitor.sock");
            string vncPath = Path.Combine(work, "vnc.sock");
            int hostPort = FreePort();
            int adminPort = options.ContainsKey("reload") ? FreePort() : 0;
            int mirrorPort = options.ContainsKey("mirror") || options.ContainsKey("desktop") ? FreePort() : 0;
            options.TryGetValue("disk", out string disk);
            var qemuMachine = new QemuMachine
            {
                Image = args[0],
                Smp = smp,
                Memory = options.GetValueOrDefault("memory", "512M"),
                Reboots = options.ContainsKey("reload") || options.ContainsKey("desktop"),
                Uefi = options.ContainsKey("uefi"),
                Gpu = hostmem != null ? Gpu.Venus : gpu ? Gpu.TwoD : Gpu.Standard,
                HostMem = hostmem ?? "1G",
                Disk = disk,
                KeepDiskWrites = options.ContainsKey("keep-disk-writes"),
                HttpPort = hostPort,
                AdminPort = adminPort,
                MirrorPort = mirrorPort,
                // Without a GPU the suite tests the PS/2 keyboard: QEMU gives keys to the last keyboard the guest enabled,
                // which a virtio keyboard would be (Input-Plan.md I3). The GPU suites test the virtio keyboard.
                VirtioKeyboard = gpu || hostmem != null,
            };
            List<string> command;
            try
            {
                command = [QemuMachine.Program, .. qemuMachine.Arguments()];
            }
            catch (InvalidOperationException e)
            {
                Console.WriteLine($"system-test: {e.Message}");
                return 2;
            }
            string qmpPath = Path.Combine(work, "qmp.sock");
            command.AddRange(["-display", hostmem != null ? "egl-headless" : "none", "-serial", "stdio",
                              "-monitor", $"unix:{monitorPath},server=on,wait=off", "-qmp", $"unix:{qmpPath},server=on,wait=off"]);
            if (gpu || hostmem != null)
                command.AddRange(["-vnc", $"unix:{vncPath}"]);
            if (hostmem != null)
                command.AddRange(["-d", "guest_errors"]);
            if (options.TryGetValue("pcap", out string pcap))
                command.AddRange(["-object", $"filter-dump,id=dump0,netdev=net0,file={pcap}"]);
            using EchoServer echo = options.TryGetValue("echo", out string echoPort)
                ? EchoServer.Start(int.Parse(echoPort, CultureInfo.InvariantCulture), Console.Out) : null;

            double started = Clock.Seconds;
            // QEMU's own messages (and the host's Mesa, through its render server) go to a file of their own: in the serial
            // stream a host line can split a guest marker (Tech-Debt T22).
            string stderrPath = options.TryGetValue("log", out string logPath) ? logPath + ".qemu-stderr" : Path.Combine(work, "qemu-stderr.log");
            string captures = options.GetValueOrDefault("capture", Paths.OutputDir);
            machine = new Machine(command, stderrPath, monitorPath, qmpPath)
            {
                HostPort = hostPort, Work = work, VncPath = vncPath, Disk = disk, Captures = captures, Deadline = started + timeout,
            };
            if (logPath != null)
                machine.LogTo(logPath);
            try
            {
                machine.ConnectQmp();
            }
            catch (Exception e) when (Channels.Failed(e))
            {
                Console.WriteLine($"system-test: QMP: {e.Message}");
            }

            Step[] bench = options.ContainsKey("builtin-client") ? Steps.Bench : Steps.HttpLoadBench;
            IEnumerable<Step> steps = options.ContainsKey("bench") ? (options.ContainsKey("profile") ? Steps.ProfileBench : bench)
                : options.ContainsKey("isolation-bench") ? Steps.IsolationBench
                : gpu ? Steps.Gpu : hostmem != null ? Steps.Venus : Steps.System;
            if (options.TryGetValue("commands", out string commands))       // ad hoc commands, ';'-separated, each only waiting for the prompt
                steps = commands.Split(';').Select(c => new Step(c, []));
            if (options.TryGetValue("only", out string only))
            {
                string[] prefixes = only.Split(',');
                steps = steps.Where(s => prefixes.Any(p => s.Command.StartsWith(p, StringComparison.Ordinal)));
            }
            List<Step> plan = steps.ToList();
            if (hostmem != null)
            {
                Directory.CreateDirectory(captures);
                foreach (string pattern in new[] { "*.ppm", "*.pnm", "*.png" })
                {
                    foreach (string stale in Host.Entries(captures, pattern))
                        File.Delete(stale);
                }
            }

            var failures = new List<string>();
            var results = new List<(string Command, string Output, JsonObject Load)>();      // of each step that finished
            string skipped = null;
            if (machine.ReadUntil(Machine.Prompt) == null)
                failures.Add("no host shell prompt after boot");
            else
            {
                Console.WriteLine($"system-test: host shell prompt {Clock.Seconds - started:F1} s after QEMU started");
                if (hostmem != null)
                {
                    (string capsets, _) = machine.Shell("gpu caps");
                    if (capsets != null && !capsets.Contains("venus", StringComparison.Ordinal))
                    {
                        skipped = "the virtio-gpu device offers no Venus capset (virglrenderer without Venus, or no render server)";
                        plan = [];
                    }
                }
                if (options.ContainsKey("reload"))
                {
                    RemoteClient remote = options.TryGetValue("remote", out string client) ? new RemoteClient(client, adminPort) : null;
                    string images = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[0])), "reload");
                    Reload.Run(machine, Clock.Seconds - started, remote, images, failures, only: options["reload"] is "a6" or "a7" or "a8" or "a10" ? options["reload"] : null);
                }
                else if (options.ContainsKey("mirror"))
                {
                    if (skipped == null)
                        Mirror.Run(machine, mirrorPort, options.GetValueOrDefault("fonts", Path.Combine(Paths.Root, "build", "data-disk", "apps", "fonts")), captures,
                                   views: options["mirror"] == "views", failures);
                }
                else if (options.ContainsKey("desktop"))
                {
                    if (skipped == null)
                        Desktop.Run(machine, mirrorPort, options.GetValueOrDefault("fonts", Path.Combine(Paths.Root, "build", "data-disk", "apps", "fonts")), captures,
                                    options["desktop"] == "1" ? null : options["desktop"], failures);
                }
                else
                    RunSteps(plan, options, smp, Mebibytes(hostmem), failures, results);
            }

            if (failures.Count == 0)
                machine.Send("poweroff");
            else
            {
                // An NMI makes every CPU print its state and every thread's stack from its NMI handler, which works when no
                // thread can run (Tech-Debt T20); the kernel then dumps the threads again with JIT-compiled frames named, if threads run.
                if (!machine.Exited)
                {
                    machine.Deadline = Clock.Seconds + 20;         // first let the app report what failed
                    machine.ReadUntil("\0never"u8.ToArray());
                    try
                    {
                        machine.MonitorCommand("nmi");
                    }
                    catch (Exception e) when (e is IOException or SocketException)
                    {
                        Console.WriteLine($"system-test: nmi: {e.Message}");
                    }
                    if (gpu || hostmem != null)
                        machine.ReportVirtioGpuQueues();
                    machine.Deadline = Clock.Seconds + 15;
                    machine.ReadUntil("\0never"u8.ToArray());
                }
                machine.Kill();                         // no clean shutdown to wait for after a failed step
            }
            int? status = machine.Wait(Math.Max(machine.Deadline - Clock.Seconds, 1));
            if (status == null)
            {
                machine.Kill();
                failures.Add("QEMU did not exit");
            }
            byte[] rest = machine.ReadRest();
            machine.Transcript.Append(rest);
            string reason = machine.ShutdownReason();
            if (failures.Count == 0 && status == KilledBySegfault && hostmem != null && reason == "guest-shutdown")
            {
                // Host Mesa's GL driver crashes destroying QEMU's virgl context at exit once the device was reset (the restart
                // step); the guest had powered off. GPU-Plan.md V2.
                Console.WriteLine("system-test: QEMU crashed at exit (SIGSEGV) after the guest powered off: the known virgl teardown crash, not a failure");
            }
            else if (failures.Count == 0 && (status != 0 || reason != "guest-shutdown"))
                failures.Add($"QEMU exit status {status}, shutdown reason {reason ?? "unknown"}; expected 0 after an ACPI power-off (guest-shutdown)");

            machine.Finish(rest);
            if (skipped != null)
            {
                Console.WriteLine($"venus-test: SKIPPED: {skipped}");
                return failures.Count == 0 ? OsNet.GpuHarness.Program.Skip : 1;
            }
            if (hostmem != null && results.Count > 0)
                failures.AddRange(JudgeMeasurements(results, captures));
            foreach (string failure in failures)
                Console.WriteLine($"system-test: FAIL: {failure}");
            if (failures.Count > 0 && new FileInfo(stderrPath).Length > 0)
            {
                IEnumerable<string> tail = File.ReadAllLines(stderrPath).TakeLast(5);
                Console.WriteLine($"system-test: QEMU's stderr ({stderrPath}), last lines:" + string.Concat(tail.Select(line => "\n  " + line)));
            }
            Console.WriteLine($"system-test: {(failures.Count == 0 ? "PASS" : "FAIL")}");
            return failures.Count == 0 ? 0 : 1;
        }

        /// <summary>The steps in order, until one fails in a way that may leave the guest away from its prompt.</summary>
        private static void RunSteps(List<Step> plan, Dictionary<string, string> options, string smp, long? hostmem,
                                     List<string> failures, List<(string, string, JsonObject)> results)
        {
            bool echoExits = options.ContainsKey("isolation-bench") || options.ContainsKey("commands");
            foreach (Step step in plan)
            {
                string command = step.Command;
                byte[] prompt = step.Awaits;
                List<string> expected = step.Expected.Select(e => e.Replace("{smp}", smp, StringComparison.Ordinal)
                    .Replace("{hostmem}", hostmem?.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)).ToList();
                if (step.Before != null)
                {
                    List<string> beforeFailures = step.Before(machine).Select(f => $"'{command}': before it: {f}").ToList();
                    failures.AddRange(beforeFailures);
                    if (beforeFailures.Count > 0)
                        break;
                }
                machine.Send(command);
                string output = "";
                int? afterMarker = null;
                if (step.Action != null)
                {
                    int started = machine.Transcript.Length;
                    if (machine.ReadUntil(step.Marker, giveUpAt: prompt) == null)
                    {
                        failures.Add($"'{command}': no {Text.Quote(step.Marker)}");
                        break;
                    }
                    // The prompt may have arrived in the same read as the marker: look for it from the marker on.
                    afterMarker = machine.Transcript.IndexOf(step.Marker, started) + step.Marker.Length;
                    List<string> actionFailures = step.Action(machine).Select(f => $"'{command}': {f}").ToList();
                    failures.AddRange(actionFailures);
                    if (actionFailures.Count > 0)
                        break;                   // the app may never return to the prompt: dump threads now
                    output = machine.Transcript.Ascii(started, afterMarker.Value);
                }
                string after = machine.ReadUntil(prompt, start: afterMarker);
                if (after == null)
                {
                    failures.Add($"'{command}': no prompt after the command");
                    break;
                }
                output += after;
                // "!text" must not appear.
                List<string> missing = expected.Where(e => e.StartsWith('!') ? output.Contains(e[1..], StringComparison.Ordinal)
                                                                             : !output.Contains(e, StringComparison.Ordinal)).ToList();
                foreach (string line in output.Split('\n'))
                {
                    if (MeasuredPrefixes.Any(p => line.Trim().StartsWith(p, StringComparison.Ordinal))
                        || (echoExits && line.Contains(" exited with ", StringComparison.Ordinal)))
                        Console.WriteLine($"system-test: {line.Trim()}");
                }
                Console.WriteLine($"system-test: '{command}' {(missing.Count == 0 ? "ok" : "FAILED")}");
                if (missing.Count > 0)
                    failures.Add($"'{command}': missing {string.Join(", ", missing.Select(Text.Quote))}");
                results.Add((command, output, machine.Load));
                machine.Load = null;
                if (step.After != null)
                    failures.AddRange(step.After(machine).Select(f => $"'{command}': {f}"));
            }
        }

        /// <summary>
        /// The run's measurements (the GPU harness's metrics), each with the host's load before its step, written to
        /// measured.json in <paramref name="captures"/> and judged against the baseline. Returns the regressions.
        /// </summary>
        private static List<string> JudgeMeasurements(List<(string Command, string Output, JsonObject Load)> results, string captures)
        {
            var metrics = new JsonObject();
            foreach (Metric metric in Baselines.Metrics)
            {
                foreach ((string command, string output, JsonObject load) in results)
                {
                    double? value = command.StartsWith(metric.Step, StringComparison.Ordinal) ? Baselines.Measure(metric, output) : null;
                    if (value != null)
                    {
                        metrics[metric.Name] = new JsonObject
                        {
                            ["value"] = value.Value, ["unit"] = metric.Unit, ["host_load"] = load?.DeepClone(), ["quiet"] = Host.Quiet(load, metric.Quiet),
                        };
                        break;
                    }
                }
            }
            if (metrics.Count == 0)
                return [];
            var measured = new JsonObject
            {
                ["recorded"] = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture),
                ["environment"] = Host.EnvironmentInfo(),
                ["metrics"] = metrics,
            };
            JsonFiles.Write(Path.Combine(captures, "measured.json"), measured);
            if (!File.Exists(Paths.BaselineFile))
            {
                Console.WriteLine("system-test: no baseline yet (4-apps/graphics/tests/harness/gpu-baseline.json): `dotnet build -t:GpuBaseline` records this run's");
                return [];
            }
            JsonNode baseline = JsonFiles.Read(Paths.BaselineFile);
            (List<string> regressions, List<string> notes) = Baselines.JudgeRun(measured, baseline);
            foreach (string note in notes)
                Console.WriteLine($"system-test: baseline: {note}");
            foreach (string regression in regressions)
                Console.WriteLine($"system-test: baseline: {regression}");
            return regressions.Select(f => $"baseline: {f}").ToList();
        }
    }
}
