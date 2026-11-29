using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using OsNet.Network;

namespace OsNet.Platform
{
    /// <summary>
    /// The socket part of the BCL's OS ABI (<c>SystemNative_*</c> in System.Native's pal_networking.c) as adapters over
    /// <see cref="SocketDescriptor"/>s in the one descriptor table: IPv4 UDP and TCP sockets, poll over every descriptor,
    /// and the event ports SocketAsyncEngine waits on. Socket calls return a PAL error code (0: success) rather than -1
    /// and errno. Socket addresses use Linux's <c>sockaddr_in</c> layout, which only these functions read and write
    /// (CoreLib's SocketAddressPal goes through them).
    /// </summary>
    /// <remarks>Nothing here throws: an unforeseen failure becomes EIO.</remarks>
    public static unsafe class SystemNativeSockets
    {
        // System.Net.Sockets values, which the PAL passes through.
        private const int AddressFamilyInterNetwork = 2;
        private const int AddressFamilyInterNetworkV6 = 23;
        private const int SocketTypeStream = 1;
        private const int SocketTypeDgram = 2;
        private const int ProtocolTcp = 6;
        private const int ProtocolUdp = 17;

        // SocketFlags as the PAL passes them (pal_networking.h).
        private const int MessagePeek = 0x0002;
        private const int MessageTruncated = 0x0100;
        private const int MessageDontWait = 0x1000;

        // Linux sockaddr_in: family (AF_INET = 2), port (big-endian), address, 8 bytes of zero.
        private const int SockaddrInBytes = 16;
        private const int SockaddrIn6Bytes = 28;
        private const ushort LinuxAfInet = 2;
        private const ushort LinuxAfInet6 = 10;

        [StructLayout(LayoutKind.Sequential)]
        public struct MessageHeader
        {
            public byte* SocketAddress;
            public IOVector* IOVectors;
            public byte* ControlBuffer;
            public int SocketAddressLen;
            public int IOVectorCount;
            public int ControlBufferLen;
            public int Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct IOVector
        {
            public byte* Base;
            public nuint Count;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PollEvent
        {
            public int FileDescriptor;
            public short Events;
            public short TriggeredEvents;
        }

        private static NetworkStack Stack => SystemNetwork.Stack;
        private static DescriptorTable Descriptors => SystemAbi.Descriptors;

        private static SocketDescriptor SocketOf(nint fd) => Descriptors.Get(fd) as SocketDescriptor;

        [AbiExport("SystemNative_Socket")]
        public static int Socket(int addressFamily, int socketType, int protocolType, nint* fd)
        {
            if (addressFamily != AddressFamilyInterNetwork)
                return Errno.EAFNOSUPPORT;
            bool stream = socketType == SocketTypeStream && protocolType is ProtocolTcp or 0;
            bool datagram = socketType == SocketTypeDgram && protocolType is ProtocolUdp or 0;
            if (!stream && !datagram)
                return Errno.EPROTONOSUPPORT;
            *fd = Descriptors.Add(new SocketDescriptor(Stack, stream));
            return 0;
        }

        [AbiExport("SystemNative_GetSocketType")]
        public static int GetSocketType(nint fd, int* addressFamily, int* socketType, int* protocolType, int* isListening)
        {
            SocketDescriptor socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            *addressFamily = AddressFamilyInterNetwork;
            *socketType = socket.Stream ? SocketTypeStream : SocketTypeDgram;
            *protocolType = socket.Stream ? ProtocolTcp : ProtocolUdp;
            *isListening = socket.Listener != null ? 1 : 0;
            return 0;
        }

        [AbiExport("SystemNative_Bind")]
        public static int Bind(nint fd, int protocolType, byte* address, int addressLength)
        {
            SocketDescriptor socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            return ReadSockaddr(address, addressLength, out uint ipv4, out ushort port) ? Guard(() => socket.Bind(ipv4, port)) : Errno.EINVAL;
        }

        [AbiExport("SystemNative_Connect")]
        public static int Connect(nint fd, byte* address, int addressLength)
        {
            SocketDescriptor socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            return ReadSockaddr(address, addressLength, out uint ipv4, out ushort port) ? Guard(() => socket.Connect(ipv4, port)) : Errno.EINVAL;
        }

        [AbiExport("SystemNative_Listen")]
        public static int Listen(nint fd, int backlog)
        {
            SocketDescriptor socket = SocketOf(fd);
            return socket == null ? Errno.EBADF : Guard(() => socket.Listen(backlog));
        }

        [AbiExport("SystemNative_Accept")]
        public static int Accept(nint fd, byte* address, int* addressLength, nint* acceptedFd)
        {
            SocketDescriptor socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            try
            {
                int error = socket.Accept(out SocketDescriptor accepted);
                if (error != 0)
                    return error;
                *acceptedFd = Descriptors.Add(accepted, owner: socket.Owner);       // also when an engine thread accepts for the app
                if (address != null && addressLength != null && *addressLength >= SockaddrInBytes)
                {
                    WriteSockaddr(address, accepted.PeerAddress, accepted.PeerPort);
                    *addressLength = SockaddrInBytes;
                }
                return 0;
            }
            catch (Exception)
            {
                return Errno.EIO;
            }
        }

        [AbiExport("SystemNative_SendMessage")]
        public static int SendMessage(nint fd, MessageHeader* header, int flags, long* sent)
        {
            SocketDescriptor socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            uint address = 0;
            ushort port = 0;
            bool addressed = header->SocketAddress != null && header->SocketAddressLen != 0;
            if (addressed && !ReadSockaddr(header->SocketAddress, header->SocketAddressLen, out address, out port))
                return Errno.EINVAL;
            try
            {
                int error;
                int count;
                if (header->IOVectorCount == 1)
                {
                    error = socket.Send(new ReadOnlySpan<byte>(header->IOVectors[0].Base, (int)header->IOVectors[0].Count), addressed && !socket.Stream, address, port, out count);
                }
                else
                {
                    byte[] gathered = Gather(header, out int length);
                    error = socket.Send(gathered.AsSpan(0, length), addressed && !socket.Stream, address, port, out count);
                    ArrayPool<byte>.Shared.Return(gathered);
                }
                *sent = count;
                return error;
            }
            catch (Exception)
            {
                return Errno.EIO;
            }
        }

        [AbiExport("SystemNative_Send")]
        public static int Send(nint fd, byte* buffer, int length, int flags, int* sent)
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

        [AbiExport("SystemNative_ReceiveMessage")]
        public static int ReceiveMessage(nint fd, MessageHeader* header, int flags, long* received)
        {
            SocketDescriptor socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            if ((flags & ~(MessagePeek | MessageDontWait)) != 0)
                return Errno.ENOTSUP;
            bool peek = (flags & MessagePeek) != 0;
            bool dontWait = (flags & MessageDontWait) != 0;
            try
            {
                int error;
                int count;
                uint from;
                ushort fromPort;
                bool truncated;
                if (header->IOVectorCount <= 1)
                {
                    var destination = header->IOVectorCount == 0 ? Span<byte>.Empty : new Span<byte>(header->IOVectors[0].Base, (int)header->IOVectors[0].Count);
                    error = socket.Receive(destination, peek, dontWait, out count, out from, out fromPort, out truncated);
                }
                else
                {
                    long total = 0;
                    for (int i = 0; i < header->IOVectorCount; i++)
                        total += (long)header->IOVectors[i].Count;
                    byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(total, int.MaxValue));
                    error = socket.Receive(buffer.AsSpan(0, (int)total), peek, dontWait, out count, out from, out fromPort, out truncated);
                    if (error == 0)
                        Scatter(header, buffer.AsSpan(0, count));
                    ArrayPool<byte>.Shared.Return(buffer);
                }
                if (error != 0)
                    return error;
                if (!socket.Stream && header->SocketAddress != null && header->SocketAddressLen >= SockaddrInBytes)
                {
                    WriteSockaddr(header->SocketAddress, from, fromPort);
                    header->SocketAddressLen = SockaddrInBytes;
                }
                else
                {
                    header->SocketAddressLen = 0;
                }
                header->Flags = truncated ? MessageTruncated : 0;
                header->ControlBufferLen = 0;
                *received = count;
                return 0;
            }
            catch (Exception)
            {
                return Errno.EIO;
            }
        }

        [AbiExport("SystemNative_Receive")]
        public static int Receive(nint fd, byte* buffer, int length, int flags, int* received)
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

        private static byte[] Gather(MessageHeader* header, out int length)
        {
            long total = 0;
            for (int i = 0; i < header->IOVectorCount; i++)
                total += (long)header->IOVectors[i].Count;
            length = (int)Math.Min(total, int.MaxValue);
            byte[] payload = ArrayPool<byte>.Shared.Rent(length);
            int offset = 0;
            for (int i = 0; i < header->IOVectorCount && offset < length; i++)
            {
                IOVector vector = header->IOVectors[i];
                int chunk = (int)Math.Min((long)vector.Count, length - offset);
                new ReadOnlySpan<byte>(vector.Base, chunk).CopyTo(payload.AsSpan(offset));
                offset += chunk;
            }
            return payload;
        }

        private static void Scatter(MessageHeader* header, ReadOnlySpan<byte> data)
        {
            for (int i = 0; i < header->IOVectorCount && !data.IsEmpty; i++)
            {
                IOVector vector = header->IOVectors[i];
                int chunk = (int)Math.Min((long)vector.Count, data.Length);
                data.Slice(0, chunk).CopyTo(new Span<byte>(vector.Base, chunk));
                data = data.Slice(chunk);
            }
        }

        [AbiExport("SystemNative_Shutdown")]
        public static int Shutdown(nint fd, int how)
        {
            SocketDescriptor socket = SocketOf(fd);
            return socket == null ? Errno.EBADF : Guard(() => socket.Shutdown(how));
        }

        [AbiExport("SystemNative_GetSocketErrorOption")]
        public static int GetSocketErrorOption(nint fd, int* error)
        {
            SocketDescriptor socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            *error = socket.Error;
            return 0;
        }

        [AbiExport("SystemNative_SetLingerOption")]
        public static int SetLingerOption(nint fd, void* option) => SocketOf(fd) != null ? 0 : Errno.EBADF;

        [AbiExport("SystemNative_GetLingerOption")]
        public static int GetLingerOption(nint fd, int* option)
        {
            if (SocketOf(fd) == null)
                return Errno.EBADF;
            option[0] = 0;
            option[1] = 0;
            return 0;
        }

        /// <summary>Options are accepted and have no effect (buffer sizes, reuse, broadcast, no-delay, ...).</summary>
        [AbiExport("SystemNative_SetSockOpt")]
        public static int SetSockOpt(nint fd, int level, int name, byte* value, int length) => SocketOf(fd) != null ? 0 : Errno.EBADF;

        [AbiExport("SystemNative_GetSockOpt")]
        public static int GetSockOpt(nint fd, int level, int name, byte* value, int* length)
        {
            if (SocketOf(fd) == null)
                return Errno.EBADF;
            new Span<byte>(value, *length).Clear();
            return 0;
        }

        [AbiExport("SystemNative_SetReceiveTimeout")]
        public static int SetReceiveTimeout(nint fd, int milliseconds)
        {
            SocketDescriptor socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            socket.ReceiveTimeoutMilliseconds = milliseconds <= 0 ? Timeout.Infinite : milliseconds;
            return 0;
        }

        [AbiExport("SystemNative_SetSendTimeout")]
        public static int SetSendTimeout(nint fd, int milliseconds)
        {
            SocketDescriptor socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            socket.SendTimeoutMilliseconds = milliseconds <= 0 ? Timeout.Infinite : milliseconds;
            return 0;
        }

        [AbiExport("SystemNative_GetBytesAvailable")]
        public static int GetBytesAvailable(nint fd, int* available)
        {
            SocketDescriptor socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            *available = socket.Available;
            return 0;
        }

        /// <summary>Non-blocking mode matters for sockets only: file and console I/O never waits on a peer.</summary>
        [AbiExport("SystemNative_FcntlSetIsNonBlocking")]
        public static int SetIsNonBlocking(nint fd, int isNonBlocking)
        {
            Descriptor descriptor = Descriptors.Get(fd);
            if (descriptor == null)
                return -1;
            if (descriptor is SocketDescriptor socket)
                socket.NonBlocking = isNonBlocking != 0;
            return 0;
        }

        [AbiExport("SystemNative_GetSockName")]
        public static int GetSockName(nint fd, byte* address, int* addressLength)
        {
            SocketDescriptor socket = SocketOf(fd);
            if (socket == null)
                return Errno.EBADF;
            if (*addressLength < SockaddrInBytes)
                return Errno.EINVAL;
            (uint local, ushort port) = socket.LocalEndpoint;
            WriteSockaddr(address, local, port);
            *addressLength = SockaddrInBytes;
            return 0;
        }

        [AbiExport("SystemNative_GetPeerName")]
        public static int GetPeerName(nint fd, byte* address, int* addressLength)
        {
            SocketDescriptor socket = SocketOf(fd);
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

        private static int Guard(Func<int> call)
        {
            try
            {
                return call();
            }
            catch (Exception)
            {
                return Errno.EIO;
            }
        }

        // ---- poll ----

        /// <summary>Wakes a poll when any of its sockets changes.</summary>
        private sealed class PollWaiter : ISocketObserver
        {
            private readonly object _gate = new object();
            private bool _signalled;

            public void Notify()
            {
                lock (_gate)
                {
                    _signalled = true;
                    Monitor.PulseAll(_gate);
                }
            }

            public void Reset()
            {
                lock (_gate)
                    _signalled = false;
            }

            public void SocketClosed(SocketDescriptor socket) => Notify();

            public bool Wait(int milliseconds)
            {
                lock (_gate)
                {
                    if (!_signalled)
                        Monitor.Wait(_gate, milliseconds);
                    return _signalled;
                }
            }
        }

        /// <summary>poll(2) over any descriptors: which requested events hold, waiting up to <paramref name="timeout"/> ms (-1: forever).</summary>
        /// <remarks>Only sockets wake a waiting poll; files are always ready, and console input shows only once a line is read.</remarks>
        [AbiExport("SystemNative_Poll")]
        public static int Poll(PollEvent* events, uint count, int timeout, uint* triggered)
        {
            try
            {
                long deadline = timeout < 0 ? long.MaxValue : Environment.TickCount64 + timeout;
                PollWaiter waiter = null;
                var sockets = new List<SocketDescriptor>();
                try
                {
                    while (true)
                    {
                        waiter?.Reset();
                        uint ready = 0;
                        for (uint i = 0; i < count; i++)
                        {
                            Descriptor descriptor = Descriptors.Get(events[i].FileDescriptor);
                            short now = descriptor?.Poll() ?? Descriptor.PollNval;
                            events[i].TriggeredEvents = (short)(now & (events[i].Events | Descriptor.PollErr | Descriptor.PollHup | Descriptor.PollNval));
                            if (events[i].TriggeredEvents != 0)
                                ready++;
                            if (waiter == null && descriptor is SocketDescriptor socket)
                                sockets.Add(socket);
                        }
                        long remaining = deadline == long.MaxValue ? Timeout.Infinite : deadline - Environment.TickCount64;
                        if (ready != 0 || (deadline != long.MaxValue && remaining <= 0))
                        {
                            *triggered = ready;
                            return 0;
                        }
                        if (waiter == null)
                        {
                            waiter = new PollWaiter();
                            foreach (SocketDescriptor socket in sockets)
                                socket.AddObserver(waiter);
                            continue;                   // look again: a change may have come before the waiter listened
                        }
                        Nucleus.ExpectWait(Nucleus.IoWait);
                        waiter.Wait((int)Math.Min(remaining, int.MaxValue));
                    }
                }
                finally
                {
                    if (waiter != null)
                    {
                        foreach (SocketDescriptor socket in sockets)
                            socket.RemoveObserver(waiter);
                    }
                }
            }
            catch (Exception)
            {
                return Errno.EIO;
            }
        }

        // ---- socket addresses ----

        [AbiExport("SystemNative_GetSocketAddressSizes")]
        public static int GetSocketAddressSizes(int* ipv4, int* ipv6, int* uds, int* max)
        {
            *ipv4 = SockaddrInBytes;
            *ipv6 = SockaddrIn6Bytes;
            *uds = 110;
            *max = 128;
            return 0;
        }

        [AbiExport("SystemNative_GetMaximumAddressSize")]
        public static int GetMaximumAddressSize() => 128;

        [AbiExport("SystemNative_PlatformSupportsDualModeIPv4PacketInfo")]
        public static int PlatformSupportsDualModeIPv4PacketInfo() => 0;

        [AbiExport("SystemNative_GetAddressFamily")]
        public static int GetAddressFamily(byte* address, int length, int* family)
        {
            if (length < 2)
                return Errno.EINVAL;
            ushort linux = *(ushort*)address;
            *family = linux == LinuxAfInet ? AddressFamilyInterNetwork : linux == LinuxAfInet6 ? AddressFamilyInterNetworkV6 : 0;
            return 0;
        }

        [AbiExport("SystemNative_SetAddressFamily")]
        public static int SetAddressFamily(byte* address, int length, int family)
        {
            if (length < 2)
                return Errno.EINVAL;
            *(ushort*)address = family == AddressFamilyInterNetwork ? LinuxAfInet : family == AddressFamilyInterNetworkV6 ? LinuxAfInet6 : (ushort)0;
            return 0;
        }

        [AbiExport("SystemNative_GetPort")]
        public static int GetPort(byte* address, int length, ushort* port)
        {
            if (length < 4)
                return Errno.EINVAL;
            *port = BinaryPrimitives.ReadUInt16BigEndian(new ReadOnlySpan<byte>(address + 2, 2));
            return 0;
        }

        [AbiExport("SystemNative_SetPort")]
        public static int SetPort(byte* address, int length, ushort port)
        {
            if (length < 4)
                return Errno.EINVAL;
            BinaryPrimitives.WriteUInt16BigEndian(new Span<byte>(address + 2, 2), port);
            return 0;
        }

        /// <summary>The address as stored (network byte order in memory), as System.Native returns <c>sin_addr.s_addr</c>.</summary>
        [AbiExport("SystemNative_GetIPv4Address")]
        public static int GetIPv4Address(byte* address, int length, uint* value)
        {
            if (length < SockaddrInBytes)
                return Errno.EINVAL;
            *value = *(uint*)(address + 4);
            return 0;
        }

        [AbiExport("SystemNative_SetIPv4Address")]
        public static int SetIPv4Address(byte* address, int length, uint value)
        {
            if (length < SockaddrInBytes)
                return Errno.EINVAL;
            *(uint*)(address + 4) = value;
            return 0;
        }

        [AbiExport("SystemNative_GetIPv6Address")]
        public static int GetIPv6Address(byte* address, int length, byte* value, int valueLength, uint* scope) => Errno.EAFNOSUPPORT;

        [AbiExport("SystemNative_SetIPv6Address")]
        public static int SetIPv6Address(byte* address, int length, byte* value, int valueLength, uint scope) => Errno.EAFNOSUPPORT;

        /// <summary>An IPv4 sockaddr's address (host order, as the stack uses it) and port.</summary>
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
