using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace OsNet.Qemu
{
    /// <summary>
    /// osnet-remote (common/tools/remote) run as an agent runs it: a process of this one's dotnet, against the admin
    /// service's port forwarded to 127.0.0.1.
    /// </summary>
    /// <param name="client">osnet-remote.dll.</param>
    public sealed class RemoteClient(string client, int port)
    {
        public sealed record Result(int ExitCode, string Output, string Errors)
        {
            public string Describe(string what) => $"{what}: exit {ExitCode}, \"{Output.Trim()}\"{(Errors.Length != 0 ? $", \"{Errors.Trim()}\"" : "")}";
        }

        /// <summary>Runs to its end; exit code -1 when it was stopped at <paramref name="timeout"/>.</summary>
        public Result Run(TimeSpan timeout, params string[] arguments)
        {
            using Process process = Start(arguments);
            var errors = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(timeout))
            {
                Stop(process);
                return new Result(-1, output.GetAwaiter().GetResult(), "timed out");
            }
            process.WaitForExit();
            return new Result(process.ExitCode, output.GetAwaiter().GetResult(), errors.GetAwaiter().GetResult());
        }

        /// <summary>Started with standard output and error redirected, for the caller to read.</summary>
        public Process Start(params string[] arguments)
        {
            var start = new ProcessStartInfo(Environment.ProcessPath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (string argument in new List<string> { client, $"--device=127.0.0.1:{port}" }.Concat(arguments))
                start.ArgumentList.Add(argument);
            return Process.Start(start);
        }

        public static void Stop(Process process)
        {
            try
            {
                process.Kill();
                process.WaitForExit();
            }
            catch (InvalidOperationException)
            {
            }
        }
    }
}
