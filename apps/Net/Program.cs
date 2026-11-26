using System.Net;
using System.Net.Sockets;
using System.Text;

// Usage: net [port]. Sends three datagrams to 10.0.2.2 (the host, through QEMU's user-mode network) and expects
// each echoed back. Returns 0 when all three come back.
int port = args.Length > 0 ? int.Parse(args[0]) : 5555;
var server = new IPEndPoint(IPAddress.Parse("10.0.2.2"), port);
using var client = new UdpClient();
client.Client.ReceiveTimeout = 3000;
int echoed = 0;
for (int i = 1; i <= 3; i++)
{
    byte[] message = Encoding.UTF8.GetBytes($"datagram {i} from os.net");
    client.Send(message, message.Length, server);
    try
    {
        IPEndPoint from = null;
        byte[] reply = client.Receive(ref from);
        string text = Encoding.UTF8.GetString(reply);
        Console.WriteLine($"  {from} echoed \"{text}\"");
        if (text == Encoding.UTF8.GetString(message))
            echoed++;
    }
    catch (SocketException e)
    {
        Console.WriteLine($"  no echo: {e.SocketErrorCode}");
    }
}
Console.WriteLine($"udp: {echoed} of 3 echoed (local {client.Client.LocalEndPoint})");
return echoed == 3 ? 0 : 1;
