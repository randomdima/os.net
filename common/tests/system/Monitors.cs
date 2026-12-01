using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using OsNet.GpuHarness;

namespace OsNet.SystemTest
{
    /// <summary>A Unix socket to one of QEMU's servers, with Python's socket.settimeout(10) on its reads and writes.</summary>
    internal static class UnixSocket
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
                // .NET reports a missing socket file as EADDRNOTAVAIL; Python as FileNotFoundError.
                if (!File.Exists(path))
                    throw new IOException("[Errno 2] No such file or directory", e);
                throw;
            }
            socket.ReceiveTimeout = 10_000;
            socket.SendTimeout = 10_000;
            return socket;
        }

        /// <summary>socket.sendall.</summary>
        public static void SendAll(this Socket socket, ReadOnlySpan<byte> data)
        {
            while (data.Length > 0)
                data = data[socket.Send(data)..];
        }
    }

    /// <summary>QEMU's human monitor (HMP), connected on first use.</summary>
    internal sealed class HumanMonitor(string path)
    {
        private Socket socket;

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
            return Py.Ascii(reply.ToArray());
        }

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
    }

    /// <summary>QMP: the connection is made, and capabilities negotiated, on first use.</summary>
    internal sealed class Qmp(string path)
    {
        private Socket socket;
        private readonly MemoryStream pending = new();

        /// <summary>file.readline(): a line with its newline, or what is left (empty) at the end.</summary>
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

        /// <summary>A command's answer (the "return" object); an "error" answer throws InvalidOperationException (Python's RuntimeError).</summary>
        public JsonNode Execute(string command, JsonObject arguments = null)
        {
            if (socket == null)
            {
                socket = UnixSocket.Connect(path);
                JsonNode.Parse(ReadLine());                     // the greeting
                Execute("qmp_capabilities");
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
                        throw new InvalidOperationException($"QMP {command}: {Py.Repr(answer["error"])}");
                }
                // events ({"event": ...}) arrive in between and are skipped
            }
        }
    }

    /// <summary>QMP input-send-event's events.</summary>
    internal static class Input
    {
        public static JsonObject Key(string name, bool down) =>
            new() { ["type"] = "key", ["data"] = new JsonObject { ["down"] = down, ["key"] = new JsonObject { ["type"] = "qcode", ["data"] = name } } };

        public static JsonObject Button(string button, bool down) =>
            new() { ["type"] = "btn", ["data"] = new JsonObject { ["down"] = down, ["button"] = button } };

        public static JsonObject Abs(string axis, int value) =>
            new() { ["type"] = "abs", ["data"] = new JsonObject { ["axis"] = axis, ["value"] = value } };

        public static JsonObject Rel(string axis, int value) =>
            new() { ["type"] = "rel", ["data"] = new JsonObject { ["axis"] = axis, ["value"] = value } };

        /// <summary>round(v * 32767 / (size - 1)): a screen pixel on the tablet's absolute axis (QEMU's span 0-32767).</summary>
        public static int Axis(int v, int size) => (int)Math.Round(v * 32767 / (double)(size - 1), MidpointRounding.ToEven);

        /// <summary>The tablet to screen pixel (x, y) of a 1280x800 screen.</summary>
        public static JsonObject[] MoveTo(int x, int y, int width = 1280, int height = 800) =>
            [Abs("x", Axis(x, width)), Abs("y", Axis(y, height))];
    }
}
