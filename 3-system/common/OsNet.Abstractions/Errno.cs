namespace OsNet
{
    /// <summary>
    /// os.net's errno values: System.Native's PAL error codes (Interop.Error), so the BCL needs no translation. One set
    /// for every host service: files, sockets and the network stack.
    /// </summary>
    public static class Errno
    {
        public const int EACCES = 0x10002;
        public const int EADDRINUSE = 0x10003;
        public const int EADDRNOTAVAIL = 0x10004;
        public const int EAFNOSUPPORT = 0x10005;
        public const int EAGAIN = 0x10006;
        public const int EALREADY = 0x10007;
        public const int EBADF = 0x10008;
        public const int EBUSY = 0x1000A;
        public const int ECONNREFUSED = 0x1000E;
        public const int ECONNRESET = 0x1000F;
        public const int EEXIST = 0x10014;
        public const int EFBIG = 0x10016;
        public const int EHOSTUNREACH = 0x10017;
        public const int EINPROGRESS = 0x1001A;
        public const int EINVAL = 0x1001C;
        public const int EIO = 0x1001D;
        public const int EISCONN = 0x1001E;
        public const int EISDIR = 0x1001F;
        public const int EMSGSIZE = 0x10023;
        public const int ENAMETOOLONG = 0x10025;
        public const int ENETUNREACH = 0x10028;
        public const int ENOENT = 0x1002D;
        public const int ENOSPC = 0x10034;
        public const int ENOTCONN = 0x10038;
        public const int ENOTDIR = 0x10039;
        public const int ENOTEMPTY = 0x1003A;
        public const int ENOTSOCK = 0x1003C;
        public const int ENOTSUP = 0x1003D;
        public const int EPERM = 0x10042;
        public const int EPIPE = 0x10043;
        public const int EPROTONOSUPPORT = 0x10045;
        public const int EROFS = 0x10048;
        public const int ESPIPE = 0x10049;
        public const int ETIMEDOUT = 0x1004D;
        public const int EXDEV = 0x1004F;

        /// <summary>The message for an errno value (strerror); null for one os.net does not name.</summary>
        public static string Describe(int error) => error switch
        {
            EACCES => "Permission denied",
            EADDRINUSE => "Address already in use",
            EADDRNOTAVAIL => "Cannot assign requested address",
            EAFNOSUPPORT => "Address family not supported by protocol",
            EAGAIN => "Resource temporarily unavailable",
            EALREADY => "Operation already in progress",
            EBADF => "Bad file descriptor",
            EBUSY => "Device or resource busy",
            ECONNREFUSED => "Connection refused",
            ECONNRESET => "Connection reset by peer",
            EEXIST => "File exists",
            EFBIG => "File too large",
            EHOSTUNREACH => "No route to host",
            EINPROGRESS => "Operation now in progress",
            EINVAL => "Invalid argument",
            EIO => "Input/output error",
            EISCONN => "Transport endpoint is already connected",
            EISDIR => "Is a directory",
            EMSGSIZE => "Message too long",
            ENAMETOOLONG => "File name too long",
            ENETUNREACH => "Network is unreachable",
            ENOENT => "No such file or directory",
            ENOSPC => "No space left on device",
            ENOTCONN => "Transport endpoint is not connected",
            ENOTDIR => "Not a directory",
            ENOTEMPTY => "Directory not empty",
            ENOTSOCK => "Socket operation on non-socket",
            ENOTSUP => "Operation not supported",
            EPERM => "Operation not permitted",
            EPIPE => "Broken pipe",
            EPROTONOSUPPORT => "Protocol not supported",
            EROFS => "Read-only file system",
            ESPIPE => "Illegal seek",
            ETIMEDOUT => "Connection timed out",
            EXDEV => "Invalid cross-device link",
            _ => null,
        };
    }
}
