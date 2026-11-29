using System.Net;
using System.Net.Sockets;
using System.Text;

// Usage: net [port]. Talks to the echo server on 10.0.2.2 (the host, through QEMU's user-mode network):
// UDP datagrams, a 100 KB TCP round trip and an async TCP exchange; a TCP server of its own over loopback; DNS
// names; HttpClient GET and POST against the host's test web server.
// Returns 0 when everything came back intact. `net bench [port]` measures instead (Bench.cs).
if (args.Length > 0 && args[0] == "bench")
    return await Bench.RunAsync(new IPEndPoint(IPAddress.Parse("10.0.2.2"), args.Length > 1 ? int.Parse(args[1]) : 5555));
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

failures += await LoopbackServerAsync() ? 0 : 1;

// Names from the test DNS server next to the echo server (the kernel test points the resolver at it).
try
{
    IPHostEntry entry = await Dns.GetHostEntryAsync("alias.osnet.test");
    IPAddress[] multi = Dns.GetHostAddresses("multi.osnet.test");
    Console.WriteLine($"dns: alias.osnet.test is {entry.HostName} {string.Join(", ", entry.AddressList.Select(a => a.ToString()))}; multi.osnet.test has {multi.Length} addresses; this machine is {Dns.GetHostName()}");
    failures += entry.HostName == "echo.osnet.test" && entry.AddressList.Single().Equals(server.Address) && multi.Length == 2 ? 0 : 1;
    using var named = new TcpClient();
    await named.ConnectAsync("echo.osnet.test", port);
    Console.WriteLine($"dns: connected by name to {named.Client.RemoteEndPoint}");
}
catch (SocketException e)
{
    Console.WriteLine($"dns: {e.SocketErrorCode}: {e.Message}");
    failures++;
}

// HttpClient (SocketsHttpHandler, HTTP/1.1) against the host's test web server, by name. The timeout covers
// JIT-compiling the HTTP stack on first use, which takes seconds under TCG.
using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) })
{
    var watch = System.Diagnostics.Stopwatch.StartNew();
    string baseAddress = $"http://echo.osnet.test:{port + 2}";
    string page = await http.GetStringAsync($"{baseAddress}/from-os.net");
    long firstMilliseconds = watch.ElapsedMilliseconds;
    watch.Restart();
    var upload = new byte[20_000];
    for (int i = 0; i < upload.Length; i++)
        upload[i] = (byte)(i % 251);
    using HttpResponseMessage response = await http.PostAsync($"{baseAddress}/echo", new ByteArrayContent(upload));
    byte[] reversed = await response.Content.ReadAsByteArrayAsync();
    Array.Reverse(reversed);
    bool ok = page == "hello from the host: /from-os.net" && response.IsSuccessStatusCode && reversed.AsSpan().SequenceEqual(upload);
    Console.WriteLine($"http: GET \"{page}\"; POST {upload.Length:N0} bytes -> {(int)response.StatusCode} {(ok ? "intact" : "WRONG")} ({firstMilliseconds} ms with JIT, then {watch.ElapsedMilliseconds} ms)");
    failures += ok ? 0 : 1;
}

return failures;

// Accepts on 127.0.0.1 (an ephemeral port), waits with a zero-byte read and echoes 64 KB back reversed to a client in
// the same app.
static async Task<bool> LoopbackServerAsync()
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    var payload = new byte[64 * 1024];
    for (int i = 0; i < payload.Length; i++)
        payload[i] = (byte)(i * 13 + 5);

    Task<int> server = Task.Run(async () =>
    {
        using TcpClient connection = await listener.AcceptTcpClientAsync();
        NetworkStream stream = connection.GetStream();
        // Waits for data without taking any (the BCL peeks one byte), as Kestrel does.
        if (await stream.ReadAsync(Memory<byte>.Empty) != 0)
            throw new InvalidOperationException("a zero-byte read returned data");
        byte[] received = await ReadExactlyAsync(stream, payload.Length);
        Array.Reverse(received);
        await stream.WriteAsync(received);
        return received.Length;
    });

    using var client = new TcpClient();
    await client.ConnectAsync(IPAddress.Loopback, port);
    NetworkStream clientStream = client.GetStream();
    await clientStream.WriteAsync(payload);
    byte[] reply = await ReadExactlyAsync(clientStream, payload.Length);
    int served = await server;
    listener.Stop();

    Array.Reverse(reply);
    bool same = served == payload.Length && reply.AsSpan().SequenceEqual(payload);
    Console.WriteLine($"tcp server: {served:N0} bytes accepted on port {port} and echoed {(same ? "intact" : "CORRUPT")}");
    return same;
}

static async Task<byte[]> ReadExactlyAsync(NetworkStream stream, int length)
{
    var buffer = new byte[length];
    int total = 0;
    while (total < length)
    {
        int read = await stream.ReadAsync(buffer.AsMemory(total));
        if (read == 0)
            break;
        total += read;
    }
    return total == length ? buffer : buffer.AsSpan(0, total).ToArray();
}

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
