using System;
using System.Runtime;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Platform
{
    /// <summary>
    /// The socket part of the BCL's OS ABI, which stays in the nucleus with the network stack until P5, and errno
    /// reporting. Descriptor numbers are the host's (OS-Plan.md §3.6): its descriptor table opens a socket here under the
    /// number it chose (the privileged <c>OsNetNet_*</c> entry points), and every other socket call takes that number.
    /// </summary>
    internal static unsafe partial class SystemNativeSockets
    {
        private static readonly System.Threading.Lock s_lock = new System.Threading.Lock();

        private static int Fail(int error)
        {
            Scheduler.Current->Errno = error;
            return -1;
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
