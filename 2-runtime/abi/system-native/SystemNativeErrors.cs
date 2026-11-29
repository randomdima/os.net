using System;
using System.Runtime;

namespace OsNet.Kernel.Platform
{
    /// <summary>
    /// Errno reporting for the nucleus's own CoreLib: os.net's errno values are PAL codes, so conversion is the identity.
    /// Apps bind the host's (<c>OsNet.Platform.SystemNativeErrors</c>), which names every code the host returns.
    /// </summary>
    internal static unsafe class SystemNativeErrors
    {
        [RuntimeExport("SystemNative_ConvertErrorPlatformToPal")]
        private static int ConvertErrorPlatformToPal(int platformError) => platformError;

        [RuntimeExport("SystemNative_ConvertErrorPalToPlatform")]
        private static int ConvertErrorPalToPlatform(int error) => error;

        /// <summary>The message for an errno value, into <paramref name="buffer"/> (NUL-terminated, truncated to fit).</summary>
        [RuntimeExport("SystemNative_StrErrorR")]
        private static byte* StrErrorR(int error, byte* buffer, int size)
        {
            string message = Errno.Describe(error) ?? "Unknown error";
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
