using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using OsNet.Apps;

namespace OsNet.Runtime
{
    /// <summary>
    /// Names the copying proxy and dispatcher of a contract interface (OS-Plan.md §3.11, D44): what crosses between type
    /// universes in place of a revocable proxy. <c>OsNet.Generators</c> writes both for interfaces marked
    /// <see cref="ServiceContractAttribute"/>.
    /// </summary>
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    public sealed class CopyingProxyAttribute(Type contract, Type proxy, Type dispatcher) : Attribute
    {
        public Type Contract => contract;

        /// <summary>A class implementing the contract, with a constructor taking a <see cref="CrossRemote"/>.</summary>
        public Type Proxy => proxy;

        /// <summary>An <see cref="ICrossDispatcher"/> with a parameterless constructor.</summary>
        public Type Dispatcher => dispatcher;
    }

    /// <summary>Calls a contract's member, numbered as its copying proxy numbers it, on an object of this universe.</summary>
    public interface ICrossDispatcher
    {
        void Dispatch(object target, int member, CrossReader arguments, CrossWriter result);
    }

    /// <summary>A copying proxy: the stand-in of an object in another universe.</summary>
    public interface ICopyingProxy
    {
        CrossRemote Remote { get; }
    }

    /// <summary>
    /// A request or reply being written: values by copy (primitives, strings, dates, lists, records the generator knows),
    /// services as references to a broker's entry (<see cref="WriteService{T}"/>).
    /// </summary>
    public sealed class CrossWriter
    {
        private byte[] _buffer = new byte[128];
        private int _length;

        /// <param name="peer">The universe the bytes go to: a service written here is handed to it.</param>
        public CrossWriter(int peer) => Peer = peer;

        public int Peer { get; }

        public ReadOnlySpan<byte> Written => _buffer.AsSpan(0, _length);

        public void Reset() => _length = 0;

        private Span<byte> Grow(int bytes)
        {
            if (_length + bytes > _buffer.Length)
                Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _length + bytes));
            Span<byte> span = _buffer.AsSpan(_length, bytes);
            _length += bytes;
            return span;
        }

        public void WriteByte(byte value) => Grow(1)[0] = value;
        public void WriteSByte(sbyte value) => WriteByte((byte)value);
        public void WriteBoolean(bool value) => WriteByte(value ? (byte)1 : (byte)0);
        public void WriteInt16(short value) => MemoryMarshal.Write(Grow(2), in value);
        public void WriteUInt16(ushort value) => MemoryMarshal.Write(Grow(2), in value);
        public void WriteChar(char value) => MemoryMarshal.Write(Grow(2), in value);
        public void WriteInt32(int value) => MemoryMarshal.Write(Grow(4), in value);
        public void WriteUInt32(uint value) => MemoryMarshal.Write(Grow(4), in value);
        public void WriteInt64(long value) => MemoryMarshal.Write(Grow(8), in value);
        public void WriteUInt64(ulong value) => MemoryMarshal.Write(Grow(8), in value);
        public void WriteSingle(float value) => MemoryMarshal.Write(Grow(4), in value);
        public void WriteDouble(double value) => MemoryMarshal.Write(Grow(8), in value);
        public void WriteDecimal(decimal value) => MemoryMarshal.Write(Grow(16), in value);
        public void WriteDateTime(DateTime value) => WriteInt64(value.ToBinary());
        public void WriteTimeSpan(TimeSpan value) => WriteInt64(value.Ticks);
        public void WriteGuid(Guid value) => value.TryWriteBytes(Grow(16));

        public void WriteDateTimeOffset(DateTimeOffset value)
        {
            WriteInt64(value.Ticks);
            WriteInt64(value.Offset.Ticks);
        }

        /// <summary>A count or length; -1 for null.</summary>
        public void WriteCount(int count) => WriteInt32(count);

        public void WriteString(string value)
        {
            WriteCount(value?.Length ?? -1);
            if (value != null)
                MemoryMarshal.AsBytes(value.AsSpan()).CopyTo(Grow(value.Length * sizeof(char)));
        }

        public void WriteBytes(byte[] value)
        {
            WriteCount(value?.Length ?? -1);
            if (value != null)
                value.CopyTo(Grow(value.Length));
        }

        public void WriteList<T>(IEnumerable<T> items, Action<CrossWriter, T> write)
        {
            if (items == null)
            {
                WriteCount(-1);
                return;
            }
            IReadOnlyCollection<T> collection = items as IReadOnlyCollection<T> ?? new List<T>(items);
            WriteCount(collection.Count);
            foreach (T item in collection)
                write(this, item);
        }

        public void WriteNullable<T>(T? value, Action<CrossWriter, T> write) where T : struct
        {
            WriteBoolean(value.HasValue);
            if (value.HasValue)
                write(this, value.Value);
        }

        /// <summary>
        /// A service reference: a copying proxy names its object where it lives; an object this app wrapped
        /// (<c>IServiceExports.Wrap</c>) is entered in this universe's broker for <see cref="Peer"/>. Nothing else crosses.
        /// </summary>
        /// <exception cref="ArgumentException">An object of the app's own that it did not wrap.</exception>
        public void WriteService<T>(T value) where T : class
        {
            switch (value)
            {
                case null:
                    WriteInt32(-1);
                    return;
                case ICopyingProxy proxy:
                    WriteInt32(proxy.Remote.Universe);
                    WriteInt32(proxy.Remote.Handle);
                    return;
                case IRevocableProxy wrapped:
                    WriteInt32(CrossBroker.Local.Universe);
                    WriteInt32(CrossBroker.Local.Register(wrapped.Revocable, typeof(T), Peer));
                    return;
                default:
                    throw new ArgumentException($"{value.GetType()} is private to an app: only data and wrapped objects (IServiceExports.Wrap) cross between apps");
            }
        }
    }

    /// <summary>A request or reply being read, in the order its <see cref="CrossWriter"/> wrote it.</summary>
    public sealed class CrossReader(byte[] buffer, int peer)
    {
        private int _position;

        /// <summary>The universe the bytes came from.</summary>
        public int Peer => peer;

        private ReadOnlySpan<byte> Take(int bytes)
        {
            if ((uint)bytes > (uint)(buffer.Length - _position))
                throw new InvalidOperationException("a cross-universe message ended early");
            ReadOnlySpan<byte> span = buffer.AsSpan(_position, bytes);
            _position += bytes;
            return span;
        }

        public byte ReadByte() => Take(1)[0];
        public sbyte ReadSByte() => (sbyte)ReadByte();
        public bool ReadBoolean() => ReadByte() != 0;
        public short ReadInt16() => MemoryMarshal.Read<short>(Take(2));
        public ushort ReadUInt16() => MemoryMarshal.Read<ushort>(Take(2));
        public char ReadChar() => MemoryMarshal.Read<char>(Take(2));
        public int ReadInt32() => MemoryMarshal.Read<int>(Take(4));
        public uint ReadUInt32() => MemoryMarshal.Read<uint>(Take(4));
        public long ReadInt64() => MemoryMarshal.Read<long>(Take(8));
        public ulong ReadUInt64() => MemoryMarshal.Read<ulong>(Take(8));
        public float ReadSingle() => MemoryMarshal.Read<float>(Take(4));
        public double ReadDouble() => MemoryMarshal.Read<double>(Take(8));
        public decimal ReadDecimal() => MemoryMarshal.Read<decimal>(Take(16));
        public DateTime ReadDateTime() => DateTime.FromBinary(ReadInt64());
        public TimeSpan ReadTimeSpan() => new TimeSpan(ReadInt64());
        public Guid ReadGuid() => new Guid(Take(16));

        public DateTimeOffset ReadDateTimeOffset()
        {
            long ticks = ReadInt64();
            return new DateTimeOffset(ticks, new TimeSpan(ReadInt64()));
        }

        public int ReadCount() => ReadInt32();

        public string ReadString()
        {
            int length = ReadCount();
            return length < 0 ? null : new string(MemoryMarshal.Cast<byte, char>(Take(checked(length * sizeof(char)))));
        }

        public byte[] ReadBytes()
        {
            int length = ReadCount();
            return length < 0 ? null : Take(length).ToArray();
        }

        public List<T> ReadList<T>(Func<CrossReader, T> read)
        {
            int count = ReadCount();
            if (count < 0)
                return null;
            var items = new List<T>(Math.Min(count, 1024));
            for (int i = 0; i < count; i++)
                items.Add(read(this));
            return items;
        }

        public T[] ReadArray<T>(Func<CrossReader, T> read) => ReadList(read)?.ToArray();

        public T? ReadNullable<T>(Func<CrossReader, T> read) where T : struct => ReadBoolean() ? read(this) : null;

        /// <summary>A service reference: this universe's own object back (as its revocable proxy), or a copying proxy.</summary>
        public T ReadService<T>() where T : class
        {
            int universe = ReadInt32();
            if (universe < 0)
                return null;
            int handle = ReadInt32();
            if (universe == CrossBroker.Local.Universe)
                return (T)CrossBroker.Local.Unwrap(handle, typeof(T));
            return CopyingProxies.Create<T>(new CrossRemote(universe, handle, typeof(T).Name));
        }
    }

    /// <summary>An object in another universe: where a copying proxy's calls go.</summary>
    public sealed class CrossRemote(int universe, int handle, string name)
    {
        public int Universe => universe;
        public int Handle => handle;
        public string Name => name;

        /// <summary>A request to call member <paramref name="member"/> of the remote object, to which the caller writes the arguments.</summary>
        public CrossWriter Begin(int member)
        {
            var request = new CrossWriter(universe);
            request.WriteInt32(CrossBroker.InvokeRequest);
            request.WriteInt32(handle);
            request.WriteInt32(member);
            return request;
        }

        /// <summary>Sends the call and waits: the reply's result, to read; or the callee's failure, thrown here.</summary>
        /// <exception cref="ServiceRevokedException">The object's app has stopped, or its universe is gone.</exception>
        public CrossReader Invoke(CrossWriter request)
        {
            var reply = new CrossReader(CrossChannel.Call(universe, request.Written, name), universe);
            CrossErrors.ThrowIfFailed(reply, name);
            return reply;
        }
    }

    /// <summary>The copying proxy of a contract, from its assembly's <see cref="CopyingProxyAttribute"/>.</summary>
    public static class CopyingProxies
    {
        private static readonly Dictionary<Type, CopyingProxyAttribute> s_byContract = new Dictionary<Type, CopyingProxyAttribute>();

        public static T Create<T>(CrossRemote remote) where T : class => (T)Create(typeof(T), remote);

        public static object Create(Type contract, CrossRemote remote) => Activator.CreateInstance(Find(contract).Proxy, remote);

        public static ICrossDispatcher Dispatcher(Type contract) => (ICrossDispatcher)Activator.CreateInstance(Find(contract).Dispatcher);

        /// <exception cref="ArgumentException">The contract has no copying proxy.</exception>
        public static CopyingProxyAttribute Find(Type contract)
        {
            lock (s_byContract)
            {
                if (s_byContract.TryGetValue(contract, out CopyingProxyAttribute known))
                    return known;
            }
            foreach (CopyingProxyAttribute attribute in contract.Assembly.GetCustomAttributes<CopyingProxyAttribute>())
            {
                if (attribute.Contract == contract)
                {
                    lock (s_byContract)
                        s_byContract[contract] = attribute;
                    return attribute;
                }
            }
            throw new ArgumentException($"{contract} has no copying proxy: mark it [ServiceContract] and reference OsNet.Generators");
        }

        /// <summary>How a contract is named to another universe, which resolves it in its own copy of the assembly.</summary>
        public static string NameOf(Type contract) => contract.FullName + ", " + contract.Assembly.GetName().Name;
    }

    /// <summary>A reply's status byte, and the exceptions a failed call is reported with.</summary>
    public static class CrossErrors
    {
        public const byte Succeeded = 0, Failed = 1, Revoked = 2;

        /// <summary>Writes <paramref name="exception"/> as the reply, over whatever was written.</summary>
        public static void Write(CrossWriter reply, Exception exception)
        {
            reply.Reset();
            if (exception is ServiceRevokedException)
            {
                reply.WriteByte(Revoked);
                return;
            }
            reply.WriteByte(Failed);
            reply.WriteString(exception.GetType().FullName);
            reply.WriteString(exception.Message);
        }

        public static void ThrowIfFailed(CrossReader reply, string service)
        {
            byte status = reply.ReadByte();
            if (status == Succeeded)
                return;
            if (status == Revoked)
                throw new ServiceRevokedException(service);
            string type = reply.ReadString();
            string message = reply.ReadString();
            throw type switch
            {
                "System.ArgumentException" => new ArgumentException(message),
                "System.ArgumentNullException" => new ArgumentNullException(null, message),
                "System.ArgumentOutOfRangeException" => new ArgumentOutOfRangeException(null, message),
                "System.InvalidOperationException" => new InvalidOperationException(message),
                "System.NotSupportedException" => new NotSupportedException(message),
                "System.OperationCanceledException" or "System.Threading.Tasks.TaskCanceledException" => new OperationCanceledException(message),
                "System.TimeoutException" => new TimeoutException(message),
                "System.UnauthorizedAccessException" => new UnauthorizedAccessException(message),
                "System.IO.IOException" => new System.IO.IOException(message),
                "System.Collections.Generic.KeyNotFoundException" => new KeyNotFoundException(message),
                _ => new InvalidOperationException(type + ": " + message),
            };
        }
    }

    /// <summary>The os.net ABI for calls between universes (<c>OsNetApps_Cross*</c>).</summary>
    public static unsafe class CrossChannel
    {
        private const int Ok = 0, TargetGone = -1, TimedOut = -3;

        [DllImport("osnet", EntryPoint = "OsNetApps_CrossCall")]
        private static extern int CrossCall(int target, byte* request, int length, byte** reply, int* replyLength);

        [DllImport("osnet", EntryPoint = "OsNetApps_CrossReceive")]
        private static extern long CrossReceive(byte** request, int* length, int* source, int timeoutMilliseconds);

        [DllImport("osnet", EntryPoint = "OsNetApps_CrossReply")]
        private static extern void CrossReply(long call, byte* reply, int length);

        [DllImport("osnet", EntryPoint = "OsNetApps_CrossFree")]
        private static extern void CrossFree(byte* memory);

        /// <summary>Sends <paramref name="request"/> to universe <paramref name="target"/> and waits for its reply.</summary>
        /// <exception cref="ServiceRevokedException">The universe is gone or was never there.</exception>
        /// <exception cref="TimeoutException">It did not answer.</exception>
        public static byte[] Call(int target, ReadOnlySpan<byte> request, string service)
        {
            byte* reply = null;
            int length = 0;
            int status;
            fixed (byte* bytes = request)
                status = CrossCall(target, bytes, request.Length, &reply, &length);
            if (status == TimedOut)
                throw new TimeoutException($"{service} did not answer");
            if (status != Ok)
                throw status == TargetGone ? new ServiceRevokedException(service) : new InvalidOperationException($"calls to {service} are refused");
            return Take(reply, length);
        }

        /// <summary>The calling universe's next call, waiting up to <paramref name="timeoutMilliseconds"/>; false on timeout or once its port is closed.</summary>
        public static bool TryReceive(int timeoutMilliseconds, out long call, out byte[] request, out int source, out bool closed)
        {
            byte* bytes = null;
            int length = 0, from = 0;
            call = CrossReceive(&bytes, &length, &from, timeoutMilliseconds);
            closed = call < 0;
            source = from;
            request = call > 0 ? Take(bytes, length) : null;
            return call > 0;
        }

        /// <summary>For a broker whose receiving is done elsewhere (the host's): the request it was handed, copied.</summary>
        public static byte[] Take(byte* memory, int length)
        {
            var copy = new byte[length];
            new ReadOnlySpan<byte>(memory, length).CopyTo(copy);
            CrossFree(memory);
            return copy;
        }

        public static void Reply(long call, ReadOnlySpan<byte> reply)
        {
            fixed (byte* bytes = reply)
                CrossReply(call, bytes, reply.Length);
        }
    }

    /// <summary>What the host lets other universes do with its services (its <see cref="CrossBroker"/> asks it).</summary>
    public interface ICrossHost
    {
        /// <summary>What <paramref name="name"/> is exported as, for universe <paramref name="client"/>; null if nothing is.</summary>
        /// <exception cref="InvalidCastException">It is exported under another contract.</exception>
        IRevocable Import(int client, string name, Type contract);

        /// <summary>Universe <paramref name="owner"/> exports <paramref name="service"/> (a copying proxy) as <paramref name="name"/>.</summary>
        void Export(int owner, string name, Type contract, object service);

        /// <summary>An exception nothing handled ended a thread of universe <paramref name="owner"/>'s app.</summary>
        void Crashed(int owner, string message);
    }

    /// <summary>
    /// One universe's side of copying calls (OS-Plan.md §3.11, D44): the objects it handed to other universes, by handle,
    /// and the requests other universes send it. A handle is usable only by the universe it was handed to.
    /// </summary>
    public sealed class CrossBroker
    {
        public const int ImportRequest = 1, InvokeRequest = 2, ReleaseRequest = 3, ExportRequest = 4, CrashedRequest = 5, StopRequest = 6;

        private sealed class Entry(object target, Type contract, int peer)
        {
            public object Target => target;
            public Type Contract => contract;
            public int Peer => peer;
            public ICrossDispatcher Dispatcher;
        }

        private readonly Dictionary<int, Entry> _entries = new Dictionary<int, Entry>();
        private int _next;

        /// <summary>This universe's broker.</summary>
        public static CrossBroker Local { get; } = new CrossBroker();

        /// <summary>This universe's id: 0 for the trusted one, until <see cref="Isolated.Enter"/> says otherwise.</summary>
        public int Universe { get; internal set; }

        /// <summary>The trusted universe's: what the host allows (<see cref="ICrossHost"/>).</summary>
        public ICrossHost Host { get; set; }

        /// <summary>For an isolated universe: asked to stop by the host.</summary>
        internal Action Stopping { get; set; }

        /// <summary>Enters <paramref name="target"/> (an <see cref="IRevocable"/> or the object itself) for universe <paramref name="peer"/>.</summary>
        public int Register(object target, Type contract, int peer)
        {
            lock (_entries)
            {
                int handle = ++_next;
                _entries.Add(handle, new Entry(target, contract, peer));
                return handle;
            }
        }

        /// <summary>A handle this universe handed out, coming back: its object, as the revocable proxy of <paramref name="contract"/> if it was wrapped.</summary>
        internal object Unwrap(int handle, Type contract)
        {
            Entry entry;
            lock (_entries)
            {
                if (!_entries.TryGetValue(handle, out entry))
                    throw new ServiceRevokedException(contract.Name);
            }
            return entry.Target is IRevocable revocable ? RevocableProxies.Create(contract, revocable) : entry.Target;
        }

        /// <summary>Universe <paramref name="peer"/> is gone: what was handed to it is forgotten.</summary>
        public int Forget(int peer)
        {
            lock (_entries)
            {
                var stale = new List<int>();
                foreach (KeyValuePair<int, Entry> entry in _entries)
                {
                    if (entry.Value.Peer == peer)
                        stale.Add(entry.Key);
                }
                foreach (int handle in stale)
                    _entries.Remove(handle);
                return stale.Count;
            }
        }

        /// <summary>Answers a request from universe <paramref name="source"/> into <paramref name="reply"/>; never throws.</summary>
        public void Dispatch(int source, byte[] request, CrossWriter reply)
        {
            try
            {
                var arguments = new CrossReader(request, source);
                switch (arguments.ReadInt32())
                {
                    case InvokeRequest:
                        Invoke(source, arguments, reply);
                        return;
                    case ImportRequest:
                        Import(source, arguments, reply);
                        return;
                    case ExportRequest:
                        Export(source, arguments, reply);
                        return;
                    case ReleaseRequest:
                        Release(source, arguments.ReadInt32());
                        reply.WriteByte(CrossErrors.Succeeded);
                        return;
                    case CrashedRequest:
                        Host?.Crashed(source, arguments.ReadString());
                        reply.WriteByte(CrossErrors.Succeeded);
                        return;
                    case StopRequest:
                        if (source == 0)
                            Stopping?.Invoke();
                        reply.WriteByte(CrossErrors.Succeeded);
                        return;
                    default:
                        throw new NotSupportedException("unknown cross-universe request");
                }
            }
            catch (Exception e)
            {
                CrossErrors.Write(reply, e);
            }
        }

        private void Invoke(int source, CrossReader arguments, CrossWriter reply)
        {
            int handle = arguments.ReadInt32();
            int member = arguments.ReadInt32();
            Entry entry;
            lock (_entries)
            {
                if (!_entries.TryGetValue(handle, out entry) || entry.Peer != source)
                    throw new ServiceRevokedException("handle " + handle);
            }
            ICrossDispatcher dispatcher = entry.Dispatcher ??= CopyingProxies.Dispatcher(entry.Contract);
            if (entry.Target is IRevocable revocable)
            {
                object target = revocable.Target;
                using (revocable.Enter())
                {
                    reply.WriteByte(CrossErrors.Succeeded);
                    dispatcher.Dispatch(target, member, arguments, reply);
                }
            }
            else
            {
                reply.WriteByte(CrossErrors.Succeeded);
                dispatcher.Dispatch(entry.Target, member, arguments, reply);
            }
        }

        private void Import(int source, CrossReader arguments, CrossWriter reply)
        {
            string name = arguments.ReadString();
            Type contract = Contract(arguments.ReadString());
            IRevocable service = Host?.Import(source, name, contract);
            reply.WriteByte(CrossErrors.Succeeded);
            reply.WriteInt32(service == null ? -1 : Register(service, contract, source));
        }

        private void Export(int source, CrossReader arguments, CrossWriter reply)
        {
            string name = arguments.ReadString();
            Type contract = Contract(arguments.ReadString());
            int handle = arguments.ReadInt32();
            if (Host == null)
                throw new NotSupportedException("only the host takes exports");
            Host.Export(source, name, contract, CopyingProxies.Create(contract, new CrossRemote(source, handle, name)));
            reply.WriteByte(CrossErrors.Succeeded);
        }

        private void Release(int source, int handle)
        {
            lock (_entries)
            {
                if (_entries.TryGetValue(handle, out Entry entry) && entry.Peer == source)
                    _entries.Remove(handle);
            }
        }

        private static Type Contract(string name)
            => Type.GetType(name, throwOnError: false) is { IsInterface: true } contract ? contract
                : throw new ArgumentException($"no contract {name} here");

        /// <summary>
        /// An isolated universe's broker thread: takes the calls the host sends (callbacks into this app, its exports, the
        /// request to stop) and answers each on the thread pool. Ends when the universe's port closes.
        /// </summary>
        internal void Serve()
        {
            while (true)
            {
                if (!CrossChannel.TryReceive(-1, out long call, out byte[] request, out int source, out bool closed))
                {
                    if (closed)
                        return;
                    continue;
                }
                ThreadPool.UnsafeQueueUserWorkItem(static state =>
                {
                    (CrossBroker broker, long call, byte[] request, int source) = state;
                    var reply = new CrossWriter(source);
                    broker.Dispatch(source, request, reply);
                    CrossChannel.Reply(call, reply.Written);
                }, (this, call, request, source), preferLocal: false);
            }
        }
    }

    /// <summary>The revocable proxy of a contract, from its assembly's <see cref="RevocableProxyAttribute"/>.</summary>
    public static class RevocableProxies
    {
        public static object Create(Type contract, IRevocable revocable)
        {
            foreach (RevocableProxyAttribute attribute in contract.Assembly.GetCustomAttributes<RevocableProxyAttribute>())
            {
                if (attribute.Contract == contract)
                    return Activator.CreateInstance(attribute.Proxy, revocable);
            }
            throw new ArgumentException($"{contract} has no revocable proxy: mark it [ServiceContract] and reference OsNet.Generators");
        }
    }
}
