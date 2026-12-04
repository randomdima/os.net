using System;
using System.Collections.Generic;
using System.Text;
using OsNet.Network;
using OsNet.Storage;

namespace OsNet.Platform
{
    /// <summary>
    /// <c>/etc</c>, read-only and generated on each read: the files the BCL reads on Linux as the system's state, made from
    /// os.net's own. Only <c>resolv.conf</c> (the DNS server DHCP gave, for <c>IPInterfaceProperties.DnsAddresses</c>):
    /// without <c>/etc</c>, <c>NetworkInterface.GetAllNetworkInterfaces</c> threw <c>DirectoryNotFoundException</c>, as it
    /// catches only a missing file (Desktop-Plan.md DT7, the web mirror's listing of the machine's addresses).
    /// </summary>
    public static class EtcFileSystem
    {
        /// <summary>Past the FAT volumes' numbers, which count up from 2 (StorageService).</summary>
        public const long DeviceNumber = 1 << 20;

        public static VfsNode Directory() => new GeneratedDirectory("etc", new Dictionary<string, Func<byte[]>>
        {
            ["resolv.conf"] = ResolvConf,
        });

        /// <summary><c>nameserver A.B.C.D</c> while the network has a DNS server; empty before.</summary>
        public static byte[] ResolvConf()
        {
            uint server = SystemNetwork.Stack.DnsServer;
            return server == 0 ? [] : Encoding.ASCII.GetBytes($"nameserver {server >> 24}.{(server >> 16) & 0xFF}.{(server >> 8) & 0xFF}.{server & 0xFF}\n");
        }

        private sealed class GeneratedDirectory(string name, Dictionary<string, Func<byte[]>> files) : VfsNode
        {
            public override string Name => name;
            public override long Device => DeviceNumber;
            public override long Inode => 1;
            public override bool IsDirectory => true;
            public override long Length => 0;
            public override long ModifiedUnixSeconds => 0;
            public override int Read(long position, Span<byte> destination) => 0;

            public override IReadOnlyList<VfsNode> Children()
            {
                var children = new List<VfsNode>();
                foreach (string file in files.Keys)
                    children.Add(Lookup(file));
                return children;
            }

            public override VfsNode Lookup(string child)
                => files.TryGetValue(child, out Func<byte[]> content) ? new GeneratedFile(child, content(), 2 + Array.IndexOf([.. files.Keys], child)) : null;
        }

        /// <summary>A file's content as it was when looked up, so a reader sees one consistent text.</summary>
        private sealed class GeneratedFile(string name, byte[] content, long inode) : VfsNode
        {
            public override string Name => name;
            public override long Device => DeviceNumber;
            public override long Inode => inode;
            public override bool IsDirectory => false;
            public override long Length => content.Length;
            public override long ModifiedUnixSeconds => 0;
            public override IReadOnlyList<VfsNode> Children() => Array.Empty<VfsNode>();

            public override int Read(long position, Span<byte> destination)
            {
                if (position >= content.Length)
                    return 0;
                int count = (int)Math.Min(destination.Length, content.Length - position);
                content.AsSpan((int)position, count).CopyTo(destination);
                return count;
            }
        }
    }
}
