using System.Security.Cryptography;
using OsNet.Kernel.Security;

namespace OsNet.Kernel.HostTests;

/// <summary>The nucleus's digests and HMAC (CryptoNative's back end), differentially against the BCL's.</summary>
public sealed class DigestTests
{
    public static TheoryData<int> Algorithms => new() { 1, 2, 3, 4, 5 };

    private static byte[] Reference(DigestAlgorithm algorithm, byte[] data) => algorithm switch
    {
        DigestAlgorithm.Md5 => MD5.HashData(data),
        DigestAlgorithm.Sha1 => SHA1.HashData(data),
        DigestAlgorithm.Sha256 => SHA256.HashData(data),
        DigestAlgorithm.Sha384 => SHA384.HashData(data),
        _ => SHA512.HashData(data),
    };

    private static byte[] ReferenceHmac(DigestAlgorithm algorithm, byte[] key, byte[] data) => algorithm switch
    {
        DigestAlgorithm.Md5 => HMACMD5.HashData(key, data),
        DigestAlgorithm.Sha1 => HMACSHA1.HashData(key, data),
        DigestAlgorithm.Sha256 => HMACSHA256.HashData(key, data),
        DigestAlgorithm.Sha384 => HMACSHA384.HashData(key, data),
        _ => HMACSHA512.HashData(key, data),
    };

    /// <summary>Lengths around the block and padding boundaries, fed in uneven pieces.</summary>
    [Theory]
    [MemberData(nameof(Algorithms))]
    public void MatchesTheBcl(int algorithmNumber)
    {
        var algorithm = (DigestAlgorithm)algorithmNumber;
        var random = new Random(algorithmNumber);
        foreach (int length in new[] { 0, 1, 55, 56, 63, 64, 65, 111, 112, 127, 128, 129, 1000, 70_000 })
        {
            byte[] data = new byte[length];
            random.NextBytes(data);
            Digest digest = Digest.Create(algorithm);
            for (int offset = 0; offset < length;)
            {
                int piece = Math.Min(random.Next(1, 200), length - offset);
                digest.Update(data.AsSpan(offset, piece));
                offset += piece;
            }
            var output = new byte[digest.Size];
            digest.Finish(output);
            Assert.Equal(Reference(algorithm, data), output);
            Assert.Equal(digest.Size, Digest.SizeOf(algorithm));
        }
    }

    [Theory]
    [MemberData(nameof(Algorithms))]
    public void HmacMatchesTheBcl(int algorithmNumber)
    {
        var algorithm = (DigestAlgorithm)algorithmNumber;
        var random = new Random(algorithmNumber + 10);
        foreach (int keyLength in new[] { 0, 16, 64, 129, 300 })
        {
            byte[] key = new byte[keyLength];
            byte[] data = new byte[777];
            random.NextBytes(key);
            random.NextBytes(data);
            var hmac = new Hmac(Digest.Create(algorithm), key);
            hmac.Update(data.AsSpan(0, 100));
            Hmac copy = hmac.Clone();
            hmac.Update(data.AsSpan(100));
            var output = new byte[hmac.Size];
            hmac.Finish(output);
            Assert.Equal(ReferenceHmac(algorithm, key, data), output);

            copy.Update(data.AsSpan(100));
            copy.Finish(output);
            Assert.Equal(ReferenceHmac(algorithm, key, data), output);
            hmac.Reset();
            hmac.Update(data);
            hmac.Finish(output);
            Assert.Equal(ReferenceHmac(algorithm, key, data), output);
        }
    }
}
