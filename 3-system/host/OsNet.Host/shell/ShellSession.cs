using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using OsNet.Apps;
using OsNet.Devices;
using OsNet.Network;
using OsNet.Power;

namespace OsNet.Host
{
    /// <summary>
    /// One interactive session of the shell: reads commands until <c>exit</c>, end of input or a stop. The console's
    /// session reads and writes the console, and the apps it runs share it; a session over an app's reader and writer
    /// (<see cref="IShell"/>, System-UI-Plan.md U5.1) captures the output of the apps it runs into its writer.
    /// </summary>
    internal sealed class ShellSession(IAppManager apps, IPowerControl power, IConfiguration configuration, IHostApplicationLifetime lifetime,
        SystemInformationService information, IAppMetrics metrics, SettingsStore settings, NetworkStack network, DnsResolver resolver, GpuCommands gpu, InputService input,
        InputDevices inputDevices, VirtualHid virtualHid, ISystemStatus status, ReloadParticipants reload, TextReader reader = null, TextWriter writer = null)
    {
        public const string Prompt = "os.net> ";

        private readonly TextReader _input = reader ?? Console.In;
        private readonly TextWriter _output = writer ?? Console.Out;

        /// <summary>How the apps the session runs are started: captured into its writer, unless it is the console's.</summary>
        private readonly AppStartOptions _appOptions = writer == null ? null : new AppStartOptions { CaptureOutput = true, ForwardOutput = writer };

        public void Run(System.Threading.CancellationToken stopping = default)
        {
            _output.WriteLine("os.net shell. Type 'help' for commands.");
            while (!lifetime.ApplicationStopping.IsCancellationRequested && !stopping.IsCancellationRequested)
            {
                _output.Write(Prompt);
                string line = _input.ReadLine();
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
                    _output.WriteLine("  apps        list the apps (ramdisk and /disk/apps)");
                    _output.WriteLine("  run APP ..  run an app with arguments and report its exit code (-i APP: isolated)");
                    _output.WriteLine("  start APP . start an app in the background (-i APP: isolated)");
                    _output.WriteLine("  ps          list the running apps: state, time up, descriptors, threads, CPU time and bytes allocated on their threads");
                    _output.WriteLine("  stop ID     stop a running app (by id or name)");
                    _output.WriteLine("  echo TEXT   print TEXT");
                    _output.WriteLine("  log L TEXT  write TEXT to the log at level L (info, warn, fail, crit): marks for scripts and remote checks");
                    _output.WriteLine("  ls [DIR]    list a directory (default /)");
                    _output.WriteLine("  cat FILE    print a text file");
                    _output.WriteLine("  time        UTC wall-clock time");
                    _output.WriteLine("  uptime      time since boot");
                    _output.WriteLine("  cpu         busy CPU time, context switches, wake IPIs and timer interrupts since boot");
                    _output.WriteLine("  status      uptime, memory used and free, the managed heap, the network (what the system UI shows)");
                    _output.WriteLine("  sysinfo     the machine and what it runs: CPU, memory, PCI devices, GPUs, display, network, image, runtime");
                    _output.WriteLine("  sleep S     wait S seconds (scripts)");
                    _output.WriteLine("  gc [reset]  collections, pauses and fragmentation since the last reset");
                    _output.WriteLine("  jitcache    the JIT code cache: methods linked from cache images and compiled");
                    _output.WriteLine("  profile S   sample every CPU from now (S=start), or report the samples to the nucleus log (S=report)");
                    _output.WriteLine("  config [S]  the host's configuration (section S), e.g. from the kernel command line");
                    _output.WriteLine("  settings    the settings store: each key's value, its default and whether it is set (persisted)");
                    _output.WriteLine("  settings set KEY VALUE | reset KEY   change a setting, or forget it for its default");
                    _output.WriteLine("  devices     PCI functions and the drivers bound to them");
                    GpuCommands.Help(_output);
                    GpuCommands.DisplayHelp(_output);
                    _output.WriteLine("  input       the input port: open queues, events delivered and unrouted; the devices");
                    _output.WriteLine("  input usb   also every USB device's interfaces and HID report descriptors");
                    _output.WriteLine("  input send key USAGE [CHAR] | click X Y   post a synthetic event to the input port, past the devices' state");
                    _output.WriteLine("  input key CHORD [down|up]   the virtual HID: keys as a keyboard sends them (ctrl+alt+backspace, enter, a, 0x28)");
                    _output.WriteLine("  input type TEXT             type through the layout (\\n Enter, \\t Tab, \\s space)");
                    _output.WriteLine("  input move X Y | move-by DX DY | click [X Y] [BUTTON] | button BUTTON down|up | wheel DY [DX] | wait MS");
                    _output.WriteLine("  input layout [NAME]   the keyboard layout (us, de)");
                    _output.WriteLine("  net         the network's configuration and counters");
                    _output.WriteLine("  watchdog    the watchdogs: on or off, their passing checks, the hardware one's time left");
                    _output.WriteLine("  ping ADDR   send ICMP echo requests");
                    _output.WriteLine("  host NAME   resolve a name (DNS)");
                    _output.WriteLine("  exit        end this session (a new one starts)");
                    _output.WriteLine("  crash       fail the shell on purpose (it restarts)");
                    _output.WriteLine("  recovery    stop the host and go to the nucleus's recovery shell");
                    _output.WriteLine("  poweroff    stop the host, then the machine");
                    _output.WriteLine("  reboot      stop the host, then restart the machine");
                    _output.WriteLine("  reload DIR [--trial=S|--no-trial] [WORDS]   check the image in DIR, then stop the host and start it in place");
                    _output.WriteLine("  confirm     keep this reloaded boot: end its trial, which would reset the machine");
                    return true;
                case "apps":
                    foreach (string app in apps.List())
                        _output.WriteLine("  " + app);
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
                    _output.WriteLine(argument);
                    return true;
                case "log":
                    LogLine(argument);
                    return true;
                case "ls":
                    List(argument.Length == 0 ? "/" : argument);
                    return true;
                case "cat":
                    Print(argument);
                    return true;
                case "time":
                    _output.WriteLine(DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss") + " UTC");
                    return true;
                case "cpu":
                    _output.WriteLine("  " + Nucleus.CpuTimes());
                    return true;
                case "status":
                    ShowStatus();
                    return true;
                case "watchdog":
                    _output.WriteLine("  watchdog: " + Nucleus.WatchdogStatus());
                    return true;
                case "sleep":
                    if (int.TryParse(argument, out int seconds) && seconds >= 0)
                        lifetime.ApplicationStopping.WaitHandle.WaitOne(TimeSpan.FromSeconds(seconds));
                    else
                        _output.WriteLine("usage: sleep SECONDS");
                    return true;
                case "uptime":
                    _output.WriteLine($"  up {Environment.TickCount64 / 1000.0:F3} s");
                    return true;
                case "gc":
                    _output.WriteLine("  " + Nucleus.GcStatistics(argument == "reset").Replace("\n", "\n  "));
                    return true;
                case "profile":
                    if (argument is "start" or "report")
                    {
                        Nucleus.Profile(argument == "start" ? 0 : 1);
                        _output.WriteLine(argument == "start" ? "  profiling" : "  profile written to the nucleus log");
                    }
                    else
                    {
                        _output.WriteLine("usage: profile start|report");
                    }
                    return true;
                case "jitcache":
                    _output.WriteLine("  " + Nucleus.CodeCacheStatistics());
                    return true;
                case "config":
                    ShowConfiguration(argument);
                    return true;
                case "settings":
                    Settings(argument);
                    return true;
                case "devices":
                    foreach (PciDeviceInformation device in information.PciDevices())
                        _output.WriteLine("  " + Describe(device));
                    return true;
                case "sysinfo":
                    ShowInformation();
                    return true;
                case "gpu":
                    gpu.Run(argument, _output);
                    return true;
                case "display":
                    gpu.Display(argument, _output);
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
                case "reload":
                    return !Reload(argument);
                case "confirm":
                    int left = Nucleus.ReloadTrial();
                    _output.WriteLine(Nucleus.ReloadConfirm() != 0 ? $"reload: boot confirmed ({left} s were left)" : "reload: this boot is not on trial");
                    return true;
                default:
                    _output.WriteLine($"unknown command: {command}");
                    return true;
            }
        }

        /// <returns>True when the image was prepared and the host is stopping for it.</returns>
        private bool Reload(string argument)
        {
            string[] words = argument.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
            {
                _output.WriteLine("usage: reload DIR [--trial=SECONDS|--no-trial] [WORDS]");
                return false;
            }
            int trial = ImageReload.DefaultTrialSeconds;
            int next = 1;
            for (; next < words.Length && words[next].StartsWith("--", StringComparison.Ordinal); next++)
            {
                if (words[next] == "--no-trial")
                    trial = 0;
                else if (!words[next].StartsWith("--trial=", StringComparison.Ordinal) || !int.TryParse(words[next].AsSpan(8), out trial) || trial < 0)
                {
                    _output.WriteLine($"reload: unknown option {words[next]}");
                    return false;
                }
            }
            int boot = configuration.GetValue("reload:boot", 0) + 1;
            string address = network.HasInterface && network.Address != 0 ? IPv4.Format(network.Address) : null;
            // Before the image: devices that stop now can say on the new command line what they left; the given words come last and win.
            string handed = reload.Prepare(_output);
            string given = string.Join(' ', words, next, words.Length - next);
            string refusal;
            try
            {
                refusal = ImageReload.Prepare(words[0], trial, $"{handed} {given}".Trim(), boot, address, _output);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Nucleus.ReloadCancel();
                refusal = e.Message;
            }
            if (refusal != null)
            {
                _output.WriteLine($"reload: refused: {refusal}");
                return false;
            }
            _output.WriteLine("reload: stopping the host");
            power.Request(PowerAction.Reload);
            return true;
        }

        /// <summary>As the host's loggers write, under the category <c>shell</c>: <c>warn: shell: TEXT</c>.</summary>
        private void LogLine(string argument)
        {
            string[] parts = argument.Split(' ', 2);
            Microsoft.Extensions.Logging.LogLevel? level = parts[0] switch
            {
                "info" => Microsoft.Extensions.Logging.LogLevel.Information,
                "warn" => Microsoft.Extensions.Logging.LogLevel.Warning,
                "fail" => Microsoft.Extensions.Logging.LogLevel.Error,
                "crit" => Microsoft.Extensions.Logging.LogLevel.Critical,
                _ => null,
            };
            if (level == null || parts.Length < 2)
            {
                _output.WriteLine("usage: log info|warn|fail|crit TEXT");
                return;
            }
            new NucleusLogger("shell").Log(level.Value, default, parts[1], null, (text, _) => text);
        }

        private void RunApp(string commandLine)
        {
            if (commandLine.Length == 0)
            {
                _output.WriteLine("usage: run APP [ARGUMENTS]");
                return;
            }
            string app = Apps.AppManager.WithoutFlags(commandLine, out _).Split(' ', 2)[0];
            var watch = Stopwatch.StartNew();
            int exitCode;
            try
            {
                IRunningApp started = apps.Start(commandLine, _appOptions);
                exitCode = started == null ? IAppManager.NotFound : started.Completion.GetAwaiter().GetResult();
            }
            catch (InvalidOperationException e)
            {
                _output.WriteLine($"run: {e.Message}");
                return;
            }
            _output.WriteLine(exitCode == IAppManager.NotFound
                ? $"no app named '{app}'"
                : $"  {app} exited with {exitCode} after {watch.ElapsedMilliseconds} ms");
        }

        private void StartApp(string commandLine)
        {
            if (commandLine.Length == 0)
            {
                _output.WriteLine("usage: start APP [ARGUMENTS]");
                return;
            }
            IRunningApp app;
            try
            {
                app = apps.Start(commandLine, _appOptions);
            }
            catch (InvalidOperationException e)
            {
                _output.WriteLine($"start: {e.Message}");
                return;
            }
            _output.WriteLine(app == null ? $"no app named '{Apps.AppManager.WithoutFlags(commandLine, out _).Split(' ', 2)[0]}'"
                : $"  started {app.Name} as {app.Id}{(app.Isolated ? " (isolated)" : "")}");
        }

        private void ListRunning()
        {
            AppMetrics sample = metrics.Sample();
            _output.WriteLine($"  {"ID",4}  {"NAME",-16} {"STATE",-10} {"UP",9} {"FDS",4} {"THREADS",7} {"CPU",10} {"ALLOCATED",11}");
            foreach (AppUsage app in sample.Apps)
                _output.WriteLine($"  {app.Id,4}  {app.Name,-16} {app.State,-10} {(Environment.TickCount64 - app.StartedAt) / 1000.0,8:F1}s {app.OpenDescriptors,4} " +
                    $"{app.Threads,7} {app.CpuNanoseconds / 1e9,9:F2}s {app.AllocatedBytes >> 10,7} KiB{(app.Isolated ? "  isolated" : "")}");
            AppUsage system = sample.System;
            _output.WriteLine($"  {"",4}  {"(system)",-16} {"",-10} {"",9} {"",4} {system.Threads,7} {system.CpuNanoseconds / 1e9,9:F2}s {system.AllocatedBytes >> 10,7} KiB");
        }

        /// <summary>A PCI function as <c>devices</c> has always shown it.</summary>
        private static string Describe(PciDeviceInformation device)
            => $"{device.Address} {device.VendorId:x4}:{device.DeviceId:x4} class {device.ClassCode >> 16:x2}.{device.ClassCode >> 8 & 0xFF:x2}.{device.ClassCode & 0xFF:x2}" +
               (device.Driver != null ? $"  {device.Driver} {device.Name}" : "");

        private void ShowInformation()
        {
            SystemInformation info = information.Read();
            ProcessorInformation cpu = info.Processor;
            _output.WriteLine($"  cpu: {cpu.Model} ({cpu.Vendor}, family {cpu.Family:x}h model {cpu.ModelNumber:x}h stepping {cpu.Stepping}), {cpu.Processors} CPUs, JIT code at {cpu.InstructionSet}");
            _output.WriteLine($"  memory: {info.MemoryBytes >> 20} MiB");
            foreach (PciDeviceInformation device in info.PciDevices)
                _output.WriteLine($"  pci: {Describe(device)}  ({device.Kind})");
            foreach (GpuInformation gpu in info.Gpus)
                _output.WriteLine($"  gpu: {gpu.Address} {gpu.VendorId:x4}:{gpu.DeviceId:x4}, driver {gpu.Driver ?? "none"}");
            _output.WriteLine($"  vulkan: {info.VulkanBackend ?? "no backend"}");
            DisplayInformation display = info.Display;
            _output.WriteLine(display == null ? "  display: none"
                : $"  display: {display.Width}x{display.Height} at {display.RefreshMillihertz / 1000.0:F3} Hz" +
                  (display.Identity is { } identity ? $", {identity.Name ?? "unnamed"}, {identity.WidthMillimetres}x{identity.HeightMillimetres} mm" : ", no EDID"));
            NetworkInformation net = info.Network;
            _output.WriteLine(net == null ? "  network: loopback only"
                : $"  network: {net.Driver ?? "?"} {net.MacAddress}, address {net.Address ?? "none yet"}" +
                  (net.Address != null ? $" mask {net.SubnetMask} gateway {net.Gateway} dns {net.DnsServer}" : ""));
            _output.WriteLine($"  software: {info.OperatingSystem}, image {info.ImageBuild ?? "unstamped"} from {info.ImageSource ?? "unknown"}, {info.RuntimeVersion}");
            _output.WriteLine($"  boot: {info.BootId}, reload {info.ReloadBoot}, up {info.UptimeNanoseconds / 1e9:F1} s");
        }

        private void StopApp(string id)
        {
            IRunningApp app = id.Length == 0 ? null : apps.Find(id);
            if (app == null)
            {
                _output.WriteLine(id.Length == 0 ? "usage: stop ID|NAME" : $"no running app '{id}'");
                return;
            }
            var watch = Stopwatch.StartNew();
            int exitCode = app.StopAsync().GetAwaiter().GetResult();
            _output.WriteLine($"  {app.Name} ({app.Id}) stopped with {exitCode} after {watch.ElapsedMilliseconds} ms");
        }

        /// <summary>The input port's counters, or a synthetic event posted as a driver would (Input-Plan.md I1).</summary>
        private void Input(string argument)
        {
            string[] words = (argument ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length > 0 && VirtualHid.IsCommand(words[0]))
            {
                _output.WriteLine(virtualHid.Run(argument));
                return;
            }
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (words.Length >= 3 && words[0] == "send" && words[1] == "key" && TryNumber(words[2], out int usage))
            {
                int text = words.Length > 3 ? words[3][0] : 0;
                NamedKey key = text != 0 ? NamedKey.Character : NamedKey.Unidentified;
                input.Post(new InputEvent(InputEventKind.KeyDown, now) { Code = (ushort)usage, Key = key, Text = text });
                input.Post(new InputEvent(InputEventKind.KeyUp, now) { Code = (ushort)usage, Key = key });
                _output.WriteLine($"input: key {usage:x2} sent");
                return;
            }
            if (words.Length == 4 && words[0] == "send" && words[1] == "click" && int.TryParse(words[2], out int x) && int.TryParse(words[3], out int y))
            {
                input.Post(new InputEvent(InputEventKind.PointerMove, now) { X = x, Y = y });
                input.Post(new InputEvent(InputEventKind.ButtonDown, now) { X = x, Y = y, Button = PointerButton.Left });
                input.Post(new InputEvent(InputEventKind.ButtonUp, now) { X = x, Y = y, Button = PointerButton.Left });
                _output.WriteLine($"input: click at {x},{y} sent");
                return;
            }
            if (words.Length is 1 or 2 && words[0] == "layout")
            {
                if (words.Length == 2 && !input.SetLayout(words[1]))
                    _output.WriteLine($"input: no layout {words[1]} ({string.Join(", ", OsNet.Drivers.Input.KeyboardLayout.Available)})");
                else
                    _output.WriteLine($"input: layout {input.Layout}");
                return;
            }
            bool usb = words is ["usb"];
            if (words.Length > 0 && !usb)
            {
                _output.WriteLine("input: usage: input [usb | send key USAGE [CHAR] | send click X Y | layout [NAME]] | " + VirtualHid.Usage);
                return;
            }
            _output.WriteLine($"input: {input.OpenQueues} queues open, {input.Delivered} events delivered, {input.Unrouted} unrouted; " +
                $"layout {input.Layout}, locks {input.Modifiers & (KeyModifiers.CapsLock | KeyModifiers.NumLock)}");
            _output.Write(inputDevices.Describe(usbDetails: usb));

            static bool TryNumber(string text, out int value)
                => text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? int.TryParse(text.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out value)
                    : int.TryParse(text, out value);
        }

        private void ShowStatus()
        {
            SystemStatus s = status.Sample();
            _output.WriteLine($"  up {s.UptimeNanoseconds / 1_000_000} ms, {s.Processors} CPUs, busy {s.BusyNanoseconds / 1_000_000} ms; memory {(s.MemoryBytes - s.MemoryFreeBytes) >> 20} MiB used, " +
                $"{s.MemoryFreeBytes >> 20} MiB free of {s.MemoryBytes >> 20} MiB; heap {s.HeapBytes >> 20} MiB after {s.Collections} collections; network {s.NetworkAddress ?? "down"}");
        }

        private void ShowNetwork()
        {
            if (!network.HasInterface)
            {
                _output.WriteLine("  no interface: loopback only");
                return;
            }
            _output.WriteLine($"  MAC {Convert.ToHexString(network.MacAddress).ToLowerInvariant()}, {network.Dropped} frames dropped");
            _output.WriteLine($"  address {IPv4.Format(network.Address)} mask {IPv4.Format(network.SubnetMask)} gateway {IPv4.Format(network.Gateway)} dns {IPv4.Format(network.DnsServer)}");
            long reachableAt = network.ReachableAt;
            _output.WriteLine($"  reachable: the gateway last answered a probe {(reachableAt < 0 ? "never" : $"{network.NowMilliseconds - reachableAt} ms ago")}; " +
                $"{network.ProbesSent} gateway probes, {network.InterfaceResets} interface resets" +
                (network.StalledFrames != 0 ? $", {network.StalledFrames} frames dropped by Network.Test.StallReceive" : ""));
            TcpCounters tcp = network.Tcp;
            _output.WriteLine($"  tcp: {tcp.DataSegmentsIn} data segments in, {tcp.OutOfOrderIn} out of order, {tcp.DuplicateIn} duplicate, " +
                $"{tcp.BeyondWindowBytesIn} bytes beyond the window, {tcp.ChecksumErrors} checksum errors, {tcp.PausesIn} pauses of the sender " +
                $"({tcp.PausedMilliseconds} ms); {tcp.AcksOut} acks out, {tcp.ClosedWindowsOut} closed windows, " +
                $"{tcp.TimeoutRetransmits} timeout and {tcp.FastRetransmits} fast retransmits");
            IReadOnlyList<KeyValuePair<string, long>> counters = network.InterfaceCounters();
            if (counters.Count != 0)
                _output.WriteLine("  interface: " + string.Join(", ", counters.Select(c => $"{c.Key} {c.Value}")));
        }

        private void Ping(string target)
        {
            if (!IPv4.TryParse(target, out uint address))
            {
                _output.WriteLine("usage: ping A.B.C.D");
                return;
            }
            for (ushort sequence = 1; sequence <= 3; sequence++)
            {
                long milliseconds = network.Ping(address, sequence);
                _output.WriteLine(milliseconds < 0
                    ? $"  no reply from {target}: seq {sequence}"
                    : $"  reply from {target}: seq {sequence} time {milliseconds} ms");
            }
        }

        private void Resolve(string name)
        {
            if (name.Length == 0)
            {
                _output.WriteLine("usage: host NAME");
                return;
            }
            DnsResolver.Status status = resolver.Resolve(name, out string canonicalName, out uint[] addresses);
            if (status != DnsResolver.Status.Success)
            {
                _output.WriteLine($"  {name}{status switch { DnsResolver.Status.NoName => ": not found", DnsResolver.Status.TryAgain => ": no answer from the DNS server", _ => ": lookup failed" }}");
                return;
            }
            if (!canonicalName.Equals(name, StringComparison.OrdinalIgnoreCase))
                _output.WriteLine($"  {name} is an alias for {canonicalName}");
            foreach (uint address in addresses)
                _output.WriteLine($"  {canonicalName} has address {IPv4.Format(address)}");
        }

        /// <summary>The settings store (Desktop-Plan.md DT6): list, <c>set KEY VALUE</c>, <c>reset KEY</c>.</summary>
        private void Settings(string argument)
        {
            string[] words = argument.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (words is ["set", var key, var value])
            {
                _output.WriteLine(settings.Set(key, value) ? $"settings: {key}={settings.Get(key)}"
                    : SettingsStore.IsKey(key) ? $"settings: {key} does not take {value}" : $"settings: not a key: {key}");
                return;
            }
            if (words is ["reset", var reset])
            {
                _output.WriteLine(settings.Reset(reset) ? $"settings: {reset}={settings.Get(reset) ?? "(none)"}, its default" : $"settings: not a key: {reset}");
                return;
            }
            if (words.Length != 0)
            {
                _output.WriteLine("usage: settings [set KEY VALUE | reset KEY]");
                return;
            }
            foreach (Setting setting in settings.List())
                _output.WriteLine($"  {setting.Key} = {setting.Value}{(setting.IsSet ? " (set" + (setting.Default != null ? $"; default {setting.Default})" : ")") : " (default)")}");
        }

        private void ShowConfiguration(string section)
        {
            IConfiguration root = section.Length == 0 ? configuration : configuration.GetSection(section);
            foreach ((string key, string value) in root.AsEnumerable(makePathsRelative: false).Where(entry => entry.Value != null).OrderBy(entry => entry.Key))
                _output.WriteLine($"  {key} = {value}");
        }

        private void List(string path)
        {
            try
            {
                foreach (string directory in Directory.GetDirectories(path))
                    _output.WriteLine($"  {Path.GetFileName(directory)}/");
                foreach (string file in Directory.GetFiles(path))
                    _output.WriteLine($"  {Path.GetFileName(file),-32} {new FileInfo(file).Length,10:N0} B");
            }
            catch (IOException e)
            {
                _output.WriteLine($"ls: {e.Message}");
            }
        }

        private void Print(string path)
        {
            try
            {
                _output.Write(File.ReadAllText(path));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _output.WriteLine($"cat: {e.Message}");
            }
        }
    }
}
