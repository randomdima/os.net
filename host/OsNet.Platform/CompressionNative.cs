using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace OsNet.Platform
{
    /// <summary>
    /// System.IO.Compression's native shim (libSystem.IO.Compression.Native's zlib exports) in IL, for every app
    /// (UI-Engine-Plan.md §10, decided 2026-11-29): Deflate, ZLib and GZip streams, ZipArchive, and the UI engine's PNG.
    /// Inflate is complete (RFC 1950-1952) and resumable at any input byte. Deflate writes stored blocks at level 0, else
    /// fixed-Huffman blocks of greedy LZ77 matches: valid streams, not zlib's ratios. Brotli and Zstandard are not
    /// provided; their streams fail to start.
    /// </summary>
    public static unsafe class CompressionNative
    {
        /// <summary>ZLibNative.ZStream (PAL_ZStream).</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct ZStream
        {
            public byte* NextIn;
            public byte* NextOut;
            public byte* Message;
            public nint InternalState;
            public uint AvailIn;
            public uint AvailOut;
        }

        /// <summary>zlib's return codes and flush modes, as ZLibNative.ErrorCode and FlushCode number them.</summary>
        public const int Ok = 0, StreamEnd = 1, StreamError = -2, DataError = -3, MemError = -4, BufError = -5;
        public const int NoFlush = 0, SyncFlush = 2, Finish = 4, Block = 5;

        private static readonly byte[] s_badData = Pinned("invalid compressed data");
        private static readonly byte[] s_badState = Pinned("invalid stream state");

        private static byte[] Pinned(string text)
        {
            byte[] bytes = GC.AllocateArray<byte>(text.Length + 1, pinned: true);
            System.Text.Encoding.ASCII.GetBytes(text, bytes);
            return bytes;
        }

        private static T State<T>(ZStream* stream) where T : class
            => stream != null && stream->InternalState != 0 ? GCHandle.FromIntPtr(stream->InternalState).Target as T : null;

        private static int Fail(ZStream* stream, int code)
        {
            fixed (byte* message = code == DataError ? s_badData : s_badState)
                stream->Message = message;      // pinned arrays: the pointer outlives the fixed block
            return code;
        }

        // ---- inflate ----

        [AbiExport("CompressionNative_InflateInit2_")]
        public static int InflateInit2(ZStream* stream, int windowBits)
        {
            if (stream == null || Inflater.WrapperFor(windowBits) is not Wrapper wrapper)
                return StreamError;
            stream->Message = null;
            stream->InternalState = GCHandle.ToIntPtr(GCHandle.Alloc(new Inflater(wrapper)));
            return Ok;
        }

        [AbiExport("CompressionNative_InflateReset2_")]
        public static int InflateReset2(ZStream* stream, int windowBits)
        {
            Inflater inflater = State<Inflater>(stream);
            if (inflater == null || Inflater.WrapperFor(windowBits) is not Wrapper wrapper)
                return StreamError;
            inflater.Reset(wrapper);
            stream->Message = null;
            return Ok;
        }

        [AbiExport("CompressionNative_Inflate")]
        public static int Inflate(ZStream* stream, int flush)
        {
            Inflater inflater = State<Inflater>(stream);
            if (inflater == null || (stream->NextIn == null && stream->AvailIn != 0) || (stream->NextOut == null && stream->AvailOut != 0))
                return StreamError;
            int result = inflater.Run(stream);
            return result < 0 && result != BufError ? Fail(stream, result) : result;
        }

        [AbiExport("CompressionNative_InflateEnd")]
        public static int InflateEnd(ZStream* stream) => End(stream);

        // ---- deflate ----

        [AbiExport("CompressionNative_DeflateInit2_")]
        public static int DeflateInit2(ZStream* stream, int level, int method, int windowBits, int memLevel, int strategy)
        {
            if (stream == null || method != 8 || level is < -1 or > 9 || memLevel is < 1 or > 9 || Deflater.WrapperFor(windowBits) is not Wrapper wrapper)
                return StreamError;
            stream->Message = null;
            stream->InternalState = GCHandle.ToIntPtr(GCHandle.Alloc(new Deflater(wrapper, level == -1 ? 6 : level, strategy)));
            return Ok;
        }

        [AbiExport("CompressionNative_DeflateReset")]
        public static int DeflateReset(ZStream* stream)
        {
            Deflater deflater = State<Deflater>(stream);
            if (deflater == null)
                return StreamError;
            deflater.Reset();
            return Ok;
        }

        [AbiExport("CompressionNative_Deflate")]
        public static int Deflate(ZStream* stream, int flush)
        {
            Deflater deflater = State<Deflater>(stream);
            if (deflater == null || flush is not (NoFlush or SyncFlush or Finish or Block) || (stream->NextIn == null && stream->AvailIn != 0))
                return StreamError;
            return deflater.Run(stream, flush);
        }

        [AbiExport("CompressionNative_DeflateEnd")]
        public static int DeflateEnd(ZStream* stream) => End(stream);

        private static int End(ZStream* stream)
        {
            if (stream == null || stream->InternalState == 0)
                return StreamError;
            GCHandle.FromIntPtr(stream->InternalState).Free();
            stream->InternalState = 0;
            return Ok;
        }

        // ---- checksums ----

        private static readonly uint[] s_crcTable = CrcTable();

        private static uint[] CrcTable()
        {
            var table = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
                table[n] = c;
            }
            return table;
        }

        [AbiExport("CompressionNative_Crc32")]
        public static uint Crc32(uint crc, byte* buffer, int length)
            => buffer == null || length <= 0 ? crc : Crc32(crc, new ReadOnlySpan<byte>(buffer, length));

        internal static uint Crc32(uint crc, ReadOnlySpan<byte> data)
        {
            uint c = ~crc;
            foreach (byte b in data)
                c = s_crcTable[(c ^ b) & 0xFF] ^ (c >> 8);
            return ~c;
        }

        internal static uint Adler32(uint adler, ReadOnlySpan<byte> data)
        {
            uint a = adler & 0xFFFF, b = adler >> 16;
            while (data.Length > 0)
            {
                int n = Math.Min(data.Length, 5552);    // the most bytes before the sums can overflow 32 bits
                foreach (byte x in data[..n])
                {
                    a += x;
                    b += a;
                }
                a %= 65521;
                b %= 65521;
                data = data[n..];
            }
            return b << 16 | a;
        }

        internal enum Wrapper : byte { Raw, Zlib, Gzip, Detect }

        // ---- shared tables (RFC 1951 §3.2.5) ----

        internal static readonly ushort[] LengthBase = { 3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258 };
        internal static readonly byte[] LengthExtra = { 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0 };
        internal static readonly ushort[] DistanceBase = { 1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577 };
        internal static readonly byte[] DistanceExtra = { 0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13 };

        /// <summary>
        /// A canonical Huffman code for decoding: a table of the codes up to <see cref="FastBits"/> long, bit-reversed,
        /// and counts and symbols for longer ones, decoded a bit at a time as zlib's puff.c does (zlib licence; a reference).
        /// </summary>
        internal sealed class Huffman
        {
            public const int FastBits = 9;
            public readonly short[] Fast = new short[1 << FastBits];     // symbol << 4 | length, or -1
            public readonly short[] Counts = new short[16];
            public readonly short[] Symbols;

            public Huffman(int symbols) => Symbols = new short[symbols];

            /// <summary>Builds the code from each symbol's length; false when the lengths over-subscribe the code space.</summary>
            public bool Build(ReadOnlySpan<byte> lengths)
            {
                Array.Clear(Counts);
                foreach (byte length in lengths)
                    Counts[length]++;
                Counts[0] = 0;
                int left = 1;
                for (int length = 1; length < 16; length++)
                {
                    left = (left << 1) - Counts[length];
                    if (left < 0)
                        return false;
                }
                Span<short> offsets = stackalloc short[16];
                for (int length = 1; length < 15; length++)
                    offsets[length + 1] = (short)(offsets[length] + Counts[length]);
                for (int symbol = 0; symbol < lengths.Length; symbol++)
                {
                    if (lengths[symbol] != 0)
                        Symbols[offsets[lengths[symbol]]++] = (short)symbol;
                }
                Array.Fill(Fast, (short)-1);
                int code = 0, index = 0;
                for (int length = 1; length <= FastBits; length++)
                {
                    for (int i = 0; i < Counts[length]; i++, code++, index++)
                    {
                        int reversed = Reverse(code, length);
                        for (int fill = reversed; fill < Fast.Length; fill += 1 << length)
                            Fast[fill] = (short)(Symbols[index] << 4 | length);
                    }
                    code <<= 1;
                }
                return true;
            }
        }

        internal static int Reverse(int code, int length)
        {
            int reversed = 0;
            for (int i = 0; i < length; i++, code >>= 1)
                reversed = reversed << 1 | (code & 1);
            return reversed;
        }

        // ---- the inflater ----

        /// <summary>
        /// A resumable decoder. Input is taken into a buffer of its own and decoded unit by unit (a header, a table, a
        /// literal, a length and distance); a unit the input ends inside is rolled back and waits for more. Output goes
        /// through the 32 KiB window and a queue the caller's buffer drains.
        /// </summary>
        private sealed class Inflater
        {
            private enum Step : byte { Header, BlockHeader, Stored, Codes, Trailer, Done }

            private Wrapper _wrapper;
            private Step _step;
            private bool _last;
            private int _storedLeft;

            private byte[] _in = new byte[8192];
            private int _inPosition, _inEnd;
            private ulong _bits;
            private int _count;

            private readonly byte[] _window = new byte[32768];
            private int _windowPosition;
            private long _total;
            private byte[] _pending = new byte[65536];
            private int _pendingStart, _pendingEnd;

            private readonly Huffman _lengths = new Huffman(288), _distances = new Huffman(32), _codeLengths = new Huffman(19);
            private static readonly Huffman s_fixedLengths = FixedCode(288), s_fixedDistances = FixedCode(32);
            private Huffman _literalCode, _distanceCode;

            public Inflater(Wrapper wrapper) => Reset(wrapper);

            public static Wrapper? WrapperFor(int windowBits) => windowBits switch
            {
                >= -15 and <= -8 => Wrapper.Raw,
                >= 8 and <= 15 => Wrapper.Zlib,
                >= 24 and <= 31 => Wrapper.Gzip,
                >= 40 and <= 47 => Wrapper.Detect,
                0 => Wrapper.Zlib,              // the window size from the stream's header
                _ => null,
            };

            private static Huffman FixedCode(int symbols)
            {
                var code = new Huffman(symbols);
                var lengths = new byte[symbols];
                if (symbols == 288)
                {
                    lengths.AsSpan(0, 144).Fill(8);
                    lengths.AsSpan(144, 112).Fill(9);
                    lengths.AsSpan(256, 24).Fill(7);
                    lengths.AsSpan(280, 8).Fill(8);
                }
                else
                    lengths.AsSpan().Fill(5);
                code.Build(lengths);
                return code;
            }

            public void Reset(Wrapper wrapper)
            {
                _wrapper = wrapper;
                _step = wrapper == Wrapper.Raw ? Step.BlockHeader : Step.Header;
                _last = false;
                _bits = 0;
                _count = 0;
                _inPosition = _inEnd = 0;
                _pendingStart = _pendingEnd = 0;
                _windowPosition = 0;
                _total = 0;
                _crc = 0xFFFFFFFF;
                (_adlerA, _adlerB, _adlerRun) = (1, 0, 0);
            }

            public int Run(ZStream* stream)
            {
                uint takenIn = stream->AvailIn;
                Take(stream);
                bool progress = takenIn > 0;
                while (true)
                {
                    if (Drain(stream))
                        progress = true;
                    if (_step == Step.Done)
                    {
                        if (_pendingStart != _pendingEnd)
                            return Ok;
                        GiveBackUnused(stream, takenIn);
                        return StreamEnd;
                    }
                    if (stream->AvailOut == 0)
                        return progress ? Ok : BufError;
                    int produced = _pendingEnd - _pendingStart;
                    int result = Decode((int)Math.Min(stream->AvailOut, int.MaxValue / 2));
                    if (result < 0)
                        return result;
                    if (_pendingEnd - _pendingStart == produced && _step != Step.Done)
                    {
                        Drain(stream);
                        return progress ? Ok : BufError;    // the input ends inside a unit
                    }
                }
            }

            /// <summary>Moves the caller's input into the buffer, compacting what was decoded.</summary>
            private void Take(ZStream* stream)
            {
                int n = (int)stream->AvailIn;
                if (n == 0)
                    return;
                if (_inPosition > 0)
                {
                    Buffer.BlockCopy(_in, _inPosition, _in, 0, _inEnd - _inPosition);
                    _inEnd -= _inPosition;
                    _inPosition = 0;
                }
                if (_inEnd + n > _in.Length)
                    Array.Resize(ref _in, Math.Max(_in.Length * 2, _inEnd + n));
                new ReadOnlySpan<byte>(stream->NextIn, n).CopyTo(_in.AsSpan(_inEnd));
                _inEnd += n;
                stream->NextIn += n;
                stream->AvailIn = 0;
            }

            /// <summary>After the end: the whole bytes past the trailer go back to the caller (a gzip member may follow).</summary>
            private void GiveBackUnused(ZStream* stream, uint takenIn)
            {
                _inPosition -= _count / 8;
                _bits = 0;
                _count = 0;
                int unused = (int)Math.Min(_inEnd - _inPosition, takenIn);
                stream->NextIn -= unused;
                stream->AvailIn += (uint)unused;
                _inEnd -= unused;
            }

            private bool Drain(ZStream* stream)
            {
                int n = (int)Math.Min((uint)(_pendingEnd - _pendingStart), stream->AvailOut);
                if (n == 0)
                    return false;
                _pending.AsSpan(_pendingStart, n).CopyTo(new Span<byte>(stream->NextOut, n));
                stream->NextOut += n;
                stream->AvailOut -= (uint)n;
                _pendingStart += n;
                if (_pendingStart == _pendingEnd)
                    _pendingStart = _pendingEnd = 0;
                return true;
            }

            private void Emit(byte value)
            {
                if (_pendingEnd == _pending.Length)
                {
                    if (_pendingStart > 0)
                    {
                        Buffer.BlockCopy(_pending, _pendingStart, _pending, 0, _pendingEnd - _pendingStart);
                        _pendingEnd -= _pendingStart;
                        _pendingStart = 0;
                    }
                    else
                        Array.Resize(ref _pending, _pending.Length * 2);
                }
                _pending[_pendingEnd++] = value;
                _window[_windowPosition] = value;
                _windowPosition = (_windowPosition + 1) & 32767;
                _total++;
                if (_wrapper == Wrapper.Gzip)
                    _crc = s_crcTable[(_crc ^ value) & 0xFF] ^ (_crc >> 8);
                else
                {
                    _adlerA += value;
                    _adlerB += _adlerA;
                    if (++_adlerRun == 5552)        // the most bytes before the sums can overflow 32 bits
                    {
                        _adlerA %= 65521;
                        _adlerB %= 65521;
                        _adlerRun = 0;
                    }
                }
            }

            // Running checks of the output: CRC-32 (gzip, kept inverted) or Adler-32 (zlib); raw streams compute one and ignore it.
            private uint _crc = 0xFFFFFFFF, _adlerA = 1, _adlerB;
            private int _adlerRun;

            private uint Check => _wrapper == Wrapper.Gzip ? ~_crc : (_adlerB % 65521) << 16 | (_adlerA % 65521);

            // Bits, least significant first, from the buffer; a unit saves the position and restores it if the input runs out.
            private (int Position, ulong Bits, int Count) Save() => (_inPosition, _bits, _count);

            private void Restore((int Position, ulong Bits, int Count) saved) => (_inPosition, _bits, _count) = saved;

            private bool Need(int n)
            {
                while (_count < n)
                {
                    if (_inPosition == _inEnd)
                        return false;
                    _bits |= (ulong)_in[_inPosition++] << _count;
                    _count += 8;
                }
                return true;
            }

            private int Bits(int n)
            {
                int value = (int)(_bits & ((1UL << n) - 1));
                _bits >>= n;
                _count -= n;
                return value;
            }

            private bool TryBits(int n, out int value)
            {
                value = 0;
                if (!Need(n))
                    return false;
                value = Bits(n);
                return true;
            }

            private bool TryByte(out int value) => TryBits(8, out value);

            /// <summary>A symbol of <paramref name="code"/>: -1 when the input ends inside it, -2 for a code the table lacks.</summary>
            private int Symbol(Huffman code)
            {
                while (_count <= 56 && _inPosition < _inEnd)
                {
                    _bits |= (ulong)_in[_inPosition++] << _count;
                    _count += 8;
                }
                short fast = code.Fast[(int)(_bits & ((1 << Huffman.FastBits) - 1))];
                if (fast >= 0 && (fast & 15) <= _count)
                {
                    Bits(fast & 15);
                    return fast >> 4;
                }
                int first = 0, index = 0, value = 0;
                ulong bits = _bits;
                for (int length = 1; length < 16; length++)
                {
                    if (length > _count)
                        return -1;
                    value |= (int)(bits & 1);
                    bits >>= 1;
                    int count = code.Counts[length];
                    if (value - count < first)
                    {
                        Bits(length);
                        return code.Symbols[index + value - first];
                    }
                    index += count;
                    first = (first + count) << 1;
                    value <<= 1;
                }
                return -2;
            }

            /// <summary>Decodes units until about <paramref name="room"/> bytes are pending or the input ends inside one; a negative zlib code on bad data.</summary>
            private int Decode(int room)
            {
                while (_pendingEnd - _pendingStart < room)
                {
                    var saved = Save();
                    switch (_step)
                    {
                        case Step.Header:
                        {
                            int header = Header();
                            if (header == 0)
                            {
                                Restore(saved);
                                return Ok;
                            }
                            if (header < 0)
                                return DataError;
                            _step = Step.BlockHeader;
                            break;
                        }
                        case Step.BlockHeader:
                        {
                            if (_last)
                            {
                                _step = Step.Trailer;
                                break;
                            }
                            if (!TryBits(3, out int header))
                                return Ok;
                            bool last = (header & 1) != 0;
                            int type = header >> 1;
                            if (type == 0)
                            {
                                Bits(_count % 8);
                                if (!TryBits(16, out int length) || !TryBits(16, out int complement))
                                {
                                    Restore(saved);
                                    return Ok;
                                }
                                if ((length ^ 0xFFFF) != complement)
                                    return DataError;
                                _storedLeft = length;
                                _step = Step.Stored;
                                _last = last;
                            }
                            else if (type == 1)
                            {
                                (_literalCode, _distanceCode) = (s_fixedLengths, s_fixedDistances);
                                _step = Step.Codes;
                                _last = last;
                            }
                            else if (type == 2)
                            {
                                int tables = Tables();
                                if (tables == 0)
                                {
                                    Restore(saved);
                                    return Ok;
                                }
                                if (tables < 0)
                                    return DataError;
                                (_literalCode, _distanceCode) = (_lengths, _distances);
                                _step = Step.Codes;
                                _last = last;
                            }
                            else
                                return DataError;
                            break;
                        }
                        case Step.Stored:
                            if (_storedLeft == 0)
                            {
                                _step = Step.BlockHeader;
                                break;
                            }
                            if (!TryByte(out int stored))
                                return Ok;
                            Emit((byte)stored);
                            _storedLeft--;
                            break;
                        case Step.Codes:
                        {
                            int symbol = Symbol(_literalCode);
                            if (symbol == -1)
                            {
                                Restore(saved);
                                return Ok;
                            }
                            if (symbol < 0 || symbol > 285)
                                return DataError;
                            if (symbol < 256)
                            {
                                Emit((byte)symbol);
                                break;
                            }
                            if (symbol == 256)
                            {
                                _step = Step.BlockHeader;
                                break;
                            }
                            symbol -= 257;
                            if (!TryBits(LengthExtra[symbol], out int extra))
                            {
                                Restore(saved);
                                return Ok;
                            }
                            int length = LengthBase[symbol] + extra;
                            int distanceSymbol = Symbol(_distanceCode);
                            if (distanceSymbol == -1)
                            {
                                Restore(saved);
                                return Ok;
                            }
                            if (distanceSymbol < 0 || distanceSymbol > 29)
                                return DataError;
                            if (!TryBits(DistanceExtra[distanceSymbol], out int distanceExtra))
                            {
                                Restore(saved);
                                return Ok;
                            }
                            int distance = DistanceBase[distanceSymbol] + distanceExtra;
                            if (distance > _total || distance > 32768)
                                return DataError;
                            for (int i = 0; i < length; i++)
                                Emit(_window[(_windowPosition - distance) & 32767]);
                            break;
                        }
                        case Step.Trailer:
                        {
                            int trailer = Trailer();
                            if (trailer == 0)
                            {
                                Restore(saved);
                                return Ok;
                            }
                            if (trailer < 0)
                                return DataError;
                            _step = Step.Done;
                            return Ok;
                        }
                        case Step.Done:
                            return Ok;
                    }
                }
                return Ok;
            }

            /// <summary>The zlib or gzip header: 1 when read, 0 when the input ends inside it, -1 when it is not one.</summary>
            private int Header()
            {
                if (!TryByte(out int first) || !TryByte(out int second))
                    return 0;
                if (_wrapper == Wrapper.Detect)
                    _wrapper = first == 0x1F && second == 0x8B ? Wrapper.Gzip : Wrapper.Zlib;
                if (_wrapper == Wrapper.Zlib)
                {
                    // CM 8, a window of at most 32 KiB, a check that divides by 31, and no preset dictionary.
                    return (first & 15) == 8 && first >> 4 <= 7 && (first << 8 | second) % 31 == 0 && (second & 0x20) == 0 ? 1 : -1;
                }
                if (first != 0x1F || second != 0x8B)
                    return -1;
                if (!TryByte(out int method) || !TryByte(out int flags))
                    return 0;
                if (method != 8 || (flags & 0xE0) != 0)
                    return -1;
                for (int i = 0; i < 6; i++)     // mtime, xfl, os
                {
                    if (!TryByte(out _))
                        return 0;
                }
                if ((flags & 4) != 0)
                {
                    if (!TryBits(16, out int extra))
                        return 0;
                    for (int i = 0; i < extra; i++)
                    {
                        if (!TryByte(out _))
                            return 0;
                    }
                }
                for (int field = 8; field <= 16; field <<= 1)      // FNAME, FCOMMENT: zero-terminated
                {
                    if ((flags & field) == 0)
                        continue;
                    int b;
                    do
                    {
                        if (!TryByte(out b))
                            return 0;
                    }
                    while (b != 0);
                }
                if ((flags & 2) != 0 && !TryBits(16, out _))
                    return 0;
                return 1;
            }

            /// <summary>The trailer after the last block, byte-aligned: 1 when it matches, 0 when the input ends inside it, -1 when it does not.</summary>
            private int Trailer()
            {
                Bits(_count % 8);
                if (_wrapper == Wrapper.Raw)
                    return 1;
                Span<byte> trailer = stackalloc byte[8];
                int length = _wrapper == Wrapper.Gzip ? 8 : 4;
                for (int i = 0; i < length; i++)
                {
                    if (!TryByte(out int b))
                        return 0;
                    trailer[i] = (byte)b;
                }
                if (_wrapper == Wrapper.Zlib)
                    return BinaryPrimitives.ReadUInt32BigEndian(trailer) == Check ? 1 : -1;
                return BinaryPrimitives.ReadUInt32LittleEndian(trailer) == Check && BinaryPrimitives.ReadUInt32LittleEndian(trailer[4..]) == (uint)_total ? 1 : -1;
            }

            private static readonly byte[] s_codeLengthOrder = { 16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15 };

            /// <summary>A dynamic block's code tables (RFC 1951 §3.2.7): 1 when built, 0 when the input ends inside them, -1 when they are invalid.</summary>
            private int Tables()
            {
                if (!TryBits(5, out int literals) || !TryBits(5, out int distances) || !TryBits(4, out int codeLengthCount))
                    return 0;
                literals += 257;
                distances += 1;
                codeLengthCount += 4;
                if (literals > 286 || distances > 30)
                    return -1;
                Span<byte> lengths = stackalloc byte[320];
                lengths.Clear();
                for (int i = 0; i < codeLengthCount; i++)
                {
                    if (!TryBits(3, out int length))
                        return 0;
                    lengths[s_codeLengthOrder[i]] = (byte)length;
                }
                if (!_codeLengths.Build(lengths[..19]))
                    return -1;
                lengths[..19].Clear();
                int total = literals + distances;
                for (int i = 0; i < total;)
                {
                    int symbol = Symbol(_codeLengths);
                    if (symbol == -1)
                        return 0;
                    if (symbol < 0)
                        return -1;
                    if (symbol < 16)
                    {
                        lengths[i++] = (byte)symbol;
                        continue;
                    }
                    int repeat, value = 0;
                    if (symbol == 16)
                    {
                        if (i == 0)
                            return -1;
                        value = lengths[i - 1];
                        if (!TryBits(2, out repeat))
                            return 0;
                        repeat += 3;
                    }
                    else if (symbol == 17)
                    {
                        if (!TryBits(3, out repeat))
                            return 0;
                        repeat += 3;
                    }
                    else
                    {
                        if (!TryBits(7, out repeat))
                            return 0;
                        repeat += 11;
                    }
                    if (i + repeat > total)
                        return -1;
                    lengths.Slice(i, repeat).Fill((byte)value);
                    i += repeat;
                }
                if (lengths[256] == 0)
                    return -1;
                return _lengths.Build(lengths[..literals]) && _distances.Build(lengths.Slice(literals, distances)) ? 1 : -1;
            }
        }

        // ---- the deflater ----

        /// <summary>
        /// An encoder that keeps its input until a block's worth (64 KiB) or a flush, then writes stored blocks (level 0)
        /// or fixed-Huffman blocks of greedy LZ77 matches found through hash chains over the block and the 32 KiB before it.
        /// </summary>
        private sealed class Deflater
        {
            private const int BlockSize = 65536, Window = 32768, MinMatch = 3, MaxMatch = 258, HashBits = 15;

            private readonly Wrapper _wrapper;
            private readonly int _level, _strategy;
            private byte[] _input = new byte[BlockSize + Window];
            private int _history, _inputLength;     // _input: [history][pending input]
            private byte[] _output = new byte[4096];
            private int _outputStart, _outputEnd;
            private ulong _bits;
            private int _count;
            private bool _headerWritten, _finished;
            private uint _check, _size;
            private readonly int[] _head = new int[1 << HashBits];
            private readonly int[] _previous = new int[BlockSize + Window];

            public Deflater(Wrapper wrapper, int level, int strategy)
            {
                _wrapper = wrapper;
                _level = level;
                _strategy = strategy;
                Reset();
            }

            public static Wrapper? WrapperFor(int windowBits) => windowBits switch
            {
                >= -15 and <= -8 => Wrapper.Raw,
                >= 8 and <= 15 => Wrapper.Zlib,
                >= 24 and <= 31 => Wrapper.Gzip,
                _ => null,
            };

            public void Reset()
            {
                _history = _inputLength = 0;
                _outputStart = _outputEnd = 0;
                _bits = 0;
                _count = 0;
                _headerWritten = _finished = false;
                _check = _wrapper == Wrapper.Gzip ? 0u : 1u;
                _size = 0;
            }

            public int Run(ZStream* stream, int flush)
            {
                bool progress = false;
                if (_finished)
                    return Drain(stream) || _outputStart != _outputEnd ? Ok : StreamEnd;
                while (stream->AvailIn > 0)
                {
                    int room = BlockSize - _inputLength;
                    if (room == 0)
                    {
                        Compress(final: false);
                        continue;
                    }
                    int n = (int)Math.Min(stream->AvailIn, (uint)room);
                    var taken = new ReadOnlySpan<byte>(stream->NextIn, n);
                    taken.CopyTo(_input.AsSpan(_history + _inputLength));
                    _check = _wrapper == Wrapper.Gzip ? Crc32(_check, taken) : _wrapper == Wrapper.Zlib ? Adler32(_check, taken) : 0;
                    _size += (uint)n;
                    _inputLength += n;
                    stream->NextIn += n;
                    stream->AvailIn -= (uint)n;
                    progress = true;
                }
                if (flush == Finish)
                {
                    Compress(final: true);
                    Trailer();
                    _finished = true;
                }
                else if (flush is SyncFlush or Block)
                {
                    Header();
                    if (_inputLength > 0)
                        Compress(final: false);
                    if (flush == SyncFlush)
                    {
                        // An empty stored block: the output so far ends on a byte and decodes in full.
                        Write(0, 3);
                        Align();
                        WriteByte(0);
                        WriteByte(0);
                        WriteByte(0xFF);
                        WriteByte(0xFF);
                    }
                }
                if (Drain(stream))
                    progress = true;
                if (_finished && _outputStart == _outputEnd)
                    return StreamEnd;
                return progress ? Ok : BufError;
            }

            private bool Drain(ZStream* stream)
            {
                int n = (int)Math.Min((uint)(_outputEnd - _outputStart), stream->AvailOut);
                if (n == 0)
                    return false;
                _output.AsSpan(_outputStart, n).CopyTo(new Span<byte>(stream->NextOut, n));
                stream->NextOut += n;
                stream->AvailOut -= (uint)n;
                _outputStart += n;
                if (_outputStart == _outputEnd)
                    _outputStart = _outputEnd = 0;
                return true;
            }

            private void WriteByte(byte value)
            {
                if (_outputEnd == _output.Length)
                {
                    if (_outputStart > 0)
                    {
                        Buffer.BlockCopy(_output, _outputStart, _output, 0, _outputEnd - _outputStart);
                        _outputEnd -= _outputStart;
                        _outputStart = 0;
                    }
                    else
                        Array.Resize(ref _output, _output.Length * 2);
                }
                _output[_outputEnd++] = value;
            }

            /// <summary>Bits least significant first, as deflate packs them.</summary>
            private void Write(int value, int length)
            {
                _bits |= (ulong)value << _count;
                _count += length;
                while (_count >= 8)
                {
                    WriteByte((byte)_bits);
                    _bits >>= 8;
                    _count -= 8;
                }
            }

            private void Align()
            {
                if (_count > 0)
                    Write(0, 8 - _count);
            }

            private void Header()
            {
                if (_headerWritten)
                    return;
                _headerWritten = true;
                if (_wrapper == Wrapper.Zlib)
                {
                    int levelFlags = _level <= 1 ? 0 : _level <= 5 ? 1 : _level == 6 ? 2 : 3;
                    int header = 0x78 << 8 | levelFlags << 6;
                    header += 31 - header % 31;
                    WriteByte((byte)(header >> 8));
                    WriteByte((byte)header);
                }
                else if (_wrapper == Wrapper.Gzip)
                {
                    foreach (byte b in stackalloc byte[] { 0x1F, 0x8B, 8, 0, 0, 0, 0, 0, 0, 255 })
                        WriteByte(b);
                }
            }

            private void Trailer()
            {
                Align();
                Span<byte> trailer = stackalloc byte[8];
                if (_wrapper == Wrapper.Zlib)
                {
                    BinaryPrimitives.WriteUInt32BigEndian(trailer, _check);
                    foreach (byte b in trailer[..4])
                        WriteByte(b);
                }
                else if (_wrapper == Wrapper.Gzip)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(trailer, _check);
                    BinaryPrimitives.WriteUInt32LittleEndian(trailer[4..], _size);
                    foreach (byte b in trailer)
                        WriteByte(b);
                }
            }

            /// <summary>Writes the pending input as one block (the last one when <paramref name="final"/>), then keeps its last 32 KiB as history.</summary>
            private void Compress(bool final)
            {
                Header();
                ReadOnlySpan<byte> data = _input.AsSpan(_history, _inputLength);
                if (_level == 0)
                {
                    int at = 0;
                    do
                    {
                        int n = Math.Min(data.Length - at, 65535);
                        bool last = final && at + n == data.Length;
                        Write(last ? 1 : 0, 3);
                        Align();
                        WriteByte((byte)n);
                        WriteByte((byte)(n >> 8));
                        WriteByte((byte)~n);
                        WriteByte((byte)(~n >> 8));
                        foreach (byte b in data.Slice(at, n))
                            WriteByte(b);
                        at += n;
                    }
                    while (at < data.Length);
                }
                else
                {
                    Write(final ? 3 : 2, 3);        // BFINAL, BTYPE 01: fixed codes
                    Matches();
                    Literal(256);
                }
                // Keep the last 32 KiB as the next block's history.
                int end = _history + _inputLength;
                int keep = Math.Min(end, Window);
                Buffer.BlockCopy(_input, end - keep, _input, 0, keep);
                _history = keep;
                _inputLength = 0;
            }

            private static int Hash(ReadOnlySpan<byte> data, int at) => ((data[at] << 10) ^ (data[at + 1] << 5) ^ data[at + 2]) & ((1 << HashBits) - 1);

            /// <summary>Greedy LZ77 over the pending input, matches reaching into the history; chain length by level.</summary>
            private void Matches()
            {
                ReadOnlySpan<byte> data = _input.AsSpan(0, _history + _inputLength);
                Array.Fill(_head, -1);
                int chainLimit = _strategy == 2 ? 0 : _level switch { 1 => 4, 2 => 8, 3 => 16, <= 5 => 32, 6 => 128, _ => 1024 };
                for (int i = 0; i + MinMatch <= _history; i++)
                    Insert(data, i);
                int position = _history;
                while (position < data.Length)
                {
                    int bestLength = 0, bestDistance = 0;
                    if (position + MinMatch <= data.Length && chainLimit > 0)
                    {
                        int limit = Math.Min(MaxMatch, data.Length - position);
                        int candidate = _head[Hash(data, position)];
                        for (int chain = 0; candidate >= 0 && chain < chainLimit && position - candidate <= Window; chain++, candidate = _previous[candidate])
                        {
                            if (_strategy == 3 && position - candidate != 1)
                                continue;
                            int length = 0;
                            while (length < limit && data[candidate + length] == data[position + length])
                                length++;
                            if (length > bestLength)
                            {
                                (bestLength, bestDistance) = (length, position - candidate);
                                if (length == limit)
                                    break;
                            }
                        }
                    }
                    if (bestLength >= MinMatch)
                    {
                        Match(bestLength, bestDistance);
                        for (int i = 0; i < bestLength; i++, position++)
                        {
                            if (position + MinMatch <= data.Length)
                                Insert(data, position);
                        }
                    }
                    else
                    {
                        Literal(data[position]);
                        if (position + MinMatch <= data.Length)
                            Insert(data, position);
                        position++;
                    }
                }
            }

            private void Insert(ReadOnlySpan<byte> data, int at)
            {
                int hash = Hash(data, at);
                _previous[at] = _head[hash];
                _head[hash] = at;
            }

            /// <summary>A literal/length symbol in the fixed code (RFC 1951 §3.2.6), bit-reversed for the LSB-first writer.</summary>
            private void Literal(int symbol)
            {
                if (symbol < 144)
                    Write(Reverse(0x30 + symbol, 8), 8);
                else if (symbol < 256)
                    Write(Reverse(0x190 + symbol - 144, 9), 9);
                else if (symbol < 280)
                    Write(Reverse(symbol - 256, 7), 7);
                else
                    Write(Reverse(0xC0 + symbol - 280, 8), 8);
            }

            private void Match(int length, int distance)
            {
                int code = 28;
                while (LengthBase[code] > length)
                    code--;
                Literal(257 + code);
                Write(length - LengthBase[code], LengthExtra[code]);
                int distanceCode = 29;
                while (DistanceBase[distanceCode] > distance)
                    distanceCode--;
                Write(Reverse(distanceCode, 5), 5);
                Write(distance - DistanceBase[distanceCode], DistanceExtra[distanceCode]);
            }
        }
    }
}
