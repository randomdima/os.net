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
                    s_mounts.Add(new FatNodeTable(volume).Mount("disk"));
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
        /// The nodes of one FAT volume: one per directory entry, shared by every lookup and open of it, so a change made
        /// through one handle (size, first cluster, slots after a rename) is what every other handle uses next.
        /// </summary>
        /// <remarks>
        /// <see cref="Lock"/> guards every node's entry, including across the volume operation that replaces it, so two
        /// writers to one file cannot both extend it from the same old entry. Nodes stay cached for the volume's life.
        /// </remarks>
        private sealed class FatNodeTable
        {
            public readonly FatVolume Volume;
            public readonly System.Threading.Lock Lock = new System.Threading.Lock();
            private readonly Dictionary<(uint DirectoryCluster, int SlotOffset), FatNode> _nodes = new Dictionary<(uint, int), FatNode>();

            public FatNodeTable(FatVolume volume) => Volume = volume;

            public FatNode Mount(string name) => new FatNode(this, Volume.Root, name);

            /// <summary>The node of <paramref name="entry"/>, just read from its directory. Requires <see cref="Lock"/>.</summary>
            public FatNode Get(FatVolume.Entry entry)
            {
                if (!_nodes.TryGetValue(Key(entry), out FatNode node))
                {
                    node = new FatNode(this, entry, null);
                    _nodes.Add(Key(entry), node);
                }
                return node;
            }

            /// <summary>Re-keys <paramref name="node"/> after its entry moved to <paramref name="moved"/>. Requires <see cref="Lock"/>.</summary>
            public void Moved(FatNode node, FatVolume.Entry moved)
            {
                _nodes.Remove(Key(node.Entry));
                Removed(moved);
                _nodes.Add(Key(moved), node);
            }

            /// <summary>Marks the node of a removed entry stale. Requires <see cref="Lock"/>.</summary>
            public void Removed(FatVolume.Entry entry)
            {
                if (_nodes.Remove(Key(entry), out FatNode node))
                    node.Deleted = true;
            }

            private static (uint, int) Key(FatVolume.Entry entry) => (entry.DirectoryCluster, entry.SlotOffset);
        }

        /// <summary>A FAT file or directory; see <see cref="FatNodeTable"/>.</summary>
        /// <remarks>
        /// A removed node is stale: it reads as empty and refuses changes, since its clusters and slots may belong to
        /// another file by now (FAT has nothing that keeps an unlinked file's data until its last close).
        /// </remarks>
        private sealed class FatNode : VfsNode
        {
            private readonly FatNodeTable _table;
            private readonly string _mountName;
            private FatVolume.Entry _entry;

            public FatNode(FatNodeTable table, FatVolume.Entry entry, string mountName)
            {
                _table = table;
                _entry = entry;
                _mountName = mountName;
            }

            private FatVolume Volume => _table.Volume;

            /// <summary>The current entry. Requires the table's lock.</summary>
            public FatVolume.Entry Entry => _entry;

            /// <summary>Set under the table's lock when the entry is removed or replaced.</summary>
            public bool Deleted;

            private FatVolume.Entry Snapshot()
            {
                lock (_table.Lock)
                    return _entry;
            }

            public override string Name => _mountName ?? Snapshot().Name;
            public override long Device => 2;
            /// <summary>Where the entry's slots are; the root has none.</summary>
            public override long Inode
            {
                get
                {
                    FatVolume.Entry entry = Snapshot();
                    return entry.IsRoot ? 1 : ((long)entry.DirectoryCluster << 24 | (uint)entry.SlotOffset) + 2;
                }
            }
            public override bool CaseInsensitiveNames => true;
            public override bool IsWritable => !Snapshot().IsReadOnly;
            public override bool IsDirectory => _entry.IsDirectory;
            public override long Length
            {
                get
                {
                    FatVolume.Entry entry = Snapshot();
                    return entry.IsDirectory ? 0 : entry.Size;
                }
            }
            public override long ModifiedUnixSeconds => Snapshot().ModifiedUnixSeconds;

            public override int Read(long position, Span<byte> destination)
            {
                lock (_table.Lock)
                    return Deleted ? 0 : Volume.Read(_entry, position, destination);
            }

            public override List<VfsNode> Children()
            {
                var children = new List<VfsNode>();
                lock (_table.Lock)
                {
                    if (Deleted)
                        return children;
                    foreach (FatVolume.Entry entry in Volume.List(_entry))
                        children.Add(_table.Get(entry));
                }
                return children;
            }

            public override int Write(long position, ReadOnlySpan<byte> data)
            {
                lock (_table.Lock)
                {
                    if (Deleted)
                        return Errno.ENOENT;
                    try
                    {
                        _entry = Volume.Write(_entry, position, data);
                        return 0;
                    }
                    catch (FatVolume.FatException e)
                    {
                        return e.Errno;
                    }
                }
            }

            public override int SetLength(long length)
            {
                lock (_table.Lock)
                {
                    if (Deleted)
                        return Errno.ENOENT;
                    try
                    {
                        _entry = Volume.SetLength(_entry, length);
                        return 0;
                    }
                    catch (FatVolume.FatException e)
                    {
                        return e.Errno;
                    }
                }
            }

            public override int Create(string name, bool directory, out VfsNode created)
            {
                created = null;
                lock (_table.Lock)
                {
                    if (Deleted)
                        return Errno.ENOENT;
                    try
                    {
                        created = _table.Get(Volume.Create(_entry, name, directory));
                        return 0;
                    }
                    catch (FatVolume.FatException e)
                    {
                        return e.Errno;
                    }
                }
            }

            public override int MoveTo(VfsNode directory, string name)
            {
                if (directory is not FatNode target || target._table != _table)
                    return Errno.EXDEV;
                lock (_table.Lock)
                {
                    if (Deleted || target.Deleted)
                        return Errno.ENOENT;
                    try
                    {
                        FatVolume.Entry? replaced = null;
                        foreach (FatVolume.Entry entry in Volume.List(target._entry))
                        {
                            if (FatVolume.NamesEqual(entry.Name, name) && (entry.DirectoryCluster, entry.SlotOffset) != (_entry.DirectoryCluster, _entry.SlotOffset))
                                replaced = entry;
                        }
                        FatVolume.Entry moved = Volume.Move(_entry, target._entry, name);
                        if (replaced.HasValue)
                            _table.Removed(replaced.Value);
                        _table.Moved(this, moved);
                        _entry = moved;
                        return 0;
                    }
                    catch (FatVolume.FatException e)
                    {
                        return e.Errno;
                    }
                }
            }

            public override int Remove(string name)
            {
                lock (_table.Lock)
                {
                    if (Deleted)
                        return Errno.ENOENT;
                    foreach (FatVolume.Entry entry in Volume.List(_entry))
                    {
                        if (!FatVolume.NamesEqual(entry.Name, name))
                            continue;
                        try
                        {
                            Volume.Delete(entry);
                            _table.Removed(entry);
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
