using System;
using OsNet.Runtime;

namespace OsNet.Apps.Shell
{
    /// <summary>An interactive shell written as an ordinary IL app: lists and runs the other apps.</summary>
    public static class Program
    {
        public static int Main()
        {
            Console.WriteLine("os.net IL shell. Type 'help' for commands.");
            while (true)
            {
                Console.Write("il> ");
                string line = Console.ReadLine().Trim();
                if (line.Length == 0)
                    continue;
                int space = line.IndexOf(' ');
                string command = space < 0 ? line : line.Substring(0, space);
                string argument = space < 0 ? "" : line.Substring(space + 1).Trim();
                switch (command)
                {
                    case "help":
                        Console.WriteLine("  apps       list the apps in the ramdisk");
                        Console.WriteLine("  run APP    run an app and report its exit code");
                        Console.WriteLine("  echo TEXT  print TEXT");
                        Console.WriteLine("  time       UTC wall-clock time");
                        Console.WriteLine("  exit       leave the shell");
                        break;
                    case "apps":
                        foreach (string app in AppLauncher.List())
                            Console.WriteLine("  " + app);
                        break;
                    case "run":
                        int code = AppLauncher.Run(argument);
                        Console.WriteLine(code < 0 ? $"no app named '{argument}'" : $"{argument} exited with {code}");
                        break;
                    case "echo":
                        Console.WriteLine(argument);
                        break;
                    case "time":
                        Console.WriteLine(DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss") + " UTC");
                        break;
                    case "exit":
                        return 0;
                    default:
                        Console.WriteLine($"unknown command: {command}");
                        break;
                }
            }
        }
    }
}
