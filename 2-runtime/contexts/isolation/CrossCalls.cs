using System;
using System.Collections.Generic;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// Calls between type universes (OS-Plan.md §3.11, D44): a request is a byte string copied into the kernel, queued on
    /// the target universe's port, taken by that universe's broker thread, and answered by a reply copied back. No object
    /// crosses, so neither universe ever holds the other's references; <c>OsNet.Runtime</c>'s copying proxies encode calls
    /// into requests.
    /// </summary>
    /// <remarks>
    /// <para>An isolated universe calls only the trusted one; the trusted one calls any (callbacks, control). A universe's
    /// teardown closes its port: calls into it fail, and its own calls in flight are abandoned. A call into an isolated
    /// universe gives up after <see cref="IsolatedReplyTimeout"/>, so an app that stops answering holds no trusted thread.</para>
    /// <para>Every export here is reached from the app world and catches nothing: none of them throws.</para>
    /// </remarks>
    internal static unsafe class CrossCalls
    {
        public const int Ok = 0, TargetGone = -1, Refused = -2, TimedOut = -3;

        /// <summary>How long a trusted caller waits for an isolated universe's reply.</summary>
        private const ulong IsolatedReplyTimeout = 30_000;

        private sealed class PendingCall
        {
            public long Id;
            public int Source;
            public int Target;
            public byte[] Request;
            public byte[] Reply;
            public int Status = TargetGone;
            public readonly KernelEvent Done = new KernelEvent(autoReset: false);
        }

        private sealed class Port
        {
            public readonly Queue<PendingCall> Pending = new Queue<PendingCall>();
            public readonly KernelEvent Arrived = new KernelEvent(autoReset: true);
            public bool Closed;
        }

        private static readonly Dictionary<int, Port> s_ports = new Dictionary<int, Port>();
        private static readonly Dictionary<long, PendingCall> s_taken = new Dictionary<long, PendingCall>();
        private static readonly HashSet<int> s_closed = new HashSet<int>();
        private static readonly System.Threading.Lock s_lock = new System.Threading.Lock();
        private static long s_nextId;

        /// <summary>Calls and replies so far, for diagnostics.</summary>
        public static long Calls;

        private static Port PortOf(int universe)
        {
            if (!s_ports.TryGetValue(universe, out Port port))
                s_ports.Add(universe, port = new Port());
            return port;
        }

        /// <summary>
        /// OsNetApps_CrossCall: sends <paramref name="request"/> to universe <paramref name="target"/>'s broker and waits for
        /// its reply, which it returns in native memory (<see cref="Free"/>).
        /// </summary>
        /// <returns><see cref="Ok"/>, or why there is no reply.</returns>
        public static int Call(int target, byte* request, int length, byte** reply, int* replyLength)
        {
            *reply = null;
            *replyLength = 0;
            ThreadControlBlock* self = Scheduler.Current;
            int source = self->UniverseId;
            if (length < 0 || target == source || source != 0 && target != 0)
                return Refused;
            if (target != 0 && Universes.Find(target) is not { IsIsolated: true })
                return TargetGone;
            var call = new PendingCall { Source = source, Target = target, Request = new ReadOnlySpan<byte>(request, length).ToArray() };
            Port port;
            lock (s_lock)
            {
                if (s_closed.Contains(target))
                    return TargetGone;
                port = PortOf(target);
                call.Id = ++s_nextId;
                port.Pending.Enqueue(call);
            }
            port.Arrived.Set();
            System.Threading.Interlocked.Increment(ref Calls);
            if (target != 0)
            {
                if (!call.Done.Wait(IsolatedReplyTimeout))
                {
                    Abandon(call);
                    return TimedOut;
                }
            }
            else
            {
                // An isolated caller: its teardown ends the wait (Isolation), and it then gives the call up.
                while (!call.Done.Wait(1000))
                {
                    if (self->Doomed != 0)
                    {
                        Abandon(call);
                        return TargetGone;
                    }
                }
            }
            if (call.Status != Ok)
                return call.Status;
            int bytes = call.Reply.Length;
            if (bytes != 0)
            {
                *reply = (byte*)NativeHeap.Allocate((ulong)bytes);
                if (*reply == null)
                    return Refused;
                call.Reply.CopyTo(new Span<byte>(*reply, bytes));
            }
            *replyLength = bytes;
            return Ok;
        }

        /// <summary>A call whose caller no longer waits: its reply, if one comes, is dropped.</summary>
        private static void Abandon(PendingCall call)
        {
            lock (s_lock)
                s_taken.Remove(call.Id);
        }

        /// <summary>
        /// The calling universe's next call: its request in native memory (<see cref="Free"/>) and the calling universe.
        /// Waits up to <paramref name="timeoutMilliseconds"/> (-1: no limit).
        /// </summary>
        /// <returns>The call's id for <see cref="Reply"/>; 0 on timeout; -1 once the port is closed.</returns>
        public static long Receive(byte** request, int* length, int* source, int timeoutMilliseconds)
            => Receive(Scheduler.Current->UniverseId, request, length, source, timeoutMilliseconds);

        /// <summary>OsNetHost_CrossReceive: the trusted universe's next call, for the host's broker.</summary>
        public static long ReceiveForHost(byte** request, int* length, int* source, int timeoutMilliseconds)
            => Scheduler.Current->UniverseId == 0 ? Receive(0, request, length, source, timeoutMilliseconds) : -1;

        /// <summary>OsNetApps_CrossReceive as the trusted universe's code binds it: only the host receives the trusted universe's calls.</summary>
        public static long RefuseReceive(byte** request, int* length, int* source, int timeoutMilliseconds) => -1;

        private static long Receive(int universe, byte** request, int* length, int* source, int timeoutMilliseconds)
        {
            *request = null;
            *length = 0;
            *source = 0;
            ulong deadline = timeoutMilliseconds < 0 ? ulong.MaxValue : Time.Tsc.NanosecondsSinceBoot + (ulong)timeoutMilliseconds * 1_000_000;
            ThreadControlBlock* self = Scheduler.Current;
            Port port;
            PendingCall call;
            while (true)
            {
                lock (s_lock)
                {
                    if (s_closed.Contains(universe))
                        return -1;
                    port = PortOf(universe);
                    if (port.Pending.TryDequeue(out call))
                    {
                        s_taken.Add(call.Id, call);
                        if (port.Pending.Count != 0)
                            port.Arrived.Set();
                        break;
                    }
                }
                ulong now = Time.Tsc.NanosecondsSinceBoot;
                if (now >= deadline || self->Doomed != 0)
                    return self->Doomed != 0 ? -1 : 0;
                ulong left = deadline == ulong.MaxValue ? 1000 : Math.Min(1000, (deadline - now) / 1_000_000 + 1);
                port.Arrived.Wait(left);
            }
            int bytes = call.Request.Length;
            if (bytes != 0)
            {
                *request = (byte*)NativeHeap.Allocate((ulong)bytes);
                call.Request.CopyTo(new Span<byte>(*request, bytes));
            }
            *length = bytes;
            *source = call.Source;
            return call.Id;
        }

        /// <summary>OsNetApps_CrossReply: answers call <paramref name="id"/>, which the calling universe received; ignored otherwise.</summary>
        public static void Reply(long id, byte* reply, int length)
        {
            PendingCall call;
            lock (s_lock)
            {
                if (!s_taken.TryGetValue(id, out call) || call.Target != Scheduler.Current->UniverseId || length < 0)
                    return;
                s_taken.Remove(id);
            }
            call.Reply = new ReadOnlySpan<byte>(reply, length).ToArray();
            call.Status = Ok;
            call.Done.Set();
        }

        /// <summary>OsNetApps_CrossFree: frees a request or reply this ABI handed out.</summary>
        public static void Free(byte* memory)
        {
            if (memory != null)
                NativeHeap.Free(memory);
        }

        /// <summary>Universe <paramref name="universe"/> is torn down: calls into it fail now and from now on.</summary>
        public static void Close(int universe)
        {
            var failed = new List<PendingCall>();
            Port port;
            lock (s_lock)
            {
                s_closed.Add(universe);
                if (s_ports.Remove(universe, out port))
                {
                    port.Closed = true;
                    while (port.Pending.TryDequeue(out PendingCall pending))
                        failed.Add(pending);
                }
                var taken = new List<long>();
                foreach (KeyValuePair<long, PendingCall> entry in s_taken)
                {
                    if (entry.Value.Target == universe)
                        taken.Add(entry.Key);
                }
                foreach (long id in taken)
                {
                    failed.Add(s_taken[id]);
                    s_taken.Remove(id);
                }
            }
            foreach (PendingCall call in failed)
            {
                call.Status = TargetGone;
                call.Done.Set();
            }
            port?.Arrived.Set();
        }
    }
}
