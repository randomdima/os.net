using System;
using System.Runtime;
using System.Text;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Net;

namespace OsNet.Kernel.Platform
{
    /// <summary>
    /// Name resolution for System.Net.NameResolution (<c>Dns</c>): System.Native's getaddrinfo-shaped exports over
    /// the kernel's stub resolver (<see cref="Net.Dns"/>). IPv4 only.
    /// </summary>
    internal static unsafe class SystemNativeNames
    {
        private const int AddressFamilyUnspecified = 0;
        private const int AddressFamilyInterNetwork = 2;

        /// <summary>Interop.Sys.HostEntry.</summary>
        private struct HostEntry
        {
            public byte* CanonicalName;
            public byte** Aliases;
            public IPAddress* IPAddressList;
            public int IPAddressCount;
        }

        /// <summary>Interop.Sys.IPAddress: 16 address bytes, then an IPv6 flag and a scope (both 0 here: allocated zeroed).</summary>
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Size = 24)]
        private struct IPAddress
        {
            public fixed byte Address[16];
        }

        [RuntimeExport("SystemNative_GetHostEntryForName")]
        private static int GetHostEntryForName(byte* address, int family, HostEntry* entry)
        {
            if (address == null || entry == null)
                return 6;                                   // EAI_BADARG
            *entry = default;
            entry->Aliases = null;                          // no aliases: the BCL accepts a null list
            if (family is not (AddressFamilyUnspecified or AddressFamilyInterNetwork))
                return (int)Dns.Status.NoName;              // no IPv6 addresses
            string name = new string((sbyte*)address);
            Dns.Status status = Dns.Resolve(name, out string canonicalName, out uint[] addresses);
            if (status != Dns.Status.Success)
                return (int)status;

            byte[] canonical = Encoding.UTF8.GetBytes(canonicalName);
            entry->CanonicalName = (byte*)NativeHeap.AllocateZeroed((ulong)canonical.Length + 1);
            canonical.CopyTo(new Span<byte>(entry->CanonicalName, canonical.Length));
            entry->IPAddressList = (IPAddress*)NativeHeap.AllocateZeroed((ulong)(addresses.Length * sizeof(IPAddress)));
            for (int i = 0; i < addresses.Length; i++)
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(new Span<byte>(entry->IPAddressList[i].Address, 4), addresses[i]);
            entry->IPAddressCount = addresses.Length;
            return 0;
        }

        [RuntimeExport("SystemNative_FreeHostEntry")]
        private static void FreeHostEntry(HostEntry* entry)
        {
            if (entry == null)
                return;
            if (entry->CanonicalName != null)
                NativeHeap.Free(entry->CanonicalName);
            if (entry->IPAddressList != null)
                NativeHeap.Free(entry->IPAddressList);
            *entry = default;
        }

        [RuntimeExport("SystemNative_GetHostName")]
        private static int GetHostName(byte* name, int nameLength)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(Dns.HostName);
            if (nameLength <= bytes.Length)
                return -1;
            bytes.CopyTo(new Span<byte>(name, bytes.Length));
            name[bytes.Length] = 0;
            return 0;
        }

        /// <summary>No asynchronous getaddrinfo: the BCL resolves on a pool thread instead.</summary>
        [RuntimeExport("SystemNative_PlatformSupportsGetAddrInfoAsync")]
        private static int PlatformSupportsGetAddrInfoAsync() => 0;
    }
}
