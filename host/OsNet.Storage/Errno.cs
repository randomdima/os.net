namespace OsNet.Storage
{
    /// <summary>os.net's errno values are System.Native's PAL error codes (Interop.Error), so no translation is needed.</summary>
    public static class Errno
    {
        public const int EACCES = 0x10002;
        public const int EBADF = 0x10008;
        public const int EEXIST = 0x10014;
        public const int EFBIG = 0x10016;
        public const int EINVAL = 0x1001C;
        public const int EIO = 0x1001D;
        public const int EISDIR = 0x1001F;
        public const int ENAMETOOLONG = 0x10025;
        public const int ENOENT = 0x1002D;
        public const int ENOSPC = 0x10034;
        public const int ENOTDIR = 0x10039;
        public const int ENOTEMPTY = 0x1003A;
        public const int ENOTSUP = 0x1003D;
        public const int EROFS = 0x10048;
        public const int ESPIPE = 0x10049;
        public const int EXDEV = 0x1004F;
        public const int EBUSY = 0x1000A;

        /// <summary>The message for an errno value (strerror).</summary>
        public static string Describe(int error) => error switch
        {
            EACCES => "Permission denied",
            EBADF => "Bad file descriptor",
            EBUSY => "Device or resource busy",
            EINVAL => "Invalid argument",
            EIO => "Input/output error",
            EISDIR => "Is a directory",
            ENOENT => "No such file or directory",
            ENOTDIR => "Not a directory",
            ENOTSUP => "Operation not supported",
            EROFS => "Read-only file system",
            EEXIST => "File exists",
            EFBIG => "File too large",
            ENAMETOOLONG => "File name too long",
            ENOSPC => "No space left on device",
            ENOTEMPTY => "Directory not empty",
            ESPIPE => "Illegal seek",
            EXDEV => "Invalid cross-device link",
            _ => null,
        };
    }
}
