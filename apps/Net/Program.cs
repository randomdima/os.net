using System.Net;
using System.Net.Sockets;
using System.Text;

// Usage: net [port]. Talks to the echo server on 10.0.2.2 (the host, through QEMU's user-mode network):
// UDP datagrams, a 100 KB TCP round trip and an async TCP exchange. Returns 0 when everything came back intact.
int port = args.Length > 0 ? int.Parse(args[0]) : 5555;
var server = new IPEndPoint(IPAddress.Parse("10.0.2.2"), port);
int failures = 0;

using (var client = new UdpClient())
{
    client.Client.ReceiveTimeout = 3000;
    int echoed = 0;
    for (int i = 1; i <= 3; i++)
    {
        byte[] message = Encoding.UTF8.GetBytes($"datagram {i} from os.net");
        client.Send(message, message.Length, server);
        try
        {
            IPEndPoint from = null;
            if (Encoding.UTF8.GetString(client.Receive(ref from)) == Encoding.UTF8.GetString(message))
                echoed++;
        }
        catch (SocketException e)
        {
            Console.WriteLine($"  udp: no echo: {e.SocketErrorCode}");
        }
    }
    Console.WriteLine($"udp: {echoed} of 3 datagrams echoed");
    failures += echoed == 3 ? 0 : 1;
}

using (var tcp = new TcpClient())
{
    tcp.ReceiveTimeout = 10000;
    tcp.Connect(server);
    NetworkStream stream = tcp.GetStream();
    var payload = new byte[100_000];
    for (int i = 0; i < payload.Length; i++)
        payload[i] = (byte)(i * 31 + 7);
    var watch = System.Diagnostics.Stopwatch.StartNew();
    stream.Write(payload);
    var echo = new byte[payload.Length];
    int total = 0;
    while (total < echo.Length)
    {
        int read = stream.Read(echo, total, echo.Length - total);
        if (read == 0)
            break;
        total += read;
    }
    bool same = total == payload.Length && echo.AsSpan().SequenceEqual(payload);
    Console.WriteLine($"tcp: {total:N0} of {payload.Length:N0} bytes echoed {(same ? "intact" : "CORRUPT")} in {watch.ElapsedMilliseconds} ms ({tcp.Client.LocalEndPoint} -> {tcp.Client.RemoteEndPoint})");
    failures += same ? 0 : 1;
}

const string greeting = "async hello from os.net";
string asyncReply = await EchoAsync(server, greeting);
Console.WriteLine($"tcp async: \"{asyncReply}\"");
failures += asyncReply == greeting ? 0 : 1;

return failures;

static async Task<string> EchoAsync(IPEndPoint server, string text)
{
    using var tcp = new TcpClient();
    await tcp.ConnectAsync(server.Address, server.Port);
    NetworkStream stream = tcp.GetStream();
    byte[] message = Encoding.UTF8.GetBytes(text);
    await stream.WriteAsync(message);
    var buffer = new byte[message.Length];
    int total = 0;
    while (total < buffer.Length)
    {
        int read = await stream.ReadAsync(buffer.AsMemory(total));
        if (read == 0)
            break;
        total += read;
    }
    return Encoding.UTF8.GetString(buffer, 0, total);
}
