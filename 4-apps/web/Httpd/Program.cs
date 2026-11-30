using System.Net;
using System.Net.Sockets;
using System.Text;

// Serves GET requests on port 8080, one connection each, until a request for /quit.
const int Port = 8080;
var listener = new TcpListener(IPAddress.Any, Port);
listener.Start();
Console.WriteLine($"httpd: listening on port {Port}");
int served = 0;
while (true)
{
    using TcpClient client = await listener.AcceptTcpClientAsync();
    string path = await ServeAsync(client, ++served);
    Console.WriteLine($"httpd: {client.Client.RemoteEndPoint} GET {path}");
    if (path == "/quit")
        break;
}
listener.Stop();
Console.WriteLine($"httpd: served {served} requests");
return 0;

static async Task<string> ServeAsync(TcpClient client, int number)
{
    NetworkStream stream = client.GetStream();
    string request = await ReadHeadAsync(stream);
    string[] requestLine = request.Split('\n', 2)[0].Trim().Split(' ');
    bool valid = requestLine.Length == 3 && requestLine[0] == "GET";
    string path = valid ? requestLine[1] : "";
    string body = valid
        ? $"Hello from os.net httpd: {path} (request {number}, {Environment.ProcessorCount} CPUs, {DateTime.UtcNow:u})\n"
        : "bad request\n";
    string status = valid ? "200 OK" : "400 Bad Request";
    byte[] content = Encoding.UTF8.GetBytes(body);
    string head = $"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {content.Length}\r\nConnection: close\r\nServer: os.net\r\n\r\n";
    await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
    await stream.WriteAsync(content);
    return path;
}

// The request line and headers, up to the blank line (requests here carry no body).
static async Task<string> ReadHeadAsync(NetworkStream stream)
{
    var head = new StringBuilder();
    var buffer = new byte[1024];
    while (head.Length < 16 * 1024)
    {
        int read = await stream.ReadAsync(buffer);
        if (read == 0)
            break;
        head.Append(Encoding.ASCII.GetString(buffer, 0, read));
        if (head.ToString().Contains("\r\n\r\n"))
            break;
    }
    return head.ToString();
}
