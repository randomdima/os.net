using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace OsNet.Qemu
{
    /// <summary>Boots an os.net image in QEMU, interactively or as a test run. See <see cref="Usage"/>.</summary>
    public static partial class Program
    {
        private const string Usage = """
            Boots an os.net image in QEMU (Build-Plan.md M10).

                dotnet run --project common/tools/qemu -- [options] [image.iso]

              --uefi               OVMF instead of SeaBIOS ($OVMF overrides where it is found)
              --gpu=2d|venus       virtio-vga, or virtio-gpu-gl with Venus (--hostmem=SIZE, default 1G); standard VGA otherwise
              --smp=N              CPUs (4)
              --disk=FILE          the data disk; with no image, build/osnet-disk.img
              --gdb                start paused, with the GDB stub on :1234
              --tcg                QEMU's emulator even where KVM is usable
              --test               headless; the run's verdict is the guest's isa-debug-exit status (exit 0 on success);
                                   the guest's disk writes are dropped unless --keep-disk-writes
              --timeout=SECONDS    (test) the guest's NMI dump, then QEMU is killed (60)
              --log=FILE           (test) the serial output, also to FILE
              --symbols=ELF        (test) after a failure, the log's raw frames named from ELF
              --echo=PORT          the network tests' echo, DNS and HTTP server on 127.0.0.1:PORT-PORT+2 while QEMU runs
                                   (the test image's is 5555)
              --symbolize=LOG      boots nothing: names the raw frames (`in 0x…`, `at 0x…`) of LOG from --symbols=ELF

            With no image, build/osnet.iso, which `dotnet build` makes. An interactive run gives QEMU the terminal for the
            serial console and forwards 127.0.0.1:$OSNET_HTTP_PORT (8080) to the guest's 8080, where `run httpd` listens.
            """;

        /// <summary>isa-debug-exit: QEMU's status is (value &lt;&lt; 1) | 1; values are OsNet.Kernel.Platform.QemuDebugExit.</summary>
        private const int GuestPassed = 33, GuestFailed = 35, TimedOut = 124;

        /// <summary>QEMU's exit status after SIGSEGV, as .NET reports a death by signal N: 128 + N.</summary>
        private const int KilledBySegfault = 128 + 11;

        [GeneratedRegex(@"^\[test\] summary: [0-9]+ passed, 0 failed", RegexOptions.Multiline)]
        private static partial Regex TestsPassed();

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
            string[] known = ["test", "uefi", "gdb", "smp", "timeout", "log", "symbols", "disk", "keep-disk-writes", "gpu", "hostmem", "tcg", "echo", "symbolize"];
            string unknown = options.Keys.FirstOrDefault(k => !known.Contains(k));
            string gpuOption = options.GetValueOrDefault("gpu");
            if (unknown != null || gpuOption is not (null or "2d" or "venus"))
            {
                Console.Error.WriteLine(unknown != null ? $"qemu: unknown option --{unknown}" : $"qemu: --gpu={gpuOption}: 2d or venus");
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

            bool test = options.ContainsKey("test");
            string disk = options.GetValueOrDefault("disk");
            if (image == null)
            {
                string root = RepositoryRoot();
                image = Path.Combine(root, "build/osnet.iso");
                disk ??= Path.Combine(root, "build/osnet-disk.img");
            }
            if (!File.Exists(image))
            {
                Console.Error.WriteLine($"qemu: no {image} (dotnet build makes it)");
                return 2;
            }

            Gpu gpu = gpuOption switch { "2d" => Gpu.TwoD, "venus" => Gpu.Venus, _ => Gpu.Standard };
            var machine = new QemuMachine
            {
                Image = image,
                Smp = options.GetValueOrDefault("smp", "4"),
                Uefi = options.ContainsKey("uefi"),
                Gpu = gpu,
                HostMem = options.GetValueOrDefault("hostmem", "1G"),
                Disk = disk,
                KeepDiskWrites = !test || options.ContainsKey("keep-disk-writes"),
                HttpPort = test ? 0 : int.Parse(Environment.GetEnvironmentVariable("OSNET_HTTP_PORT") ?? "8080", CultureInfo.InvariantCulture),
                Tcg = options.ContainsKey("tcg"),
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
            if (log != null)
                args.AddRange(["-chardev", $"stdio,id=serial0,logfile={log},signal=on", "-serial", "chardev:serial0"]);
            else
                args.AddRange(["-serial", "stdio"]);

            using EchoServer echo = options.TryGetValue("echo", out string port) ? EchoServer.Start(int.Parse(port, CultureInfo.InvariantCulture), Console.Out) : null;
            return test ? RunTest(machine, args, options, log) : RunInteractive(gpu, args);
        }

        /// <summary>QEMU in this terminal: its serial console on stdio, its window (or VNC), its exit status.</summary>
        private static int RunInteractive(Gpu gpu, List<string> args)
        {
            // A QEMU without its GUI modules (e.g. Fedora's qemu-system-x86-core alone, as in a Toolbx) falls back to VNC silently.
            string displays = Capture([QemuMachine.Program, "-display", "help"]);
            if (!displays.Split('\n').Any(line => line.Trim() is "gtk" or "sdl"))
            {
                Console.Error.WriteLine("qemu: no gtk/sdl display in this QEMU (install qemu-ui-gtk); screen on VNC localhost:5900, serial console here");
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
        /// A headless run judged by the guest's isa-debug-exit status. At the timeout an NMI makes every CPU print its
        /// state and every thread's stack (Tech-Debt T20) before QEMU is killed; a failed run's raw frames are then named.
        /// </summary>
        private static int RunTest(QemuMachine machine, List<string> args, Dictionary<string, string> options, string log)
        {
            string stem = Path.ChangeExtension(machine.Image, null);
            string monitorPath = stem + ".monitor";
            args.AddRange(["-display", machine.Gpu == Gpu.Venus ? "egl-headless" : "none",
                           "-monitor", $"unix:{monitorPath},server=on,wait=off", "-d", "guest_errors,cpu_reset", "-D", stem + ".qemu.log"]);
            double timeout = double.Parse(options.GetValueOrDefault("timeout", "60"), CultureInfo.InvariantCulture);

            int status;
            using (Process qemu = Start(args))
            {
                if (qemu.WaitForExit(TimeSpan.FromSeconds(timeout)))
                    status = qemu.ExitCode;
                else
                {
                    try
                    {
                        using var monitor = new HumanMonitor(monitorPath);
                        monitor.Command("nmi");
                    }
                    catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException)
                    {
                        Console.WriteLine($"qemu: nmi: {e.Message}");
                    }
                    if (!qemu.WaitForExit(TimeSpan.FromSeconds(10)))         // the dump goes out over serial at 115200 baud
                        qemu.Kill();
                    qemu.WaitForExit();
                    status = TimedOut;
                }
            }
            File.Delete(monitorPath);

            string transcript = log != null && File.Exists(log) ? File.ReadAllText(log) : "";
            // Host Mesa's GL driver crashes destroying QEMU's virgl context at exit once the device was reset (Tech-Debt T14):
            // a Venus run whose log shows the kernel's own verdict passed is judged by that verdict.
            if (machine.Gpu == Gpu.Venus && status == KilledBySegfault && TestsPassed().IsMatch(transcript))
            {
                Console.WriteLine("qemu: QEMU crashed at exit (SIGSEGV) after the tests passed: the known virgl teardown crash");
                status = GuestPassed;
            }
            Console.WriteLine(status switch
            {
                GuestPassed => "qemu: PASS",
                GuestFailed => "qemu: FAIL (kernel reported failure)",
                TimedOut => $"qemu: FAIL (timeout after {timeout}s)",
                _ => $"qemu: FAIL (exit status {status})",
            });
            if (status == GuestPassed)
                return 0;
            if (options.TryGetValue("symbols", out string elf) && Symbolizer.HasFrames(transcript))
            {
                Console.WriteLine("symbolised stack:");
                foreach (string line in Symbolizer.Symbolize(transcript, elf))
                    Console.WriteLine(line);
            }
            return 1;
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
