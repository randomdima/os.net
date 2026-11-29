using System;
using System.Collections.Generic;

namespace OsNet.Storage
{
    /// <summary>A file or directory in the virtual file system.</summary>
    /// <remarks>Operations that change something return 0 or a PAL errno (<see cref="Errno"/>); nodes that do not override them are read-only.</remarks>
    public abstract class VfsNode
    {
        public abstract string Name { get; }
        public abstract bool IsDirectory { get; }
        public abstract long Length { get; }
        public abstract long ModifiedUnixSeconds { get; }

        /// <summary>
        /// File identity for stat's (Dev, Ino): the same file through any path gives the same pair, different files
        /// different pairs. CoreLib's File.Move relies on it to tell "rename onto itself" from "would overwrite".
        /// </summary>
        public abstract long Device { get; }
        public abstract long Inode { get; }

        /// <summary>Reads from <paramref name="position"/>; returns the bytes read (0 at the end).</summary>
        public abstract int Read(long position, Span<byte> destination);

        public abstract IReadOnlyList<VfsNode> Children();

        /// <summary>The child named <paramref name="name"/>, or null.</summary>
        public virtual VfsNode Lookup(string name)
        {
            foreach (VfsNode child in Children())
            {
                if (child.Name == name)
                    return child;
            }
            return null;
        }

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
}
