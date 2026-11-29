using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using OsNet.Storage;

namespace OsNet.Platform
{
    /// <summary>
    /// The boot ramdisk as read-only directories (OS-Plan.md §3.6): the nucleus's boot modules under one top-level
    /// directory each (Limine paths <c>boot():/NAME/FILE</c>), read in place from where the bootloader put them.
    /// </summary>
    public static unsafe class RamdiskFileSystem
    {
        public const long DeviceNumber = 1;

        /// <summary>One directory per top-level ramdisk directory (<c>system</c>, <c>apps</c>), indexed once.</summary>
        public static IReadOnlyList<VfsNode> Directories()
        {
            var directories = new Dictionary<string, Dictionary<string, VfsNode>>();
            int count = Nucleus.RamdiskCount();
            for (int i = 0; i < count; i++)
            {
                byte* path;
                byte* data;
                ulong size;
                if (Nucleus.RamdiskFile(i, &path, &data, &size) != 0)
                    continue;
                string text = Encoding.UTF8.GetString(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(path));
                int root = text.IndexOf(":/", StringComparison.Ordinal);
                string[] parts = text.Substring(root < 0 ? 0 : root + 2).Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 2)
                    continue;
                if (!directories.TryGetValue(parts[0], out Dictionary<string, VfsNode> files))
                    directories.Add(parts[0], files = new Dictionary<string, VfsNode>());
                files[parts[1]] = new RamdiskFile(parts[1], data, (long)size);
            }
            var result = new List<VfsNode>();
            foreach ((string name, Dictionary<string, VfsNode> files) in directories)
                result.Add(new RamdiskDirectory(name, files));
            return result;
        }

        private sealed class RamdiskDirectory(string name, Dictionary<string, VfsNode> files) : VfsNode
        {
            public override string Name => name;
            public override long Device => DeviceNumber;
            public override long Inode => name.GetHashCode() & 0x7FFF_FFFF;
            public override bool IsDirectory => true;
            public override long Length => 0;
            public override long ModifiedUnixSeconds => 0;
            public override int Read(long position, Span<byte> destination) => 0;
            public override IReadOnlyList<VfsNode> Children() => new List<VfsNode>(files.Values);
            public override VfsNode Lookup(string child) => files.TryGetValue(child, out VfsNode file) ? file : null;
        }

        private sealed class RamdiskFile(string name, byte* data, long length) : VfsNode
        {
            public override string Name => name;
            public override long Device => DeviceNumber;
            public override long Inode => (long)data;
            public override bool IsDirectory => false;
            public override long Length => length;
            public override long ModifiedUnixSeconds => 0;
            public override IReadOnlyList<VfsNode> Children() => Array.Empty<VfsNode>();

            public override int Read(long position, Span<byte> destination)
            {
                if (position >= length)
                    return 0;
                int count = (int)Math.Min(destination.Length, length - position);
                new ReadOnlySpan<byte>(data + position, count).CopyTo(destination);
                return count;
            }
        }
    }
}
