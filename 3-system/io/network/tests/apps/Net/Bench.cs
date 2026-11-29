using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

/// <summary>
/// <c>net bench [port]</c>: network throughput and latency, one line each (<c>netbench: ...</c>). TCP streams to the
/// host's echo server and back, and through loopback inside the guest; small round trips over TCP and UDP.
/// </summary>
internal static class Bench
{
    private const int HostStreamBytes = 4 * 1024 * 1024;
    private const int LoopbackStreamBytes = 16 * 1024 * 1024;
    private const int Chunk = 64 * 1024;
    private const int RoundTrips = 200;
    private const int BulkRoundTrips = 10;

    public static async Task<int> RunAsync(IPEndPoint server)
    {
        Report("tcp echo via host", await EchoStreamAsync(server, HostStreamBytes), HostStreamBytes);
        Console.WriteLine($"netbench: tcp 100 KB round trip {Median(HundredKilobyteRoundTrips(server)):F1} ms median over {BulkRoundTrips}");
        Report("tcp loopback", await LoopbackStreamAsync(LoopbackStreamBytes), LoopbackStreamBytes);
        Console.WriteLine($"netbench: tcp round trip {Median(TcpRoundTrips(server)):F0} us median over {RoundTrips}");
        Console.WriteLine($"netbench: udp round trip {Median(UdpRoundTrips(server)):F0} us median over {RoundTrips}");
        return 0;
    }

    private static void Report(string name, double seconds, int bytes)
        => Console.WriteLine($"netbench: {name} {bytes / (1024.0 * 1024.0) / seconds:F2} MiB/s ({bytes / 1024} KiB in {seconds * 1000:F0} ms)");

    /// <summary>Writes while a second task reads the echo back: seconds until the last byte returned.</summary>
    private static async Task<double> EchoStreamAsync(IPEndPoint server, int total)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(server);
        NetworkStream stream = tcp.GetStream();
        var watch = Stopwatch.StartNew();
        Task<long> reader = DrainAsync(stream, total);
        var chunk = new byte[Chunk];
        for (int sent = 0; sent < total; sent += chunk.Length)
            await stream.WriteAsync(chunk.AsMemory(0, Math.Min(chunk.Length, total - sent)));
        long received = await reader;
        if (received != total)
            throw new InvalidOperationException($"echo returned {received} of {total} bytes");
        return watch.Elapsed.TotalSeconds;
    }

    /// <summary>One direction through a listener on 127.0.0.1: seconds until the receiver has every byte.</summary>
    private static async Task<double> LoopbackStreamAsync(int total)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Task<TcpClient> accepted = listener.AcceptTcpClientAsync();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using TcpClient connection = await accepted;
        listener.Stop();
        var watch = Stopwatch.StartNew();
        Task<long> reader = DrainAsync(connection.GetStream(), total);
        NetworkStream stream = client.GetStream();
        var chunk = new byte[Chunk];
        for (int sent = 0; sent < total; sent += chunk.Length)
            await stream.WriteAsync(chunk.AsMemory(0, Math.Min(chunk.Length, total - sent)));
        long received = await reader;
        if (received != total)
            throw new InvalidOperationException($"loopback delivered {received} of {total} bytes");
        return watch.Elapsed.TotalSeconds;
    }

    private static async Task<long> DrainAsync(NetworkStream stream, long expected)
    {
        var buffer = new byte[Chunk];
        long total = 0;
        while (total < expected)
        {
            int read = await stream.ReadAsync(buffer);
            if (read == 0)
                break;
            total += read;
        }
        return total;
    }

    /// <summary>Milliseconds to write 100 KB and read it back, as <c>net</c> does once: on a connection each, once warm.</summary>
    private static double[] HundredKilobyteRoundTrips(IPEndPoint server)
    {
        var payload = new byte[100_000];
        var echo = new byte[payload.Length];
        var times = new double[BulkRoundTrips];
        for (int i = 0; i < times.Length; i++)
        {
            using var tcp = new TcpClient();
            tcp.Connect(server);
            NetworkStream stream = tcp.GetStream();
            long started = Stopwatch.GetTimestamp();
            stream.Write(payload);
            stream.ReadExactly(echo);
            times[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }
        return times;
    }

    /// <summary>Microseconds per 32-byte echo over one connection, synchronous calls (the blocking socket path).</summary>
    private static double[] TcpRoundTrips(IPEndPoint server)
    {
        using var tcp = new TcpClient { NoDelay = true };
        tcp.Connect(server);
        NetworkStream stream = tcp.GetStream();
        var message = new byte[32];
        var reply = new byte[32];
        var times = new double[RoundTrips];
        for (int i = 0; i < times.Length; i++)
        {
            long started = Stopwatch.GetTimestamp();
            stream.Write(message);
            stream.ReadExactly(reply);
            times[i] = Stopwatch.GetElapsedTime(started).TotalMicroseconds;
        }
        return times;
    }

    private static double[] UdpRoundTrips(IPEndPoint server)
    {
        using var udp = new UdpClient();
        udp.Client.ReceiveTimeout = 3000;
        var message = new byte[32];
        var times = new double[RoundTrips];
        for (int i = 0; i < times.Length; i++)
        {
            long started = Stopwatch.GetTimestamp();
            udp.Send(message, message.Length, server);
            IPEndPoint from = null;
            udp.Receive(ref from);
            times[i] = Stopwatch.GetElapsedTime(started).TotalMicroseconds;
        }
        return times;
    }

    private static double Median(double[] values)
    {
        Array.Sort(values);
        return values[values.Length / 2];
    }
}
