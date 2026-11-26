using System;
using System.Collections.Generic;
using System.Runtime;
using OsNet.Kernel.Security;

namespace OsNet.Kernel.Platform
{
    /// <summary>
    /// The message-digest and HMAC part of System.Security.Cryptography's native shim (<c>CryptoNative_*</c>,
    /// OpenSSL's EVP and HMAC_CTX shapes), implemented in managed code: hashing, <c>IncrementalHash</c> and
    /// <c>HMAC*</c> work for apps. Ciphers, keys and TLS are not provided.
    /// </summary>
    /// <remarks>
    /// An EVP_MD handle is the <see cref="DigestAlgorithm"/> value; contexts are handles into a table. Functions
    /// return 1 for success as OpenSSL does. The version reported is 1.1.1, so the BCL takes the HMAC_CTX path
    /// rather than OpenSSL 3's EVP_MAC (whose fetch reports the algorithm as absent anyway).
    /// </remarks>
    internal static unsafe class CryptoNative
    {
        private const int MaxDigestBytes = 64;

        private static readonly Dictionary<long, object> s_contexts = new Dictionary<long, object>();
        private static readonly System.Threading.Lock s_lock = new System.Threading.Lock();
        private static long s_nextContext = 1;

        private static nint Register(object context)
        {
            lock (s_lock)
            {
                long handle = s_nextContext++;
                s_contexts.Add(handle, context);
                return (nint)handle;
            }
        }

        private static T Get<T>(nint handle) where T : class
        {
            lock (s_lock)
                return s_contexts.TryGetValue(handle, out object context) ? context as T : null;
        }

        private static void Release(nint handle)
        {
            lock (s_lock)
                s_contexts.Remove(handle);
        }

        private static Digest NewDigest(nint type) => Digest.Create((DigestAlgorithm)type);

        // ---- initialisation and errors: there is no OpenSSL error queue ----

        [RuntimeExport("CryptoNative_EnsureOpenSslInitialized")]
        private static int EnsureOpenSslInitialized() => 0;

        [RuntimeExport("CryptoNative_OpenSslAvailable")]
        private static int OpenSslAvailable() => 1;

        [RuntimeExport("CryptoNative_OpenSslVersionNumber")]
        private static long OpenSslVersionNumber() => 0x1010_1000L;

        [RuntimeExport("CryptoNative_ErrClearError")]
        private static ulong ErrClearError() => 0;

        [RuntimeExport("CryptoNative_ErrPeekError")]
        private static ulong ErrPeekError() => 0;

        [RuntimeExport("CryptoNative_ErrPeekLastError")]
        private static ulong ErrPeekLastError() => 0;

        [RuntimeExport("CryptoNative_ErrGetExceptionError")]
        private static ulong ErrGetExceptionError(int* isAllocFailure)
        {
            *isAllocFailure = 0;
            return 0;
        }

        [RuntimeExport("CryptoNative_ErrErrorStringN")]
        private static void ErrErrorStringN(ulong error, byte* buffer, int length)
        {
            if (length > 0)
                buffer[0] = 0;
        }

        [RuntimeExport("CryptoNative_ErrReasonErrorString")]
        private static byte* ErrReasonErrorString(ulong error) => null;

        /// <summary>No EVP_MAC: the BCL falls back to the HMAC_CTX functions below.</summary>
        [RuntimeExport("CryptoNative_EvpMacFetch")]
        private static nint EvpMacFetch(byte* algorithm, int* haveFeature)
        {
            *haveFeature = 0;
            return 0;
        }

        // ---- digests (EVP_MD, EVP_MD_CTX) ----

        [RuntimeExport("CryptoNative_EvpMd5")]
        private static nint EvpMd5() => (nint)DigestAlgorithm.Md5;

        [RuntimeExport("CryptoNative_EvpSha1")]
        private static nint EvpSha1() => (nint)DigestAlgorithm.Sha1;

        [RuntimeExport("CryptoNative_EvpSha256")]
        private static nint EvpSha256() => (nint)DigestAlgorithm.Sha256;

        [RuntimeExport("CryptoNative_EvpSha384")]
        private static nint EvpSha384() => (nint)DigestAlgorithm.Sha384;

        [RuntimeExport("CryptoNative_EvpSha512")]
        private static nint EvpSha512() => (nint)DigestAlgorithm.Sha512;

        /// <summary>SHA-3 and SHAKE are not implemented: a null EVP_MD makes the BCL report them unsupported.</summary>
        [RuntimeExport("CryptoNative_EvpSha3_256")]
        private static nint EvpSha3_256() => 0;

        [RuntimeExport("CryptoNative_EvpSha3_384")]
        private static nint EvpSha3_384() => 0;

        [RuntimeExport("CryptoNative_EvpSha3_512")]
        private static nint EvpSha3_512() => 0;

        [RuntimeExport("CryptoNative_EvpShake128")]
        private static nint EvpShake128() => 0;

        [RuntimeExport("CryptoNative_EvpShake256")]
        private static nint EvpShake256() => 0;

        [RuntimeExport("CryptoNative_EvpMdSize")]
        private static int EvpMdSize(nint type) => NewDigest(type)?.Size ?? 0;

        [RuntimeExport("CryptoNative_GetMaxMdSize")]
        private static int GetMaxMdSize() => MaxDigestBytes;

        [RuntimeExport("CryptoNative_EvpDigestOneShot")]
        private static int EvpDigestOneShot(nint type, byte* source, int sourceSize, byte* md, uint* mdSize)
        {
            Digest digest = NewDigest(type);
            if (digest == null)
                return 0;
            digest.Update(new ReadOnlySpan<byte>(source, sourceSize));
            digest.Finish(new Span<byte>(md, digest.Size));
            *mdSize = (uint)digest.Size;
            return 1;
        }

        [RuntimeExport("CryptoNative_EvpMdCtxCreate")]
        private static nint EvpMdCtxCreate(nint type)
        {
            Digest digest = NewDigest(type);
            return digest == null ? 0 : Register(digest);
        }

        [RuntimeExport("CryptoNative_EvpMdCtxCopyEx")]
        private static nint EvpMdCtxCopyEx(nint context)
        {
            Digest digest = Get<Digest>(context);
            return digest == null ? 0 : Register(digest.Clone());
        }

        [RuntimeExport("CryptoNative_EvpMdCtxDestroy")]
        private static void EvpMdCtxDestroy(nint context) => Release(context);

        [RuntimeExport("CryptoNative_EvpDigestReset")]
        private static int EvpDigestReset(nint context, nint type)
        {
            Digest digest = NewDigest(type);
            if (digest == null || Get<Digest>(context) == null)
                return 0;
            lock (s_lock)
                s_contexts[context] = digest;
            return 1;
        }

        [RuntimeExport("CryptoNative_EvpDigestUpdate")]
        private static int EvpDigestUpdate(nint context, byte* data, int count)
        {
            Digest digest = Get<Digest>(context);
            if (digest == null)
                return 0;
            digest.Update(new ReadOnlySpan<byte>(data, count));
            return 1;
        }

        /// <summary>Finishes the digest; the context must be reset before reuse (the BCL does).</summary>
        [RuntimeExport("CryptoNative_EvpDigestFinalEx")]
        private static int EvpDigestFinalEx(nint context, byte* md, uint* size)
        {
            Digest digest = Get<Digest>(context);
            if (digest == null)
                return 0;
            digest.Finish(new Span<byte>(md, digest.Size));
            *size = (uint)digest.Size;
            return 1;
        }

        /// <summary>The digest so far, leaving the context to continue.</summary>
        [RuntimeExport("CryptoNative_EvpDigestCurrent")]
        private static int EvpDigestCurrent(nint context, byte* md, uint* size)
        {
            Digest digest = Get<Digest>(context)?.Clone();
            if (digest == null)
                return 0;
            digest.Finish(new Span<byte>(md, digest.Size));
            *size = (uint)digest.Size;
            return 1;
        }

        // ---- HMAC (HMAC_CTX) ----

        [RuntimeExport("CryptoNative_HmacCreate")]
        private static nint HmacCreate(byte* key, int keyLength, nint type)
        {
            Digest digest = NewDigest(type);
            return digest == null ? 0 : Register(new Hmac(digest, new ReadOnlySpan<byte>(key, keyLength)));
        }

        [RuntimeExport("CryptoNative_HmacCopy")]
        private static nint HmacCopy(nint context)
        {
            Hmac hmac = Get<Hmac>(context);
            return hmac == null ? 0 : Register(hmac.Clone());
        }

        [RuntimeExport("CryptoNative_HmacDestroy")]
        private static void HmacDestroy(nint context) => Release(context);

        [RuntimeExport("CryptoNative_HmacReset")]
        private static int HmacReset(nint context)
        {
            Hmac hmac = Get<Hmac>(context);
            if (hmac == null)
                return 0;
            hmac.Reset();
            return 1;
        }

        [RuntimeExport("CryptoNative_HmacUpdate")]
        private static int HmacUpdate(nint context, byte* data, int length)
        {
            Hmac hmac = Get<Hmac>(context);
            if (hmac == null)
                return 0;
            hmac.Update(new ReadOnlySpan<byte>(data, length));
            return 1;
        }

        [RuntimeExport("CryptoNative_HmacFinal")]
        private static int HmacFinal(nint context, byte* md, int* length)
        {
            Hmac hmac = Get<Hmac>(context);
            if (hmac == null)
                return 0;
            hmac.Finish(new Span<byte>(md, hmac.Size));
            *length = hmac.Size;
            return 1;
        }

        [RuntimeExport("CryptoNative_HmacCurrent")]
        private static int HmacCurrent(nint context, byte* md, int* length)
        {
            Hmac hmac = Get<Hmac>(context)?.Clone();
            if (hmac == null)
                return 0;
            hmac.Finish(new Span<byte>(md, hmac.Size));
            *length = hmac.Size;
            return 1;
        }

        [RuntimeExport("CryptoNative_HmacOneShot")]
        private static int HmacOneShot(nint type, byte* key, int keySize, byte* source, int sourceSize, byte* md, int* mdSize)
        {
            Digest digest = NewDigest(type);
            if (digest == null)
                return 0;
            var hmac = new Hmac(digest, new ReadOnlySpan<byte>(key, keySize));
            hmac.Update(new ReadOnlySpan<byte>(source, sourceSize));
            hmac.Finish(new Span<byte>(md, hmac.Size));
            *mdSize = hmac.Size;
            return 1;
        }
    }
}
