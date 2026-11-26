using System.Collections.Generic;
using System.Runtime;
using OsNet.Kernel.FileSystems;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Platform
{
    /// <summary>
    /// Socket event ports, System.Native's epoll stand-in, which System.Net.Sockets' SocketAsyncEngine waits on.
    /// Edge-triggered as the engine expects (EPOLLET): a socket is reported readable once per change (data, end of
    /// stream, error) and writable once per change that leaves it writable (UDP: once after registering; TCP: connected,
    /// acknowledgments that free buffer space, or an error).
    /// </summary>
    /// <remarks>
    /// Waiters sleep until the network stack handles frames (<see cref="Net.NetworkStack.WaitForActivity"/>), with
    /// a short timeout for state that changes without frames (TCP timeouts, a socket closed by another thread).
    /// </remarks>
    internal static unsafe partial class SystemNativeFiles
    {
        private const int EventRead = 0x01;
        private const int EventWrite = 0x02;
        private const int WaitPollMilliseconds = 10;

        /// <summary>System.Native's 16-byte entry: data, events, padding.</summary>
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Size = 16)]
        private struct SocketEvent
        {
            public nint Data;
            public int Events;
        }

        private sealed class Registration
        {
            public int Events;
            public nint Data;
            public int ReportedRead;
            public int ReportedWrite = int.MinValue;
        }

        private sealed class EventPort
        {
            public readonly Dictionary<long, Registration> Registrations = new Dictionary<long, Registration>();
        }

        private static readonly Dictionary<long, EventPort> s_eventPorts = new Dictionary<long, EventPort>();
        private static long s_nextEventPort = 1;

        /// <summary>Change counters for edge-triggered readiness, and whether the socket can be written now.</summary>
        private static void Readiness(Socket socket, out int readSequence, out int writeSequence, out bool writable)
        {
            if (socket.Listener != null)
            {
                readSequence = socket.Listener.ReadEvents;
                writeSequence = 0;
                writable = false;
                return;
            }
            if (socket.Connection != null)
            {
                readSequence = socket.Connection.ReadEvents;
                writeSequence = socket.Connection.WriteEvents;
                writable = socket.Connection.IsWritable;
                return;
            }
            readSequence = socket.Endpoint?.Arrivals ?? 0;
            writeSequence = 0;
            writable = !socket.Stream;              // an unconnected stream socket has nothing to write to
        }

        [RuntimeExport("SystemNative_CreateSocketEventPort")]
        private static int CreateSocketEventPort(nint* port)
        {
            lock (s_lock)
            {
                long handle = s_nextEventPort++;
                s_eventPorts.Add(handle, new EventPort());
                *port = (nint)handle;
            }
            return 0;
        }

        [RuntimeExport("SystemNative_CloseSocketEventPort")]
        private static int CloseSocketEventPort(nint port)
        {
            lock (s_lock)
                return s_eventPorts.Remove(port) ? 0 : Errno.EBADF;
        }

        [RuntimeExport("SystemNative_CreateSocketEventBuffer")]
        private static int CreateSocketEventBuffer(int count, SocketEvent** buffer)
        {
            *buffer = (SocketEvent*)NativeHeap.AllocateZeroed((ulong)(count * sizeof(SocketEvent)));
            return *buffer == null ? Errno.ENOSPC : 0;
        }

        [RuntimeExport("SystemNative_FreeSocketEventBuffer")]
        private static int FreeSocketEventBuffer(SocketEvent* buffer)
        {
            NativeHeap.Free(buffer);
            return 0;
        }

        [RuntimeExport("SystemNative_TryChangeSocketEventRegistration")]
        private static int TryChangeSocketEventRegistration(nint port, nint socket, int currentEvents, int newEvents, nint data)
        {
            lock (s_lock)
            {
                if (!s_eventPorts.TryGetValue(port, out EventPort eventPort))
                    return Errno.EBADF;
                if (newEvents == 0)
                {
                    eventPort.Registrations.Remove(socket);
                    return 0;
                }
                if (!eventPort.Registrations.TryGetValue(socket, out Registration registration))
                {
                    registration = new Registration();
                    eventPort.Registrations.Add(socket, registration);
                }
                if ((newEvents & EventWrite) != 0 && (registration.Events & EventWrite) == 0)
                    registration.ReportedWrite = int.MinValue;
                registration.Events = newEvents;
                registration.Data = data;
            }
            return 0;
        }

        /// <summary>Waits until at least one registered socket has news; fills up to <c>*count</c> events.</summary>
        [RuntimeExport("SystemNative_WaitForSocketEvents")]
        private static int WaitForSocketEvents(nint port, SocketEvent* buffer, int* count)
        {
            int capacity = *count;
            while (true)
            {
                int seen = Net.NetworkStack.Activity;
                int found = 0;
                lock (s_lock)
                {
                    if (!s_eventPorts.TryGetValue(port, out EventPort eventPort))
                        return Errno.EBADF;
                    foreach (KeyValuePair<long, Registration> entry in eventPort.Registrations)
                    {
                        if (found == capacity)
                            break;
                        Registration registration = entry.Value;
                        int events = 0;
                        if (s_sockets.TryGetValue(entry.Key, out Socket socket))
                        {
                            Readiness(socket, out int readSequence, out int writeSequence, out bool writable);
                            if ((registration.Events & EventRead) != 0 && readSequence != registration.ReportedRead)
                            {
                                registration.ReportedRead = readSequence;
                                events |= EventRead;
                            }
                            if ((registration.Events & EventWrite) != 0 && writable && writeSequence != registration.ReportedWrite)
                            {
                                registration.ReportedWrite = writeSequence;
                                events |= EventWrite;
                            }
                        }
                        if (events != 0)
                        {
                            buffer[found].Data = registration.Data;
                            buffer[found].Events = events;
                            found++;
                        }
                    }
                }
                if (found != 0)
                {
                    *count = found;
                    return 0;
                }
                Net.NetworkStack.Poll();
                Net.NetworkStack.WaitForActivity(seen, WaitPollMilliseconds);
            }
        }
    }
}
