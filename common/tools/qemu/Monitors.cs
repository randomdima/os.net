using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;

namespace OsNet.Qemu
{
    /// <summary>A Unix socket to one of QEMU's servers; reads and writes time out after 10 s.</summary>
    public static class UnixSocket
    {
        public static Socket Connect(string path)
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                socket.Connect(new UnixDomainSocketEndPoint(path));
            }
            catch (SocketException e)
            {
                socket.Dispose();
                // .NET reports a missing socket file as EADDRNOTAVAIL: say what it is.
                if (!File.Exists(path))
                    throw new IOException($"{path}: no such socket", e);
                throw;
            }
            socket.ReceiveTimeout = 10_000;
            socket.SendTimeout = 10_000;
            return socket;
        }

        /// <summary>Sends all of <paramref name="data"/>.</summary>
        public static void SendAll(this Socket socket, ReadOnlySpan<byte> data)
        {
            while (data.Length > 0)
                data = data[socket.Send(data)..];
        }
    }

    /// <summary>QEMU's human monitor (HMP), connected on first use.</summary>
    public sealed class HumanMonitor(string path) : IDisposable
    {
        private Socket socket;

        public string Command(string line)
        {
            if (socket == null)
            {
                socket = UnixSocket.Connect(path);
                ReadPrompt();                                   // the banner
            }
            socket.SendAll(Encoding.UTF8.GetBytes(line + "\n"));
            return ReadPrompt();
        }

        public void Dispose() => socket?.Dispose();

        private string ReadPrompt()
        {
            var reply = new MemoryStream();
            var buffer = new byte[4096];
            while (!reply.GetBuffer().AsSpan(0, (int)reply.Length).EndsWith("(qemu) "u8))
            {
                int n = socket.Receive(buffer);
                if (n == 0)
                    throw new IOException("the QEMU monitor closed");
                reply.Write(buffer, 0, n);
            }
            return Encoding.ASCII.GetString(reply.ToArray());
        }
    }

    /// <summary>QMP: the connection is made, and capabilities negotiated, on first use; the events it sends are kept.</summary>
    public sealed class Qmp(string path)
    {
        private Socket socket;
        private readonly MemoryStream pending = new();

        /// <summary>The events QEMU sent so far that this connection read.</summary>
        public List<JsonObject> Events { get; } = [];

        /// <summary>Connects now, while QEMU may still be creating its socket: events are sent only to a connected client.</summary>
        public void Connect(TimeSpan within)
        {
            DateTime deadline = DateTime.UtcNow + within;
            while (socket == null)
            {
                try
                {
                    Execute("query-status");
                }
                catch (Exception e) when (e is IOException or SocketException && DateTime.UtcNow < deadline)
                {
                    Thread.Sleep(50);
                }
            }
        }

        /// <summary>
        /// Once QEMU has exited: the reason of its SHUTDOWN event (QAPI ShutdownCause: "guest-shutdown" for an ACPI
        /// power-off, "guest-reset" for a reset under -no-reboot), reading what is left on the socket; null if none came.
        /// </summary>
        public string ShutdownReason()
        {
            if (socket != null)
            {
                try
                {
                    for (string line; (line = ReadLine()).Length > 0;)
                        Keep(JsonNode.Parse(line));
                }
                catch (Exception e) when (e is IOException or SocketException or System.Text.Json.JsonException)
                {
                }
            }
            JsonObject shutdown = Events.LastOrDefault(e => (string)e["event"] == "SHUTDOWN");
            return (string)shutdown?["data"]?["reason"];
        }

        private void Keep(JsonNode message)
        {
            if (message is JsonObject e && e.ContainsKey("event"))
                Events.Add(e);
        }

        /// <summary>A command's answer (the "return" object); an "error" answer throws InvalidOperationException.</summary>
        public JsonNode Execute(string command, JsonObject arguments = null)
        {
            if (socket == null)
            {
                Socket connected = UnixSocket.Connect(path);
                socket = connected;
                try
                {
                    JsonNode.Parse(ReadLine());                 // the greeting
                    Execute("qmp_capabilities");
                }
                catch
                {
                    socket = null;
                    connected.Dispose();
                    throw;
                }
            }
            var request = new JsonObject { ["execute"] = command };
            if (arguments is { Count: > 0 })
                request["arguments"] = arguments;
            socket.SendAll(Encoding.UTF8.GetBytes(request.ToJsonString() + "\n"));
            while (true)
            {
                JsonNode reply = JsonNode.Parse(ReadLine());
                if (reply is JsonObject answer)
                {
                    if (answer.ContainsKey("return"))
                        return answer["return"];
                    if (answer.ContainsKey("error"))
                        throw new InvalidOperationException($"QMP {command}: {answer["error"].ToJsonString()}");
                }
                if (reply == null)
                    throw new IOException("QMP closed");
                Keep(reply);                                    // events ({"event": ...}) arrive in between
            }
        }

        /// <summary>A line with its newline, or what is left (empty) at the end of the stream.</summary>
        private string ReadLine()
        {
            var buffer = new byte[4096];
            while (true)
            {
                int newline = pending.GetBuffer().AsSpan(0, (int)pending.Length).IndexOf((byte)'\n');
                if (newline >= 0)
                {
                    byte[] all = pending.ToArray();
                    pending.SetLength(0);
                    pending.Write(all, newline + 1, all.Length - newline - 1);
                    return Encoding.UTF8.GetString(all, 0, newline + 1);
                }
                int n = socket.Receive(buffer);
                if (n == 0)
                {
                    string rest = Encoding.UTF8.GetString(pending.ToArray());
                    pending.SetLength(0);
                    return rest;
                }
                pending.Write(buffer, 0, n);
            }
        }
    }
}
