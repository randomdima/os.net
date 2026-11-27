using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using OsNet.Network;

namespace OsNet.Platform
{
    /// <summary>
    /// Name resolution for System.Net.NameResolution (<c>Dns</c>): System.Native's getaddrinfo-shaped exports over the
    /// system's stub resolver, IPv4 only.
    /// </summary>
    public static unsafe class SystemNativeNames
    {
        private const int AddressFamilyUnspecified = 0;
        private const int AddressFamilyInterNetwork = 2;
        private const int BadArgument = 6;                  // EAI_BADARG

        /// <summary>Interop.Sys.HostEntry.</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct HostEntry
        {
            public byte* CanonicalName;
            public byte** Aliases;
            public IPAddress* IPAddressList;
            public int IPAddressCount;
        }

        /// <summary>Interop.Sys.IPAddress: 16 address bytes, then an IPv6 flag and a scope (both 0 here: allocated zeroed).</summary>
        [StructLayout(LayoutKind.Sequential, Size = 24)]
        public struct IPAddress
        {
            public fixed byte Address[16];
        }

        [AbiExport("SystemNative_GetHostEntryForName")]
        public static int GetHostEntryForName(byte* address, int family, HostEntry* entry)
        {
            if (address == null || entry == null)
                return BadArgument;
            *entry = default;
            if (family is not (AddressFamilyUnspecified or AddressFamilyInterNetwork))
                return (int)DnsResolver.Status.NoName;      // no IPv6 addresses
            try
            {
                string name = Encoding.UTF8.GetString(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(address));
                DnsResolver.Status status = SystemNetwork.Resolver.Resolve(name, out string canonicalName, out uint[] addresses);
                if (status != DnsResolver.Status.Success)
                    return (int)status;
                byte[] canonical = Encoding.UTF8.GetBytes(canonicalName);
                entry->CanonicalName = (byte*)NativeMemory.AllocZeroed((nuint)canonical.Length + 1);
                canonical.CopyTo(new Span<byte>(entry->CanonicalName, canonical.Length));
                entry->IPAddressList = (IPAddress*)NativeMemory.AllocZeroed((nuint)(addresses.Length * sizeof(IPAddress)));
                for (int i = 0; i < addresses.Length; i++)
                    BinaryPrimitives.WriteUInt32BigEndian(new Span<byte>(entry->IPAddressList[i].Address, 4), addresses[i]);
                entry->IPAddressCount = addresses.Length;
                return 0;
            }
            catch (Exception)
            {
                return (int)DnsResolver.Status.Fail;
            }
        }

        [AbiExport("SystemNative_FreeHostEntry")]
        public static void FreeHostEntry(HostEntry* entry)
        {
            if (entry == null)
                return;
            NativeMemory.Free(entry->CanonicalName);
            NativeMemory.Free(entry->IPAddressList);
            *entry = default;
        }

        [AbiExport("SystemNative_GetHostName")]
        public static int GetHostName(byte* name, int nameLength)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(DnsResolver.HostName);
            if (nameLength <= bytes.Length)
                return -1;
            bytes.CopyTo(new Span<byte>(name, bytes.Length));
            name[bytes.Length] = 0;
            return 0;
        }

        /// <summary>No asynchronous getaddrinfo: the BCL resolves on a pool thread instead.</summary>
        [AbiExport("SystemNative_PlatformSupportsGetAddrInfoAsync")]
        public static int PlatformSupportsGetAddrInfoAsync() => 0;
    }
}
