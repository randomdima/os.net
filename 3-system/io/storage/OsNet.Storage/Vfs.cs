using System;
using System.Collections.Generic;
using System.Threading;

namespace OsNet.Storage
{
    /// <summary>
    /// The file namespace: a root whose children are mounted file systems (<c>/system</c>, <c>/apps</c>, <c>/disk</c>).
    /// Paths are Unix-style; relative paths start at <c>/</c>, the only working directory.
    /// </summary>
    /// <remarks>
    /// A private directory (<see cref="MakePrivate"/>) and everything under it is reached only by callers
    /// <see cref="MayEnterPrivate"/> admits; others get EACCES, by whatever path or spelling they name it.
    /// </remarks>
    public sealed class Vfs
    {
        private readonly MountRoot _root;
        private readonly Lock _lock = new Lock();
        private Dictionary<string, VfsNode> _mounts = new Dictionary<string, VfsNode>();
        private HashSet<(long Device, long Inode)> _private = new HashSet<(long, long)>();

        /// <summary>Whether the calling code may reach private directories; null admits everyone.</summary>
        public Func<bool> MayEnterPrivate { get; set; }

        /// <summary>Makes <paramref name="directory"/> private, by its identity (device and inode).</summary>
        public void MakePrivate(VfsNode directory)
        {
            lock (_lock)
                _private = new HashSet<(long, long)>(_private) { (directory.Device, directory.Inode) };
        }

        public Vfs() => _root = new MountRoot(this);

        public VfsNode Root => _root;

        /// <summary>Makes <paramref name="root"/> the directory <c>/</c> plus its name.</summary>
        /// <returns>0, or EEXIST if the name is taken.</returns>
        public int Mount(VfsNode root)
        {
            lock (_lock)
            {
                if (_mounts.ContainsKey(root.Name))
                    return Errno.EEXIST;
                // Copy on write: lookups read the dictionary without the lock.
                _mounts = new Dictionary<string, VfsNode>(_mounts) { [root.Name] = root };
                return 0;
            }
        }

        /// <summary>Removes the mount <c>/<paramref name="name"/></c>; nodes already looked up stay usable as far as their file system allows.</summary>
        public bool Unmount(string name)
        {
            lock (_lock)
            {
                if (!_mounts.ContainsKey(name))
                    return false;
                var mounts = new Dictionary<string, VfsNode>(_mounts);
                mounts.Remove(name);
                _mounts = mounts;
                return true;
            }
        }

        /// <summary>The node at <paramref name="path"/>, or null if there is none (<paramref name="error"/>: ENOENT or ENOTDIR).</summary>
        public VfsNode Resolve(string path, out int error)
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
            VfsNode current = _root;
            foreach (string part in parts)
            {
                if (!current.IsDirectory)
                {
                    error = Errno.ENOTDIR;
                    return null;
                }
                current = current.Lookup(part);
                if (current == null)
                {
                    error = Errno.ENOENT;
                    return null;
                }
                if (_private.Count != 0 && _private.Contains((current.Device, current.Inode)) && MayEnterPrivate?.Invoke() == false)
                {
                    error = Errno.EACCES;
                    return null;
                }
            }
            return current;
        }

        /// <summary>
        /// The parent directory of <paramref name="path"/> and its last component; null if the parent does not exist
        /// (<paramref name="error"/>), or the path names the root.
        /// </summary>
        public VfsNode ResolveParent(string path, out string name, out int error)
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

        private sealed class MountRoot(Vfs vfs) : VfsNode
        {
            public override string Name => "";
            public override long Device => 0;
            public override long Inode => 1;
            public override bool IsDirectory => true;
            public override long Length => 0;
            public override long ModifiedUnixSeconds => 0;
            public override int Read(long position, Span<byte> destination) => 0;
            public override IReadOnlyList<VfsNode> Children() => new List<VfsNode>(vfs._mounts.Values);
            public override VfsNode Lookup(string name) => vfs._mounts.TryGetValue(name, out VfsNode root) ? root : null;
        }
    }
}
