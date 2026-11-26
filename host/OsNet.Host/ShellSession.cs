using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using OsNet.Apps;
using OsNet.Drivers.Pci;
using OsNet.Power;

namespace OsNet.Host
{
    /// <summary>One interactive session of the shell: reads commands from the console until <c>exit</c>, end of input or a stop.</summary>
    internal sealed class ShellSession(IAppManager apps, IPowerControl power, IConfiguration configuration, IHostApplicationLifetime lifetime,
        PciDeviceList devices)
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
                    Console.WriteLine("  run APP ..  run an app with arguments and report its exit code");
                    Console.WriteLine("  echo TEXT   print TEXT");
                    Console.WriteLine("  ls [DIR]    list a directory (default /)");
                    Console.WriteLine("  cat FILE    print a text file");
                    Console.WriteLine("  time        UTC wall-clock time");
                    Console.WriteLine("  uptime      time since boot");
                    Console.WriteLine("  config [S]  the host's configuration (section S), e.g. from the kernel command line");
                    Console.WriteLine("  devices     PCI functions and the drivers bound to them");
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
                case "uptime":
                    Console.WriteLine($"  up {Environment.TickCount64 / 1000.0:F3} s");
                    return true;
                case "config":
                    ShowConfiguration(argument);
                    return true;
                case "devices":
                    foreach (PciDevice device in devices.Devices)
                        Console.WriteLine($"  {device.Function}{(device.Driver != null ? $"  {device.Driver} {device.Name}" : "")}");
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
            string app = commandLine.Split(' ', 2)[0];
            var watch = Stopwatch.StartNew();
            int exitCode = apps.Run(commandLine);
            Console.WriteLine(exitCode == IAppManager.NotFound
                ? $"no app named '{app}'"
                : $"  {app} exited with {exitCode} after {watch.ElapsedMilliseconds} ms");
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
