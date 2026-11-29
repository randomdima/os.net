using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using OsNet.Apps;
using OsNet.Devices;
using OsNet.Drivers.Pci;
using OsNet.Network;
using OsNet.Power;

namespace OsNet.Host
{
    /// <summary>One interactive session of the shell: reads commands from the console until <c>exit</c>, end of input or a stop.</summary>
    internal sealed class ShellSession(IAppManager apps, IPowerControl power, IConfiguration configuration, IHostApplicationLifetime lifetime,
        PciDeviceList devices, NetworkStack network, DnsResolver resolver, GpuCommands gpu, InputService input, InputDevices inputDevices)
    {
        public const string Prompt = "os.net> ";

        public void Run()
        {
            Console.WriteLine("os.net shell. Type 'help' for commands.");
            while (!lifetime.ApplicationStopping.IsCancellationRequested)
            {
                Console.Write(Prompt);
                string line = Console.ReadLine();
                if (line == null)
                    return;
                line = line.Trim();
                if (line.Length == 0)
                    continue;
                int space = line.IndexOf(' ');
                string command = space < 0 ? line : line.Substring(0, space);
                string argument = space < 0 ? "" : line.Substring(space + 1).Trim();
                if (!Execute(command, argument))
                    return;
            }
        }

        /// <returns>False when the session ends.</returns>
        private bool Execute(string command, string argument)
        {
            switch (command)
            {
                case "help":
                    Console.WriteLine("  apps        list the apps (ramdisk and /disk/apps)");
                    Console.WriteLine("  run APP ..  run an app with arguments and report its exit code (-i APP: isolated)");
                    Console.WriteLine("  start APP . start an app in the background (-i APP: isolated)");
                    Console.WriteLine("  ps          list the running apps");
                    Console.WriteLine("  stop ID     stop a running app (by id or name)");
                    Console.WriteLine("  echo TEXT   print TEXT");
                    Console.WriteLine("  ls [DIR]    list a directory (default /)");
                    Console.WriteLine("  cat FILE    print a text file");
                    Console.WriteLine("  time        UTC wall-clock time");
                    Console.WriteLine("  uptime      time since boot");
                    Console.WriteLine("  cpu         busy CPU time, context switches, wake IPIs and timer interrupts since boot");
                    Console.WriteLine("  gc [reset]  collections, pauses and fragmentation since the last reset");
                    Console.WriteLine("  jitcache    the JIT code cache: methods linked from cache images and compiled");
                    Console.WriteLine("  profile S   sample every CPU from now (S=start), or report the samples to the nucleus log (S=report)");
                    Console.WriteLine("  config [S]  the host's configuration (section S), e.g. from the kernel command line");
                    Console.WriteLine("  devices     PCI functions and the drivers bound to them");
                    GpuCommands.Help();
                    Console.WriteLine("  input       the input port: open queues, events delivered and unrouted");
                    Console.WriteLine("  input send key USAGE [CHAR] | click X Y   post a synthetic key (HID usage) or click");
                    Console.WriteLine("  input layout [NAME]   the keyboard layout (us, de)");
                    Console.WriteLine("  net         the network's configuration");
                    Console.WriteLine("  ping ADDR   send ICMP echo requests");
                    Console.WriteLine("  host NAME   resolve a name (DNS)");
                    Console.WriteLine("  exit        end this session (a new one starts)");
                    Console.WriteLine("  crash       fail the shell on purpose (it restarts)");
                    Console.WriteLine("  recovery    stop the host and go to the nucleus's recovery shell");
                    Console.WriteLine("  poweroff    stop the host, then the machine");
                    Console.WriteLine("  reboot      stop the host, then restart the machine");
                    return true;
                case "apps":
                    foreach (string app in apps.List())
                        Console.WriteLine("  " + app);
                    return true;
                case "run":
                    RunApp(argument);
                    return true;
                case "start":
                    StartApp(argument);
                    return true;
                case "ps":
                    ListRunning();
                    return true;
                case "stop":
                    StopApp(argument);
                    return true;
                case "echo":
                    Console.WriteLine(argument);
                    return true;
                case "ls":
                    List(argument.Length == 0 ? "/" : argument);
                    return true;
                case "cat":
                    Print(argument);
                    return true;
                case "time":
                    Console.WriteLine(DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss") + " UTC");
                    return true;
                case "cpu":
                    Console.WriteLine("  " + Nucleus.CpuTimes());
                    return true;
                case "uptime":
                    Console.WriteLine($"  up {Environment.TickCount64 / 1000.0:F3} s");
                    return true;
                case "gc":
                    Console.WriteLine("  " + Nucleus.GcStatistics(argument == "reset").Replace("\n", "\n  "));
                    return true;
                case "profile":
                    if (argument is "start" or "report")
                    {
                        Nucleus.Profile(argument == "start" ? 0 : 1);
                        Console.WriteLine(argument == "start" ? "  profiling" : "  profile written to the nucleus log");
                    }
                    else
                    {
                        Console.WriteLine("usage: profile start|report");
                    }
                    return true;
                case "jitcache":
                    Console.WriteLine("  " + Nucleus.CodeCacheStatistics());
                    return true;
                case "config":
                    ShowConfiguration(argument);
                    return true;
                case "devices":
                    foreach (PciDevice device in devices.Devices)
                        Console.WriteLine($"  {device.Function}{(device.Driver != null ? $"  {device.Driver} {device.Name}" : "")}");
                    return true;
                case "gpu":
                    gpu.Run(argument);
                    return true;
                case "input":
                    Input(argument);
                    return true;
                case "net":
                    ShowNetwork();
                    return true;
                case "ping":
                    Ping(argument);
                    return true;
                case "host":
                    Resolve(argument);
                    return true;
                case "exit":
                    return false;
                case "crash":
                    throw new InvalidOperationException("shell crash requested");
                case "recovery":
                    lifetime.StopApplication();
                    return false;
                case "poweroff":
                    power.Request(PowerAction.PowerOff);
                    return false;
                case "reboot":
                    power.Request(PowerAction.Reboot);
                    return false;
                default:
                    Console.WriteLine($"unknown command: {command}");
                    return true;
            }
        }

        private void RunApp(string commandLine)
        {
            if (commandLine.Length == 0)
            {
                Console.WriteLine("usage: run APP [ARGUMENTS]");
                return;
            }
            string app = Apps.AppManager.WithoutFlags(commandLine, out _).Split(' ', 2)[0];
            var watch = Stopwatch.StartNew();
            int exitCode;
            try
            {
                exitCode = apps.Run(commandLine);
            }
            catch (InvalidOperationException e)
            {
                Console.WriteLine($"run: {e.Message}");
                return;
            }
            Console.WriteLine(exitCode == IAppManager.NotFound
                ? $"no app named '{app}'"
                : $"  {app} exited with {exitCode} after {watch.ElapsedMilliseconds} ms");
        }

        private void StartApp(string commandLine)
        {
            if (commandLine.Length == 0)
            {
                Console.WriteLine("usage: start APP [ARGUMENTS]");
                return;
            }
            IRunningApp app;
            try
            {
                app = apps.Start(commandLine);
            }
            catch (InvalidOperationException e)
            {
                Console.WriteLine($"start: {e.Message}");
                return;
            }
            Console.WriteLine(app == null ? $"no app named '{Apps.AppManager.WithoutFlags(commandLine, out _).Split(' ', 2)[0]}'"
                : $"  started {app.Name} as {app.Id}{(app.Isolated ? " (isolated)" : "")}");
        }

        private void ListRunning()
        {
            Console.WriteLine($"  {"ID",4}  {"NAME",-16} {"STATE",-10} {"UP",9}  FDS");
            foreach (IRunningApp app in apps.Running)
                Console.WriteLine($"  {app.Id,4}  {app.Name,-16} {app.State,-10} {(Environment.TickCount64 - app.StartedAt) / 1000.0,8:F1}s  {app.OpenDescriptors}{(app.Isolated ? "  isolated" : "")}");
        }

        private void StopApp(string id)
        {
            IRunningApp app = id.Length == 0 ? null : apps.Find(id);
            if (app == null)
            {
                Console.WriteLine(id.Length == 0 ? "usage: stop ID|NAME" : $"no running app '{id}'");
                return;
            }
            var watch = Stopwatch.StartNew();
            int exitCode = app.StopAsync().GetAwaiter().GetResult();
            Console.WriteLine($"  {app.Name} ({app.Id}) stopped with {exitCode} after {watch.ElapsedMilliseconds} ms");
        }

        /// <summary>The input port's counters, or a synthetic event posted as a driver would (Input-Plan.md I1).</summary>
        private void Input(string argument)
        {
            string[] words = (argument ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (words.Length >= 3 && words[0] == "send" && words[1] == "key" && TryNumber(words[2], out int usage))
            {
                int text = words.Length > 3 ? words[3][0] : 0;
                NamedKey key = text != 0 ? NamedKey.Character : NamedKey.Unidentified;
                input.Post(new InputEvent(InputEventKind.KeyDown, now) { Code = (ushort)usage, Key = key, Text = text });
                input.Post(new InputEvent(InputEventKind.KeyUp, now) { Code = (ushort)usage, Key = key });
                Console.WriteLine($"input: key {usage:x2} sent");
                return;
            }
            if (words.Length == 4 && words[0] == "send" && words[1] == "click" && int.TryParse(words[2], out int x) && int.TryParse(words[3], out int y))
            {
                input.Post(new InputEvent(InputEventKind.PointerMove, now) { X = x, Y = y });
                input.Post(new InputEvent(InputEventKind.ButtonDown, now) { X = x, Y = y, Button = PointerButton.Left });
                input.Post(new InputEvent(InputEventKind.ButtonUp, now) { X = x, Y = y, Button = PointerButton.Left });
                Console.WriteLine($"input: click at {x},{y} sent");
                return;
            }
            if (words.Length is 1 or 2 && words[0] == "layout")
            {
                if (words.Length == 2 && !input.SetLayout(words[1]))
                    Console.WriteLine($"input: no layout {words[1]} ({string.Join(", ", OsNet.Drivers.Input.KeyboardLayout.Available)})");
                else
                    Console.WriteLine($"input: layout {input.Layout}");
                return;
            }
            if (words.Length > 0)
            {
                Console.WriteLine("input: usage: input [send key USAGE [CHAR] | send click X Y | layout [NAME]]");
                return;
            }
            Console.WriteLine($"input: {input.OpenQueues} queues open, {input.Delivered} events delivered, {input.Unrouted} unrouted; " +
                $"layout {input.Layout}, locks {input.Modifiers & (KeyModifiers.CapsLock | KeyModifiers.NumLock)}");
            Console.Write(inputDevices.Describe());

            static bool TryNumber(string text, out int value)
                => text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? int.TryParse(text.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out value)
                    : int.TryParse(text, out value);
        }

        private void ShowNetwork()
        {
            if (!network.HasInterface)
            {
                Console.WriteLine("  no interface: loopback only");
                return;
            }
            Console.WriteLine($"  MAC {Convert.ToHexString(network.MacAddress).ToLowerInvariant()}, {network.Dropped} frames dropped");
            Console.WriteLine($"  address {IPv4.Format(network.Address)} mask {IPv4.Format(network.SubnetMask)} gateway {IPv4.Format(network.Gateway)} dns {IPv4.Format(network.DnsServer)}");
        }

        private void Ping(string target)
        {
            if (!IPv4.TryParse(target, out uint address))
            {
                Console.WriteLine("usage: ping A.B.C.D");
                return;
            }
            for (ushort sequence = 1; sequence <= 3; sequence++)
            {
                long milliseconds = network.Ping(address, sequence);
                Console.WriteLine(milliseconds < 0
                    ? $"  no reply from {target}: seq {sequence}"
                    : $"  reply from {target}: seq {sequence} time {milliseconds} ms");
            }
        }

        private void Resolve(string name)
        {
            if (name.Length == 0)
            {
                Console.WriteLine("usage: host NAME");
                return;
            }
            DnsResolver.Status status = resolver.Resolve(name, out string canonicalName, out uint[] addresses);
            if (status != DnsResolver.Status.Success)
            {
                Console.WriteLine($"  {name}{status switch { DnsResolver.Status.NoName => ": not found", DnsResolver.Status.TryAgain => ": no answer from the DNS server", _ => ": lookup failed" }}");
                return;
            }
            if (!canonicalName.Equals(name, StringComparison.OrdinalIgnoreCase))
                Console.WriteLine($"  {name} is an alias for {canonicalName}");
            foreach (uint address in addresses)
                Console.WriteLine($"  {canonicalName} has address {IPv4.Format(address)}");
        }

        private void ShowConfiguration(string section)
        {
            IConfiguration root = section.Length == 0 ? configuration : configuration.GetSection(section);
            foreach ((string key, string value) in root.AsEnumerable(makePathsRelative: false).Where(entry => entry.Value != null).OrderBy(entry => entry.Key))
                Console.WriteLine($"  {key} = {value}");
        }

        private static void List(string path)
        {
            try
            {
                foreach (string directory in Directory.GetDirectories(path))
                    Console.WriteLine($"  {Path.GetFileName(directory)}/");
                foreach (string file in Directory.GetFiles(path))
                    Console.WriteLine($"  {Path.GetFileName(file),-32} {new FileInfo(file).Length,10:N0} B");
            }
            catch (IOException e)
            {
                Console.WriteLine($"ls: {e.Message}");
            }
        }

        private static void Print(string path)
        {
            try
            {
                Console.Write(File.ReadAllText(path));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Console.WriteLine($"cat: {e.Message}");
            }
        }
    }
}
