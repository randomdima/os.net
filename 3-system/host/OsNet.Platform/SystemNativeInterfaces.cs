using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using OsNet.Network;

namespace OsNet.Platform
{
    /// <summary>
    /// The interface listing of System.Net.NetworkInformation (<c>NetworkInterface.GetAllNetworkInterfaces</c> on Linux,
    /// System.Native's pal_interfaceaddresses.c) over the one network stack: <c>lo</c> with 127.0.0.1/8, and <c>net0</c>,
    /// the interface the host attached, with its MAC and, once configured, its IPv4 address. IPv4 only, as the stack.
    /// </summary>
    /// <remarks>Desktop-Plan.md DT7: Blazor Native's web mirror lists the machine's addresses for the URLs it prints.</remarks>
    public static unsafe class SystemNativeInterfaces
    {
        /// <summary>Interop.Sys.NetworkInterfaceInfo.</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct NetworkInterfaceInfo
        {
            public fixed byte Name[16];
            public long Speed;
            public int InterfaceIndex;
            public int Mtu;
            public ushort HardwareType;
            public byte OperationalState;
            public byte NumAddressBytes;
            public fixed byte AddressBytes[12];
            public byte SupportsMulticast;
            private fixed byte _padding[3];
        }

        /// <summary>Interop.Sys.IpAddressInfo.</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct IpAddressInfo
        {
            public int InterfaceIndex;
            public fixed byte AddressBytes[16];
            public byte NumAddressBytes;
            public byte PrefixLength;
            private fixed byte _padding[2];
        }

        // NetworkInterfaceType and OperationalStatus as the BCL casts them.
        private const ushort Ethernet = 6, Loopback = 24;
        private const byte Up = 1, Down = 2;
        private const int LoopbackIndex = 1, InterfaceIndex = 2;

        /// <summary>
        /// The interfaces, then their addresses, in one block the caller frees with <c>Marshal.FreeHGlobal</c> on
        /// <paramref name="interfaces"/>, as the native one is.
        /// </summary>
        [AbiExport("SystemNative_GetNetworkInterfaces")]
        public static int GetNetworkInterfaces(int* interfaceCount, NetworkInterfaceInfo** interfaces, int* addressCount, IpAddressInfo** addresses)
        {
            NetworkStack stack = SystemNetwork.Stack;
            bool attached = stack.HasInterface;
            uint address = stack.Address;
            int interfacesMade = attached ? 2 : 1, addressesMade = 1 + (attached && address != 0 ? 1 : 0);
            var block = (byte*)NativeMemory.AllocZeroed((nuint)(interfacesMade * sizeof(NetworkInterfaceInfo) + addressesMade * sizeof(IpAddressInfo)));
            var listed = (NetworkInterfaceInfo*)block;
            var addressed = (IpAddressInfo*)(block + interfacesMade * sizeof(NetworkInterfaceInfo));

            Describe(&listed[0], "lo", LoopbackIndex, NetworkStack.LoopbackMaximum, Loopback, Up, []);
            SetAddress(&addressed[0], LoopbackIndex, 0x7F00_0001, 8);
            if (attached)
            {
                Describe(&listed[1], "net0", InterfaceIndex, stack.Mtu, Ethernet, address != 0 ? Up : Down, stack.MacAddress);
                if (address != 0)
                    SetAddress(&addressed[1], InterfaceIndex, address, PrefixOf(stack.SubnetMask));
            }
            *interfaceCount = interfacesMade;
            *interfaces = listed;
            *addressCount = addressesMade;
            *addresses = addressed;
            return 0;
        }

        private static void Describe(NetworkInterfaceInfo* info, string name, int index, int mtu, ushort type, byte state, ReadOnlySpan<byte> mac)
        {
            for (int i = 0; i < name.Length; i++)
                info->Name[i] = (byte)name[i];
            (info->Speed, info->InterfaceIndex, info->Mtu, info->HardwareType, info->OperationalState) = (-1, index, mtu, type, state);
            int length = Math.Min(mac.Length, 12);
            mac[..length].CopyTo(new Span<byte>(info->AddressBytes, 12));
            info->NumAddressBytes = (byte)length;
        }

        private static void SetAddress(IpAddressInfo* info, int index, uint address, int prefix)
        {
            info->InterfaceIndex = index;
            BinaryPrimitives.WriteUInt32BigEndian(new Span<byte>(info->AddressBytes, 4), address);
            (info->NumAddressBytes, info->PrefixLength) = (4, (byte)prefix);
        }

        private static int PrefixOf(uint mask) => System.Numerics.BitOperations.PopCount(mask);
    }
}
