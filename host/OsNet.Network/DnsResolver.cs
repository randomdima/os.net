using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace OsNet.Network
{
    /// <summary>Where the resolver asks (configuration section <c>Network:Dns</c>); unset, the DHCP-supplied server on port 53.</summary>
    public sealed class DnsResolverOptions
    {
        /// <summary>A dotted-quad server address, overriding DHCP's.</summary>
        public string Server { get; set; }
        public int Port { get; set; } = 53;
    }

    /// <summary>
    /// A stub resolver (RFC 1035): IPv4 address (A) queries over UDP, recursion desired, CNAME chains followed (asking
    /// again for a target the answer leaves unresolved), answers cached for their TTL. <c>localhost</c> and the
    /// machine's own name resolve locally.
    /// </summary>
    public sealed class DnsResolver(NetworkStack stack, DnsResolverOptions options = null)
    {
        public const string HostName = "osnet";

        private const ushort TypeA = 1;
        private const ushort TypeCname = 5;
        private const ushort ClassIn = 1;
        private const int AttemptTimeoutMilliseconds = 2000;
        private const int Attempts = 3;
        /// <summary>Queries per lookup, CNAME targets included.</summary>
        private const int MaxQueries = 8;

        /// <summary>Outcome of a lookup, as getaddrinfo's EAI_* codes (Interop.Sys.GetAddrInfoErrorFlags).</summary>
        public enum Status { Success = 0, TryAgain = 1, Fail = 3, NoName = 5 }

        private sealed record CacheEntry(string CanonicalName, uint[] Addresses, long Expires);

        private readonly Dictionary<string, CacheEntry> _cache = new Dictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);
        private readonly System.Threading.Lock _lock = new System.Threading.Lock();
        private ushort _nextId = (ushort)Random.Shared.Next();

        public DnsResolverOptions Options { get; set; } = options ?? new DnsResolverOptions();

        /// <summary>The IPv4 addresses of <paramref name="name"/> and its canonical name.</summary>
        public Status Resolve(string name, out string canonicalName, out uint[] addresses)
        {
            name = name.TrimEnd('.');
            canonicalName = name;
            addresses = null;
            if (name.Length == 0 || name.Length > 253)
                return Status.NoName;
            if (name.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            {
                addresses = [IPv4.Loopback];
                return Status.Success;
            }
            if (name.Equals(HostName, StringComparison.OrdinalIgnoreCase))
            {
                addresses = [stack.Address != 0 ? stack.Address : IPv4.Loopback];
                return Status.Success;
            }
            lock (_lock)
            {
                if (_cache.TryGetValue(name, out CacheEntry cached) && cached.Expires > Environment.TickCount64)
                {
                    canonicalName = cached.CanonicalName;
                    addresses = cached.Addresses;
                    return Status.Success;
                }
            }

            DnsResolverOptions current = Options;
            uint server = current.Server != null && IPv4.TryParse(current.Server, out uint configured) ? configured : stack.DnsServer;
            ushort port = (ushort)current.Port;
            if (server == 0 || stack.Address == 0)
                return Status.TryAgain;

            string query = name;
            uint ttl = uint.MaxValue;
            for (int queries = 0; queries < MaxQueries; queries++)
            {
                Status status = Query(server, port, query, out string canonical, out addresses, out uint answerTtl);
                if (status != Status.Success)
                    return status;
                ttl = Math.Min(ttl, answerTtl);
                canonicalName = canonical;
                if (addresses != null)
                {
                    lock (_lock)
                        _cache[name] = new CacheEntry(canonicalName, addresses, Environment.TickCount64 + Math.Min(ttl, 3600u) * 1000L);
                    return Status.Success;
                }
                query = canonical;                      // the answer named a target but not its address
            }
            return Status.Fail;
        }

        /// <returns>Success with <paramref name="addresses"/> null when the chain ends at <paramref name="canonicalName"/> unresolved.</returns>
        private Status Query(uint server, ushort port, string name, out string canonicalName, out uint[] addresses, out uint ttl)
        {
            canonicalName = name;
            addresses = null;
            ttl = 0;
            ushort id;
            lock (_lock)
                id = _nextId++;
            byte[] query = BuildQuery(name, id);
            if (query == null)
                return Status.NoName;
            UdpEndpoint endpoint = stack.BindUdp(IPv4.Any, 0);
            if (endpoint == null)
                return Status.TryAgain;
            try
            {
                var reply = new byte[1500];
                for (int attempt = 0; attempt < Attempts; attempt++)
                {
                    if (stack.SendUdp(endpoint, server, port, query) != 0)
                        continue;
                    long deadline = Environment.TickCount64 + AttemptTimeoutMilliseconds;
                    while (true)
                    {
                        int seen = endpoint.Version;
                        int length = stack.ReceiveUdp(endpoint, reply, peek: false, out uint from, out ushort fromPort, out _);
                        if (length < 0)
                        {
                            long remaining = deadline - Environment.TickCount64;
                            if (remaining <= 0 || !endpoint.WaitForChange(seen, (int)remaining))
                                break;
                            continue;
                        }
                        if (from != server || fromPort != port || length < 12 || BinaryPrimitives.ReadUInt16BigEndian(reply) != id)
                            continue;                   // stray or spoofed
                        return ParseReply(reply.AsSpan(0, length), name, out canonicalName, out addresses, out ttl);
                    }
                }
                return Status.TryAgain;
            }
            finally
            {
                stack.Close(endpoint);
            }
        }

        internal static byte[] BuildQuery(string name, ushort id)
        {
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

        /// <summary>
        /// The addresses an answer gives <paramref name="name"/>, following the CNAME records it carries. Success with
        /// null <paramref name="addresses"/>: the chain's last name (<paramref name="canonicalName"/>) has no A record here.
        /// </summary>
        internal static Status ParseReply(ReadOnlySpan<byte> reply, string name, out string canonicalName, out uint[] addresses, out uint ttlSeconds)
        {
            canonicalName = name;
            addresses = null;
            ttlSeconds = uint.MaxValue;
            if (reply.Length < 12)
                return Status.Fail;
            ushort flags = BinaryPrimitives.ReadUInt16BigEndian(reply.Slice(2));
            int responseCode = flags & 0xF;
            if ((flags & 0x8000) == 0)
                return Status.Fail;
            if (responseCode == 3)
                return Status.NoName;
            if (responseCode != 0)
                return responseCode == 2 ? Status.TryAgain : Status.Fail;
            int questions = BinaryPrimitives.ReadUInt16BigEndian(reply.Slice(4));
            int answers = BinaryPrimitives.ReadUInt16BigEndian(reply.Slice(6));
            var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var found = new Dictionary<string, List<uint>>(StringComparer.OrdinalIgnoreCase);
            var ttls = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            try
            {
                int offset = 12;
                for (int i = 0; i < questions; i++)
                    offset = SkipName(reply, offset) + 4;
                for (int i = 0; i < answers; i++)
                {
                    string owner = ReadName(reply, offset);
                    offset = SkipName(reply, offset);
                    ushort type = BinaryPrimitives.ReadUInt16BigEndian(reply.Slice(offset));
                    ushort recordClass = BinaryPrimitives.ReadUInt16BigEndian(reply.Slice(offset + 2));
                    uint ttl = BinaryPrimitives.ReadUInt32BigEndian(reply.Slice(offset + 4));
                    int length = BinaryPrimitives.ReadUInt16BigEndian(reply.Slice(offset + 8));
                    int data = offset + 10;
                    if (data + length > reply.Length)
                        return Status.Fail;
                    if (recordClass == ClassIn && type == TypeA && length == 4)
                    {
                        if (!found.TryGetValue(owner, out List<uint> list))
                            found.Add(owner, list = new List<uint>());
                        list.Add(BinaryPrimitives.ReadUInt32BigEndian(reply.Slice(data)));
                        ttls[owner] = Math.Min(ttls.GetValueOrDefault(owner, uint.MaxValue), ttl);
                    }
                    else if (recordClass == ClassIn && type == TypeCname)
                    {
                        aliases[owner] = ReadName(reply, data);
                        ttls[owner] = Math.Min(ttls.GetValueOrDefault(owner, uint.MaxValue), ttl);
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

            string current = name;
            for (int hops = 0; aliases.TryGetValue(current, out string target); hops++)
            {
                if (hops == MaxQueries)
                    return Status.Fail;             // a loop
                ttlSeconds = Math.Min(ttlSeconds, ttls[current]);
                current = target;
            }
            canonicalName = current;
            if (found.TryGetValue(current, out List<uint> result))
            {
                ttlSeconds = Math.Min(ttlSeconds, ttls[current]);
                addresses = result.ToArray();
                return Status.Success;
            }
            return current.Equals(name, StringComparison.OrdinalIgnoreCase) ? Status.NoName : Status.Success;
        }

        private static int SkipName(ReadOnlySpan<byte> message, int offset)
        {
            while (true)
            {
                byte length = message[offset];
                if (length == 0)
                    return offset + 1;
                if ((length & 0xC0) == 0xC0)
                    return offset + 2;              // a compression pointer ends the name
                offset += 1 + length;
            }
        }

        private static string ReadName(ReadOnlySpan<byte> message, int offset)
        {
            var name = new StringBuilder();
            for (int jumps = 0; ;)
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
                name.Append(Encoding.ASCII.GetString(message.Slice(offset + 1, length)));
                offset += 1 + length;
            }
        }
    }
}
