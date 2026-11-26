using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Net
{
    /// <summary>
    /// A stub resolver (RFC 1035): IPv4 address (A) queries over UDP to the DHCP-supplied server, recursion desired,
    /// answers cached for their TTL. <c>localhost</c> and the machine's own name resolve locally.
    /// </summary>
    internal static class Dns
    {
        public const string HostName = "osnet";

        private const ushort Port = 53;
        private const ushort TypeA = 1;
        private const ushort TypeCname = 5;
        private const ushort ClassIn = 1;
        private const int AttemptTimeoutMilliseconds = 2000;
        private const int Attempts = 3;
        private const uint Loopback = 0x7F000001;

        /// <summary>Outcome of a lookup, as getaddrinfo's EAI_* codes (Interop.Sys.GetAddrInfoErrorFlags).</summary>
        public enum Status { Success = 0, TryAgain = 1, Fail = 3, NoName = 5 }

        private sealed class CacheEntry
        {
            public string CanonicalName;
            public uint[] Addresses;
            public ulong ExpiresNanoseconds;
        }

        private static readonly Dictionary<string, CacheEntry> s_cache = new Dictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);
        private static readonly System.Threading.Lock s_lock = new System.Threading.Lock();
        private static ushort s_nextId = (ushort)Tsc.NanosecondsSinceBoot;

        /// <summary>Overrides the server (address and port) for tests; 0 address: the DHCP-supplied one.</summary>
        public static uint ServerOverride;
        public static ushort ServerPortOverride;

        /// <summary>The IPv4 addresses of <paramref name="name"/> and its canonical name.</summary>
        public static Status Resolve(string name, out string canonicalName, out uint[] addresses)
        {
            name = name.TrimEnd('.');
            canonicalName = name;
            addresses = null;
            if (name.Length == 0 || name.Length > 253)
                return Status.NoName;
            if (name.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            {
                addresses = [Loopback];
                return Status.Success;
            }
            if (name.Equals(HostName, StringComparison.OrdinalIgnoreCase))
            {
                addresses = [NetworkStack.Address != 0 ? NetworkStack.Address : Loopback];
                return Status.Success;
            }
            lock (s_lock)
            {
                if (s_cache.TryGetValue(name, out CacheEntry cached) && cached.ExpiresNanoseconds > Tsc.NanosecondsSinceBoot)
                {
                    canonicalName = cached.CanonicalName;
                    addresses = cached.Addresses;
                    return Status.Success;
                }
            }

            uint server = ServerOverride != 0 ? ServerOverride : NetworkStack.DnsServer;
            ushort port = ServerOverride != 0 ? ServerPortOverride : Port;
            if (!NetworkStack.IsAvailable || NetworkStack.Address == 0 || server == 0)
                return Status.TryAgain;
            byte[] query = BuildQuery(name, out ushort id);
            if (query == null)
                return Status.NoName;

            NetworkStack.UdpEndpoint endpoint = NetworkStack.BindUdp(0);
            if (endpoint == null)
                return Status.TryAgain;
            try
            {
                for (int attempt = 0; attempt < Attempts; attempt++)
                {
                    if (!NetworkStack.SendUdpTo(server, endpoint.Port, port, query))
                        continue;
                    ulong deadline = Tsc.NanosecondsSinceBoot + AttemptTimeoutMilliseconds * 1_000_000UL;
                    while (Tsc.NanosecondsSinceBoot < deadline)
                    {
                        int remaining = (int)((deadline - Tsc.NanosecondsSinceBoot) / 1_000_000);
                        if (!endpoint.TryReceive(remaining, out uint from, out ushort fromPort, out byte[] reply))
                            break;
                        if (from != server || fromPort != port || reply.Length < 12 || BinaryPrimitives.ReadUInt16BigEndian(reply) != id)
                            continue;               // stray or spoofed
                        Status status = ParseReply(reply, name, out canonicalName, out addresses, out uint ttlSeconds);
                        if (status == Status.Success)
                        {
                            lock (s_lock)
                                s_cache[name] = new CacheEntry
                                {
                                    CanonicalName = canonicalName,
                                    Addresses = addresses,
                                    ExpiresNanoseconds = Tsc.NanosecondsSinceBoot + Math.Min(ttlSeconds, 3600u) * 1_000_000_000UL,
                                };
                        }
                        return status;
                    }
                }
                return Status.TryAgain;
            }
            finally
            {
                NetworkStack.UnbindUdp(endpoint);
            }
        }

        private static byte[] BuildQuery(string name, out ushort id)
        {
            lock (s_lock)
                id = s_nextId++;
            var message = new List<byte>(12 + name.Length + 6)
            {
                (byte)(id >> 8), (byte)id,
                0x01, 0x00,                 // standard query, recursion desired
                0, 1, 0, 0, 0, 0, 0, 0,     // one question
            };
            foreach (string label in name.Split('.'))
            {
                byte[] bytes = Encoding.ASCII.GetBytes(label);
                if (bytes.Length == 0 || bytes.Length > 63)
                    return null;
                message.Add((byte)bytes.Length);
                message.AddRange(bytes);
            }
            message.AddRange([0, 0, (byte)TypeA, 0, (byte)ClassIn]);         // root label, QTYPE A, QCLASS IN
            return message.ToArray();
        }

        private static Status ParseReply(byte[] reply, string name, out string canonicalName, out uint[] addresses, out uint ttlSeconds)
        {
            canonicalName = name;
            addresses = null;
            ttlSeconds = uint.MaxValue;
            ushort flags = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(2));
            int responseCode = flags & 0xF;
            if ((flags & 0x8000) == 0)
                return Status.Fail;
            if (responseCode == 3)
                return Status.NoName;
            if (responseCode != 0)
                return responseCode == 2 ? Status.TryAgain : Status.Fail;
            int questions = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(4));
            int answers = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(6));
            int offset = 12;
            var found = new List<uint>();
            try
            {
                for (int i = 0; i < questions; i++)
                    offset = SkipName(reply, offset) + 4;
                for (int i = 0; i < answers; i++)
                {
                    offset = SkipName(reply, offset);
                    ushort type = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(offset));
                    ushort recordClass = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(offset + 2));
                    uint ttl = BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(offset + 4));
                    int length = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(offset + 8));
                    int data = offset + 10;
                    if (data + length > reply.Length)
                        return Status.Fail;
                    if (recordClass == ClassIn && type == TypeA && length == 4)
                    {
                        found.Add(BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(data)));
                        ttlSeconds = Math.Min(ttlSeconds, ttl);
                    }
                    else if (recordClass == ClassIn && type == TypeCname)
                    {
                        canonicalName = ReadName(reply, data);
                    }
                    offset = data + length;
                }
            }
            catch (ArgumentOutOfRangeException)
            {
                return Status.Fail;                 // truncated or malformed
            }
            catch (IndexOutOfRangeException)
            {
                return Status.Fail;
            }
            catch (FormatException)
            {
                return Status.Fail;
            }
            if (found.Count == 0)
                return Status.NoName;
            addresses = found.ToArray();
            return Status.Success;
        }

        private static int SkipName(byte[] message, int offset)
        {
            while (true)
            {
                byte length = message[offset];
                if (length == 0)
                    return offset + 1;
                if ((length & 0xC0) == 0xC0)
                    return offset + 2;              // compression pointer ends the name
                offset += 1 + length;
            }
        }

        private static string ReadName(byte[] message, int offset)
        {
            var name = new StringBuilder();
            for (int jumps = 0; ; )
            {
                byte length = message[offset];
                if (length == 0)
                    return name.ToString();
                if ((length & 0xC0) == 0xC0)
                {
                    if (++jumps > 16)
                        throw new FormatException("dns: compression loop");
                    offset = ((length & 0x3F) << 8) | message[offset + 1];
                    continue;
                }
                if (name.Length != 0)
                    name.Append('.');
                name.Append(Encoding.ASCII.GetString(message, offset + 1, length));
                offset += 1 + length;
            }
        }
    }
}
