using System.Net;
using System.Net.Sockets;

// Leaks on purpose: a file read and a file written, a TCP listener, both ends of a loopback connection and a UDP
// socket, none of them closed. It then ignores the request to stop and blocks reading its connection: what wakes it is
// its descriptors being closed when the app manager stops it. The listener's port is free again afterwards.
const int Port = 7777;
var held = new List<object>
{
    new FileStream("/system/OsNet.Host.dll", FileMode.Open, FileAccess.Read),
};
if (Directory.Exists("/disk"))
    held.Add(new FileStream("/disk/leaky.txt", FileMode.Create, FileAccess.Write));
var listener = new TcpListener(IPAddress.Loopback, Port);
listener.Start();
var client = new TcpClient();
client.Connect(IPAddress.Loopback, Port);
TcpClient accepted = listener.AcceptTcpClient();
var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, Port + 1));
held.AddRange(new object[] { listener, client, accepted, udp });
Console.WriteLine($"leaky: holding {held.Count + 1} descriptors on port {Port}");
try
{
    int read = accepted.GetStream().Read(new byte[1]);
    Console.WriteLine($"leaky: read returned {read}");
}
catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException)
{
    Console.WriteLine($"leaky: woken by {e.GetType().Name}");
}
GC.KeepAlive(held);
return 0;
