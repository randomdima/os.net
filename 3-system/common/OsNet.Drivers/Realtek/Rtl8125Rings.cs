// Ported from OpenBSD's rge(4) (README.md here): if_rge.c 1.50, if_rgereg.h 1.22.
//
// Copyright (c) 2019, 2020, 2023-2026
//	Kevin Lo <kevlo@openbsd.org>
//
// Permission to use, copy, modify, and distribute this software for any
// purpose with or without fee is hereby granted, provided that the above
// copyright notice and this permission notice appear in all copies.
//
// THE SOFTWARE IS PROVIDED "AS IS" AND THE AUTHOR DISCLAIMS ALL WARRANTIES
// WITH REGARD TO THIS SOFTWARE INCLUDING ALL IMPLIED WARRANTIES OF
// MERCHANTABILITY AND FITNESS. IN NO EVENT SHALL THE AUTHOR BE LIABLE FOR
// ANY SPECIAL, DIRECT, INDIRECT, OR CONSEQUENTIAL DAMAGES OR ANY DAMAGES
// WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS, WHETHER IN AN
// ACTION OF CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION, ARISING OUT OF
// OR IN CONNECTION WITH THE USE OR PERFORMANCE OF THIS SOFTWARE.

using System;
using System.Buffers.Binary;
using System.Threading;
using OsNet.Devices;

namespace OsNet.Drivers.Realtek
{
    /// <summary>
    /// The receive ring: 32-byte descriptors (<c>struct rge_rx_desc</c>), each owning one buffer of the buffer area; the
    /// chip owns a descriptor while its OWN bit is set, and the last one carries EOR, so the chip wraps after it. A
    /// frame longer than a buffer spans descriptors from SOF to EOF; such frames exceed the MTU and are dropped.
    /// </summary>
    /// <remarks>Not thread-safe: one thread drains it.</remarks>
    public sealed unsafe class Rtl8125ReceiveRing
    {
        public const int DescriptorBytes = 32;
        internal const uint Own = 0x80000000, EndOfRing = 0x40000000, StartOfFrame = 0x02000000, EndOfFrame = 0x01000000;
        internal const uint ErrorSummary = 0x00100000, FragmentLength = 0x00003fff;
        private const int AddressOffset = 16, ExtendedStatusOffset = 24, StatusOffset = 28;
        private const int FcsBytes = 4, MinimumFrameBytes = 14;

        private readonly byte* _descriptors;
        private readonly byte* _buffers;
        private readonly ulong _buffersPhysical;
        private int _next;

        /// <param name="descriptors">The CPU's view of <paramref name="count"/> descriptors, 256-byte aligned; <paramref name="descriptorsPhysical"/> their bus address.</param>
        /// <param name="buffers"><paramref name="count"/> buffers of <paramref name="bufferBytes"/>; <paramref name="buffersPhysical"/> their bus address.</param>
        public Rtl8125ReceiveRing(byte* descriptors, ulong descriptorsPhysical, byte* buffers, ulong buffersPhysical, int count, int bufferBytes)
        {
            if (count < 2 || bufferBytes is < 64 or > (int)FragmentLength)
                throw new ArgumentOutOfRangeException(nameof(count));
            _descriptors = descriptors;
            DescriptorsPhysical = descriptorsPhysical;
            _buffers = buffers;
            _buffersPhysical = buffersPhysical;
            Count = count;
            BufferBytes = bufferBytes;
        }

        public ulong DescriptorsPhysical { get; }
        public int Count { get; }
        public int BufferBytes { get; }

        /// <summary>The descriptor the next frame is taken from.</summary>
        public int Next => _next;

        public long Frames { get; private set; }
        public long Errors { get; private set; }
        /// <summary>Frames that spanned descriptors (longer than a buffer), dropped.</summary>
        public long TooLong { get; private set; }
        /// <summary>Frames shorter than an Ethernet header, dropped.</summary>
        public long Runts { get; private set; }

        /// <summary>Hands every descriptor to the chip, from the first (<c>rge_rx_list_init</c>).</summary>
        public void Reset()
        {
            new Span<byte>(_descriptors, Count * DescriptorBytes).Clear();
            for (int i = 0; i < Count; i++)
                Post(i);
            _next = 0;
        }

        /// <summary>The address first, then the status with OWN, so the chip never sees an owned descriptor half-written (<c>rge_newbuf</c>).</summary>
        private void Post(int index)
        {
            byte* descriptor = _descriptors + index * DescriptorBytes;
            Volatile.Write(ref *(ulong*)(descriptor + AddressOffset), _buffersPhysical + (ulong)(index * BufferBytes));
            Volatile.Write(ref *(uint*)(descriptor + ExtendedStatusOffset), 0u);
            Volatile.Write(ref *(uint*)(descriptor + StatusOffset), Own | (uint)BufferBytes | (index == Count - 1 ? EndOfRing : 0));
        }

        internal uint Status(int index) => Volatile.Read(ref *(uint*)(_descriptors + index * DescriptorBytes + StatusOffset));

        /// <summary>
        /// Takes every descriptor the chip has handed back, in order (<c>rge_rxeof</c>): a whole frame goes to
        /// <paramref name="receiver"/> without its FCS, straight from the buffer; then the descriptor goes back to the chip.
        /// </summary>
        /// <returns>The descriptors taken.</returns>
        public int Drain(IFrameReceiver receiver)
        {
            int taken = 0;
            while (taken < Count)
            {
                uint status = Status(_next);
                if ((status & Own) != 0)
                    break;
                int index = _next;
                _next = index == Count - 1 ? 0 : index + 1;
                taken++;
                bool start = (status & StartOfFrame) != 0, end = (status & EndOfFrame) != 0;
                if (!start || !end)
                {
                    if (start)
                        TooLong++;                          // counted once, at its first descriptor
                }
                else if ((status & ErrorSummary) != 0)
                {
                    Errors++;
                }
                else
                {
                    int length = (int)(status & FragmentLength) - FcsBytes;
                    if (length < MinimumFrameBytes || length > BufferBytes)
                    {
                        Runts++;
                    }
                    else
                    {
                        Frames++;
                        try
                        {
                            receiver?.Receive(new ReadOnlySpan<byte>(_buffers + index * BufferBytes, length));
                        }
                        catch (Exception)
                        {
                            Errors++;                           // one bad frame must not stop the ring
                        }
                    }
                }
                Post(index);
            }
            return taken;
        }
    }

    /// <summary>
    /// The transmit ring: 32-byte descriptors (<c>struct rge_tx_desc</c>), one per frame, each frame copied into its
    /// slot's buffer. A descriptor is the chip's while OWN is set; the last carries EOR.
    /// </summary>
    /// <remarks>Not thread-safe: its owner serialises enqueues and reclaims.</remarks>
    public sealed unsafe class Rtl8125TransmitRing
    {
        public const int DescriptorBytes = 32;
        internal const uint Own = 0x80000000, EndOfRing = 0x40000000, StartOfFrame = 0x20000000, EndOfFrame = 0x10000000;
        internal const uint TransmitError = 0x00800000;
        private const int StatusOffset = 0, ExtendedStatusOffset = 4, AddressOffset = 8;

        private readonly byte* _descriptors;
        private readonly byte* _buffers;
        private readonly ulong _buffersPhysical;
        private int _producer, _consumer, _inFlight;

        public Rtl8125TransmitRing(byte* descriptors, ulong descriptorsPhysical, byte* buffers, ulong buffersPhysical, int count, int bufferBytes)
        {
            if (count < 2 || bufferBytes is < 64 or > 0xffff)
                throw new ArgumentOutOfRangeException(nameof(count));
            _descriptors = descriptors;
            DescriptorsPhysical = descriptorsPhysical;
            _buffers = buffers;
            _buffersPhysical = buffersPhysical;
            Count = count;
            BufferBytes = bufferBytes;
        }

        public ulong DescriptorsPhysical { get; }
        public int Count { get; }
        public int BufferBytes { get; }

        /// <summary>Frames handed to the chip and not yet reclaimed.</summary>
        public int InFlight => _inFlight;

        public long Errors { get; private set; }

        /// <summary>Every descriptor the CPU's, the last marked EOR (<c>rge_tx_list_init</c>).</summary>
        public void Reset()
        {
            new Span<byte>(_descriptors, Count * DescriptorBytes).Clear();
            Volatile.Write(ref *(uint*)(_descriptors + (Count - 1) * DescriptorBytes + StatusOffset), EndOfRing);
            _producer = _consumer = _inFlight = 0;
        }

        /// <summary>
        /// Copies <paramref name="frame"/> into the next slot, zero-padded to <paramref name="paddedLength"/>, and hands its
        /// descriptor to the chip (<c>rge_encap</c> for one segment). The caller then starts the transmitter.
        /// </summary>
        /// <returns>False if every slot is in flight.</returns>
        public bool TryEnqueue(ReadOnlySpan<byte> frame, int paddedLength)
        {
            if (paddedLength < frame.Length || paddedLength > BufferBytes)
                throw new ArgumentOutOfRangeException(nameof(paddedLength));
            if (_inFlight == Count)
                return false;
            int index = _producer;
            var buffer = new Span<byte>(_buffers + index * BufferBytes, paddedLength);
            frame.CopyTo(buffer);
            buffer[frame.Length..].Clear();
            byte* descriptor = _descriptors + index * DescriptorBytes;
            Volatile.Write(ref *(ulong*)(descriptor + AddressOffset), _buffersPhysical + (ulong)(index * BufferBytes));
            Volatile.Write(ref *(uint*)(descriptor + ExtendedStatusOffset), 0u);
            Volatile.Write(ref *(uint*)(descriptor + StatusOffset),
                Own | StartOfFrame | EndOfFrame | (uint)paddedLength | (index == Count - 1 ? EndOfRing : 0));
            _producer = index == Count - 1 ? 0 : index + 1;
            _inFlight++;
            return true;
        }

        internal uint Status(int index) => Volatile.Read(ref *(uint*)(_descriptors + index * DescriptorBytes + StatusOffset));

        /// <summary>Takes back the slots the chip is done with, oldest first (<c>rge_txeof</c>).</summary>
        /// <returns>How many.</returns>
        public int Reclaim()
        {
            int reclaimed = 0;
            while (_inFlight > 0)
            {
                uint status = Status(_consumer);
                if ((status & Own) != 0)
                    break;
                if ((status & TransmitError) != 0)
                    Errors++;
                _consumer = _consumer == Count - 1 ? 0 : _consumer + 1;
                _inFlight--;
                reclaimed++;
            }
            return reclaimed;
        }
    }

    public static class Rtl8125Padding
    {
        /// <summary>The shortest frame the MAC checksums correctly, without FCS (<c>RGE_MIN_FRAMELEN</c>).</summary>
        public const int MinimumFrameBytes = 60;

        /// <summary>UDP data short of this, to PTP's ports, hangs an RTL8125A's or B's transmitter (<c>RGE_MIN_PATCHLEN</c>).</summary>
        private const int MinimumPtpUdpBytes = 47;

        /// <summary>
        /// How long <paramref name="frame"/> is sent (<c>rge_tx_offload</c>'s padding): at least 60 bytes, and on an RTL8125A
        /// or B, a short UDP datagram to port 319 or 320 padded to 47 bytes of UDP, as the chip looks for PTP messages there
        /// regardless of fragmentation and hangs on short ones. Padding goes after the IP datagram, so its length is unchanged.
        /// </summary>
        public static int PaddedLength(ReadOnlySpan<byte> frame, Rtl8125Variant variant)
        {
            int length = frame.Length, padding = 0;
            if (variant is Rtl8125Variant.Rtl8125A or Rtl8125Variant.Rtl8125B && length < 128 + MinimumPtpUdpBytes && length >= 14)
            {
                ushort etherType = BinaryPrimitives.ReadUInt16BigEndian(frame[12..]);
                int headers = 0, protocol = -1;
                if (etherType == 0x0800 && length >= 14 + 20)
                {
                    headers = 14 + (frame[14] & 0x0f) * 4;
                    protocol = frame[14 + 9];
                }
                else if (etherType == 0x86dd && length >= 14 + 40)
                {
                    headers = 14 + 40;
                    protocol = frame[14 + 6];
                }
                if (protocol == 17 && headers <= length)
                {
                    int udp = length - headers;
                    if (udp > 3 && udp < MinimumPtpUdpBytes)
                    {
                        ushort port = BinaryPrimitives.ReadUInt16BigEndian(frame[(headers + 2)..]);
                        if (port is 319 or 320)
                            padding = MinimumPtpUdpBytes - udp;
                    }
                    if (udp < 8)
                        padding = Math.Max(padding, 8 - udp);
                }
            }
            if (length + padding < MinimumFrameBytes)
                padding = MinimumFrameBytes - length;
            return length + padding;
        }
    }
}
