using System.Runtime;
using System.Runtime.CompilerServices;
using System.Threading;
using OsNet.Kernel.Drivers;

namespace OsNet.Kernel.Diagnostics
{
    /// <summary>
    /// Allocation-free kernel log over serial, and on the framebuffer while the host's terminal does not hold it; safe in
    /// any context, including panic.
    /// </summary>
    /// <remarks>
    /// Each call's output stays together across CPUs: a recursive spinlock owned by a CPU, held with interrupts off
    /// for the call. The spin is bounded, so a panic still prints when the holder is wedged.
    /// </remarks>
    internal static unsafe class Log
    {
        private const int MaxSpins = 50_000_000;

        [RuntimeImport("osnet_save_flags_and_disable_interrupts"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern ulong SaveFlagsAndDisable();

        [RuntimeImport("osnet_restore_flags"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void RestoreFlags(ulong flags);

        private static int s_owner;         // owning CPU's index + 1
        private static int s_depth;

        private readonly struct Section
        {
            private readonly ulong _flags;

            private Section(ulong flags) => _flags = flags;

            public static Section Enter()
            {
                var section = new Section(SaveFlagsAndDisable());
                int me = Arch.X64.PerCpu.This->Index + 1;
                if (Volatile.Read(ref s_owner) == me)
                {
                    s_depth++;
                    return section;
                }
                for (int spins = 0; Interlocked.CompareExchange(ref s_owner, me, 0) != 0; spins++)
                {
                    if (spins == MaxSpins)
                    {
                        Volatile.Write(ref s_owner, me);        // the holder is not coming back
                        break;
                    }
                    Arch.X64.Cpu.Pause();
                }
                s_depth = 1;
                return section;
            }

            public void Exit()
            {
                if (--s_depth == 0)
                    Volatile.Write(ref s_owner, 0);
                RestoreFlags(_flags);
            }
        }

        public static void Write(string text)
        {
            Section section = Section.Enter();
            char* chars = Runtime.StringData.Chars(text);
            for (int i = 0; i < text.Length; i++)
                Put(chars[i]);
            section.Exit();
        }

        /// <summary>Writes <paramref name="length"/> characters as one block: no other CPU's output lands inside it.</summary>
        public static void Write(char* text, int length)
        {
            Section section = Section.Enter();
            for (int i = 0; i < length; i++)
                Put(text[i]);
            section.Exit();
        }

        public static void WriteLine(string text)
        {
            Section section = Section.Enter();
            Write(text);
            Put('\n');
            section.Exit();
        }

        /// <summary>Writes a NUL-terminated byte string (as handed over by the bootloader).</summary>
        public static void WriteAscii(byte* text)
        {
            if (text == null)
            {
                Write("(null)");
                return;
            }
            Section section = Section.Enter();
            for (; *text != 0; text++)
                Put((char)*text);
            section.Exit();
        }

        public static void WriteHex(ulong value)
        {
            Section section = Section.Enter();
            Write("0x");
            for (int shift = 60; shift >= 0; shift -= 4)
            {
                int nibble = (int)(value >> shift) & 0xF;
                Put((char)(nibble < 10 ? '0' + nibble : 'a' + nibble - 10));
            }
            section.Exit();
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
            Section section = Section.Enter();
            while (count > 0)
                Put(digits[--count]);
            section.Exit();
        }

        /// <summary>Hands the framebuffer to the host's terminal; the log stays on serial until <see cref="ReleaseScreen"/>.</summary>
        public static bool ClaimScreen(Console.FramebufferInfo* info)
        {
            Section section = Section.Enter();
            bool claimed = Console.FramebufferConsole.Claim(info);
            section.Exit();
            return claimed;
        }

        public static void ReleaseScreen()
        {
            Section section = Section.Enter();
            Console.FramebufferConsole.Release();
            section.Exit();
        }

        public static void ClearScreen()
        {
            Section section = Section.Enter();
            Console.FramebufferConsole.Clear();
            section.Exit();
        }

        public static void WriteChar(char c)
        {
            Section section = Section.Enter();
            Put(c);
            section.Exit();
        }

        /// <remarks>Non-ASCII is replaced by '?': the serial console is ASCII until M3 adds a text encoder.</remarks>
        private static void Put(char c)
        {
            if (c == '\n')
                Serial16550.Write((byte)'\r');
            Serial16550.Write(c < 0x80 ? (byte)c : (byte)'?');
            Console.FramebufferConsole.Write(c);
        }
    }
}
