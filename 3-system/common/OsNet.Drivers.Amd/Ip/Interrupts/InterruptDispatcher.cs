using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Amd.Interrupts
{
    /// <summary>Handles one interrupt vector, on the dispatcher's thread; it must not block.</summary>
    public delegate void IvHandler(in IvEntry entry);

    /// <summary>
    /// The IH ring's consumer: a thread that waits for the ring's MSI-X vector, takes every entry between the read and
    /// the write pointer (<c>amdgpu_ih.c</c> <c>amdgpu_ih_process()</c>), hands each to the handler registered for its
    /// client and source, and gives the read pointer back. Entries no handler wants are counted and the last one kept.
    /// </summary>
    /// <remarks>
    /// Nothing is allocated per entry (GPU-Plan.md §4.5a): entries are decoded into a struct and handlers are looked up in
    /// a short array. The wait has a timeout, so a lost interrupt delays an entry by at most <see cref="PollInterval"/>.
    /// </remarks>
    public sealed unsafe class InterruptDispatcher : IDisposable
    {
        public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

        private readonly IhV6_0 _ih;
        private readonly GpuMemory _ring;
        private readonly GpuMemory _writeBack;
        private readonly InterruptLine _line;
        private readonly uint _mask;
        private readonly Lock _lock = new Lock();
        private readonly Lock _drain = new Lock();
        private readonly long[] _byClient = new long[256];
        private (uint Client, uint Source, IvHandler Handler)[] _handlers = [];
        private Thread _thread;
        private volatile bool _stopping;
        private uint _readPointer;

        /// <param name="line">The ring's MSI-X vector; null to poll (the unit tests).</param>
        public InterruptDispatcher(IhV6_0 ih, GpuMemory ring, GpuMemory writeBack, InterruptLine line)
        {
            _ih = ih;
            _ring = ring;
            _writeBack = writeBack;
            _line = line;
            _mask = (uint)ring.Length - 1;
        }

        /// <summary>Interrupts the vector delivered; -1 without one.</summary>
        public long Delivered => _line?.Delivered ?? -1;

        public long Entries { get; private set; }
        public long Unhandled { get; private set; }
        public long Overflows { get; private set; }

        /// <summary>The last entry no handler took, if any.</summary>
        public IvEntry? LastUnhandled { get; private set; }

        /// <summary>Entries no handler took, by client and source: how many, and the first (for its data).</summary>
        public IReadOnlyList<(uint Client, uint Source, long Count, IvEntry First)> UnhandledBySource()
        {
            lock (_unhandled)
                return [.. _unhandled.OrderBy(u => u.Key).Select(u => (u.Key >> 8, u.Key & 0xFF, u.Value.Count, u.Value.First))];
        }

        private readonly Dictionary<uint, (long Count, IvEntry First)> _unhandled = [];

        public long CountFor(uint client) => Volatile.Read(ref _byClient[client & 0xFF]);

        public void Start()
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "amdgpu ih" };
            _thread.Start();
        }

        /// <summary>Calls <paramref name="handler"/> for every entry from <paramref name="client"/> with <paramref name="source"/>, until the result is disposed.</summary>
        public IDisposable Register(uint client, uint source, IvHandler handler)
        {
            lock (_lock)
            {
                var handlers = new List<(uint, uint, IvHandler)>(_handlers) { (client, source, handler) };
                _handlers = handlers.ToArray();
            }
            return new Registration(this, handler);
        }

        /// <summary>Takes every entry the IH has written and returns how many; on the dispatcher's thread, or the caller's in tests.</summary>
        public int Drain()
        {
            lock (_drain)
                return DrainOnce();
        }

        private int DrainOnce()
        {
            uint* ring = (uint*)_ring.At(0, _ring.Length);
            uint* writeBack = (uint*)_writeBack.At(0, 4);
            int taken = 0;
            while (true)
            {
                uint wptr = _ih.WritePointer(writeBack, ref _readPointer, _mask, out bool overflowed);
                if (overflowed)
                    Overflows++;
                if (wptr == _readPointer)
                    break;
                while (_readPointer != wptr)
                {
                    IvEntry entry = IvEntry.Decode(new ReadOnlySpan<uint>(ring + _readPointer / 4, IvEntry.Bytes / 4));
                    _readPointer = (_readPointer + IvEntry.Bytes) & _mask;
                    Dispatch(entry);
                    taken++;
                }
                _ih.SetReadPointer(_readPointer);
            }
            return taken;
        }

        public void Dispose()
        {
            _stopping = true;
            _thread?.Join(PollInterval * 4);
        }

        private void Run()
        {
            while (!_stopping)
            {
                if (_line == null)
                    Thread.Sleep(PollInterval);
                else if (_line.Wait((int)PollInterval.TotalMilliseconds) < 0)
                    return;
                if (!_stopping)
                    Drain();
            }
        }

        private void Dispatch(in IvEntry entry)
        {
            Entries++;
            Interlocked.Increment(ref _byClient[entry.ClientId]);
            foreach ((uint client, uint source, IvHandler handler) in _handlers)
            {
                if (client == entry.ClientId && source == entry.SourceId)
                {
                    handler(entry);
                    return;
                }
            }
            Unhandled++;
            LastUnhandled = entry;
            lock (_unhandled)
            {
                uint key = entry.ClientId << 8 | entry.SourceId & 0xFF;
                _unhandled[key] = _unhandled.TryGetValue(key, out var seen) ? (seen.Count + 1, seen.First) : (1, entry);
            }
        }

        private sealed class Registration(InterruptDispatcher owner, IvHandler handler) : IDisposable
        {
            public void Dispose()
            {
                lock (owner._lock)
                    owner._handlers = Array.FindAll(owner._handlers, h => h.Handler != handler);
            }
        }
    }
}
