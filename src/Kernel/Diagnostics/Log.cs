using OsNet.Kernel.Drivers;

namespace OsNet.Kernel.Diagnostics
{
    /// <summary>Allocation-free kernel log over serial; safe in any context, including panic.</summary>
    internal static unsafe class Log
    {
        public static void Write(string text)
        {
            char* chars = Runtime.StringData.Chars(text);
            for (int i = 0; i < text.Length; i++)
                WriteChar(chars[i]);
        }

        public static void WriteLine(string text)
        {
            Write(text);
            WriteChar('\n');
        }

        /// <summary>Writes a NUL-terminated byte string (as handed over by the bootloader).</summary>
        public static void WriteAscii(byte* text)
        {
            if (text == null)
            {
                Write("(null)");
                return;
            }
            for (; *text != 0; text++)
                WriteChar((char)*text);
        }

        public static void WriteHex(ulong value)
        {
            Write("0x");
            for (int shift = 60; shift >= 0; shift -= 4)
            {
                int nibble = (int)(value >> shift) & 0xF;
                WriteChar((char)(nibble < 10 ? '0' + nibble : 'a' + nibble - 10));
            }
        }

        public static void WriteDecimal(ulong value)
        {
            char* digits = stackalloc char[20];
            int count = 0;
            do
            {
                digits[count++] = (char)('0' + (int)(value % 10));
                value /= 10;
            } while (value != 0);
            while (count > 0)
                WriteChar(digits[--count]);
        }

        /// <remarks>Non-ASCII is replaced by '?': the serial console is ASCII until M3 adds a text encoder.</remarks>
        public static void WriteChar(char c)
        {
            if (c == '\n')
                Serial16550.Write((byte)'\r');
            Serial16550.Write(c < 0x80 ? (byte)c : (byte)'?');
            Console.FramebufferConsole.Write(c);
        }
    }
}
