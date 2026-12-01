using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using OsNet.GpuHarness;
using OsNet.Qemu;

namespace OsNet.SystemTest
{
    /// <summary>A host hook: an action while a step runs, or a check before or after it. Returns its failures.</summary>
    internal delegate List<string> Hook(Machine machine);

    /// <summary>Text for the failure messages.</summary>
    internal static class Text
    {
        /// <summary>Quoted, newlines shown as \n.</summary>
        public static string Quote(string text) => "'" + text.ReplaceLineEndings("\\n") + "'";

        public static string Quote(byte[] marker) => Quote(Encoding.ASCII.GetString(marker));
    }

    /// <summary>The guest's serial output so far. A negative start counts back from the end.</summary>
    internal sealed class Transcript
    {
        private byte[] data = new byte[1 << 16];

        public int Length { get; private set; }

        public ReadOnlySpan<byte> Span => data.AsSpan(0, Length);

        public void Append(ReadOnlySpan<byte> chunk)
        {
            if (Length + chunk.Length > data.Length)
                Array.Resize(ref data, Math.Max(data.Length * 2, Length + chunk.Length));
            chunk.CopyTo(data.AsSpan(Length));
            Length += chunk.Length;
        }

        /// <summary>A start position within the output: negative counts back from the end.</summary>
        public int Clamp(int start) => start < 0 ? Math.Max(Length + start, 0) : Math.Min(start, Length);

        public int IndexOf(byte[] value, int start)
        {
            start = Clamp(start);
            int at = Span[start..].IndexOf(value);
            return at < 0 ? -1 : start + at;
        }

        public bool Contains(byte[] value, int start) => IndexOf(value, start) >= 0;

        public int LastIndexOf(byte[] value) => Span.LastIndexOf(value);

        /// <summary>Non-overlapping occurrences of <paramref name="value"/> from <paramref name="start"/>.</summary>
        public int Count(byte[] value, int start)
        {
            int count = 0;
            for (int at = IndexOf(value, start); at >= 0; at = IndexOf(value, at + value.Length))
                count++;
            return count;
        }

        /// <summary>The output from <paramref name="start"/> to <paramref name="end"/> as text, carriage returns dropped.</summary>
        public string Ascii(int start, int end)
        {
            start = Clamp(start);
            return Encoding.ASCII.GetString(data, start, Math.Max(end - start, 0)).Replace("\r", "", StringComparison.Ordinal);
        }

        public string Utf8(int start) => Encoding.UTF8.GetString(Span[Clamp(start)..]);
    }

    /// <summary>QEMU running the image: its serial console, its monitors, and what the steps' hooks need of it.</summary>
    internal sealed class Machine
    {
        public static readonly byte[] Prompt = "os.net> "u8.ToArray();
        public static readonly byte[] RecoveryPrompt = "recovery> "u8.ToArray();

        private readonly Process qemu;
        private readonly BlockingCollection<byte[]> chunks = [];
        private readonly Thread stderrPump;
        private readonly HumanMonitor monitor;
        private readonly Qmp qmp;
        private FileStream log;
        private bool outputEnded;

        public Machine(IReadOnlyList<string> command, string stderrPath, string monitorPath, string qmpPath)
        {
            monitor = new HumanMonitor(monitorPath);
            qmp = new Qmp(qmpPath);
            var info = new ProcessStartInfo(command[0])
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            for (int i = 1; i < command.Count; i++)
                info.ArgumentList.Add(command[i]);
            var stderr = new FileStream(stderrPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            qemu = Process.Start(info);
            // A failing hook must not leave QEMU running.
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Kill();
            Stream stdout = qemu.StandardOutput.BaseStream;
            new Thread(() =>
            {
                try
                {
                    var buffer = new byte[4096];
                    for (int n; (n = stdout.Read(buffer)) > 0;)
                        chunks.Add(buffer[..n]);
                }
                catch (IOException)
                {
                }
                finally
                {
                    chunks.Add([]);
                }
            }) { IsBackground = true, Name = "qemu stdout" }.Start();
            Stream errors = qemu.StandardError.BaseStream;
            stderrPump = new Thread(() =>
            {
                using (stderr)
                {
                    try
                    {
                        var buffer = new byte[4096];
                        for (int n; (n = errors.Read(buffer)) > 0;)
                        {
                            stderr.Write(buffer, 0, n);
                            stderr.Flush();
                        }
                    }
                    catch (IOException)
                    {
                    }
                }
            }) { IsBackground = true, Name = "qemu stderr" };
            stderrPump.Start();
        }

        public Transcript Transcript { get; } = new();

        /// <summary>When ReadUntil gives up waiting (monotonic seconds); moved for the dumps after a failure.</summary>
        public double Deadline { get; set; }

        public int HostPort { get; init; }
        public string Work { get; init; }
        public string VncPath { get; init; }
        public string Disk { get; init; }
        public string Captures { get; init; }
        public HostLoad HostLoad { get; } = new();

        /// <summary>The host's load before the current step, when a hook measured it.</summary>
        public JsonObject Load { get; set; }

        public int QemuPid => qemu.Id;

        public bool Exited => qemu.HasExited;

        /// <summary>Written as it arrives, so a hung step can be inspected while the run waits.</summary>
        public void LogTo(string path) => log = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);

        /// <summary>
        /// Output from <paramref name="start"/> (default: what is not read yet) up to what was read when
        /// <paramref name="marker"/> appeared; null on timeout, exit, or (if given) <paramref name="giveUpAt"/> appearing first.
        /// </summary>
        public string ReadUntil(byte[] marker, byte[] giveUpAt = null, int? start = null)
        {
            // A negative start counts back from the end on every look, as the output grows.
            int from = start ?? Transcript.Length;
            while (!Transcript.Contains(marker, from))
            {
                if (giveUpAt != null && Transcript.Contains(giveUpAt, from))
                    return null;
                double remaining = Deadline - Clock.Seconds;
                if (remaining <= 0 || qemu.HasExited || outputEnded)
                    return null;
                if (chunks.TryTake(out byte[] chunk, TimeSpan.FromSeconds(Math.Min(remaining, 0.5))))
                {
                    if (chunk.Length == 0)
                    {
                        outputEnded = true;
                        return null;
                    }
                    Transcript.Append(chunk);
                    if (log != null)
                    {
                        log.Write(chunk);
                        log.Flush();
                    }
                }
            }
            return Transcript.Ascii(from, Transcript.Length);
        }

        public void Send(string line)
        {
            if (line.StartsWith("keys:", StringComparison.Ordinal))
            {
                TypeKeys(line["keys:".Length..]);
                return;
            }
            Stream stdin = qemu.StandardInput.BaseStream;
            stdin.Write(Encoding.UTF8.GetBytes(line + "\r"));
            stdin.Flush();
        }

        /// <summary>A command at the host shell's prompt, from a host hook: its output (null without a prompt) and the action's failures.</summary>
        public (string Output, List<string> Failures) Shell(string line, byte[] marker = null, Hook action = null)
        {
            Send(line);
            int started = Transcript.Length;
            var actionFailures = new List<string>();
            if (marker != null)
            {
                if (ReadUntil(marker, giveUpAt: Prompt) == null)
                    return (null, [$"'{line}': no {Text.Quote(marker)}"]);
                actionFailures = action(this);
            }
            return (ReadUntil(Prompt, start: started), actionFailures);
        }

        /// <summary>Runs a command on QEMU's human monitor and returns its reply.</summary>
        public string MonitorCommand(string line) => monitor.Command(line);

        /// <summary>A QMP command's answer (the "return" object).</summary>
        public JsonNode Qmp(string command, JsonObject arguments = null) => qmp.Execute(command, arguments);

        /// <summary>Connects QMP now, so its SHUTDOWN event reaches <see cref="ShutdownReason"/>.</summary>
        public void ConnectQmp() => qmp.Connect(TimeSpan.FromSeconds(10));

        /// <summary>Once QEMU has exited: why it shut down ("guest-shutdown" for an ACPI power-off), or null.</summary>
        public string ShutdownReason() => qmp.ShutdownReason();

        /// <summary>
        /// QMP input-send-event: key, btn, rel and abs events (Input-Plan.md I0). QEMU routes each kind to its most
        /// recently activated handler: a virtio-input device once the guest enables it, else the PS/2 keyboard. (Its
        /// `device` argument names a display console, not an input device, and aborts QEMU without a display.)
        /// </summary>
        public JsonNode InputEvents(params IEnumerable<JsonNode> events) => Qmp("input-send-event", new JsonObject { ["events"] = new JsonArray(events.ToArray()) });

        private static readonly Dictionary<string, string> KeyNames = new() { [" "] = "spc", ["."] = "dot", ["-"] = "minus", ["/"] = "slash" };

        /// <summary>
        /// Types <paramref name="text"/> and Enter on the keyboard through QEMU's monitor (sendkey), not the serial port.
        /// "{name}" is a key by QEMU's name: {left}, {home}, {delete}.
        /// </summary>
        public void TypeKeys(string text)
        {
            var keys = new List<string>();
            foreach (Match token in Regex.Matches(text, @"\{[a-z_0-9-]+\}|."))
                keys.Add(token.Value.StartsWith('{') ? token.Value[1..^1] : KeyNames.GetValueOrDefault(token.Value, token.Value));
            keys.Add("ret");
            foreach (string key in keys)
                MonitorCommand($"sendkey {key} 20");            // keys go one at a time
        }

        /// <summary>
        /// How far QEMU took and answered the virtio-gpu queues (control, cursor): a show that never completes (Tech-Debt
        /// S44, S48) is either a command QEMU never took or one it took and never answered.
        /// </summary>
        public void ReportVirtioGpuQueues()
        {
            try
            {
                foreach (JsonNode device in Qmp("x-query-virtio").AsArray())
                {
                    string name = (string)device["name"] ?? "";
                    if (!name.Contains("gpu", StringComparison.Ordinal))
                        continue;
                    foreach ((int queue, string what) in new[] { (0, "control"), (1, "cursor") })
                    {
                        JsonNode state = Qmp("x-query-virtio-queue-status", new JsonObject { ["path"] = device["path"].DeepClone(), ["queue"] = queue });
                        Console.WriteLine($"system-test: {device["name"]} {what} queue: avail {state["shadow-avail-idx"]}, taken "
                                          + $"{state["last-avail-idx"]}, answered {state["used-idx"]}, in use {state["inuse"]}");
                    }
                }
            }
            catch (Exception e) when (Channels.Failed(e))
            {
                Console.WriteLine($"system-test: virtio queue status: {e.Message}");
            }
        }

        public void Kill()
        {
            try
            {
                if (!qemu.HasExited)
                    qemu.Kill();
            }
            catch (InvalidOperationException)
            {
            }
        }

        /// <summary>QEMU's exit status (128 + N after signal N), or null if it is still running after <paramref name="seconds"/>.</summary>
        public int? Wait(double seconds) =>
            qemu.WaitForExit(TimeSpan.FromSeconds(seconds)) ? qemu.ExitCode : null;

        /// <summary>The rest of QEMU's output, to its end.</summary>
        public byte[] ReadRest()
        {
            var rest = new MemoryStream();
            while (!outputEnded)
            {
                byte[] chunk = chunks.Take();
                if (chunk.Length == 0)
                    outputEnded = true;
                rest.Write(chunk);
            }
            return rest.ToArray();
        }

        /// <summary>Appends the rest to the log and closes it; QEMU's stderr is complete once its pipe ends.</summary>
        public void Finish(byte[] rest)
        {
            if (log != null)
            {
                log.Write(rest);
                log.Dispose();
            }
            stderrPump.Join(TimeSpan.FromSeconds(5));
        }
    }
}
