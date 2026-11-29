using System;
using System.Collections.Generic;
using System.Threading;
using OsNet.Network;
using OsNet.Storage;

namespace OsNet.Platform
{
    /// <summary>Told when a socket's readiness may have changed: an event port or a poll waiting on it.</summary>
    internal interface ISocketObserver
    {
        /// <summary>Must not block.</summary>
        void Notify();

        /// <summary>The socket closed: forget it. Must not block on the socket.</summary>
        void SocketClosed(SocketDescriptor socket);
    }

    /// <summary>
    /// An IPv4 socket over <see cref="SystemNetwork"/>: a UDP endpoint, or a TCP connection or listener once it has one.
    /// Blocking calls sleep on the endpoint until the stack signals a change, with no polling; event ports and polls
    /// observe it. Results are 0 or an errno, as the socket ABI returns them.
    /// </summary>
    public sealed class SocketDescriptor : Descriptor, IEndpointObserver
    {
        private const int ConnectTimeoutMilliseconds = 75_000;

        private readonly NetworkStack _stack;
        private readonly Lock _lock = new Lock();
        private readonly List<ISocketObserver> _observers = new List<ISocketObserver>();
        private volatile bool _closed;

        public SocketDescriptor(NetworkStack stack, bool stream)
        {
            _stack = stack;
            Stream = stream;
        }

        private SocketDescriptor(NetworkStack stack, TcpConnection accepted)
            : this(stack, stream: true)
        {
            Connection = accepted;
            PeerAddress = accepted.RemoteAddress;
            PeerPort = accepted.RemotePort;
            accepted.Observer = this;
        }

        public bool Stream { get; }
        public TcpConnection Connection { get; private set; }
        public TcpListener Listener { get; private set; }
        public UdpEndpoint Endpoint { get; private set; }
        public uint PeerAddress { get; private set; }
        public ushort PeerPort { get; private set; }
        public int ReceiveTimeoutMilliseconds { get; set; } = Timeout.Infinite;
        public int SendTimeoutMilliseconds { get; set; } = Timeout.Infinite;
        public bool NonBlocking { get; set; }
        public bool IsClosed => _closed;

        /// <summary>The address a stream socket was bound to, for <see cref="Listen"/> and the socket's name.</summary>
        private uint _boundAddress;
        private ushort _boundPort;

        // ---- set-up ----

        public int Bind(uint address, ushort port)
        {
            if (address != IPv4.Any && !IPv4.IsLoopback(address) && address != _stack.Address)
                return Errno.EADDRNOTAVAIL;
            if (!Stream)
                return EnsureBound(address, port);
            if (Connection != null || Listener != null)
                return Errno.EINVAL;
            _boundAddress = address;
            _boundPort = port;              // claimed by Listen; a connecting socket takes an ephemeral port
            return 0;
        }

        /// <summary>Binds a datagram socket on first use: an explicit bind, a connect or the first send.</summary>
        private int EnsureBound(uint address, ushort port)
        {
            lock (_lock)
            {
                if (Endpoint != null)
                    return port == 0 || port == Endpoint.Port ? 0 : Errno.EINVAL;
                UdpEndpoint endpoint = _stack.BindUdp(address, port);
                if (endpoint == null)
                    return Errno.EADDRINUSE;
                endpoint.Observer = this;
                Endpoint = endpoint;
            }
            Notify();
            return 0;
        }

        public int Connect(uint address, ushort port)
        {
            if (!Stream)
            {
                PeerAddress = address;
                PeerPort = port;
                return EnsureBound(IPv4.Any, 0);
            }
            if (Connection != null)
                return Connection.State == TcpState.SynSent ? Errno.EALREADY : Errno.EISCONN;
            if (Listener != null)
                return Errno.EINVAL;
            TcpConnection connection = _stack.Connect(address, port, out int error);
            if (connection == null)
                return error;
            PeerAddress = address;
            PeerPort = port;
            connection.Observer = this;
            Connection = connection;
            Notify();
            if (NonBlocking)
                return Errno.EINPROGRESS;           // completion shows as write readiness, then the socket's error option
            long deadline = Environment.TickCount64 + ConnectTimeoutMilliseconds;
            while (true)
            {
                int seen = connection.Version;
                if (connection.State != TcpState.SynSent)
                    return connection.Error;
                if (_closed)
                    return Errno.EBADF;
                if (!Await(connection, seen, deadline))
                    return Errno.ETIMEDOUT;
            }
        }

        public int Listen(int backlog)
        {
            if (!Stream)
                return Errno.ENOTSUP;
            if (Connection != null)
                return Errno.EISCONN;
            if (Listener != null)
                return 0;
            TcpListener listener = _stack.Listen(_boundPort, backlog);
            if (listener == null)
                return Errno.EADDRINUSE;
            listener.Observer = this;
            Listener = listener;
            Notify();
            return 0;
        }

        /// <summary>The next connection on a listening socket, waiting for one unless non-blocking.</summary>
        public int Accept(out SocketDescriptor accepted)
        {
            accepted = null;
            TcpListener listener = Listener;
            if (listener == null)
                return Errno.EINVAL;
            while (true)
            {
                int seen = listener.Version;
                if (_closed || listener.IsClosed)
                    return Errno.EBADF;
                TcpConnection connection = _stack.Accept(listener);
                if (connection != null)
                {
                    accepted = new SocketDescriptor(_stack, connection);
                    return 0;
                }
                if (NonBlocking || !Await(listener, seen, long.MaxValue))
                    return Errno.EAGAIN;
            }
        }

        public int Shutdown(int how)
        {
            if (Connection == null)
                return Stream ? Errno.ENOTCONN : 0;
            if (how != 0)                           // SHUT_WR or SHUT_RDWR send our FIN; receiving needs nothing
                _stack.Shutdown(Connection);
            return 0;
        }

        // ---- data ----

        public override int Read(Span<byte> destination)
        {
            int error = Receive(destination, peek: false, dontWait: false, out int received, out _, out _, out _);
            return error == 0 ? received : -error;
        }

        public override int Write(ReadOnlySpan<byte> source)
        {
            int error = Send(source, hasDestination: false, 0, 0, out int sent);
            return error == 0 ? sent : -error;
        }

        /// <summary>
        /// Received bytes (0 at end of stream), or EAGAIN when there are none and the socket is non-blocking or timed out.
        /// For a datagram socket, the datagram's sender and whether it was longer than <paramref name="destination"/>.
        /// </summary>
        /// <param name="peek">MSG_PEEK: copy without taking. The BCL turns every zero-byte read into a one-byte peek.</param>
        public int Receive(Span<byte> destination, bool peek, bool dontWait, out int received, out uint source, out ushort sourcePort, out bool truncated)
        {
            received = 0;
            source = PeerAddress;
            sourcePort = PeerPort;
            truncated = false;
            int timeout = NonBlocking || dontWait ? 0 : ReceiveTimeoutMilliseconds;
            long deadline = timeout < 0 ? long.MaxValue : Environment.TickCount64 + timeout;
            if (!Stream)
            {
                int error = EnsureBound(IPv4.Any, 0);
                if (error != 0)
                    return error;
                UdpEndpoint endpoint = Endpoint;
                while (true)
                {
                    int seen = endpoint.Version;
                    if (_closed)
                        return Errno.EBADF;
                    int copied = _stack.ReceiveUdp(endpoint, destination, peek, out source, out sourcePort, out int length);
                    if (copied >= 0)
                    {
                        received = copied;
                        truncated = copied < length;
                        return 0;
                    }
                    if (!Await(endpoint, seen, deadline))
                        return Errno.EAGAIN;
                }
            }

            TcpConnection connection = Connection;
            if (connection == null)
                return Errno.ENOTCONN;
            while (true)
            {
                int seen = connection.Version;
                if (_closed)
                    return Errno.EBADF;
                if (connection.IsReadable)
                    break;
                if (!Await(connection, seen, deadline))
                    return Errno.EAGAIN;
            }
            if (destination.IsEmpty)
            {
                // A zero-byte read waits for data without taking any (SocketsHttpHandler, SslStream): as on Linux it
                // succeeds once the socket is readable, and the edge already reported must not be waited for again.
                return connection.Available == 0 && !connection.FinReceived && connection.Error != 0 ? connection.Error : 0;
            }
            received = _stack.Receive(connection, destination, peek);
            if (received == 0 && !connection.FinReceived && connection.Error != 0)
                return connection.Error;
            return received == 0 && !connection.IsAtEnd ? Errno.EAGAIN : 0;
        }

        /// <summary>Sends <paramref name="data"/>: a stream waits for buffer space unless non-blocking; a datagram goes out whole or not at all.</summary>
        public int Send(ReadOnlySpan<byte> data, bool hasDestination, uint destination, ushort destinationPort, out int sent)
        {
            sent = 0;
            if (!Stream)
            {
                uint address = hasDestination ? destination : PeerAddress;
                ushort port = hasDestination ? destinationPort : PeerPort;
                if (port == 0)
                    return Errno.ENOTCONN;
                int error = EnsureBound(IPv4.Any, 0);
                if (error != 0)
                    return error;
                error = _stack.SendUdp(Endpoint, address, port, data);
                if (error == 0)
                    sent = data.Length;
                return error;
            }

            TcpConnection connection = Connection;
            if (connection == null)
                return Errno.ENOTCONN;
            long deadline = SendTimeoutMilliseconds < 0 ? long.MaxValue : Environment.TickCount64 + SendTimeoutMilliseconds;
            while (true)
            {
                int seen = connection.Version;
                if (_closed)
                    return Errno.EBADF;
                int accepted = _stack.Send(connection, data.Slice(sent));
                if (accepted < 0)
                    return sent != 0 ? 0 : -accepted;
                sent += accepted;
                if (sent == data.Length || NonBlocking)
                    break;
                if (accepted == 0 && !Await(connection, seen, deadline))
                    break;                          // the send timeout: report what went
            }
            return sent == 0 && data.Length != 0 ? Errno.EAGAIN : 0;
        }

        /// <summary>Bytes a read would return now: queued stream bytes, or the next datagram's length.</summary>
        public int Available => Connection != null ? Connection.Available : Endpoint != null ? _stack.NextDatagramLength(Endpoint) : 0;

        /// <summary>The error that ended the connection, or 0 (SO_ERROR).</summary>
        public int Error => Connection?.Error ?? 0;

        public (uint Address, ushort Port) LocalEndpoint
            => Connection != null ? (Connection.LocalAddress, Connection.LocalPort)
               : Listener != null ? (_boundAddress, Listener.LocalPort)
               : Endpoint != null ? (Endpoint.LocalAddress, Endpoint.Port)
               : (_boundAddress, _boundPort);

        /// <summary>Waits for the endpoint to change from <paramref name="seen"/>, until <paramref name="deadline"/> (TickCount64; MaxValue: forever).</summary>
        private static bool Await(NetEndpoint endpoint, int seen, long deadline)
        {
            int remaining = Timeout.Infinite;
            if (deadline != long.MaxValue)
            {
                remaining = (int)Math.Clamp(deadline - Environment.TickCount64, 0, int.MaxValue);
                if (remaining == 0)
                    return false;
            }
            Nucleus.ExpectWait(Nucleus.IoWait);
            return endpoint.WaitForChange(seen, remaining);
        }

        // ---- readiness ----

        /// <summary>Change counters for edge-triggered readiness (event ports), and whether the socket can be written now.</summary>
        internal void Readiness(out int readSequence, out int writeSequence, out bool writable)
        {
            if (Listener != null)
            {
                (readSequence, writeSequence, writable) = (Listener.ReadEvents, 0, false);
                return;
            }
            if (Connection != null)
            {
                (readSequence, writeSequence, writable) = (Connection.ReadEvents, Connection.WriteEvents, Connection.IsWritable);
                return;
            }
            readSequence = Endpoint?.ReadEvents ?? 0;
            writeSequence = 0;
            writable = !Stream;                     // an unconnected stream socket has nothing to write to
        }

        public override short Poll()
        {
            if (_closed)
                return PollNval;
            if (!Stream)
                return (short)(PollOut | (Endpoint != null && Endpoint.IsReadable ? PollIn : 0));
            if (Listener != null)
                return Listener.IsReadable ? PollIn : (short)0;
            TcpConnection connection = Connection;
            if (connection == null)
                return PollOut;
            short state = 0;
            if (connection.IsReadable)
                state |= PollIn;
            if (connection.IsWritable)
                state |= PollOut;
            if (connection.Error != 0)
                state |= PollErr;
            if (connection.IsAtEnd)
                state |= PollHup;
            return state;
        }

        internal void AddObserver(ISocketObserver observer)
        {
            lock (_lock)
            {
                if (!_observers.Contains(observer))
                    _observers.Add(observer);
            }
        }

        internal void RemoveObserver(ISocketObserver observer)
        {
            lock (_lock)
                _observers.Remove(observer);
        }

        void IEndpointObserver.OnChanged(NetEndpoint endpoint) => Notify();

        private void Notify()
        {
            ISocketObserver[] observers;
            lock (_lock)
            {
                if (_observers.Count == 0)
                    return;
                observers = _observers.ToArray();
            }
            foreach (ISocketObserver observer in observers)
                observer.Notify();
        }

        // ---- descriptor ----

        public override void Describe(out int type, out VfsNode node)
        {
            type = TypeSocket;
            node = null;
        }

        /// <summary>Releases the endpoint: a TCP connection finishes closing on its own, listeners reset what they hold.</summary>
        public override int Close()
        {
            _closed = true;
            if (Connection != null)
                _stack.Close(Connection);
            if (Listener != null)
                _stack.Close(Listener);
            if (Endpoint != null)
                _stack.Close(Endpoint);
            ((NetEndpoint)Connection ?? (NetEndpoint)Listener ?? Endpoint)?.Wake();      // threads blocked on it see the close
            Notify();
            ISocketObserver[] observers;
            lock (_lock)
            {
                observers = _observers.ToArray();
                _observers.Clear();
            }
            foreach (ISocketObserver observer in observers)
                observer.SocketClosed(this);
            return 0;
        }
    }
}
