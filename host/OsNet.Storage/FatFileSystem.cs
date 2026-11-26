using System;
using System.Collections.Generic;
using System.Threading;

namespace OsNet.Storage
{
    /// <summary>
    /// A FAT volume as VFS nodes: one node per directory entry, shared by every lookup and open of it, so a change made
    /// through one handle (size, first cluster, slots after a rename) is what every other handle uses next.
    /// </summary>
    /// <remarks>
    /// <see cref="_lock"/> guards every node's entry, including across the volume operation that replaces it, so two
    /// writers to one file cannot both extend it from the same old entry. Nodes stay cached for the volume's life.
    /// </remarks>
    public sealed class FatFileSystem
    {
        private readonly FatVolume _volume;
        private readonly Lock _lock = new Lock();
        private readonly Dictionary<(uint DirectoryCluster, int SlotOffset), FatNode> _nodes = new Dictionary<(uint, int), FatNode>();

        /// <param name="device">The <see cref="VfsNode.Device"/> number of every node, unique per mounted file system.</param>
        public FatFileSystem(FatVolume volume, string mountName, long device)
        {
            _volume = volume;
            DeviceNumber = device;
            Root = new FatNode(this, volume.Root, mountName);
        }

        public FatVolume Volume => _volume;

        public long DeviceNumber { get; }

        /// <summary>The root directory, named as its mount point.</summary>
        public VfsNode Root { get; }

        /// <summary>The node of <paramref name="entry"/>, just read from its directory. Requires <see cref="_lock"/>.</summary>
        private FatNode Get(FatVolume.Entry entry)
        {
            if (!_nodes.TryGetValue(Key(entry), out FatNode node))
            {
                node = new FatNode(this, entry, null);
                _nodes.Add(Key(entry), node);
            }
            return node;
        }

        /// <summary>Re-keys <paramref name="node"/> after its entry moved to <paramref name="moved"/>. Requires <see cref="_lock"/>.</summary>
        private void Moved(FatNode node, FatVolume.Entry moved)
        {
            _nodes.Remove(Key(node.Entry));
            Removed(moved);
            _nodes.Add(Key(moved), node);
        }

        /// <summary>Marks the node of a removed entry stale. Requires <see cref="_lock"/>.</summary>
        private void Removed(FatVolume.Entry entry)
        {
            if (_nodes.Remove(Key(entry), out FatNode node))
                node.Deleted = true;
        }

        private static (uint, int) Key(FatVolume.Entry entry) => (entry.DirectoryCluster, entry.SlotOffset);

        /// <summary>A FAT file or directory; see <see cref="FatFileSystem"/>.</summary>
        /// <remarks>
        /// A removed node is stale: it reads as empty and refuses changes, since its clusters and slots may belong to
        /// another file by now (FAT has nothing that keeps an unlinked file's data until its last close).
        /// </remarks>
        private sealed class FatNode : VfsNode
        {
            private readonly FatFileSystem _fs;
            private readonly string _mountName;
            private readonly FatVolume.ChainCursor _cursor = new FatVolume.ChainCursor();
            private FatVolume.Entry _entry;

            public FatNode(FatFileSystem fs, FatVolume.Entry entry, string mountName)
            {
                _fs = fs;
                _entry = entry;
                _mountName = mountName;
            }

            private FatVolume Volume => _fs._volume;

            /// <summary>The current entry. Requires the file system's lock.</summary>
            public FatVolume.Entry Entry => _entry;

            /// <summary>Set under the file system's lock when the entry is removed or replaced.</summary>
            public bool Deleted;

            private FatVolume.Entry Snapshot()
            {
                lock (_fs._lock)
                    return _entry;
            }

            public override string Name => _mountName ?? Snapshot().Name;
            public override long Device => _fs.DeviceNumber;
            /// <summary>Where the entry's slots are; the root has none.</summary>
            public override long Inode
            {
                get
                {
                    FatVolume.Entry entry = Snapshot();
                    return entry.IsRoot ? 1 : ((long)entry.DirectoryCluster << 24 | (uint)entry.SlotOffset) + 2;
                }
            }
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
                lock (_fs._lock)
                    return Deleted ? 0 : Volume.Read(_entry, position, destination, _cursor);
            }

            public override IReadOnlyList<VfsNode> Children()
            {
                var children = new List<VfsNode>();
                lock (_fs._lock)
                {
                    if (Deleted)
                        return children;
                    foreach (FatVolume.Entry entry in Volume.List(_entry))
                        children.Add(_fs.Get(entry));
                }
                return children;
            }

            public override VfsNode Lookup(string name)
            {
                lock (_fs._lock)
                {
                    if (Deleted || !_entry.IsDirectory)
                        return null;
                    FatVolume.Entry? entry = Volume.FindChild(_entry, name);
                    return entry.HasValue ? _fs.Get(entry.Value) : null;
                }
            }

            public override int Write(long position, ReadOnlySpan<byte> data)
            {
                lock (_fs._lock)
                {
                    if (Deleted)
                        return Errno.ENOENT;
                    try
                    {
                        _entry = Volume.Write(_entry, position, data, _cursor);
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
                lock (_fs._lock)
                {
                    if (Deleted)
                        return Errno.ENOENT;
                    try
                    {
                        _entry = Volume.SetLength(_entry, length, _cursor);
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
                lock (_fs._lock)
                {
                    if (Deleted)
                        return Errno.ENOENT;
                    try
                    {
                        created = _fs.Get(Volume.Create(_entry, name, directory));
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
                if (directory is not FatNode target || target._fs != _fs)
                    return Errno.EXDEV;
                lock (_fs._lock)
                {
                    if (Deleted || target.Deleted)
                        return Errno.ENOENT;
                    try
                    {
                        FatVolume.Entry? replaced = Volume.FindChild(target._entry, name);
                        if (replaced.HasValue && (replaced.Value.DirectoryCluster, replaced.Value.SlotOffset) == (_entry.DirectoryCluster, _entry.SlotOffset))
                            replaced = null;
                        FatVolume.Entry moved = Volume.Move(_entry, target._entry, name);
                        if (replaced.HasValue)
                            _fs.Removed(replaced.Value);
                        _fs.Moved(this, moved);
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
                lock (_fs._lock)
                {
                    if (Deleted)
                        return Errno.ENOENT;
                    FatVolume.Entry? entry = Volume.FindChild(_entry, name);
                    if (!entry.HasValue)
                        return Errno.ENOENT;
                    try
                    {
                        Volume.Delete(entry.Value);
                        _fs.Removed(entry.Value);
                        return 0;
                    }
                    catch (FatVolume.FatException e)
                    {
                        return e.Errno;
                    }
                }
            }
        }
    }
}
