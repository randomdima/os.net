using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime;
using OsNet.Kernel.Net;

namespace OsNet.Kernel.Platform
{
    /// <summary>
    /// The socket part of the BCL's OS ABI (<c>SystemNative_*</c> in System.Native's pal_networking.c), over
    /// <see cref="NetworkStack"/> and <see cref="Tcp"/>: IPv4 UDP and TCP sockets (TCP clients and listeners). Sockets are
    /// created, read, written and closed through the host's descriptor table (<c>OsNetNet_*</c>); the calls only sockets
    /// have bind here directly. Socket calls return a PAL error code (0: success)
    /// rather than -1 and errno. Socket addresses use Linux's <c>sockaddr_in</c> layout, which only these functions
    /// read and write (CoreLib's SocketAddressPal goes through them).
    /// </summary>
    internal static unsafe partial class SystemNativeSockets
    {
        // System.Net.Sockets values, which the PAL passes through.
        private const int AddressFamilyInterNetwork = 2;
        private const int AddressFamilyInterNetworkV6 = 23;
        private const int SocketTypeStream = 1;
        private const int SocketTypeDgram = 2;
        private const int ProtocolTcp = 6;
        private const int ProtocolUdp = 17;
        private const int ConnectTimeoutMilliseconds = 75_000;
        private const int SocketFlagsPeek = 0x2;


        // Linux sockaddr_in: family (AF_INET = 2), port (big-endian), address, 8 bytes of zero.
        private const int SockaddrInBytes = 16;
        private const int SockaddrIn6Bytes = 28;
        private const ushort LinuxAfInet = 2;
        private const ushort LinuxAfInet6 = 10;

        private sealed class Socket
        {
            public bool Stream;
            public Tcp.Connection Connection;
            public Tcp.Listener Listener;
            /// <summary>The port a stream socket was bound to, for <see cref="Listen"/>.</summary>
            public ushort BoundPort;
            public NetworkStack.UdpEndpoint Endpoint;
            public uint PeerAddress;
            public ushort PeerPort;
            public int ReceiveTimeoutMilliseconds = -1;
            public bool NonBlocking;
        }

        private struct MessageHeader
        {
            public byte* SocketAddress;
            public IOVector* IOVectors;
            public byte* ControlBuffer;
            public int SocketAddressLen;
            public int IOVectorCount;
            public int ControlBufferLen;
            public int Flags;
        }

        private struct IOVector
        {
            public byte* Base;
            public nuint Count;
        }

        private static readonly Dictionary<nint, Socket> s_sockets = new Dictionary<nint, Socket>();

        private static Socket SocketOf(nint fd)
        {
            lock (s_lock)
                return s_sockets.TryGetValue(fd, out Socket socket) ? socket : null;
        }

        private static bool CloseSocket(nint fd)
        {
            Socket socket;
            lock (s_lock)
            {
                if (!s_sockets.Remove(fd, out socket))
                    return false;
            }
            if (socket.Endpoint != null)
                NetworkStack.UnbindUdp(socket.Endpoint);
            if (socket.Connection != null)
                Tcp.Close(socket.Connection);
            if (socket.Listener != null)
                Tcp.StopListening(socket.Listener);
            return true;
        }

        /// <summary>Waits until <paramref name="done"/> holds or the time is up (false); rechecked whenever the network handles frames.</summary>
        private static bool WaitUntil(Func<bool> done, int timeoutMilliseconds)
        {
            ulong deadline = timeoutMilliseconds < 0 ? ulong.MaxValue : Time.Tsc.NanosecondsSinceBoot + (ulong)timeoutMilliseconds * 1_000_000;
            while (true)
            {
                int seen = NetworkStack.Activity;
                if (done())
                    return true;
                ulong now = Time.Tsc.NanosecondsSinceBoot;
                if (now >= deadline)
                    return false;
                NetworkStack.Poll();
                if (done())
                    return true;
                NetworkStack.WaitForActivity(seen, Math.Min(10, (deadline - now) / 1_000_000 + 1));
            }
        }

        /// <summary>OsNetNet_Socket: SystemNative_Socket under descriptor number <paramref name="fd"/>, which the host's table chose.</summary>
        public static int Open(nint fd, int addressFamily, int socketType, int protocolType)
        {
            if (addressFamily != AddressFamilyInterNetwork)
                return Errno.EAFNOSUPPORT;
            bool stream = socketType == SocketTypeStream && protocolType is ProtocolTcp or 0;
            bool datagram = socketType == SocketTypeDgram && protocolType is ProtocolUdp or 0;
            if (!stream && !datagram)
                return Errno.EPROTONOSUPPORT;
            lock (s_lock)
            {
                if (!s_sockets.TryAdd(fd, new Socket { Stream = stream }))
                    return Errno.EBADF;
            }
            return 0;
        }

        /// <summary>OsNetNet_Read: read(2) on a socket; -1 with errno on failure.</summary>
        public static int Read(nint fd, byte* buffer, int count)
        {
            int received;
            int error = Receive(fd, buffer, count, 0, &received);
            return error == 0 ? received : Fail(error);
        }

        /// <summary>OsNetNet_Write: write(2) on a socket; -1 with errno on failure.</summary>
        public static int Write(nint fd, byte* buffer, int count)
        {
            int sent;
            int error = Send(fd, buffer, count, 0, &sent);
            return error == 0 ? sent : Fail(error);
        }

        /// <summary>OsNetNet_Close: 0, or -1 with EBADF.</summary>
        public static int Close(nint fd) => CloseSocket(fd) ? 0 : Fail(Errno.EBADF);

        [RuntimeExport("SystemNative_GetSocketType")]
        private static int GetSocketType(nint fd, int* addressFamily, int* socketType, int* protocolType, int* isListening)
        {
            if (SocketOf(fd) == null)
                return Errno.EBADF;
            Socket socket = SocketOf(fd);
            *addressFamily = AddressFamilyInterNetwork;
            *socketType = socket.Stream ? SocketTypeStream : SocketTypeDgram;
            *protocolType = socket.Stream ? ProtocolTcp : ProtocolUdp;
            *isListening = socket.Listener != null ? 1 : 0;
            return 0;
        }

        /// <summary>Binds on first use: an explicit Bind, or the first send.</summary>
        private static int EnsureBound(Socket socket, ushort port)
        {
            if (socket.Endpoint != null)
                return port == 0 || port == socket.Endpoint.Port ? 0 : Errno.EINVAL;
            socket.Endpoint = NetworkStack.BindUdp(port);
            return socket.Endpoint == null ? Errno.EADDRINUSE : 0;
        }

        [RuntimeExport("SystemNative_Bind")]
        private static int Bind(nint fd, int protocolType, byte* address, int addressLength)
        {
            Socket socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            if (!ReadSockaddr(address, addressLength, out _, out ushort port))
                return Errno.EINVAL;
            if (!socket.Stream)
                return EnsureBound(socket, port);
            if (socket.Connection != null || socket.Listener != null)
                return Errno.EINVAL;
            socket.BoundPort = port;            // claimed by Listen; a connecting socket takes an ephemeral port
            return 0;
        }

        [RuntimeExport("SystemNative_Connect")]
        private static int Connect(nint fd, byte* address, int addressLength)
        {
            Socket socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            if (!ReadSockaddr(address, addressLength, out socket.PeerAddress, out socket.PeerPort))
                return Errno.EINVAL;
            if (!socket.Stream)
                return EnsureBound(socket, 0);
            if (socket.Connection != null)
                return socket.Connection.State == Tcp.TcpState.SynSent ? Errno.EALREADY : Errno.EISCONN;
            if (!NetworkStack.IsAvailable || NetworkStack.Address == 0)
                return Errno.EHOSTUNREACH;
            Tcp.Connection connection = Tcp.Connect(socket.PeerAddress, socket.PeerPort);
            socket.Connection = connection;
            if (socket.NonBlocking)
                return Errno.EINPROGRESS;                 // completion shows as write readiness, then GetSocketErrorOption
            if (!WaitUntil(() => connection.State != Tcp.TcpState.SynSent, ConnectTimeoutMilliseconds))
                return Tcp.ETIMEDOUT;
            return connection.Error;
        }

        [RuntimeExport("SystemNative_SendMessage")]
        private static int SendMessage(nint fd, MessageHeader* header, int flags, long* sent)
        {
            Socket socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            if (socket.Stream)
                return SendStream(socket, Gather(header), sent);
            uint address = socket.PeerAddress;
            ushort port = socket.PeerPort;
            if (header->SocketAddress != null && header->SocketAddressLen != 0
                && !ReadSockaddr(header->SocketAddress, header->SocketAddressLen, out address, out port))
                return Errno.EINVAL;
            if (port == 0)
                return Errno.ENOTCONN;
            int error = EnsureBound(socket, 0);
            if (error != 0)
                return error;
            byte[] payload = Gather(header);
            if (!NetworkStack.SendUdpTo(address, socket.Endpoint.Port, port, payload))
                return Errno.EHOSTUNREACH;
            *sent = payload.Length;
            return 0;
        }

        [RuntimeExport("SystemNative_Send")]
        private static int Send(nint fd, byte* buffer, int length, int flags, int* sent)
        {
            IOVector vector = new IOVector { Base = buffer, Count = (nuint)length };
            MessageHeader header = default;
            header.IOVectors = &vector;
            header.IOVectorCount = 1;
            long count;
            int error = SendMessage(fd, &header, flags, &count);
            *sent = (int)count;
            return error;
        }

        // SocketFlags as the PAL passes them (pal_networking.h).
        private const int MessagePeek = 0x0002;
        private const int MessageTruncated = 0x0100;
        private const int MessageDontWait = 0x1000;

        [RuntimeExport("SystemNative_ReceiveMessage")]
        private static int ReceiveMessage(nint fd, MessageHeader* header, int flags, long* received)
        {
            Socket socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            if ((flags & ~(MessagePeek | MessageDontWait)) != 0)
                return Errno.ENOTSUP;
            if (socket.Stream)
                return ReceiveStream(socket, header, (flags & MessagePeek) != 0, (flags & MessageDontWait) != 0, received);
            if ((flags & MessagePeek) != 0)
                return Errno.ENOTSUP;                                  // datagram peek: not supported yet
            int error = EnsureBound(socket, 0);
            if (error != 0)
                return error;
            int timeout = socket.NonBlocking || (flags & MessageDontWait) != 0 ? 0 : socket.ReceiveTimeoutMilliseconds;
            if (!socket.Endpoint.TryReceive(timeout, out uint address, out ushort port, out byte[] data))
                return Errno.EAGAIN;
            int copied = Scatter(header, data);
            if (header->SocketAddress != null && header->SocketAddressLen >= SockaddrInBytes)
            {
                WriteSockaddr(header->SocketAddress, address, port);
                header->SocketAddressLen = SockaddrInBytes;
            }
            header->Flags = copied < data.Length ? MessageTruncated : 0;
            header->ControlBufferLen = 0;
            *received = copied;
            return 0;
        }

        [RuntimeExport("SystemNative_Receive")]
        private static int Receive(nint fd, byte* buffer, int length, int flags, int* received)
        {
            IOVector vector = new IOVector { Base = buffer, Count = (nuint)length };
            MessageHeader header = default;
            header.IOVectors = &vector;
            header.IOVectorCount = 1;
            long count;
            int error = ReceiveMessage(fd, &header, flags, &count);
            *received = (int)count;
            return error;
        }

        private static int SendStream(Socket socket, byte[] data, long* sent)
        {
            Tcp.Connection connection = socket.Connection;
            if (connection == null)
                return Errno.ENOTCONN;
            int done = 0;
            while (true)
            {
                int accepted = Tcp.Send(connection, data.AsSpan(done));
                if (accepted < 0)
                    return connection.Error != 0 ? connection.Error : Errno.EPIPE;
                done += accepted;
                if (done == data.Length || socket.NonBlocking)
                    break;
                int seen = NetworkStack.Activity;      // the send buffer is full: wait for acknowledgments
                NetworkStack.Poll();
                NetworkStack.WaitForActivity(seen, 10);
            }
            if (done == 0 && data.Length != 0)
                return Errno.EAGAIN;
            *sent = done;
            return 0;
        }

        /// <summary>Received bytes; 0 at end of stream; Errno.EAGAIN when none and non-blocking or timed out.</summary>
        /// <param name="peek">MSG_PEEK: copy without taking. The BCL turns every zero-byte read into a one-byte peek.</param>
        private static int ReceiveStream(Socket socket, MessageHeader* header, bool peek, bool dontWait, long* received)
        {
            Tcp.Connection connection = socket.Connection;
            if (connection == null)
                return Errno.ENOTCONN;
            int timeout = socket.NonBlocking || dontWait ? 0 : socket.ReceiveTimeoutMilliseconds;
            WaitUntil(() => connection.IsReadable, timeout);
            long requested = 0;
            for (int i = 0; i < header->IOVectorCount; i++)
                requested += (long)header->IOVectors[i].Count;
            if (requested == 0)
            {
                // A zero-byte read waits for data without taking any (SocketsHttpHandler, SslStream): as on Linux it
                // succeeds once the socket is readable, and the edge already reported must not be waited for again.
                if (!connection.IsReadable)
                    return Errno.EAGAIN;
                if (connection.Received.Count == 0 && !connection.FinReceived && connection.Error != 0)
                    return connection.Error;
                header->Flags = 0;
                header->SocketAddressLen = 0;
                *received = 0;
                return 0;
            }
            long total = 0;
            for (int i = 0; i < header->IOVectorCount; i++)
            {
                IOVector vector = header->IOVectors[i];
                var destination = new Span<byte>(vector.Base, (int)vector.Count);
                int count = peek ? Tcp.Peek(connection, destination) : Tcp.Receive(connection, destination);
                total += count;
                if (count < (int)vector.Count || peek)
                    break;
            }
            if (total == 0 && !connection.FinReceived)
            {
                if (connection.Error != 0)
                    return connection.Error;
                return Errno.EAGAIN;
            }
            header->Flags = 0;
            header->SocketAddressLen = 0;
            *received = total;
            return 0;
        }

        [RuntimeExport("SystemNative_GetSocketErrorOption")]
        private static int GetSocketErrorOption(nint fd, int* error)
        {
            Socket socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            *error = socket.Connection?.Error ?? 0;
            return 0;
        }

        [RuntimeExport("SystemNative_SetLingerOption")]
        private static int SetLingerOption(nint fd, void* option) => SocketOf(fd) != null ? 0 : Errno.EBADF;

        [RuntimeExport("SystemNative_GetLingerOption")]
        private static int GetLingerOption(nint fd, int* option)
        {
            if (SocketOf(fd) == null)
                return Errno.EBADF;
            option[0] = 0;
            option[1] = 0;
            return 0;
        }

        [RuntimeExport("SystemNative_Listen")]
        private static int Listen(nint fd, int backlog)
        {
            Socket socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            if (!socket.Stream)
                return Errno.ENOTSUP;
            if (socket.Connection != null)
                return Errno.EISCONN;
            if (socket.Listener != null)
                return 0;
            socket.Listener = Tcp.Listen(socket.BoundPort, backlog);
            return socket.Listener == null ? Errno.EADDRINUSE : 0;
        }

        /// <summary>OsNetNet_Accept: SystemNative_Accept, the new connection under <paramref name="acceptedFd"/>, which the host's table chose.</summary>
        public static int Accept(nint fd, byte* address, int* addressLength, nint acceptedFd)
        {
            Socket socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            Tcp.Listener listener = socket.Listener;
            if (listener == null)
                return Errno.EINVAL;
            Tcp.Connection connection = null;
            WaitUntil(() => (connection = Tcp.Accept(listener)) != null, socket.NonBlocking ? 0 : -1);
            if (connection == null)
                return Errno.EAGAIN;
            var accepted = new Socket { Stream = true, Connection = connection, PeerAddress = connection.RemoteAddress, PeerPort = connection.RemotePort };
            lock (s_lock)
            {
                if (!s_sockets.TryAdd(acceptedFd, accepted))
                {
                    Tcp.Close(connection);
                    return Errno.EBADF;
                }
            }
            if (address != null && addressLength != null && *addressLength >= SockaddrInBytes)
            {
                WriteSockaddr(address, connection.RemoteAddress, connection.RemotePort);
                *addressLength = SockaddrInBytes;
            }
            return 0;
        }

#pragma warning disable CS0649 // written by the caller (Interop.Sys.PollEvent)
        private struct PollEvent
        {
            public int FileDescriptor;
            public short Events;
            public short TriggeredEvents;
        }
#pragma warning restore CS0649

        private const short PollIn = 0x1;
        private const short PollOut = 0x4;
        private const short PollErr = 0x8;
        private const short PollHup = 0x10;
        private const short PollNval = 0x20;

        /// <summary>poll(2) over sockets: which of the requested events hold now, waiting up to <paramref name="timeout"/> ms (-1: forever).</summary>
        [RuntimeExport("SystemNative_Poll")]
        private static int Poll(PollEvent* events, uint count, int timeout, uint* triggered)
        {
            uint ready = 0;
            WaitUntil(() =>
            {
                ready = 0;
                for (uint i = 0; i < count; i++)
                {
                    short now = SocketPollState(events[i].FileDescriptor);
                    events[i].TriggeredEvents = (short)(now & (events[i].Events | PollErr | PollHup | PollNval));
                    if (events[i].TriggeredEvents != 0)
                        ready++;
                }
                return ready != 0;
            }, timeout);
            *triggered = ready;
            return 0;
        }

        private static short SocketPollState(int fd)
        {
            Socket socket = SocketOf(fd);
            if (socket == null)
                return PollNval;
            if (!socket.Stream)
                return (short)(PollOut | (socket.Endpoint != null && socket.Endpoint.NextLength != 0 ? PollIn : 0));
            if (socket.Listener != null)
                return socket.Listener.IsReadable ? PollIn : (short)0;
            Tcp.Connection connection = socket.Connection;
            if (connection == null)
                return PollOut;
            short state = 0;
            if (connection.IsReadable)
                state |= PollIn;
            if (connection.IsWritable)
                state |= PollOut;
            if (connection.Error != 0)
                state |= PollErr;
            if (connection.FinReceived || connection.State == Tcp.TcpState.Closed)
                state |= PollHup;
            return state;
        }

        private static byte[] Gather(MessageHeader* header)
        {
            long total = 0;
            for (int i = 0; i < header->IOVectorCount; i++)
                total += (long)header->IOVectors[i].Count;
            var payload = new byte[total];
            int offset = 0;
            for (int i = 0; i < header->IOVectorCount; i++)
            {
                IOVector vector = header->IOVectors[i];
                new ReadOnlySpan<byte>(vector.Base, (int)vector.Count).CopyTo(payload.AsSpan(offset));
                offset += (int)vector.Count;
            }
            return payload;
        }

        private static int Scatter(MessageHeader* header, byte[] data)
        {
            int offset = 0;
            for (int i = 0; i < header->IOVectorCount && offset < data.Length; i++)
            {
                IOVector vector = header->IOVectors[i];
                int chunk = Math.Min((int)vector.Count, data.Length - offset);
                data.AsSpan(offset, chunk).CopyTo(new Span<byte>(vector.Base, chunk));
                offset += chunk;
            }
            return offset;
        }

        [RuntimeExport("SystemNative_GetSockName")]
        private static int GetSockName(nint fd, byte* address, int* addressLength)
        {
            Socket socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            if (*addressLength < SockaddrInBytes)
                return Errno.EINVAL;
            WriteSockaddr(address, NetworkStack.Address, socket.Connection?.LocalPort ?? socket.Listener?.LocalPort ?? socket.Endpoint?.Port ?? socket.BoundPort);
            *addressLength = SockaddrInBytes;
            return 0;
        }

        [RuntimeExport("SystemNative_GetPeerName")]
        private static int GetPeerName(nint fd, byte* address, int* addressLength)
        {
            Socket socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            if (socket.PeerPort == 0)
                return Errno.ENOTCONN;
            if (*addressLength < SockaddrInBytes)
                return Errno.EINVAL;
            WriteSockaddr(address, socket.PeerAddress, socket.PeerPort);
            *addressLength = SockaddrInBytes;
            return 0;
        }

        /// <summary>Options are accepted and have no effect (buffer sizes, reuse, broadcast, ...).</summary>
        [RuntimeExport("SystemNative_SetSockOpt")]
        private static int SetSockOpt(nint fd, int level, int name, byte* value, int length) => SocketOf(fd) != null ? 0 : Errno.EBADF;

        [RuntimeExport("SystemNative_GetSockOpt")]
        private static int GetSockOpt(nint fd, int level, int name, byte* value, int* length)
        {
            if (SocketOf(fd) == null)
                return Errno.EBADF;
            new Span<byte>(value, *length).Clear();
            return 0;
        }

        [RuntimeExport("SystemNative_SetReceiveTimeout")]
        private static int SetReceiveTimeout(nint fd, int milliseconds)
        {
            Socket socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            socket.ReceiveTimeoutMilliseconds = milliseconds <= 0 ? -1 : milliseconds;
            return 0;
        }

        [RuntimeExport("SystemNative_SetSendTimeout")]
        private static int SetSendTimeout(nint fd, int milliseconds) => SocketOf(fd) != null ? 0 : Errno.EBADF;

        [RuntimeExport("SystemNative_GetBytesAvailable")]
        private static int GetBytesAvailable(nint fd, int* available)
        {
            Socket socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            *available = socket.Connection != null ? Tcp.Available(socket.Connection) : socket.Endpoint?.NextLength ?? 0;
            return 0;
        }

        /// <summary>Shutting down sending (1) or both (2) sends TCP's FIN; receiving needs no action.</summary>
        [RuntimeExport("SystemNative_Shutdown")]
        private static int Shutdown(nint fd, int how)
        {
            Socket socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            if (socket.Connection != null && how != 0)
                Tcp.Close(socket.Connection);
            return 0;
        }

        [RuntimeExport("SystemNative_FcntlSetIsNonBlocking")]
        private static int SetIsNonBlocking(nint fd, int isNonBlocking)
        {
            Socket socket = SocketOf(fd);
            if (socket != null)
                socket.NonBlocking = isNonBlocking != 0;
            return 0;
        }

        // ---- socket addresses ----

        [RuntimeExport("SystemNative_GetSocketAddressSizes")]
        private static int GetSocketAddressSizes(int* ipv4, int* ipv6, int* uds, int* max)
        {
            *ipv4 = SockaddrInBytes;
            *ipv6 = SockaddrIn6Bytes;
            *uds = 110;
            *max = 128;
            return 0;
        }

        [RuntimeExport("SystemNative_GetMaximumAddressSize")]
        private static int GetMaximumAddressSize() => 128;

        [RuntimeExport("SystemNative_PlatformSupportsDualModeIPv4PacketInfo")]
        private static int PlatformSupportsDualModeIPv4PacketInfo() => 0;

        [RuntimeExport("SystemNative_GetAddressFamily")]
        private static int GetAddressFamily(byte* address, int length, int* family)
        {
            if (length < 2)
                return Errno.EINVAL;
            ushort linux = *(ushort*)address;
            *family = linux == LinuxAfInet ? AddressFamilyInterNetwork : linux == LinuxAfInet6 ? AddressFamilyInterNetworkV6 : 0;
            return 0;
        }

        [RuntimeExport("SystemNative_SetAddressFamily")]
        private static int SetAddressFamily(byte* address, int length, int family)
        {
            if (length < 2)
                return Errno.EINVAL;
            *(ushort*)address = family == AddressFamilyInterNetwork ? LinuxAfInet : family == AddressFamilyInterNetworkV6 ? LinuxAfInet6 : (ushort)0;
            return 0;
        }

        [RuntimeExport("SystemNative_GetPort")]
        private static int GetPort(byte* address, int length, ushort* port)
        {
            if (length < 4)
                return Errno.EINVAL;
            *port = BinaryPrimitives.ReadUInt16BigEndian(new ReadOnlySpan<byte>(address + 2, 2));
            return 0;
        }

        [RuntimeExport("SystemNative_SetPort")]
        private static int SetPort(byte* address, int length, ushort port)
        {
            if (length < 4)
                return Errno.EINVAL;
            BinaryPrimitives.WriteUInt16BigEndian(new Span<byte>(address + 2, 2), port);
            return 0;
        }

        /// <summary>The address as stored (network byte order in memory), as System.Native returns <c>sin_addr.s_addr</c>.</summary>
        [RuntimeExport("SystemNative_GetIPv4Address")]
        private static int GetIPv4Address(byte* address, int length, uint* value)
        {
            if (length < SockaddrInBytes)
                return Errno.EINVAL;
            *value = *(uint*)(address + 4);
            return 0;
        }

        [RuntimeExport("SystemNative_SetIPv4Address")]
        private static int SetIPv4Address(byte* address, int length, uint value)
        {
            if (length < SockaddrInBytes)
                return Errno.EINVAL;
            *(uint*)(address + 4) = value;
            return 0;
        }

        [RuntimeExport("SystemNative_GetIPv6Address")]
        private static int GetIPv6Address(byte* address, int length, byte* value, int valueLength, uint* scope) => Errno.EAFNOSUPPORT;

        [RuntimeExport("SystemNative_SetIPv6Address")]
        private static int SetIPv6Address(byte* address, int length, byte* value, int valueLength, uint scope) => Errno.EAFNOSUPPORT;

        /// <summary>An IPv4 sockaddr's address (host order, as NetworkStack uses it) and port.</summary>
        private static bool ReadSockaddr(byte* address, int length, out uint ipv4, out ushort port)
        {
            ipv4 = 0;
            port = 0;
            if (length < SockaddrInBytes || *(ushort*)address != LinuxAfInet)
                return false;
            port = BinaryPrimitives.ReadUInt16BigEndian(new ReadOnlySpan<byte>(address + 2, 2));
            ipv4 = BinaryPrimitives.ReadUInt32BigEndian(new ReadOnlySpan<byte>(address + 4, 4));
            // One interface: loopback (127/8) is our own address, which the stack delivers locally.
            if ((ipv4 >> 24) == 127 && NetworkStack.Address != 0)
                ipv4 = NetworkStack.Address;
            return true;
        }

        private static void WriteSockaddr(byte* address, uint ipv4, ushort port)
        {
            new Span<byte>(address, SockaddrInBytes).Clear();
            *(ushort*)address = LinuxAfInet;
            BinaryPrimitives.WriteUInt16BigEndian(new Span<byte>(address + 2, 2), port);
            BinaryPrimitives.WriteUInt32BigEndian(new Span<byte>(address + 4, 4), ipv4);
        }
    }
}
