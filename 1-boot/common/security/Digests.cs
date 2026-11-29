using System;
using System.Buffers.Binary;
using System.Numerics;

namespace OsNet.Kernel.Security
{
    /// <summary>An incremental message digest.</summary>
    internal abstract class Digest
    {
        public abstract int Size { get; }
        public abstract int BlockSize { get; }
        public abstract void Update(ReadOnlySpan<byte> data);
        /// <summary>Writes the digest of everything so far to <paramref name="output"/> (at least <see cref="Size"/> bytes); the state is spent.</summary>
        public abstract void Finish(Span<byte> output);
        public abstract Digest Clone();
        public abstract Digest CreateFresh();

        /// <summary>The digest size in bytes of <paramref name="algorithm"/>; 0 for none.</summary>
        public static int SizeOf(DigestAlgorithm algorithm) => algorithm switch
        {
            DigestAlgorithm.Md5 => 16,
            DigestAlgorithm.Sha1 => 20,
            DigestAlgorithm.Sha256 => 32,
            DigestAlgorithm.Sha384 => 48,
            DigestAlgorithm.Sha512 => 64,
            _ => 0,
        };

        public static Digest Create(DigestAlgorithm algorithm) => algorithm switch
        {
            DigestAlgorithm.Md5 => new Md5(),
            DigestAlgorithm.Sha1 => new Sha1(),
            DigestAlgorithm.Sha256 => new Sha256(),
            DigestAlgorithm.Sha384 => new Sha512(truncatedTo384: true),
            DigestAlgorithm.Sha512 => new Sha512(truncatedTo384: false),
            _ => null,
        };
    }

    internal enum DigestAlgorithm { None, Md5, Sha1, Sha256, Sha384, Sha512 }

    /// <summary>Block buffering and Merkle–Damgård length padding shared by MD5 and the SHA family.</summary>
    internal abstract class BlockDigest : Digest
    {
        private readonly byte[] _buffer;
        private int _buffered;
        private ulong _length;

        protected BlockDigest(int blockSize) => _buffer = new byte[blockSize];

        public override int BlockSize => _buffer.Length;

        /// <summary>Bytes of length field after the 0x80 padding byte: 8 for 64-byte blocks, 16 for 128-byte blocks.</summary>
        private int LengthFieldBytes => _buffer.Length == 128 ? 16 : 8;

        protected abstract void Compress(ReadOnlySpan<byte> block);
        protected abstract void WriteState(Span<byte> output);
        protected virtual bool LittleEndianLength => false;

        public override void Update(ReadOnlySpan<byte> data)
        {
            _length += (ulong)data.Length;
            if (_buffered != 0)
            {
                int take = Math.Min(data.Length, _buffer.Length - _buffered);
                data.Slice(0, take).CopyTo(_buffer.AsSpan(_buffered));
                _buffered += take;
                data = data.Slice(take);
                if (_buffered < _buffer.Length)
                    return;
                Compress(_buffer);
                _buffered = 0;
            }
            while (data.Length >= _buffer.Length)
            {
                Compress(data.Slice(0, _buffer.Length));
                data = data.Slice(_buffer.Length);
            }
            data.CopyTo(_buffer);
            _buffered = data.Length;
        }

        public override void Finish(Span<byte> output)
        {
            ulong bits = _length * 8;
            Span<byte> padding = stackalloc byte[_buffer.Length * 2];
            padding.Clear();
            padding[0] = 0x80;
            int padLength = _buffer.Length - (int)((_length + (ulong)LengthFieldBytes) % (ulong)_buffer.Length);
            if (padLength == 0)
                padLength = _buffer.Length;
            Span<byte> lengthField = padding.Slice(padLength, LengthFieldBytes);
            if (LittleEndianLength)
                BinaryPrimitives.WriteUInt64LittleEndian(lengthField, bits);
            else
                BinaryPrimitives.WriteUInt64BigEndian(lengthField.Slice(LengthFieldBytes - 8), bits);
            Update(padding.Slice(0, padLength + LengthFieldBytes));
            WriteState(output);
        }

        protected void CopyBufferTo(BlockDigest other)
        {
            _buffer.CopyTo(other._buffer, 0);
            other._buffered = _buffered;
            other._length = _length;
        }
    }

    /// <summary>MD5 (RFC 1321).</summary>
    internal sealed class Md5 : BlockDigest
    {
        /// <summary>K[i] = floor(2^32 * |sin(i + 1)|), as tabulated in RFC 1321.</summary>
        private static readonly uint[] K =
        {
            0xd76aa478, 0xe8c7b756, 0x242070db, 0xc1bdceee, 0xf57c0faf, 0x4787c62a, 0xa8304613, 0xfd469501,
            0x698098d8, 0x8b44f7af, 0xffff5bb1, 0x895cd7be, 0x6b901122, 0xfd987193, 0xa679438e, 0x49b40821,
            0xf61e2562, 0xc040b340, 0x265e5a51, 0xe9b6c7aa, 0xd62f105d, 0x02441453, 0xd8a1e681, 0xe7d3fbc8,
            0x21e1cde6, 0xc33707d6, 0xf4d50d87, 0x455a14ed, 0xa9e3e905, 0xfcefa3f8, 0x676f02d9, 0x8d2a4c8a,
            0xfffa3942, 0x8771f681, 0x6d9d6122, 0xfde5380c, 0xa4beea44, 0x4bdecfa9, 0xf6bb4b60, 0xbebfbc70,
            0x289b7ec6, 0xeaa127fa, 0xd4ef3085, 0x04881d05, 0xd9d4d039, 0xe6db99e5, 0x1fa27cf8, 0xc4ac5665,
            0xf4292244, 0x432aff97, 0xab9423a7, 0xfc93a039, 0x655b59c3, 0x8f0ccc92, 0xffeff47d, 0x85845dd1,
            0x6fa87e4f, 0xfe2ce6e0, 0xa3014314, 0x4e0811a1, 0xf7537e82, 0xbd3af235, 0x2ad7d2bb, 0xeb86d391,
        };
        private static readonly int[] Shifts = { 7, 12, 17, 22, 5, 9, 14, 20, 4, 11, 16, 23, 6, 10, 15, 21 };
        private uint _a = 0x67452301, _b = 0xefcdab89, _c = 0x98badcfe, _d = 0x10325476;

        public Md5() : base(64) { }

        public override int Size => 16;
        protected override bool LittleEndianLength => true;

        protected override void Compress(ReadOnlySpan<byte> block)
        {
            Span<uint> m = stackalloc uint[16];
            for (int i = 0; i < 16; i++)
                m[i] = BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(i * 4));
            uint a = _a, b = _b, c = _c, d = _d;
            for (int i = 0; i < 64; i++)
            {
                uint f;
                int g;
                if (i < 16) { f = (b & c) | (~b & d); g = i; }
                else if (i < 32) { f = (d & b) | (~d & c); g = (5 * i + 1) % 16; }
                else if (i < 48) { f = b ^ c ^ d; g = (3 * i + 5) % 16; }
                else { f = c ^ (b | ~d); g = 7 * i % 16; }
                uint rotated = BitOperations.RotateLeft(a + f + K[i] + m[g], Shifts[(i / 16) * 4 + i % 4]);
                a = d;
                d = c;
                c = b;
                b += rotated;
            }
            _a += a; _b += b; _c += c; _d += d;
        }

        protected override void WriteState(Span<byte> output)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(output, _a);
            BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(4), _b);
            BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(8), _c);
            BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(12), _d);
        }

        public override Digest Clone()
        {
            var copy = new Md5 { _a = _a, _b = _b, _c = _c, _d = _d };
            CopyBufferTo(copy);
            return copy;
        }

        public override Digest CreateFresh() => new Md5();
    }

    /// <summary>SHA-1 (FIPS 180-4).</summary>
    internal sealed class Sha1 : BlockDigest
    {
        private readonly uint[] _h = { 0x67452301, 0xEFCDAB89, 0x98BADCFE, 0x10325476, 0xC3D2E1F0 };

        public Sha1() : base(64) { }

        public override int Size => 20;

        protected override void Compress(ReadOnlySpan<byte> block)
        {
            Span<uint> w = stackalloc uint[80];
            for (int i = 0; i < 16; i++)
                w[i] = BinaryPrimitives.ReadUInt32BigEndian(block.Slice(i * 4));
            for (int i = 16; i < 80; i++)
                w[i] = BitOperations.RotateLeft(w[i - 3] ^ w[i - 8] ^ w[i - 14] ^ w[i - 16], 1);
            uint a = _h[0], b = _h[1], c = _h[2], d = _h[3], e = _h[4];
            for (int i = 0; i < 80; i++)
            {
                uint f, k;
                if (i < 20) { f = (b & c) | (~b & d); k = 0x5A827999; }
                else if (i < 40) { f = b ^ c ^ d; k = 0x6ED9EBA1; }
                else if (i < 60) { f = (b & c) | (b & d) | (c & d); k = 0x8F1BBCDC; }
                else { f = b ^ c ^ d; k = 0xCA62C1D6; }
                uint temp = BitOperations.RotateLeft(a, 5) + f + e + k + w[i];
                e = d;
                d = c;
                c = BitOperations.RotateLeft(b, 30);
                b = a;
                a = temp;
            }
            _h[0] += a; _h[1] += b; _h[2] += c; _h[3] += d; _h[4] += e;
        }

        protected override void WriteState(Span<byte> output)
        {
            for (int i = 0; i < 5; i++)
                BinaryPrimitives.WriteUInt32BigEndian(output.Slice(i * 4), _h[i]);
        }

        public override Digest Clone()
        {
            var copy = new Sha1();
            _h.CopyTo(copy._h, 0);
            CopyBufferTo(copy);
            return copy;
        }

        public override Digest CreateFresh() => new Sha1();
    }

    /// <summary>SHA-256 (FIPS 180-4).</summary>
    internal sealed class Sha256 : BlockDigest
    {
        private static readonly uint[] K =
        {
            0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
            0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
            0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
            0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
            0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
            0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
            0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
            0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
        };

        private readonly uint[] _h = { 0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19 };

        public Sha256() : base(64) { }

        public override int Size => 32;

        protected override void Compress(ReadOnlySpan<byte> block)
        {
            Span<uint> w = stackalloc uint[64];
            for (int i = 0; i < 16; i++)
                w[i] = BinaryPrimitives.ReadUInt32BigEndian(block.Slice(i * 4));
            for (int i = 16; i < 64; i++)
            {
                uint s0 = BitOperations.RotateRight(w[i - 15], 7) ^ BitOperations.RotateRight(w[i - 15], 18) ^ (w[i - 15] >> 3);
                uint s1 = BitOperations.RotateRight(w[i - 2], 17) ^ BitOperations.RotateRight(w[i - 2], 19) ^ (w[i - 2] >> 10);
                w[i] = w[i - 16] + s0 + w[i - 7] + s1;
            }
            uint a = _h[0], b = _h[1], c = _h[2], d = _h[3], e = _h[4], f = _h[5], g = _h[6], h = _h[7];
            for (int i = 0; i < 64; i++)
            {
                uint s1 = BitOperations.RotateRight(e, 6) ^ BitOperations.RotateRight(e, 11) ^ BitOperations.RotateRight(e, 25);
                uint choice = (e & f) ^ (~e & g);
                uint temp1 = h + s1 + choice + K[i] + w[i];
                uint s0 = BitOperations.RotateRight(a, 2) ^ BitOperations.RotateRight(a, 13) ^ BitOperations.RotateRight(a, 22);
                uint majority = (a & b) ^ (a & c) ^ (b & c);
                uint temp2 = s0 + majority;
                h = g; g = f; f = e; e = d + temp1;
                d = c; c = b; b = a; a = temp1 + temp2;
            }
            _h[0] += a; _h[1] += b; _h[2] += c; _h[3] += d; _h[4] += e; _h[5] += f; _h[6] += g; _h[7] += h;
        }

        protected override void WriteState(Span<byte> output)
        {
            for (int i = 0; i < 8; i++)
                BinaryPrimitives.WriteUInt32BigEndian(output.Slice(i * 4), _h[i]);
        }

        public override Digest Clone()
        {
            var copy = new Sha256();
            _h.CopyTo(copy._h, 0);
            CopyBufferTo(copy);
            return copy;
        }

        public override Digest CreateFresh() => new Sha256();
    }

    /// <summary>SHA-512, and SHA-384 (its truncation with other initial values) (FIPS 180-4).</summary>
    internal sealed class Sha512 : BlockDigest
    {
        private static readonly ulong[] K =
        {
            0x428a2f98d728ae22, 0x7137449123ef65cd, 0xb5c0fbcfec4d3b2f, 0xe9b5dba58189dbbc, 0x3956c25bf348b538,
            0x59f111f1b605d019, 0x923f82a4af194f9b, 0xab1c5ed5da6d8118, 0xd807aa98a3030242, 0x12835b0145706fbe,
            0x243185be4ee4b28c, 0x550c7dc3d5ffb4e2, 0x72be5d74f27b896f, 0x80deb1fe3b1696b1, 0x9bdc06a725c71235,
            0xc19bf174cf692694, 0xe49b69c19ef14ad2, 0xefbe4786384f25e3, 0x0fc19dc68b8cd5b5, 0x240ca1cc77ac9c65,
            0x2de92c6f592b0275, 0x4a7484aa6ea6e483, 0x5cb0a9dcbd41fbd4, 0x76f988da831153b5, 0x983e5152ee66dfab,
            0xa831c66d2db43210, 0xb00327c898fb213f, 0xbf597fc7beef0ee4, 0xc6e00bf33da88fc2, 0xd5a79147930aa725,
            0x06ca6351e003826f, 0x142929670a0e6e70, 0x27b70a8546d22ffc, 0x2e1b21385c26c926, 0x4d2c6dfc5ac42aed,
            0x53380d139d95b3df, 0x650a73548baf63de, 0x766a0abb3c77b2a8, 0x81c2c92e47edaee6, 0x92722c851482353b,
            0xa2bfe8a14cf10364, 0xa81a664bbc423001, 0xc24b8b70d0f89791, 0xc76c51a30654be30, 0xd192e819d6ef5218,
            0xd69906245565a910, 0xf40e35855771202a, 0x106aa07032bbd1b8, 0x19a4c116b8d2d0c8, 0x1e376c085141ab53,
            0x2748774cdf8eeb99, 0x34b0bcb5e19b48a8, 0x391c0cb3c5c95a63, 0x4ed8aa4ae3418acb, 0x5b9cca4f7763e373,
            0x682e6ff3d6b2b8a3, 0x748f82ee5defb2fc, 0x78a5636f43172f60, 0x84c87814a1f0ab72, 0x8cc702081a6439ec,
            0x90befffa23631e28, 0xa4506cebde82bde9, 0xbef9a3f7b2c67915, 0xc67178f2e372532b, 0xca273eceea26619c,
            0xd186b8c721c0c207, 0xeada7dd6cde0eb1e, 0xf57d4f7fee6ed178, 0x06f067aa72176fba, 0x0a637dc5a2c898a6,
            0x113f9804bef90dae, 0x1b710b35131c471b, 0x28db77f523047d84, 0x32caab7b40c72493, 0x3c9ebe0a15c9bebc,
            0x431d67c49c100d4c, 0x4cc5d4becb3e42b6, 0x597f299cfc657e2a, 0x5fcb6fab3ad6faec, 0x6c44198c4a475817,
        };

        private static readonly ulong[] Initial512 =
            { 0x6a09e667f3bcc908, 0xbb67ae8584caa73b, 0x3c6ef372fe94f82b, 0xa54ff53a5f1d36f1, 0x510e527fade682d1, 0x9b05688c2b3e6c1f, 0x1f83d9abfb41bd6b, 0x5be0cd19137e2179 };
        private static readonly ulong[] Initial384 =
            { 0xcbbb9d5dc1059ed8, 0x629a292a367cd507, 0x9159015a3070dd17, 0x152fecd8f70e5939, 0x67332667ffc00b31, 0x8eb44a8768581511, 0xdb0c2e0d64f98fa7, 0x47b5481dbefa4fa4 };

        private readonly bool _384;
        private readonly ulong[] _h;

        public Sha512(bool truncatedTo384) : base(128)
        {
            _384 = truncatedTo384;
            _h = (ulong[])(truncatedTo384 ? Initial384 : Initial512).Clone();
        }

        public override int Size => _384 ? 48 : 64;

        protected override void Compress(ReadOnlySpan<byte> block)
        {
            Span<ulong> w = stackalloc ulong[80];
            for (int i = 0; i < 16; i++)
                w[i] = BinaryPrimitives.ReadUInt64BigEndian(block.Slice(i * 8));
            for (int i = 16; i < 80; i++)
            {
                ulong s0 = BitOperations.RotateRight(w[i - 15], 1) ^ BitOperations.RotateRight(w[i - 15], 8) ^ (w[i - 15] >> 7);
                ulong s1 = BitOperations.RotateRight(w[i - 2], 19) ^ BitOperations.RotateRight(w[i - 2], 61) ^ (w[i - 2] >> 6);
                w[i] = w[i - 16] + s0 + w[i - 7] + s1;
            }
            ulong a = _h[0], b = _h[1], c = _h[2], d = _h[3], e = _h[4], f = _h[5], g = _h[6], h = _h[7];
            for (int i = 0; i < 80; i++)
            {
                ulong s1 = BitOperations.RotateRight(e, 14) ^ BitOperations.RotateRight(e, 18) ^ BitOperations.RotateRight(e, 41);
                ulong choice = (e & f) ^ (~e & g);
                ulong temp1 = h + s1 + choice + K[i] + w[i];
                ulong s0 = BitOperations.RotateRight(a, 28) ^ BitOperations.RotateRight(a, 34) ^ BitOperations.RotateRight(a, 39);
                ulong majority = (a & b) ^ (a & c) ^ (b & c);
                ulong temp2 = s0 + majority;
                h = g; g = f; f = e; e = d + temp1;
                d = c; c = b; b = a; a = temp1 + temp2;
            }
            _h[0] += a; _h[1] += b; _h[2] += c; _h[3] += d; _h[4] += e; _h[5] += f; _h[6] += g; _h[7] += h;
        }

        protected override void WriteState(Span<byte> output)
        {
            int words = Size / 8;
            for (int i = 0; i < words; i++)
                BinaryPrimitives.WriteUInt64BigEndian(output.Slice(i * 8), _h[i]);
        }

        public override Digest Clone()
        {
            var copy = new Sha512(_384);
            _h.CopyTo(copy._h, 0);
            CopyBufferTo(copy);
            return copy;
        }

        public override Digest CreateFresh() => new Sha512(_384);
    }

    /// <summary>HMAC (RFC 2104) over any <see cref="Digest"/>.</summary>
    internal sealed class Hmac
    {
        private readonly Digest _algorithm;
        private readonly Digest _outerStart;
        private readonly Digest _innerStart;
        private Digest _current;

        public Hmac(Digest algorithm, ReadOnlySpan<byte> key)
        {
            int blockSize = algorithm.BlockSize;
            Span<byte> block = stackalloc byte[blockSize];
            block.Clear();
            if (key.Length > blockSize)
            {
                Digest keyDigest = algorithm.CreateFresh();
                keyDigest.Update(key);
                keyDigest.Finish(block);
            }
            else
            {
                key.CopyTo(block);
            }
            Span<byte> pad = stackalloc byte[blockSize];
            for (int i = 0; i < blockSize; i++)
                pad[i] = (byte)(block[i] ^ 0x36);
            _innerStart = algorithm.CreateFresh();
            _innerStart.Update(pad);
            for (int i = 0; i < blockSize; i++)
                pad[i] = (byte)(block[i] ^ 0x5c);
            _outerStart = algorithm.CreateFresh();
            _outerStart.Update(pad);
            block.Clear();                          // the key, and pads derived from it, do not stay on the stack
            pad.Clear();
            _algorithm = algorithm;
            _current = _innerStart.Clone();
        }

        private Hmac(Hmac source)
        {
            _algorithm = source._algorithm;
            _innerStart = source._innerStart;
            _outerStart = source._outerStart;
            _current = source._current.Clone();
        }

        public int Size => _algorithm.Size;

        public void Reset() => _current = _innerStart.Clone();

        public void Update(ReadOnlySpan<byte> data) => _current.Update(data);

        public void Finish(Span<byte> output)
        {
            Span<byte> innerHash = stackalloc byte[64];
            _current.Finish(innerHash);
            Digest outer = _outerStart.Clone();
            outer.Update(innerHash.Slice(0, Size));
            outer.Finish(output);
        }

        public Hmac Clone() => new Hmac(this);
    }
}
