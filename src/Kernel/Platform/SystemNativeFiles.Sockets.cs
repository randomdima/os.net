using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime;
using OsNet.Kernel.FileSystems;
using OsNet.Kernel.Net;

namespace OsNet.Kernel.Platform
{
    /// <summary>
    /// The socket part of the BCL's OS ABI (<c>SystemNative_*</c> in System.Native's pal_networking.c), over
    /// <see cref="NetworkStack"/>: IPv4 UDP sockets for now. Socket calls return a PAL error code (0: success)
    /// rather than -1 and errno. Socket addresses use Linux's <c>sockaddr_in</c> layout, which only these functions
    /// read and write (CoreLib's SocketAddressPal goes through them).
    /// </summary>
    internal static unsafe partial class SystemNativeFiles
    {
        // System.Net.Sockets values, which the PAL passes through.
        private const int AddressFamilyInterNetwork = 2;
        private const int AddressFamilyInterNetworkV6 = 23;
        private const int SocketTypeDgram = 2;
        private const int ProtocolUdp = 17;
        private const int SocketFlagsPeek = 0x2;

        // PAL error codes (Interop.Error).
        private const int EAFNOSUPPORT = 0x10005;
        private const int EAGAIN = 0x10006;
        private const int EADDRINUSE = 0x10003;
        private const int EHOSTUNREACH = 0x10017;
        private const int ENOTCONN = 0x10038;
        private const int EPROTONOSUPPORT = 0x10045;

        // Linux sockaddr_in: family (AF_INET = 2), port (big-endian), address, 8 bytes of zero.
        private const int SockaddrInBytes = 16;
        private const int SockaddrIn6Bytes = 28;
        private const ushort LinuxAfInet = 2;
        private const ushort LinuxAfInet6 = 10;

        private sealed class Socket
        {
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

        private static readonly Dictionary<long, Socket> s_sockets = new Dictionary<long, Socket>();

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
            return true;
        }

        [RuntimeExport("SystemNative_Socket")]
        private static int CreateSocket(int addressFamily, int socketType, int protocolType, nint* fd)
        {
            if (addressFamily != AddressFamilyInterNetwork)
                return EAFNOSUPPORT;
            if (socketType != SocketTypeDgram || (protocolType != ProtocolUdp && protocolType != 0))
                return EPROTONOSUPPORT;
            lock (s_lock)
            {
                long descriptor = s_nextDescriptor++;
                s_sockets.Add(descriptor, new Socket());
                *fd = (nint)descriptor;
            }
            return 0;
        }

        [RuntimeExport("SystemNative_GetSocketType")]
        private static int GetSocketType(nint fd, int* addressFamily, int* socketType, int* protocolType, int* isListening)
        {
            if (SocketOf(fd) == null)
                return Errno.EBADF;
            *addressFamily = AddressFamilyInterNetwork;
            *socketType = SocketTypeDgram;
            *protocolType = ProtocolUdp;
            *isListening = 0;
            return 0;
        }

        /// <summary>Binds on first use: an explicit Bind, or the first send.</summary>
        private static int EnsureBound(Socket socket, ushort port)
        {
            if (socket.Endpoint != null)
                return port == 0 || port == socket.Endpoint.Port ? 0 : Errno.EINVAL;
            socket.Endpoint = NetworkStack.BindUdp(port);
            return socket.Endpoint == null ? EADDRINUSE : 0;
        }

        [RuntimeExport("SystemNative_Bind")]
        private static int Bind(nint fd, int protocolType, byte* address, int addressLength)
        {
            Socket socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            if (!ReadSockaddr(address, addressLength, out _, out ushort port))
                return Errno.EINVAL;
            return EnsureBound(socket, port);
        }

        [RuntimeExport("SystemNative_Connect")]
        private static int Connect(nint fd, byte* address, int addressLength)
        {
            Socket socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            if (!ReadSockaddr(address, addressLength, out socket.PeerAddress, out socket.PeerPort))
                return Errno.EINVAL;
            return EnsureBound(socket, 0);
        }

        [RuntimeExport("SystemNative_SendMessage")]
        private static int SendMessage(nint fd, MessageHeader* header, int flags, long* sent)
        {
            Socket socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            uint address = socket.PeerAddress;
            ushort port = socket.PeerPort;
            if (header->SocketAddress != null && header->SocketAddressLen != 0
                && !ReadSockaddr(header->SocketAddress, header->SocketAddressLen, out address, out port))
                return Errno.EINVAL;
            if (port == 0)
                return ENOTCONN;
            int error = EnsureBound(socket, 0);
            if (error != 0)
                return error;
            byte[] payload = Gather(header);
            if (!NetworkStack.SendUdpTo(address, socket.Endpoint.Port, port, payload))
                return EHOSTUNREACH;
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

        [RuntimeExport("SystemNative_ReceiveMessage")]
        private static int ReceiveMessage(nint fd, MessageHeader* header, int flags, long* received)
        {
            Socket socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            int error = EnsureBound(socket, 0);
            if (error != 0)
                return error;
            int timeout = socket.NonBlocking ? 0 : socket.ReceiveTimeoutMilliseconds;
            if (!socket.Endpoint.TryReceive(timeout, out uint address, out ushort port, out byte[] data))
                return EAGAIN;
            int copied = Scatter(header, data);
            if (header->SocketAddress != null && header->SocketAddressLen >= SockaddrInBytes)
            {
                WriteSockaddr(header->SocketAddress, address, port);
                header->SocketAddressLen = SockaddrInBytes;
            }
            header->Flags = copied < data.Length ? 0x20 : 0;          // SocketFlags.Truncated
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
            WriteSockaddr(address, NetworkStack.Address, socket.Endpoint?.Port ?? 0);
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
                return ENOTCONN;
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
            *available = socket.Endpoint?.NextLength ?? 0;
            return 0;
        }

        [RuntimeExport("SystemNative_Shutdown")]
        private static int Shutdown(nint fd, int how) => SocketOf(fd) != null ? 0 : Errno.EBADF;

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
        private static int GetIPv6Address(byte* address, int length, byte* value, int valueLength, uint* scope) => EAFNOSUPPORT;

        [RuntimeExport("SystemNative_SetIPv6Address")]
        private static int SetIPv6Address(byte* address, int length, byte* value, int valueLength, uint scope) => EAFNOSUPPORT;

        /// <summary>An IPv4 sockaddr's address (host order, as NetworkStack uses it) and port.</summary>
        private static bool ReadSockaddr(byte* address, int length, out uint ipv4, out ushort port)
        {
            ipv4 = 0;
            port = 0;
            if (length < SockaddrInBytes || *(ushort*)address != LinuxAfInet)
                return false;
            port = BinaryPrimitives.ReadUInt16BigEndian(new ReadOnlySpan<byte>(address + 2, 2));
            ipv4 = BinaryPrimitives.ReadUInt32BigEndian(new ReadOnlySpan<byte>(address + 4, 4));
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
