#!/usr/bin/env -S dotnet run --file
// Sends one command to a QEMU human monitor on a Unix socket and prints what it answers within half a second.
//
//   common/tools/qemu-monitor.cs SOCKET COMMAND...      e.g. qemu-monitor.cs build/qemu-monitor.sock nmi
//
// qemu.sh's watchdog sends `nmi` this way, so a hung guest dumps its CPUs' stacks before it is killed.

using System;
using System.Net.Sockets;
using System.Text;
using System.Threading;

if (args.Length < 2)
{
    Console.Error.WriteLine("usage: qemu-monitor.cs SOCKET COMMAND...");
    return 2;
}
using var monitor = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
{
    ReceiveTimeout = 5000,
    SendTimeout = 5000,
};
monitor.Connect(new UnixDomainSocketEndPoint(args[0]));
byte[] buffer = new byte[4096];
monitor.Receive(buffer);                                   // the greeting and the first prompt
monitor.Send(Encoding.ASCII.GetBytes(string.Join(' ', args[1..]) + "\n"));
Thread.Sleep(500);
monitor.ReceiveTimeout = 1;
var answer = new StringBuilder();
try
{
    int length;
    while (monitor.Available > 0 && (length = monitor.Receive(buffer)) > 0)
        answer.Append(Encoding.ASCII.GetString(buffer, 0, length));
}
catch (SocketException)
{
}
Console.Write(answer.ToString());
return 0;
