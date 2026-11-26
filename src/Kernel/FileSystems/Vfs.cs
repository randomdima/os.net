using System;
using System.Collections.Generic;
using OsNet.Kernel.Boot;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Drivers.Storage;

namespace OsNet.Kernel.FileSystems
{
    /// <summary>A file or directory in the virtual file system.</summary>
    internal abstract class VfsNode
    {
        public abstract string Name { get; }
        public abstract bool IsDirectory { get; }
        /// <summary>A device read and written as a stream (the console), not a file with positions and a length.</summary>
        public virtual bool IsCharacterDevice => false;
        public abstract long Length { get; }
        public abstract long ModifiedUnixSeconds { get; }

        /// <summary>
        /// File identity for stat's (Dev, Ino): the same file through any path gives the same pair, different files
        /// different pairs. CoreLib's File.Move relies on it to tell "rename onto itself" from "would overwrite".
        /// </summary>
        public abstract long Device { get; }
        public abstract long Inode { get; }

        /// <summary>Whether children are looked up ignoring ASCII case (FAT).</summary>
        public virtual bool CaseInsensitiveNames => false;

        /// <summary>Reads from <paramref name="position"/>; returns the bytes read (0 at the end).</summary>
        public abstract int Read(long position, Span<byte> destination);

        public abstract List<VfsNode> Children();

        // Changes: each returns 0 or a PAL errno. Nodes that do not override them are read-only.

        public virtual bool IsWritable => false;

        public virtual int Write(long position, ReadOnlySpan<byte> data) => Errno.EROFS;
        public virtual int SetLength(long length) => Errno.EROFS;
        public virtual int Create(string name, bool directory, out VfsNode created)
        {
            created = null;
            return Errno.EROFS;
        }

        /// <summary>Removes the child <paramref name="name"/> (a file, or an empty directory).</summary>
        public virtual int Remove(string name) => Errno.EROFS;

        /// <summary>Moves this node into <paramref name="directory"/> as <paramref name="name"/>; EXDEV across file systems.</summary>
        public virtual int MoveTo(VfsNode directory, string name) => Errno.EROFS;
    }

    /// <summary>
    /// The file namespace: <c>/system</c> and <c>/apps</c> are the boot ramdisk (Limine modules), <c>/disk</c> the FAT
    /// file system on the first virtio-blk disk, the only writable place. Paths are Unix-style; relative paths
    /// start at <c>/</c>, the only working directory.
    /// </summary>
    internal static class Vfs
    {
        private static readonly List<VfsNode> s_mounts = new List<VfsNode>();
        private static readonly VfsNode s_root = new MountRoot();

        public static void Initialize()
        {
            s_mounts.Add(new RamdiskDirectory("system"));
            s_mounts.Add(new RamdiskDirectory("apps"));
            if (VirtioBlock.Devices.Count != 0)
            {
                FatVolume volume = FatVolume.Mount(VirtioBlock.Devices[0]);
                if (volume != null)
                {
                    s_mounts.Add(new FatNode(volume, volume.Root, "disk"));
                    Log.WriteLine("vfs: /disk is the FAT file system on virtio-blk 0");
                }
            }
        }

        /// <summary>
        /// The parent directory of <paramref name="path"/> and its last component; null if the parent does not exist
        /// (<paramref name="error"/>), or the path names the root.
        /// </summary>
        public static VfsNode ResolveParent(string path, out string name, out int error)
        {
            string trimmed = path.TrimEnd('/');
            int slash = trimmed.LastIndexOf('/');
            name = slash < 0 ? trimmed : trimmed.Substring(slash + 1);
            if (name.Length == 0 || name == "." || name == "..")
            {
                error = Errno.EINVAL;
                return null;
            }
            VfsNode parent = Resolve(slash <= 0 ? "/" : trimmed.Substring(0, slash), out error);
            if (parent != null && !parent.IsDirectory)
            {
                error = Errno.ENOTDIR;
                return null;
            }
            return parent;
        }

        /// <summary>The node at <paramref name="path"/>, or null if there is none (<paramref name="error"/>: ENOENT or ENOTDIR).</summary>
        public static VfsNode Resolve(string path, out int error)
        {
            error = 0;
            var parts = new List<string>();
            foreach (string part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part == ".")
                    continue;
                if (part == "..")
                {
                    if (parts.Count != 0)
                        parts.RemoveAt(parts.Count - 1);
                    continue;
                }
                parts.Add(part);
            }
            VfsNode current = s_root;
            foreach (string part in parts)
            {
                if (!current.IsDirectory)
                {
                    error = Errno.ENOTDIR;
                    return null;
                }
                VfsNode next = null;
                foreach (VfsNode child in current.Children())
                {
                    if (current.CaseInsensitiveNames ? FatVolume.NamesEqual(child.Name, part) : child.Name == part)
                    {
                        next = child;
                        break;
                    }
                }
                if (next == null)
                {
                    error = Errno.ENOENT;
                    return null;
                }
                current = next;
            }
            return current;
        }

        private sealed class MountRoot : VfsNode
        {
            public override string Name => "";
            public override long Device => 0;
            public override long Inode => 1;
            public override bool IsDirectory => true;
            public override long Length => 0;
            public override long ModifiedUnixSeconds => 0;
            public override int Read(long position, Span<byte> destination) => 0;
            public override List<VfsNode> Children() => new List<VfsNode>(s_mounts);
        }

        /// <summary>The boot modules under one top-level ramdisk directory (Limine paths <c>boot():/NAME/FILE</c>).</summary>
        private sealed unsafe class RamdiskDirectory : VfsNode
        {
            private readonly string _name;

            public RamdiskDirectory(string name) => _name = name;

            public override string Name => _name;
            public override long Device => 1;
            public override long Inode => _name.GetHashCode() & 0x7FFF_FFFF;
            public override bool IsDirectory => true;
            public override long Length => 0;
            public override long ModifiedUnixSeconds => 0;
            public override int Read(long position, Span<byte> destination) => 0;

            public override List<VfsNode> Children()
            {
                var files = new List<VfsNode>();
                string prefix = "/" + _name + "/";
                for (int i = 0; i < BootModules.Count; i++)
                {
                    LimineFile* file = BootModules.Get(i);
                    string path = new string((sbyte*)file->Path);
                    int start = path.IndexOf(prefix, StringComparison.Ordinal);
                    if (start >= 0 && path.IndexOf('/', start + prefix.Length) < 0)
                        files.Add(new RamdiskFile(file, path.Substring(start + prefix.Length)));
                }
                return files;
            }
        }

        private sealed unsafe class RamdiskFile : VfsNode
        {
            private readonly LimineFile* _file;
            private readonly string _name;

            public RamdiskFile(LimineFile* file, string name)
            {
                _file = file;
                _name = name;
            }

            public override string Name => _name;
            public override long Device => 1;
            public override long Inode => (long)_file->Address;
            public override bool IsDirectory => false;
            public override long Length => (long)_file->Size;
            public override long ModifiedUnixSeconds => 0;
            public override List<VfsNode> Children() => new List<VfsNode>();

            public override int Read(long position, Span<byte> destination)
            {
                if (position >= Length)
                    return 0;
                int count = (int)Math.Min(destination.Length, Length - position);
                new ReadOnlySpan<byte>(_file->Address + position, count).CopyTo(destination);
                return count;
            }
        }

        /// <summary>
        /// A FAT file or directory. Its entry is refreshed by its own changes; another node for the same file (opened
        /// separately) does not see them until looked up again.
        /// </summary>
        private sealed class FatNode : VfsNode
        {
            private readonly FatVolume _volume;
            private FatVolume.Entry _entry;
            private readonly string _name;

            public FatNode(FatVolume volume, FatVolume.Entry entry, string name)
            {
                _volume = volume;
                _entry = entry;
                _name = name;
            }

            public override string Name => _name;
            public override long Device => 2;
            /// <summary>Where the entry's slots are; the root has none.</summary>
            public override long Inode => _entry.IsRoot ? 1 : ((long)_entry.DirectoryCluster << 24 | (uint)_entry.SlotOffset) + 2;
            public override bool CaseInsensitiveNames => true;
            public override bool IsWritable => !_entry.IsReadOnly;
            public override bool IsDirectory => _entry.IsDirectory;
            public override long Length => _entry.IsDirectory ? 0 : _entry.Size;
            public override long ModifiedUnixSeconds => _entry.ModifiedUnixSeconds;
            public override int Read(long position, Span<byte> destination) => _volume.Read(_entry, position, destination);

            public override List<VfsNode> Children()
            {
                var children = new List<VfsNode>();
                foreach (FatVolume.Entry entry in _volume.List(_entry))
                    children.Add(new FatNode(_volume, entry, entry.Name));
                return children;
            }

            public override int Write(long position, ReadOnlySpan<byte> data)
            {
                try
                {
                    _entry = _volume.Write(_entry, position, data);
                    return 0;
                }
                catch (FatVolume.FatException e)
                {
                    return e.Errno;
                }
            }

            public override int SetLength(long length)
            {
                try
                {
                    _entry = _volume.SetLength(_entry, length);
                    return 0;
                }
                catch (FatVolume.FatException e)
                {
                    return e.Errno;
                }
            }

            public override int Create(string name, bool directory, out VfsNode created)
            {
                created = null;
                try
                {
                    FatVolume.Entry entry = _volume.Create(_entry, name, directory);
                    created = new FatNode(_volume, entry, entry.Name);
                    return 0;
                }
                catch (FatVolume.FatException e)
                {
                    return e.Errno;
                }
            }

            public override int MoveTo(VfsNode directory, string name)
            {
                if (directory is not FatNode target || target._volume != _volume)
                    return Errno.EXDEV;
                try
                {
                    _entry = _volume.Move(_entry, target._entry, name);
                    return 0;
                }
                catch (FatVolume.FatException e)
                {
                    return e.Errno;
                }
            }

            public override int Remove(string name)
            {
                foreach (FatVolume.Entry entry in _volume.List(_entry))
                {
                    if (!FatVolume.NamesEqual(entry.Name, name))
                        continue;
                    try
                    {
                        _volume.Delete(entry);
                        return 0;
                    }
                    catch (FatVolume.FatException e)
                    {
                        return e.Errno;
                    }
                }
                return Errno.ENOENT;
            }
        }
    }

    /// <summary>os.net's errno values are System.Native's PAL error codes (Interop.Error), so no translation is needed.</summary>
    internal static class Errno
    {
        public const int EACCES = 0x10002;
        public const int EEXIST = 0x10014;
        public const int EFBIG = 0x10016;
        public const int ENAMETOOLONG = 0x10025;
        public const int ENOSPC = 0x10034;
        public const int ENOTEMPTY = 0x1003A;
        public const int EXDEV = 0x1004F;
        public const int EALREADY = 0x10007;
        public const int EBADF = 0x10008;
        public const int EINVAL = 0x1001C;
        public const int EISDIR = 0x1001F;
        public const int ENOENT = 0x1002D;
        public const int ENOTDIR = 0x10039;
        public const int ENOTSUP = 0x1003D;
        public const int EROFS = 0x10048;
        public const int ESPIPE = 0x10049;
    }
}
