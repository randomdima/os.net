namespace OsNet.Kernel.Platform
{
    /// <summary>
    /// The errno values the nucleus itself reports: PAL error codes (Interop.Error), as the host's <c>OsNet.Errno</c>,
    /// which apps see. The nucleus serves no files or sockets, so it needs few.
    /// </summary>
    internal static class Errno
    {
        public const int ENOTSUP = 0x1003D;

        /// <summary>The message for an errno value (strerror); null for one the nucleus does not name.</summary>
        public static string Describe(int error) => error switch
        {
            ENOTSUP => "Operation not supported",
            _ => null,
        };
    }
}
