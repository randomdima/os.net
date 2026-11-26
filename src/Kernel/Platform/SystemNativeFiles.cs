using System;
using System.Collections.Generic;
using System.Runtime;
using System.Runtime.InteropServices;
using OsNet.Kernel.FileSystems;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Platform
{
    /// <summary>
    /// The file part of the BCL's OS ABI (<c>SystemNative_*</c>, as declared in
    /// <c>libraries/Common/src/Interop/Unix/System.Native</c>) over the <see cref="Vfs"/>: what <c>FileStream</c>,
    /// <c>File</c> and <c>Directory</c> call. File descriptors index one table shared by all threads. Writes go to the
    /// file systems that support them (FAT on <c>/disk</c>); elsewhere they fail with EROFS. Errors are returned as -1
    /// with the PAL code in errno.
    /// </summary>
    internal static unsafe partial class SystemNativeFiles
    {
        // Interop.Sys.OpenFlags
        private const int AccessModeMask = 0x0003;
        private const int OpenReadOnly = 0x0000;
        private const int OpenCreate = 0x0020;
        private const int OpenExclusive = 0x0040;
        private const int OpenTruncate = 0x0080;

        // Interop.Sys.FileTypes
        private const int TypeDirectory = 0x4000;
        private const int TypeCharacterDevice = 0x2000;
        private const int TypeRegular = 0x8000;
        private const int ReadOnlyPermissions = 0x16D;      // r-xr-xr-x (0555); files 0444 below
        private const int FilePermissions = 0x124;

        // Interop.Sys.NodeType
        private const int NodeDirectory = 4;
        private const int NodeRegular = 8;

        private const int FirstDescriptor = 3;              // 0-2 are the standard streams (the console)

        [StructLayout(LayoutKind.Sequential)]
        private struct FileStatus
        {
            public int Flags;
            public int Mode;
            public uint Uid;
            public uint Gid;
            public long Size;
            public long ATime;
            public long ATimeNsec;
            public long MTime;
            public long MTimeNsec;
            public long CTime;
            public long CTimeNsec;
            public long BirthTime;
            public long BirthTimeNsec;
            public long Dev;
            public long RDev;
            public long Ino;
            public uint UserFlags;
            public int HardLinkCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DirectoryEntry
        {
            public byte* Name;
            public int NameLength;
            public int InodeType;
        }

        private sealed class OpenFile
        {
            public VfsNode Node;
            public long Position;
            public bool Readable;
            public bool Writable;
        }

        private sealed class OpenDirectory
        {
            public List<VfsNode> Entries;
            public int Next;
            public byte* NameBuffer;            // the last entry's UTF-8 name, valid until the next ReadDir
        }

        /// <summary>Open files by descriptor; 0, 1 and 2 are the console (standard input, output and error).</summary>
        private static readonly Dictionary<long, OpenFile> s_files = new Dictionary<long, OpenFile>
        {
            [0] = new OpenFile { Node = ConsoleDevice.Instance, Readable = true },
            [1] = new OpenFile { Node = ConsoleDevice.Instance, Writable = true },
            [2] = new OpenFile { Node = ConsoleDevice.Instance, Writable = true },
        };
        private static readonly Dictionary<long, OpenDirectory> s_directories = new Dictionary<long, OpenDirectory>();
        private static readonly System.Threading.Lock s_lock = new System.Threading.Lock();
        private static long s_nextDescriptor = FirstDescriptor;
        private static long s_nextDirectory = 1;

        private static int Fail(int error)
        {
            Scheduler.Current->Errno = error;
            return -1;
        }

        private static string Utf8(byte* text) => new string((sbyte*)text, 0, Length(text), System.Text.Encoding.UTF8);

        private static int Length(byte* text)
        {
            int length = 0;
            while (text[length] != 0)
                length++;
            return length;
        }

        private static OpenFile Descriptor(nint fd)
        {
            lock (s_lock)
                return s_files.TryGetValue(fd, out OpenFile file) ? file : null;
        }

        [RuntimeExport("SystemNative_Open")]
        private static nint Open(byte* path, int flags, int mode)
        {
            string text = Utf8(path);
            int access = flags & AccessModeMask;
            VfsNode node = Vfs.Resolve(text, out int error);
            if (node != null && (flags & (OpenCreate | OpenExclusive)) == (OpenCreate | OpenExclusive))
                return Fail(Errno.EEXIST);
            if (node == null)
            {
                if (error != Errno.ENOENT || (flags & OpenCreate) == 0)
                    return Fail(error);
                VfsNode parent = Vfs.ResolveParent(text, out string name, out error);
                if (parent == null)
                    return Fail(error);
                error = parent.Create(name, directory: false, out node);
                if (error != 0)
                    return Fail(error);
            }
            if (node.IsDirectory && access != OpenReadOnly)
                return Fail(Errno.EISDIR);
            if ((flags & OpenTruncate) != 0 && access != OpenReadOnly && node.Length != 0)
            {
                error = node.SetLength(0);
                if (error != 0)
                    return Fail(error);
            }
            lock (s_lock)
            {
                long fd = s_nextDescriptor++;
                s_files.Add(fd, new OpenFile { Node = node, Readable = access != 1, Writable = access != OpenReadOnly });
                return (nint)fd;
            }
        }

        /// <summary>Closes a file or a socket (they share descriptor numbers).</summary>
        [RuntimeExport("SystemNative_Close")]
        private static int Close(nint fd)
        {
            if (fd is >= 0 and <= 2)
                return 0;                                   // the console stays open for the next app
            lock (s_lock)
            {
                if (s_files.Remove(fd))
                    return 0;
            }
            return CloseSocket(fd) ? 0 : Fail(Errno.EBADF);
        }

        [RuntimeExport("SystemNative_FStat")]
        private static int FStat(nint fd, FileStatus* status)
        {
            OpenFile file = Descriptor(fd);
            if (file == null)
                return Fail(Errno.EBADF);
            Describe(file.Node, status);
            return 0;
        }

        [RuntimeExport("SystemNative_Stat")]
        private static int Stat(byte* path, FileStatus* status)
        {
            VfsNode node = Vfs.Resolve(Utf8(path), out int error);
            if (node == null)
                return Fail(error);
            Describe(node, status);
            return 0;
        }

        /// <summary>There are no symbolic links: the same as Stat.</summary>
        [RuntimeExport("SystemNative_LStat")]
        private static int LStat(byte* path, FileStatus* status) => Stat(path, status);

        private static void Describe(VfsNode node, FileStatus* status)
        {
            *status = default;
            status->Mode = node.IsDirectory ? TypeDirectory | ReadOnlyPermissions
                : node.IsCharacterDevice ? TypeCharacterDevice | FilePermissions : TypeRegular | FilePermissions;
            status->Size = node.Length;
            status->MTime = status->ATime = status->CTime = node.ModifiedUnixSeconds;
            status->HardLinkCount = 1;
            status->Dev = node.Device;
            status->Ino = node.Inode;
        }

        [RuntimeExport("SystemNative_Read")]
        private static int Read(nint fd, byte* buffer, int count)
        {
            if (SocketOf(fd) != null)
            {
                int received;
                int error = Receive(fd, buffer, count, 0, &received);   // System.Net.Sockets reads sockets with read(2)
                return error == 0 ? received : Fail(error);
            }
            OpenFile file = Descriptor(fd);
            if (file == null || !file.Readable)
                return Fail(Errno.EBADF);
            if (file.Node.IsDirectory)
                return Fail(Errno.EISDIR);
            int read = file.Node.Read(file.Position, new Span<byte>(buffer, count));
            file.Position += read;
            return read;
        }

        [RuntimeExport("SystemNative_PRead")]
        private static int PRead(nint fd, byte* buffer, int count, long offset)
        {
            OpenFile file = Descriptor(fd);
            if (file == null || !file.Readable)
                return Fail(Errno.EBADF);
            if (file.Node.IsDirectory)
                return Fail(Errno.EISDIR);
            return file.Node.Read(offset, new Span<byte>(buffer, count));
        }

        [RuntimeExport("SystemNative_Write")]
        private static int Write(nint fd, byte* buffer, int count)
        {
            if (SocketOf(fd) != null)
            {
                int sent;
                int sendError = Send(fd, buffer, count, 0, &sent);      // and writes them with write(2)
                return sendError == 0 ? sent : Fail(sendError);
            }
            OpenFile file = Descriptor(fd);
            if (file == null || !file.Writable)
                return Fail(Errno.EBADF);
            int error = file.Node.Write(file.Position, new ReadOnlySpan<byte>(buffer, count));
            if (error != 0)
                return Fail(error);
            file.Position += count;
            return count;
        }

        [RuntimeExport("SystemNative_PWrite")]
        private static int PWrite(nint fd, byte* buffer, int count, long offset)
        {
            OpenFile file = Descriptor(fd);
            if (file == null || !file.Writable)
                return Fail(Errno.EBADF);
            int error = file.Node.Write(offset, new ReadOnlySpan<byte>(buffer, count));
            return error != 0 ? Fail(error) : count;
        }

        [RuntimeExport("SystemNative_FTruncate")]
        private static int FTruncate(nint fd, long length)
        {
            OpenFile file = Descriptor(fd);
            if (file == null || !file.Writable)
                return Fail(Errno.EBADF);
            int error = file.Node.SetLength(length);
            return error != 0 ? Fail(error) : 0;
        }

        /// <summary>Preallocation: the file grows to cover the range (FAT has no sparse or reserved space).</summary>
        [RuntimeExport("SystemNative_FAllocate")]
        private static int FAllocate(nint fd, long offset, long length)
        {
            OpenFile file = Descriptor(fd);
            if (file == null || !file.Writable)
                return Fail(Errno.EBADF);
            if (offset + length <= file.Node.Length)
                return 0;
            int error = file.Node.SetLength(offset + length);
            return error != 0 ? Fail(error) : 0;
        }

        /// <summary>Writes are not cached: every change is already on the disk.</summary>
        [RuntimeExport("SystemNative_FSync")]
        private static int FSync(nint fd) => Descriptor(fd) != null ? 0 : Fail(Errno.EBADF);

        [RuntimeExport("SystemNative_Unlink")]
        private static int Unlink(byte* path) => RemoveEntry(Utf8(path), directory: false);

        [RuntimeExport("SystemNative_RmDir")]
        private static int RmDir(byte* path) => RemoveEntry(Utf8(path), directory: true);

        private static int RemoveEntry(string path, bool directory)
        {
            VfsNode node = Vfs.Resolve(path, out int error);
            if (node == null)
                return Fail(error);
            if (node.IsDirectory != directory)
                return Fail(directory ? Errno.ENOTDIR : Errno.EISDIR);
            VfsNode parent = Vfs.ResolveParent(path, out string name, out error);
            if (parent == null)
                return Fail(error);
            error = parent.Remove(name);
            return error != 0 ? Fail(error) : 0;
        }

        /// <summary>POSIX rename: replaces an existing file (or empty directory) at <paramref name="newPath"/>.</summary>
        [RuntimeExport("SystemNative_Rename")]
        private static int Rename(byte* oldPath, byte* newPath)
        {
            VfsNode node = Vfs.Resolve(Utf8(oldPath), out int error);
            if (node == null)
                return Fail(error);
            VfsNode directory = Vfs.ResolveParent(Utf8(newPath), out string name, out error);
            if (directory == null)
                return Fail(error);
            error = node.MoveTo(directory, name);
            return error != 0 ? Fail(error) : 0;
        }

        /// <summary>FAT has no hard links; CoreLib then copies (File.Move without overwrite) or reports the error.</summary>
        [RuntimeExport("SystemNative_Link")]
        private static int Link(byte* source, byte* linkTarget) => Fail(Errno.ENOTSUP);

        [RuntimeExport("SystemNative_MkDir")]
        private static int MkDir(byte* path, int mode)
        {
            string text = Utf8(path);
            if (Vfs.Resolve(text, out _) != null)
                return Fail(Errno.EEXIST);
            VfsNode parent = Vfs.ResolveParent(text, out string name, out int error);
            if (parent == null)
                return Fail(error);
            error = parent.Create(name, directory: true, out _);
            return error != 0 ? Fail(error) : 0;
        }

        [RuntimeExport("SystemNative_LSeek")]
        private static long LSeek(nint fd, long offset, int whence)
        {
            OpenFile file = Descriptor(fd);
            if (file == null)
                return Fail(Errno.EBADF);
            if (file.Node.IsCharacterDevice)
                return Fail(Errno.ESPIPE);
            long position = whence switch
            {
                0 => offset,
                1 => file.Position + offset,
                2 => file.Node.Length + offset,
                _ => -1,
            };
            if (position < 0)
                return Fail(Errno.EINVAL);
            file.Position = position;
            return position;
        }

        /// <summary>Advisory locks are granted and not tracked: there is one app domain, and its FileShare checks are its own.</summary>
        [RuntimeExport("SystemNative_FLock")]
        private static int FLock(nint fd, int operation) => Descriptor(fd) != null ? 0 : Fail(Errno.EBADF);

        /// <remarks>Locks are accepted (see FLock); 4-byte BOOL result.</remarks>
        [RuntimeExport("SystemNative_FileSystemSupportsLocking")]
        private static int FileSystemSupportsLocking(nint fd, int operation, int accessWrite) => 1;

        [RuntimeExport("SystemNative_PosixFAdvise")]
        private static int PosixFAdvise(nint fd, long offset, long length, int advice) => 0;

        [RuntimeExport("SystemNative_FcntlSetFD")]
        private static int FcntlSetFD(nint fd, int flags) => 0;

        [RuntimeExport("SystemNative_FcntlGetFD")]
        private static int FcntlGetFD(nint fd) => 0;

        [RuntimeExport("SystemNative_Access")]
        private static int Access(byte* path, int mode)
        {
            VfsNode node = Vfs.Resolve(Utf8(path), out int error);
            if (node == null)
                return Fail(error);
            return (mode & 2) != 0 && !node.IsWritable ? Fail(Errno.EROFS) : 0;          // W_OK
        }

        /// <summary>The working directory is always the root.</summary>
        [RuntimeExport("SystemNative_GetCwd")]
        private static byte* GetCwd(byte* buffer, int size)
        {
            if (size < 2)
            {
                Fail(Errno.EINVAL);
                return null;
            }
            buffer[0] = (byte)'/';
            buffer[1] = 0;
            return buffer;
        }

        [RuntimeExport("SystemNative_OpenDir")]
        private static nint OpenDir(byte* path)
        {
            VfsNode node = Vfs.Resolve(Utf8(path), out int error);
            if (node == null)
                return Fail(error);
            if (!node.IsDirectory)
                return Fail(Errno.ENOTDIR);
            lock (s_lock)
            {
                long handle = s_nextDirectory++;
                s_directories.Add(handle, new OpenDirectory { Entries = node.Children() });
                return (nint)handle;
            }
        }

        /// <returns>0 with an entry, -1 at the end (System.Native's contract).</returns>
        [RuntimeExport("SystemNative_ReadDir")]
        private static int ReadDir(nint handle, DirectoryEntry* entry)
        {
            OpenDirectory directory;
            lock (s_lock)
                s_directories.TryGetValue(handle, out directory);
            if (directory == null)
                return Errno.EBADF;
            if (directory.Next == directory.Entries.Count)
                return -1;
            VfsNode node = directory.Entries[directory.Next++];
            byte[] name = System.Text.Encoding.UTF8.GetBytes(node.Name);
            if (directory.NameBuffer != null)
                NativeHeap.Free(directory.NameBuffer);
            directory.NameBuffer = (byte*)NativeHeap.Allocate((ulong)name.Length + 1);
            for (int i = 0; i < name.Length; i++)
                directory.NameBuffer[i] = name[i];
            directory.NameBuffer[name.Length] = 0;
            entry->Name = directory.NameBuffer;
            entry->NameLength = name.Length;
            entry->InodeType = node.IsDirectory ? NodeDirectory : NodeRegular;
            return 0;
        }

        [RuntimeExport("SystemNative_CloseDir")]
        private static int CloseDir(nint handle)
        {
            OpenDirectory directory;
            lock (s_lock)
            {
                if (!s_directories.Remove(handle, out directory))
                    return Fail(Errno.EBADF);
            }
            if (directory.NameBuffer != null)
                NativeHeap.Free(directory.NameBuffer);
            return 0;
        }

        /// <summary>os.net's errno values are already PAL codes (<see cref="Errno"/>).</summary>
        [RuntimeExport("SystemNative_ConvertErrorPlatformToPal")]
        private static int ConvertErrorPlatformToPal(int platformError) => platformError;

        [RuntimeExport("SystemNative_ConvertErrorPalToPlatform")]
        private static int ConvertErrorPalToPlatform(int error) => error;

        /// <summary>The message for an errno value, into <paramref name="buffer"/> (NUL-terminated, truncated to fit).</summary>
        [RuntimeExport("SystemNative_StrErrorR")]
        private static byte* StrErrorR(int error, byte* buffer, int size)
        {
            string message = error switch
            {
                Errno.EACCES => "Permission denied",
                Errno.EBADF => "Bad file descriptor",
                Errno.EINVAL => "Invalid argument",
                Errno.EISDIR => "Is a directory",
                Errno.ENOENT => "No such file or directory",
                Errno.ENOTDIR => "Not a directory",
                Errno.ENOTSUP => "Operation not supported",
                Errno.EROFS => "Read-only file system",
                Errno.EEXIST => "File exists",
                Errno.EFBIG => "File too large",
                Errno.ENAMETOOLONG => "File name too long",
                Errno.ENOSPC => "No space left on device",
                Errno.ENOTEMPTY => "Directory not empty",
                Errno.EXDEV => "Invalid cross-device link",
                _ => "Unknown error",
            };
            if (size <= 0)
                return buffer;
            int length = Math.Min(message.Length, size - 1);
            for (int i = 0; i < length; i++)
                buffer[i] = (byte)message[i];
            buffer[length] = 0;
            return buffer;
        }

        /// <summary>One user, the superuser: there is no account model.</summary>
        [RuntimeExport("SystemNative_GetEUid")]
        private static uint GetEUid() => 0;
    }
}
