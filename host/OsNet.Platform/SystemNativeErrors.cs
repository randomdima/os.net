using System;

namespace OsNet.Platform
{
    /// <summary>Errno reporting: os.net's errno values are already PAL codes (<see cref="Errno"/>), so conversion is the identity.</summary>
    public static unsafe class SystemNativeErrors
    {
        [AbiExport("SystemNative_ConvertErrorPlatformToPal")]
        public static int ConvertErrorPlatformToPal(int platformError) => platformError;

        [AbiExport("SystemNative_ConvertErrorPalToPlatform")]
        public static int ConvertErrorPalToPlatform(int error) => error;

        /// <summary>The message for an errno value, into <paramref name="buffer"/> (NUL-terminated, truncated to fit).</summary>
        [AbiExport("SystemNative_StrErrorR")]
        public static byte* StrErrorR(int error, byte* buffer, int size)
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
        [AbiExport("SystemNative_GetEUid")]
        public static uint GetEUid() => 0;
    }
}
