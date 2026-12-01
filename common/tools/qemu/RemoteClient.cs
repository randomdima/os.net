using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace OsNet.Qemu
{
    /// <summary>
    /// osnet-remote (common/tools/remote) run as an agent runs it: a process of this one's dotnet, against a machine's
    /// admin service: the device, or QEMU's port forwarded to 127.0.0.1.
    /// </summary>
    /// <param name="client">osnet-remote.dll.</param>
    /// <param name="device">The machine, as osnet-remote's <c>--device=HOST[:PORT]</c> takes it.</param>
    public sealed class RemoteClient(string client, string device)
    {
        public RemoteClient(string client, int port) : this(client, $"127.0.0.1:{port}")
        {
        }

        public string Device => device;

        public sealed record Result(int ExitCode, string Output, string Errors)
        {
            public string Describe(string what) => $"{what}: exit {ExitCode}, \"{Output.Trim()}\"{(Errors.Length != 0 ? $", \"{Errors.Trim()}\"" : "")}";
        }

        /// <summary>Runs to its end; exit code -1 when it was stopped at <paramref name="timeout"/>.</summary>
        public Result Run(TimeSpan timeout, params string[] arguments) => Run(timeout, null, arguments);

        /// <summary>As <see cref="Run(TimeSpan, string[])"/>, each line of its output and errors also written to <paramref name="echo"/> as it comes.</summary>
        public Result Run(TimeSpan timeout, TextWriter echo, params string[] arguments)
        {
            using Process process = Start(arguments);
            Task<string> errors = ReadAsync(process.StandardError, echo);
            Task<string> output = ReadAsync(process.StandardOutput, echo);
            if (!process.WaitForExit(timeout))
            {
                Stop(process);
                return new Result(-1, output.GetAwaiter().GetResult(), "timed out");
            }
            process.WaitForExit();
            return new Result(process.ExitCode, output.GetAwaiter().GetResult(), errors.GetAwaiter().GetResult());
        }

        private static async Task<string> ReadAsync(StreamReader reader, TextWriter echo)
        {
            if (echo == null)
                return await reader.ReadToEndAsync();
            var all = new StringBuilder();
            while (await reader.ReadLineAsync() is { } line)
            {
                all.Append(line).Append('\n');
                lock (echo)
                    echo.WriteLine($"  | {line}");
            }
            return all.ToString();
        }

        /// <summary>Started with standard output and error redirected, for the caller to read.</summary>
        public Process Start(params string[] arguments)
        {
            // The host's dotnet; a tool started through its apphost (system-test) is not one.
            string dotnet = System.IO.Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet" ? Environment.ProcessPath : "dotnet";
            var start = new ProcessStartInfo(dotnet)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (string argument in new List<string> { client, $"--device={device}" }.Concat(arguments))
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
