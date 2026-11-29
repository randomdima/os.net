using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace OsNet.Platform
{
    /// <summary>
    /// Socket event ports, System.Native's epoll stand-in, which System.Net.Sockets' SocketAsyncEngine waits on.
    /// Edge-triggered as the engine expects (EPOLLET): a socket is reported readable once per change (data, end of
    /// stream, error) and writable once per change that leaves it writable (UDP: once after registering; TCP: connected,
    /// acknowledgments that free buffer space, or an error). A waiting port sleeps until one of its sockets changes.
    /// </summary>
    public static unsafe class SystemNativeSocketEvents
    {
        private const int EventRead = 0x01;
        private const int EventWrite = 0x02;

        /// <summary>System.Native's 16-byte entry: data, events, padding.</summary>
        [StructLayout(LayoutKind.Sequential, Size = 16)]
        public struct SocketEvent
        {
            public nint Data;
            public int Events;
        }

        private sealed class Registration(SocketDescriptor socket)
        {
            public SocketDescriptor Socket => socket;
            public int Events;
            public nint Data;
            public int ReportedRead;
            public int ReportedWrite = int.MinValue;
        }

        private sealed class EventPort : ISocketObserver
        {
            private readonly object _gate = new object();
            private bool _signalled;
            public readonly Dictionary<nint, Registration> Registrations = new Dictionary<nint, Registration>();
            public bool Closed;
            /// <summary>The isolated app whose socket engine made it; 0 for the trusted universe's, which every trusted app shares.</summary>
            public int Owner;

            public object Gate => _gate;

            /// <summary>Drops the closed socket's registrations: they would keep it, and its buffers, alive.</summary>
            public void SocketClosed(SocketDescriptor socket)
            {
                lock (_gate)
                {
                    List<nint> stale = null;
                    foreach (KeyValuePair<nint, Registration> entry in Registrations)
                    {
                        if (entry.Value.Socket == socket)
                            (stale ??= new List<nint>()).Add(entry.Key);
                    }
                    if (stale != null)
                    {
                        foreach (nint fd in stale)
                            Registrations.Remove(fd);
                    }
                }
                Notify();
            }

            public void Notify()
            {
                lock (_gate)
                {
                    _signalled = true;
                    Monitor.PulseAll(_gate);
                }
            }

            /// <summary>Fills <paramref name="buffer"/> with what changed; waits for a change when nothing has.</summary>
            public int Wait(SocketEvent* buffer, int capacity)
            {
                lock (_gate)
                {
                    while (true)
                    {
                        if (Closed)
                            return -1;
                        _signalled = false;
                        int found = Collect(buffer, capacity);
                        if (found != 0)
                            return found;
                        while (!_signalled)
                        {
                            Nucleus.ExpectWait(Nucleus.IoWait);
                            Monitor.Wait(_gate);
                        }
                    }
                }
            }

            private int Collect(SocketEvent* buffer, int capacity)
            {
                int found = 0;
                foreach (Registration registration in Registrations.Values)
                {
                    if (found == capacity)
                        break;
                    if (registration.Socket.IsClosed)
                        continue;
                    registration.Socket.Readiness(out int readSequence, out int writeSequence, out bool writable);
                    int events = 0;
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
                    if (events != 0)
                    {
                        buffer[found].Data = registration.Data;
                        buffer[found].Events = events;
                        found++;
                    }
                }
                return found;
            }
        }

        private static readonly Dictionary<nint, EventPort> s_ports = new Dictionary<nint, EventPort>();
        private static readonly Lock s_lock = new Lock();
        private static nint s_nextPort = 1;

        private static EventPort PortOf(nint port)
        {
            lock (s_lock)
                return s_ports.TryGetValue(port, out EventPort eventPort) ? eventPort : null;
        }

        /// <summary>
        /// Whether app <paramref name="id"/> runs isolated (the host's app manager answers): its universe has a socket engine
        /// of its own, whose event port is the app's, closed when it stops.
        /// </summary>
        public static System.Func<int, bool> IsIsolatedApp { get; set; }

        [AbiExport("SystemNative_CreateSocketEventPort")]
        public static int CreateSocketEventPort(nint* port)
        {
            int app = OsNet.Runtime.App.CurrentId;
            var eventPort = new EventPort { Owner = app != 0 && IsIsolatedApp?.Invoke(app) == true ? app : 0 };
            lock (s_lock)
            {
                *port = s_nextPort++;
                s_ports.Add(*port, eventPort);
            }
            return 0;
        }

        [AbiExport("SystemNative_CloseSocketEventPort")]
        public static int CloseSocketEventPort(nint port) => Close(port);

        /// <summary>Closes the event ports isolated app <paramref name="owner"/> made, waking its socket engine; how many.</summary>
        public static int CloseOwnedBy(int owner)
        {
            var owned = new List<nint>();
            lock (s_lock)
            {
                foreach (KeyValuePair<nint, EventPort> entry in s_ports)
                {
                    if (entry.Value.Owner == owner)
                        owned.Add(entry.Key);
                }
            }
            foreach (nint port in owned)
                Close(port);
            return owned.Count;
        }

        private static int Close(nint port)
        {
            EventPort eventPort;
            lock (s_lock)
            {
                if (!s_ports.Remove(port, out eventPort))
                    return Errno.EBADF;
            }
            lock (eventPort.Gate)
            {
                eventPort.Closed = true;
                foreach (Registration registration in eventPort.Registrations.Values)
                    registration.Socket.RemoveObserver(eventPort);
                eventPort.Registrations.Clear();
            }
            eventPort.Notify();
            return 0;
        }

        [AbiExport("SystemNative_CreateSocketEventBuffer")]
        public static int CreateSocketEventBuffer(int count, SocketEvent** buffer)
        {
            *buffer = (SocketEvent*)NativeMemory.AllocZeroed((nuint)(count * sizeof(SocketEvent)));
            return *buffer == null ? Errno.ENOSPC : 0;
        }

        [AbiExport("SystemNative_FreeSocketEventBuffer")]
        public static int FreeSocketEventBuffer(SocketEvent* buffer)
        {
            NativeMemory.Free(buffer);
            return 0;
        }

        /// <summary>Sockets only, as epoll refuses regular files (EPERM).</summary>
        [AbiExport("SystemNative_TryChangeSocketEventRegistration")]
        public static int TryChangeSocketEventRegistration(nint port, nint fd, int currentEvents, int newEvents, nint data)
        {
            EventPort eventPort = PortOf(port);
            if (eventPort == null)
                return Errno.EBADF;
            Descriptor descriptor = SystemAbi.Descriptors.Get(fd);
            if (descriptor is not SocketDescriptor socket)
                return descriptor == null ? Errno.EBADF : Errno.EPERM;
            lock (eventPort.Gate)
            {
                if (newEvents == 0)
                {
                    eventPort.Registrations.Remove(fd);
                    socket.RemoveObserver(eventPort);
                    return 0;
                }
                if (!eventPort.Registrations.TryGetValue(fd, out Registration registration))
                {
                    registration = new Registration(socket);
                    eventPort.Registrations.Add(fd, registration);
                    socket.AddObserver(eventPort);
                }
                if ((newEvents & EventWrite) != 0 && (registration.Events & EventWrite) == 0)
                    registration.ReportedWrite = int.MinValue;
                registration.Events = newEvents;
                registration.Data = data;
            }
            eventPort.Notify();
            return 0;
        }

        /// <summary>Waits until at least one registered socket has news; fills up to <c>*count</c> events.</summary>
        [AbiExport("SystemNative_WaitForSocketEvents")]
        public static int WaitForSocketEvents(nint port, SocketEvent* buffer, int* count)
        {
            EventPort eventPort = PortOf(port);
            if (eventPort == null)
                return Errno.EBADF;
            int found = eventPort.Wait(buffer, *count);
            if (found < 0)
                return Errno.EBADF;
            *count = found;
            return 0;
        }
    }
}
