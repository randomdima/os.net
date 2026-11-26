using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using OsNet.Storage;

namespace OsNet.Platform
{
    /// <summary>
    /// The file and terminal part of the BCL's OS ABI (<c>SystemNative_*</c>, as declared in
    /// <c>libraries/Common/src/Interop/Unix/System.Native</c>) as adapters over <see cref="SystemAbi"/>: what
    /// <c>FileStream</c>, <c>File</c>, <c>Directory</c> and <c>System.Console</c> call. Descriptor calls work on any
    /// descriptor (file, console, socket); sockets are opened here too, so they get their numbers from the same table.
    /// Errors are returned as -1 with the PAL code in errno.
    /// </summary>
    /// <remarks>Nothing here throws: a failure the file systems did not foresee (a device error) becomes EIO.</remarks>
    public static unsafe class SystemNativeFiles
    {
        // Interop.Sys.OpenFlags
        private const int AccessModeMask = 0x0003;
        private const int OpenReadOnly = 0x0000;
        private const int OpenWriteOnly = 0x0001;
        private const int OpenCreate = 0x0020;
        private const int OpenExclusive = 0x0040;
        private const int OpenTruncate = 0x0080;

        private const int ReadOnlyPermissions = 0x16D;      // r-xr-xr-x (0555); files 0444 below
        private const int FilePermissions = 0x124;

        // Interop.Sys.NodeType
        private const int NodeDirectory = 4;
        private const int NodeRegular = 8;

        [StructLayout(LayoutKind.Sequential)]
        public struct FileStatus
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
        public struct DirectoryEntry
        {
            public byte* Name;
            public int NameLength;
            public int InodeType;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct WindowSize
        {
            public ushort Rows;
            public ushort Columns;
            public ushort PixelWidth;
            public ushort PixelHeight;
        }

        private sealed class OpenDirectory
        {
            public IReadOnlyList<VfsNode> Entries;
            public int Next;
            public byte* NameBuffer;            // the last entry's UTF-8 name, valid until the next ReadDir
        }

        private static readonly Dictionary<nint, OpenDirectory> s_directories = new Dictionary<nint, OpenDirectory>();
        private static readonly Lock s_directoriesLock = new Lock();
        private static nint s_nextDirectory = 1;

        private static Vfs Files => SystemAbi.FileSystem;
        private static DescriptorTable Descriptors => SystemAbi.Descriptors;

        private static int Fail(int error)
        {
            Nucleus.SetErrNo(error);
            return -1;
        }

        /// <summary>A descriptor's count, or -1 with errno for its negative errno.</summary>
        private static int Result(int result) => result < 0 ? Fail(-result) : result;

        private static string Utf8(byte* text) => Encoding.UTF8.GetString(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(text));

        [AbiExport("SystemNative_Open")]
        public static nint Open(byte* path, int flags, int mode)
        {
            try
            {
                string text = Utf8(path);
                int access = flags & AccessModeMask;
                VfsNode node = Files.Resolve(text, out int error);
                if (node != null && (flags & (OpenCreate | OpenExclusive)) == (OpenCreate | OpenExclusive))
                    return Fail(Errno.EEXIST);
                if (node == null)
                {
                    if (error != Errno.ENOENT || (flags & OpenCreate) == 0)
                        return Fail(error);
                    VfsNode parent = Files.ResolveParent(text, out string name, out error);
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
                return Descriptors.Add(new FileDescriptor(node, readable: access != OpenWriteOnly, writable: access != OpenReadOnly));
            }
            catch (Exception)
            {
                return Fail(Errno.EIO);
            }
        }

        /// <summary>Closes any descriptor: a file, a socket, or (a no-op) the console.</summary>
        [AbiExport("SystemNative_Close")]
        public static int Close(nint fd)
        {
            try
            {
                Descriptor descriptor = Descriptors.Remove(fd);
                return descriptor == null ? Fail(Errno.EBADF) : Result(descriptor.Close());
            }
            catch (Exception)
            {
                return Fail(Errno.EIO);
            }
        }

        [AbiExport("SystemNative_Read")]
        public static int Read(nint fd, byte* buffer, int count)
        {
            try
            {
                Descriptor descriptor = Descriptors.Get(fd);
                return descriptor == null ? Fail(Errno.EBADF) : Result(descriptor.Read(new Span<byte>(buffer, count)));
            }
            catch (Exception)
            {
                return Fail(Errno.EIO);
            }
        }

        [AbiExport("SystemNative_PRead")]
        public static int PRead(nint fd, byte* buffer, int count, long offset)
        {
            try
            {
                Descriptor descriptor = Descriptors.Get(fd);
                return descriptor == null ? Fail(Errno.EBADF) : Result(descriptor.ReadAt(offset, new Span<byte>(buffer, count)));
            }
            catch (Exception)
            {
                return Fail(Errno.EIO);
            }
        }

        [AbiExport("SystemNative_Write")]
        public static int Write(nint fd, byte* buffer, int count)
        {
            try
            {
                Descriptor descriptor = Descriptors.Get(fd);
                return descriptor == null ? Fail(Errno.EBADF) : Result(descriptor.Write(new ReadOnlySpan<byte>(buffer, count)));
            }
            catch (Exception)
            {
                return Fail(Errno.EIO);
            }
        }

        [AbiExport("SystemNative_PWrite")]
        public static int PWrite(nint fd, byte* buffer, int count, long offset)
        {
            try
            {
                Descriptor descriptor = Descriptors.Get(fd);
                return descriptor == null ? Fail(Errno.EBADF) : Result(descriptor.WriteAt(offset, new ReadOnlySpan<byte>(buffer, count)));
            }
            catch (Exception)
            {
                return Fail(Errno.EIO);
            }
        }

        [AbiExport("SystemNative_LSeek")]
        public static long LSeek(nint fd, long offset, int whence)
        {
            try
            {
                Descriptor descriptor = Descriptors.Get(fd);
                if (descriptor == null)
                    return Fail(Errno.EBADF);
                long position = descriptor.Seek(offset, whence);
                return position < 0 ? Fail((int)-position) : position;
            }
            catch (Exception)
            {
                return Fail(Errno.EIO);
            }
        }

        [AbiExport("SystemNative_FTruncate")]
        public static int FTruncate(nint fd, long length)
        {
            try
            {
                Descriptor descriptor = Descriptors.Get(fd);
                return descriptor == null ? Fail(Errno.EBADF) : Result(descriptor.SetLength(length));
            }
            catch (Exception)
            {
                return Fail(Errno.EIO);
            }
        }

        /// <summary>Preallocation: the file grows to cover the range (FAT has no sparse or reserved space).</summary>
        [AbiExport("SystemNative_FAllocate")]
        public static int FAllocate(nint fd, long offset, long length)
        {
            try
            {
                if (Descriptors.Get(fd) is not FileDescriptor file)
                    return Fail(Errno.EBADF);
                return offset + length <= file.Node.Length ? 0 : Result(file.SetLength(offset + length));
            }
            catch (Exception)
            {
                return Fail(Errno.EIO);
            }
        }

        /// <summary>Writes are not cached: every change is already on the disk.</summary>
        [AbiExport("SystemNative_FSync")]
        public static int FSync(nint fd) => Descriptors.Get(fd) != null ? 0 : Fail(Errno.EBADF);

        [AbiExport("SystemNative_FStat")]
        public static int FStat(nint fd, FileStatus* status)
        {
            try
            {
                Descriptor descriptor = Descriptors.Get(fd);
                if (descriptor == null)
                    return Fail(Errno.EBADF);
                descriptor.Describe(out int type, out VfsNode node);
                Describe(type, node, status);
                return 0;
            }
            catch (Exception)
            {
                return Fail(Errno.EIO);
            }
        }

        [AbiExport("SystemNative_Stat")]
        public static int Stat(byte* path, FileStatus* status)
        {
            try
            {
                VfsNode node = Files.Resolve(Utf8(path), out int error);
                if (node == null)
                    return Fail(error);
                Describe(node.IsDirectory ? 0x4000 : 0x8000, node, status);
                return 0;
            }
            catch (Exception)
            {
                return Fail(Errno.EIO);
            }
        }

        /// <summary>There are no symbolic links: the same as Stat.</summary>
        [AbiExport("SystemNative_LStat")]
        public static int LStat(byte* path, FileStatus* status) => Stat(path, status);

        private static void Describe(int type, VfsNode node, FileStatus* status)
        {
            *status = default;
            status->Mode = type | (node != null && node.IsDirectory ? ReadOnlyPermissions : FilePermissions);
            status->HardLinkCount = 1;
            if (node == null)
                return;
            status->Size = node.Length;
            status->MTime = status->ATime = status->CTime = node.ModifiedUnixSeconds;
            status->Dev = node.Device;
            status->Ino = node.Inode;
        }

        [AbiExport("SystemNative_Unlink")]
        public static int Unlink(byte* path) => RemoveEntry(path, directory: false);

        [AbiExport("SystemNative_RmDir")]
        public static int RmDir(byte* path) => RemoveEntry(path, directory: true);

        private static int RemoveEntry(byte* path, bool directory)
        {
            try
            {
                string text = Utf8(path);
                VfsNode node = Files.Resolve(text, out int error);
                if (node == null)
                    return Fail(error);
                if (node.IsDirectory != directory)
                    return Fail(directory ? Errno.ENOTDIR : Errno.EISDIR);
                VfsNode parent = Files.ResolveParent(text, out string name, out error);
                if (parent == null)
                    return Fail(error);
                error = parent.Remove(name);
                return error != 0 ? Fail(error) : 0;
            }
            catch (Exception)
            {
                return Fail(Errno.EIO);
            }
        }

        /// <summary>POSIX rename: replaces an existing file (or empty directory) at <paramref name="newPath"/>.</summary>
        [AbiExport("SystemNative_Rename")]
        public static int Rename(byte* oldPath, byte* newPath)
        {
            try
            {
                VfsNode node = Files.Resolve(Utf8(oldPath), out int error);
                if (node == null)
                    return Fail(error);
                VfsNode directory = Files.ResolveParent(Utf8(newPath), out string name, out error);
                if (directory == null)
                    return Fail(error);
                error = node.MoveTo(directory, name);
                return error != 0 ? Fail(error) : 0;
            }
            catch (Exception)
            {
                return Fail(Errno.EIO);
            }
        }

        /// <summary>FAT has no hard links; CoreLib then copies (File.Move without overwrite) or reports the error.</summary>
        [AbiExport("SystemNative_Link")]
        public static int Link(byte* source, byte* linkTarget) => Fail(Errno.ENOTSUP);

        [AbiExport("SystemNative_MkDir")]
        public static int MkDir(byte* path, int mode)
        {
            try
            {
                string text = Utf8(path);
                if (Files.Resolve(text, out _) != null)
                    return Fail(Errno.EEXIST);
                VfsNode parent = Files.ResolveParent(text, out string name, out int error);
                if (parent == null)
                    return Fail(error);
                error = parent.Create(name, directory: true, out _);
                return error != 0 ? Fail(error) : 0;
            }
            catch (Exception)
            {
                return Fail(Errno.EIO);
            }
        }

        /// <summary>Advisory locks are granted and not tracked: there is one app domain, and its FileShare checks are its own.</summary>
        [AbiExport("SystemNative_FLock")]
        public static int FLock(nint fd, int operation) => Descriptors.Get(fd) != null ? 0 : Fail(Errno.EBADF);

        /// <remarks>Locks are accepted (see FLock); 4-byte BOOL result.</remarks>
        [AbiExport("SystemNative_FileSystemSupportsLocking")]
        public static int FileSystemSupportsLocking(nint fd, int operation, int accessWrite) => 1;

        [AbiExport("SystemNative_PosixFAdvise")]
        public static int PosixFAdvise(nint fd, long offset, long length, int advice) => 0;

        [AbiExport("SystemNative_FcntlSetFD")]
        public static int FcntlSetFD(nint fd, int flags) => 0;

        [AbiExport("SystemNative_FcntlGetFD")]
        public static int FcntlGetFD(nint fd) => 0;

        [AbiExport("SystemNative_Access")]
        public static int Access(byte* path, int mode)
        {
            try
            {
                VfsNode node = Files.Resolve(Utf8(path), out int error);
                if (node == null)
                    return Fail(error);
                const int WriteAccess = 2;          // W_OK
                return (mode & WriteAccess) != 0 && !node.IsWritable ? Fail(Errno.EROFS) : 0;
            }
            catch (Exception)
            {
                return Fail(Errno.EIO);
            }
        }

        /// <summary>The working directory is always the root.</summary>
        [AbiExport("SystemNative_GetCwd")]
        public static byte* GetCwd(byte* buffer, int size)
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

        [AbiExport("SystemNative_OpenDir")]
        public static nint OpenDir(byte* path)
        {
            try
            {
                VfsNode node = Files.Resolve(Utf8(path), out int error);
                if (node == null)
                    return Fail(error);
                if (!node.IsDirectory)
                    return Fail(Errno.ENOTDIR);
                lock (s_directoriesLock)
                {
                    nint handle = s_nextDirectory++;
                    s_directories.Add(handle, new OpenDirectory { Entries = node.Children() });
                    return handle;
                }
            }
            catch (Exception)
            {
                return Fail(Errno.EIO);
            }
        }

        /// <returns>0 with an entry, -1 at the end (System.Native's contract), an errno for a bad handle.</returns>
        [AbiExport("SystemNative_ReadDir")]
        public static int ReadDir(nint handle, DirectoryEntry* entry)
        {
            OpenDirectory directory;
            lock (s_directoriesLock)
                s_directories.TryGetValue(handle, out directory);
            if (directory == null)
                return Errno.EBADF;
            if (directory.Next == directory.Entries.Count)
                return -1;
            VfsNode node = directory.Entries[directory.Next++];
            byte[] name = Encoding.UTF8.GetBytes(node.Name);
            NativeMemory.Free(directory.NameBuffer);
            directory.NameBuffer = (byte*)NativeMemory.Alloc((nuint)name.Length + 1);
            name.CopyTo(new Span<byte>(directory.NameBuffer, name.Length));
            directory.NameBuffer[name.Length] = 0;
            entry->Name = directory.NameBuffer;
            entry->NameLength = name.Length;
            entry->InodeType = node.IsDirectory ? NodeDirectory : NodeRegular;
            return 0;
        }

        [AbiExport("SystemNative_CloseDir")]
        public static int CloseDir(nint handle)
        {
            OpenDirectory directory;
            lock (s_directoriesLock)
            {
                if (!s_directories.Remove(handle, out directory))
                    return Fail(Errno.EBADF);
            }
            NativeMemory.Free(directory.NameBuffer);
            return 0;
        }

        // ---- sockets: opened here, so they take their numbers from the one descriptor table ----

        [AbiExport("SystemNative_Socket")]
        public static int Socket(int addressFamily, int socketType, int protocolType, nint* fd)
        {
            nint number = Descriptors.Reserve();
            int error = Nucleus.SocketOpen(number, addressFamily, socketType, protocolType);
            if (error == 0)
            {
                Descriptors.Install(number, new SocketDescriptor(number));
                *fd = number;
            }
            return error;
        }

        [AbiExport("SystemNative_Accept")]
        public static int Accept(nint fd, byte* address, int* addressLength, nint* acceptedFd)
        {
            if (Descriptors.Get(fd) is not SocketDescriptor)
                return Errno.EBADF;
            nint number = Descriptors.Reserve();
            int error = Nucleus.SocketAccept(fd, address, addressLength, number);
            if (error == 0)
            {
                Descriptors.Install(number, new SocketDescriptor(number));
                *acceptedFd = number;
            }
            return error;
        }

        // ---- the terminal side of System.Console's Unix layer ----
        // The console reports itself as no terminal (IsATty is false), so System.Console reads and writes it as plain
        // streams: input arrives a line at a time from the terminal's line editor, which already echoes.

        [AbiExport("SystemNative_IsATty")]
        public static int IsATty(nint fd) => 0;

        [AbiExport("SystemNative_InitializeTerminalAndSignalHandling")]
        public static int InitializeTerminalAndSignalHandling() => 1;

        [AbiExport("SystemNative_UninitializeTerminal")]
        public static void UninitializeTerminal() { }

        [AbiExport("SystemNative_SetKeypadXmit")]
        public static void SetKeypadXmit(nint fd, byte* terminfoString) { }

        [AbiExport("SystemNative_SetTerminalInvalidationHandler")]
        public static void SetTerminalInvalidationHandler(void* handler) { }

        /// <summary>Ctrl+C is input, not a signal: there are no signals.</summary>
        [AbiExport("SystemNative_GetSignalForBreak")]
        public static int GetSignalForBreak() => 0;

        [AbiExport("SystemNative_SetSignalForBreak")]
        public static int SetSignalForBreak(int signalForBreak) => 1;

        /// <summary>The terminal's screen in characters (80x25 without one).</summary>
        [AbiExport("SystemNative_GetWindowSize")]
        public static int GetWindowSize(nint fd, WindowSize* size)
        {
            (int columns, int rows) = SystemAbi.Terminal.Size;
            *size = new WindowSize { Columns = (ushort)columns, Rows = (ushort)rows };
            return 0;
        }
    }
}
