using System;
using System.IO;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OsNet.SystemTest
{
    internal static class Channels
    {
        /// <summary>What an exchange with QEMU's monitor, QMP or VNC server throws: socket errors and timeouts, a closed stream, a malformed or error answer.</summary>
        public static bool Failed(Exception e) => e is IOException or SocketException or JsonException or InvalidOperationException;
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
