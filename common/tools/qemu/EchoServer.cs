using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace OsNet.Qemu
{
    /// <summary>
    /// The host side of the network tests: echoes UDP datagrams and TCP streams on 127.0.0.1:Port (QEMU's user-mode
    /// network maps the guest's 10.0.2.2 to the host's loopback), answers DNS queries on UDP Port+1 from a fixed zone, and
    /// HTTP on TCP Port+2 (GET: a greeting naming the path; POST: the body back, reversed).
    /// </summary>
    /// <remarks>
    /// The test image has its port built in, so runs that need it take turns: <see cref="Start"/> waits for a lock file
    /// held until <see cref="Dispose"/>, in the system's temporary folder since the ports are the machine's.
    /// </remarks>
    public sealed class EchoServer : IDisposable
    {
        /// <summary>Name to (canonical name or null, IPv4 addresses).</summary>
        private static readonly Dictionary<string, (string Canonical, string[] Addresses)> Zone = new()
        {
            ["echo.osnet.test"] = (null, ["10.0.2.2"]),
            ["multi.osnet.test"] = (null, ["192.0.2.1", "192.0.2.2"]),
            ["alias.osnet.test"] = ("echo.osnet.test", ["10.0.2.2"]),
        };

        private readonly FileStream portLock;
        private readonly Socket[] sockets;

        private EchoServer(FileStream portLock, Socket[] sockets)
        {
            this.portLock = portLock;
            this.sockets = sockets;
        }

        /// <summary>Waits for the port's lock, binds the four sockets and serves them on background threads.</summary>
        public static EchoServer Start(int port, TextWriter status)
        {
            FileStream portLock = TakeLock(Path.Combine(Path.GetTempPath(), $"osnet-echo-{port}.lock"), status);
            Socket udp = Bind(SocketType.Dgram, ProtocolType.Udp, port);
            Socket dns = Bind(SocketType.Dgram, ProtocolType.Udp, port + 1);
            Socket tcp = Bind(SocketType.Stream, ProtocolType.Tcp, port);
            Socket http = Bind(SocketType.Stream, ProtocolType.Tcp, port + 2);
            Run(() => Udp(udp));
            Run(() => Dns(dns));
            Run(() => Tcp(tcp));
            Run(() => Http(http));
            status.WriteLine($"echo-server: listening on 127.0.0.1:{port}-{port + 2}");
            return new EchoServer(portLock, [udp, dns, tcp, http]);
        }

        public void Dispose()
        {
            foreach (Socket socket in sockets)
                socket.Dispose();
            portLock.Dispose();
        }

        /// <summary>An exclusive lock (flock on Unix, through FileShare.None), waited for.</summary>
        private static FileStream TakeLock(string path, TextWriter status)
        {
            bool told = false;
            while (true)
            {
                try
                {
                    return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException) when (File.Exists(path))
                {
                    if (!told)
                        status.WriteLine($"echo-server: waiting for {path}, held by another run");
                    told = true;
                    Thread.Sleep(200);
                }
            }
        }

        private static void Run(Action body) => new Thread(() =>
        {
            try
            {
                body();
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
            }
        }) { IsBackground = true, Name = "echo server" }.Start();

        private static Socket Bind(SocketType type, ProtocolType protocol, int port)
        {
            var socket = new Socket(AddressFamily.InterNetwork, type, protocol);
            if (type == SocketType.Stream)
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
            if (type == SocketType.Stream)
                socket.Listen();
            return socket;
        }

        private static void Udp(Socket server)
        {
            byte[] buffer = new byte[65535];
            EndPoint peer = new IPEndPoint(IPAddress.Any, 0);
            while (true)
            {
                int length = server.ReceiveFrom(buffer, ref peer);
                server.SendTo(buffer.AsSpan(0, length), peer);
            }
        }

        private static void Tcp(Socket server)
        {
            while (true)
            {
                Socket connection = server.Accept();
                Run(() => TcpClient(connection));
            }
        }

        private static void TcpClient(Socket connection)
        {
            // Without Nagle: its wait for the ACK of the last chunk (up to Linux's 40 ms delayed ACK, between QEMU's slirp and
            // this socket) would be timed as the guest's.
            connection.NoDelay = true;
            using (connection)
            {
                byte[] buffer = new byte[65536];
                int length;
                while ((length = connection.Receive(buffer)) > 0)
                    connection.Send(buffer.AsSpan(0, length));
            }
        }

        private static void Dns(Socket server)
        {
            byte[] buffer = new byte[512];
            EndPoint peer = new IPEndPoint(IPAddress.Any, 0);
            while (true)
            {
                int length = server.ReceiveFrom(buffer, ref peer);
                byte[] answer;
                try
                {
                    answer = DnsAnswer(buffer.AsSpan(0, length));
                }
                catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException or DecoderFallbackException)
                {
                    continue;                                        // a malformed query gets no answer
                }
                server.SendTo(answer, peer);
            }
        }

        /// <summary>A reply to one standard A query: answers from Zone (a CNAME first for aliases), else NXDOMAIN.</summary>
        private static byte[] DnsAnswer(ReadOnlySpan<byte> query)
        {
            ushort ident = BinaryPrimitives.ReadUInt16BigEndian(query);
            int offset = 12;
            var labels = new List<string>();
            var strict = new UTF8Encoding(false, throwOnInvalidBytes: true);
            while (query[offset] != 0)
            {
                labels.Add(strict.GetString(query.Slice(offset + 1, query[offset])));
                offset += 1 + query[offset];
            }
            ReadOnlySpan<byte> question = query[12..(offset + 5)];
            ushort type = BinaryPrimitives.ReadUInt16BigEndian(query[(offset + 1)..]);
            ushort @class = BinaryPrimitives.ReadUInt16BigEndian(query[(offset + 3)..]);
            string name = string.Join('.', labels).ToLowerInvariant();
            var (canonical, addresses) = type == 1 && @class == 1 && Zone.TryGetValue(name, out var entry) ? entry : (null, []);

            var records = new MemoryStream();
            ushort count = 0;
            byte[] owner = [0xc0, 0x0c];                              // pointer to the question's name
            if (canonical is not null)
            {
                byte[] target = EncodeName(canonical);
                WriteRecord(records, owner, 5, target);
                owner = target;
                count++;
            }
            foreach (string address in addresses)
            {
                WriteRecord(records, owner, 1, IPAddress.Parse(address).GetAddressBytes());
                count++;
            }
            ushort rcode = (ushort)(addresses.Length > 0 ? 0 : 3);

            byte[] reply = new byte[12 + question.Length + records.Length];
            ushort[] header = [ident, (ushort)(0x8180 | rcode), 1, count, 0, 0];
            for (int i = 0; i < header.Length; i++)
                BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(2 * i), header[i]);
            question.CopyTo(reply.AsSpan(12));
            records.ToArray().CopyTo(reply, 12 + question.Length);
            return reply;
        }

        private static void WriteRecord(MemoryStream records, byte[] owner, ushort type, byte[] data)
        {
            Span<byte> fixedPart = stackalloc byte[10];
            BinaryPrimitives.WriteUInt16BigEndian(fixedPart, type);
            BinaryPrimitives.WriteUInt16BigEndian(fixedPart[2..], 1);
            BinaryPrimitives.WriteUInt32BigEndian(fixedPart[4..], 300);
            BinaryPrimitives.WriteUInt16BigEndian(fixedPart[8..], (ushort)data.Length);
            records.Write(owner);
            records.Write(fixedPart);
            records.Write(data);
        }

        private static byte[] EncodeName(string name) =>
            name.Split('.').SelectMany(label => new[] { (byte)label.Length }.Concat(Encoding.ASCII.GetBytes(label))).Append((byte)0).ToArray();

        // Plain sockets, not HttpListener: HttpListener matches the Host header against its prefix, and the guest names the
        // host 10.0.2.2, not the loopback address the server must stay bound to.
        private static void Http(Socket server)
        {
            while (true)
            {
                Socket connection = server.Accept();
                Run(() => HttpClient(connection));
            }
        }

        /// <summary>HTTP/1.1 requests on one connection, kept alive unless the client says otherwise.</summary>
        private static void HttpClient(Socket connection)
        {
            using (connection)
            using (var stream = new BufferedStream(new NetworkStream(connection), 65536))
            {
                try
                {
                    while (ReadLine(stream) is { Length: > 0 } requestLine)
                    {
                        string[] request = requestLine.Split(' ');
                        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        for (string line = ReadLine(stream); !string.IsNullOrEmpty(line); line = ReadLine(stream))
                        {
                            int colon = line.IndexOf(':', StringComparison.Ordinal);
                            if (colon > 0)
                                headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                        }
                        if (request.Length != 3)
                            return;
                        string method = request[0], target = request[1], version = request[2];
                        string connectionHeader = headers.GetValueOrDefault("Connection", "");
                        bool keepAlive = version == "HTTP/1.1"
                            ? !connectionHeader.Equals("close", StringComparison.OrdinalIgnoreCase)
                            : connectionHeader.Equals("keep-alive", StringComparison.OrdinalIgnoreCase);

                        byte[] body = new byte[int.Parse(headers.GetValueOrDefault("Content-Length", "0"), CultureInfo.InvariantCulture)];
                        stream.ReadExactly(body);
                        int status = 200;
                        string contentType = "text/plain; charset=utf-8";
                        if (method == "POST")
                        {
                            Array.Reverse(body);
                            contentType = "application/octet-stream";
                        }
                        else if (method == "GET")
                        {
                            body = Encoding.UTF8.GetBytes($"hello from the host: {target}");
                        }
                        else
                        {
                            status = 501;
                            body = [];
                            keepAlive = false;
                        }
                        string head = $"HTTP/1.1 {status} {(status == 200 ? "OK" : "Not Implemented")}\r\n"
                                      + $"Date: {DateTime.UtcNow.ToString("R", CultureInfo.InvariantCulture)}\r\n"
                                      + $"Content-Type: {contentType}\r\nContent-Length: {body.Length}\r\n"
                                      + (keepAlive ? "" : "Connection: close\r\n") + "\r\n";
                        stream.Write(Encoding.ASCII.GetBytes(head));
                        stream.Write(body);
                        stream.Flush();
                        if (!keepAlive)
                            return;
                    }
                }
                catch (Exception e) when (e is IOException or SocketException or FormatException or EndOfStreamException)
                {
                }
            }
        }

        /// <summary>One CRLF- or LF-terminated line, or null at the end of the stream.</summary>
        private static string ReadLine(Stream stream)
        {
            var line = new StringBuilder();
            int b;
            while ((b = stream.ReadByte()) >= 0)
            {
                if (b == '\n')
                    return line.ToString().TrimEnd('\r');
                line.Append((char)b);
            }
            return line.Length > 0 ? line.ToString() : null;
        }
    }
}
