namespace OsNet.Kernel.Platform
{
    /// <summary>os.net's errno values are System.Native's PAL error codes (Interop.Error), so no translation is needed.</summary>
    internal static class Errno
    {
        public const int EADDRINUSE = 0x10003;
        public const int EAFNOSUPPORT = 0x10005;
        public const int EAGAIN = 0x10006;
        public const int EALREADY = 0x10007;
        public const int EBADF = 0x10008;
        public const int EHOSTUNREACH = 0x10017;
        public const int EINPROGRESS = 0x1001A;
        public const int EINVAL = 0x1001C;
        public const int EISCONN = 0x1001E;
        public const int ENOSPC = 0x10034;
        public const int ENOTCONN = 0x10038;
        public const int ENOTSUP = 0x1003D;
        public const int EPIPE = 0x10043;
        public const int EPROTONOSUPPORT = 0x10045;

        /// <summary>The message for an errno value (strerror); null for one os.net does not name.</summary>
        public static string Describe(int error) => error switch
        {
            0x10002 => "Permission denied",
            EADDRINUSE => "Address already in use",
            EAFNOSUPPORT => "Address family not supported by protocol",
            EAGAIN => "Resource temporarily unavailable",
            EALREADY => "Operation already in progress",
            EBADF => "Bad file descriptor",
            0x1000A => "Device or resource busy",
            0x1000E => "Connection refused",
            0x1000F => "Connection reset by peer",
            0x10014 => "File exists",
            0x10016 => "File too large",
            EHOSTUNREACH => "No route to host",
            EINPROGRESS => "Operation now in progress",
            EINVAL => "Invalid argument",
            0x1001D => "Input/output error",
            EISCONN => "Transport endpoint is already connected",
            0x1001F => "Is a directory",
            0x10025 => "File name too long",
            0x1002D => "No such file or directory",
            ENOSPC => "No space left on device",
            ENOTCONN => "Transport endpoint is not connected",
            0x10039 => "Not a directory",
            0x1003A => "Directory not empty",
            ENOTSUP => "Operation not supported",
            EPIPE => "Broken pipe",
            EPROTONOSUPPORT => "Protocol not supported",
            0x10048 => "Read-only file system",
            0x10049 => "Illegal seek",
            0x1004D => "Connection timed out",
            0x1004F => "Invalid cross-device link",
            _ => null,
        };
    }
}
