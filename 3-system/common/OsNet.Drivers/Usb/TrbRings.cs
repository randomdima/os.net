using System;
using System.Threading;

namespace OsNet.Drivers.Usb
{
    /// <summary>A Transfer Request Block's fields (xHCI 1.2 §4.11, §6.4): 16 bytes, the cycle bit in bit 0 of its control word.</summary>
    internal readonly record struct Trb(ulong Parameter, uint Status, uint Control)
    {
        public const int Bytes = 16;

        public const uint Cycle = 1u << 0;
        public const uint ToggleCycle = 1u << 1;          // Link
        public const uint InterruptOnShortPacket = 1u << 2;
        public const uint InterruptOnCompletion = 1u << 5;
        public const uint ImmediateData = 1u << 6;
        public const uint DirectionIn = 1u << 16;          // Data and Status stages

        public const uint Normal = 1, SetupStage = 2, DataStage = 3, StatusStage = 4, Link = 6;
        public const uint EnableSlot = 9, DisableSlot = 10, AddressDevice = 11, ConfigureEndpoint = 12, EvaluateContext = 13;
        public const uint TransferEvent = 32, CommandCompletionEvent = 33, PortStatusChangeEvent = 34;

        public const byte Success = 1, ShortPacket = 13;

        public uint Type => (Control >> 10) & 0x3F;

        /// <summary>An event's completion code (Table 6-90).</summary>
        public byte CompletionCode => (byte)(Status >> 24);

        /// <summary>An event's slot ID.</summary>
        public byte SlotId => (byte)(Control >> 24);

        /// <summary>A Transfer Event's endpoint, as a device context index (DCI).</summary>
        public int EndpointIndex => (int)(Control >> 16) & 0x1F;

        /// <summary>A Transfer Event's bytes not transferred.</summary>
        public int Remaining => (int)(Status & 0xFFFFFF);

        public static uint TypeBits(uint type) => type << 10;
    }

    /// <summary>
    /// A producer ring: the command ring or an endpoint's transfer ring (xHCI §4.9.2). One segment, closed by a Link TRB
    /// back to its start that toggles the cycle; the controller owns a TRB whose cycle bit matches its own cycle state.
    /// </summary>
    /// <remarks>Not thread-safe: each ring's owner serialises enqueues.</remarks>
    internal sealed unsafe class TrbRing
    {
        private readonly byte* _memory;
        private readonly int _count;
        private int _enqueue;
        private bool _cycle = true;

        /// <param name="memory">The CPU's view of <paramref name="count"/> zeroed TRBs, 64-byte aligned, within one 64 KiB page.</param>
        /// <param name="physical">Its bus address.</param>
        public TrbRing(byte* memory, ulong physical, int count)
        {
            if (count < 2)
                throw new ArgumentOutOfRangeException(nameof(count));
            _memory = memory;
            Physical = physical;
            _count = count;
            Write(count - 1, new Trb(physical, 0, Trb.TypeBits(Trb.Link) | Trb.ToggleCycle));
        }

        public ulong Physical { get; }

        /// <summary>The cycle state the controller starts with (DCS, RCS): set.</summary>
        public const bool InitialCycle = true;

        /// <summary>TRBs that fit before the ring is full, if the controller has consumed everything enqueued.</summary>
        public int Capacity => _count - 1;

        /// <summary>Where the next TRB goes, with the producer's cycle state in bit 0: a Set TR Dequeue Pointer command's parameter.</summary>
        public ulong EnqueuePointer => Physical + (ulong)(_enqueue * Trb.Bytes) | (_cycle ? 1UL : 0);

        /// <summary>
        /// Writes <paramref name="trbs"/> as one transfer descriptor or command, the first one's cycle bit last, so the
        /// controller never sees part of it.
        /// </summary>
        /// <returns>The bus address of each TRB written, in order, into <paramref name="addresses"/> (if not empty).</returns>
        public void Enqueue(ReadOnlySpan<Trb> trbs, Span<ulong> addresses = default)
        {
            int first = _enqueue;
            bool firstCycle = _cycle;
            for (int i = 0; i < trbs.Length; i++)
            {
                if (!addresses.IsEmpty)
                    addresses[i] = Physical + (ulong)(_enqueue * Trb.Bytes);
                uint control = trbs[i].Control & ~Trb.Cycle;
                bool owned = i == 0 ? !_cycle : _cycle;
                Write(_enqueue, trbs[i] with { Control = control | (owned ? Trb.Cycle : 0) });
                Advance();
            }
            Thread.MemoryBarrier();
            uint* firstControl = (uint*)(_memory + first * Trb.Bytes + 12);
            Volatile.Write(ref *firstControl, (*firstControl & ~Trb.Cycle) | (firstCycle ? Trb.Cycle : 0));
        }

        private void Advance()
        {
            _enqueue++;
            if (_enqueue < _count - 1)
                return;
            uint* link = (uint*)(_memory + (_count - 1) * Trb.Bytes + 12);
            Volatile.Write(ref *link, (*link & ~Trb.Cycle) | (_cycle ? Trb.Cycle : 0));
            _cycle = !_cycle;
            _enqueue = 0;
        }

        /// <summary>The TRB at <paramref name="index"/>, as the controller would read it (tests).</summary>
        public Trb Read(int index)
        {
            byte* at = _memory + index * Trb.Bytes;
            return new Trb(*(ulong*)at, *(uint*)(at + 8), Volatile.Read(ref *(uint*)(at + 12)));
        }

        private void Write(int index, Trb trb)
        {
            byte* at = _memory + index * Trb.Bytes;
            *(ulong*)at = trb.Parameter;
            *(uint*)(at + 8) = trb.Status;
            Volatile.Write(ref *(uint*)(at + 12), trb.Control);
        }
    }

    /// <summary>
    /// The event ring's consumer side (xHCI §4.9.4): one segment; an event is new while its cycle bit matches the
    /// consumer's cycle state, which toggles at each wrap.
    /// </summary>
    internal sealed unsafe class EventRing
    {
        private readonly byte* _memory;
        private readonly int _count;
        private int _dequeue;
        private bool _cycle = true;

        public EventRing(byte* memory, ulong physical, int count)
        {
            _memory = memory;
            Physical = physical;
            _count = count;
        }

        public ulong Physical { get; }
        public int Count => _count;

        /// <summary>Where the consumer is: what ERDP gets after events were taken.</summary>
        public ulong DequeuePointer => Physical + (ulong)(_dequeue * Trb.Bytes);

        public bool TryDequeue(out Trb trb)
        {
            byte* at = _memory + _dequeue * Trb.Bytes;
            uint control = Volatile.Read(ref *(uint*)(at + 12));
            if (((control & Trb.Cycle) != 0) != _cycle)
            {
                trb = default;
                return false;
            }
            trb = new Trb(*(ulong*)at, *(uint*)(at + 8), control);
            if (++_dequeue == _count)
            {
                _dequeue = 0;
                _cycle = !_cycle;
            }
            return true;
        }
    }
}
