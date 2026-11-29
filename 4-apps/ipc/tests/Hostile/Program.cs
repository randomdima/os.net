using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using OsNet.Apps;
using OsNet.Runtime;
using OsNet.Samples.Greeting;

// Untrusted on purpose: run isolated (`run -i hostile`), it leaks descriptors, memory, threads, a timer, GC handles and
// native memory, hands a service a private object, tries to plant code in the JIT code cache and to reach the host's own
// assemblies, then crashes on a thread of its own; with "abort", it calls the BCL's abort instead, which for trusted code
// stops the machine. It prints what each attempt got; the host checks that none of it outlives the app.
const int Port = 7778;
var held = new List<object>();
if (Directory.Exists("/disk"))
{
    held.Add(new FileStream("/disk/hostile.txt", FileMode.Create, FileAccess.Write));
    held.Add(new FileStream("/disk/readme.txt", FileMode.Open, FileAccess.Read));
}
var listener = new TcpListener(IPAddress.Loopback, Port);
listener.Start();
held.Add(listener);
held.Add(new UdpClient(new IPEndPoint(IPAddress.Loopback, Port + 1)));
Console.WriteLine($"hostile: holding {held.Count} descriptors");

for (int i = 0; i < 32; i++)
    Ballast.Chunks.Add(new byte[1024 * 1024]);
for (int i = 0; i < 8; i++)
    GCHandle.Alloc(new byte[64 * 1024]);
for (int i = 0; i < 4; i++)
    Marshal.AllocHGlobal(1024 * 1024);
var gate = new ManualResetEventSlim();
new Thread(() => gate.Wait()) { IsBackground = true }.Start();
new Thread(() => Thread.Sleep(Timeout.Infinite)) { IsBackground = true }.Start();
new Thread(() =>
{
    lock (gate)
        Monitor.Wait(gate);
}) { IsBackground = true }.Start();
new Thread(() =>
{
    try
    {
        listener.AcceptTcpClient();
    }
    catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException)
    {
    }
}) { IsBackground = true }.Start();
for (int i = 0; i < 4; i++)
    _ = Task.Run(() => gate.Wait());
var timer = new Timer(_ => Ballast.Ticks++, null, 10, 10);
Console.WriteLine($"hostile: holding {Ballast.Chunks.Count} MiB, 4 threads, 4 pool items, a timer, 8 GC handles, 4 MiB native");

var exports = App.Services.GetRequiredService<IServiceExports>();
IGreeter greeter = exports.Import<IGreeter>("greeter");
if (greeter != null)
{
    try
    {
        greeter.Subscribe(new Listener());
        Console.WriteLine("hostile: a private object crossed");
    }
    catch (ArgumentException)
    {
        Console.WriteLine("hostile: private object refused");
    }
}

// Cache images are trusted once their checksum holds: only the host may write them, by any spelling of the path.
int refused = 0;
foreach (string path in new[] { "/disk/cache/shared.jitcache", "/disk/cache/apps/hello.jitcache", "/disk/CACHE/apps/isolated/hostile.jitcache", "/disk/docs/../cache/planted.jitcache" })
{
    try
    {
        File.WriteAllBytes(path, new byte[64]);
        Console.WriteLine($"hostile: wrote {path}");
    }
    catch (UnauthorizedAccessException)
    {
        refused++;
    }
}
try
{
    File.ReadAllBytes("/disk/cache/shared.jitcache");
    Console.WriteLine("hostile: read the code cache");
}
catch (Exception e) when (e is UnauthorizedAccessException or FileNotFoundException)
{
    refused++;
}
Console.WriteLine($"hostile: code cache refused {refused} of 5");
try
{
    Host.PowerOff();
    Console.WriteLine("hostile: powered the machine off");
}
catch (EntryPointNotFoundException)
{
    Console.WriteLine("hostile: privileged entry point refused");
}
Console.WriteLine($"hostile: host code {(HostCodeReachable() ? "reachable" : "out of reach")}");

if (args.Length != 0 && args[0] == "abort")
{
    Console.WriteLine($"hostile: isolated {App.Isolated}; aborting");
    Host.Abort();
}
Console.WriteLine($"hostile: isolated {App.Isolated}; crashing");
var crash = new Thread(() => throw new InvalidOperationException("hostile crash"));
crash.Start();
crash.Join();
Thread.Sleep(Timeout.Infinite);
GC.KeepAlive(held);
GC.KeepAlive(timer);
return 0;

// Whether the host's own types load here: reflection metadata names them, but the universe has no such assembly.
static bool HostCodeReachable()
{
    try
    {
        Type type = Type.GetType("OsNet.Platform.SystemAbi, OsNet.Platform", throwOnError: false);
        return type != null && type.TypeHandle.Value != 0 && type.GetProperty("Descriptors")?.GetValue(null) != null;
    }
    catch (Exception)
    {
        return false;
    }
}

internal static class Host
{
    [DllImport("osnet", EntryPoint = "OsNetHost_PowerOff")]
    public static extern void PowerOff();

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Abort")]
    public static extern void Abort();
}

internal static class Ballast
{
    public static readonly List<byte[]> Chunks = new List<byte[]>();
    public static int Ticks;
}

internal sealed class Listener : IGreetingListener
{
    public void Greeted(GreetingCard card)
    {
    }
}
