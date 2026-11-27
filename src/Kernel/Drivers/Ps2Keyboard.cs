using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Console;
using OsNet.Kernel.Runtime;

namespace OsNet.Kernel.Drivers
{
    /// <summary>
    /// PS/2 keyboard on the i8042 controller (port 1, IRQ 1), scancode set 1 as produced by the controller's
    /// translation, US layout. Feeds <see cref="ConsoleInput"/>.
    /// </summary>
    internal static unsafe class Ps2Keyboard
    {
        public const byte Vector = 0x21;
        private const int IsaIrq = 1;

        private const ushort DataPort = 0x60;
        private const ushort StatusCommandPort = 0x64;
        private const byte StatusOutputFull = 0x01;
        private const byte StatusInputFull = 0x02;
        private const byte CommandReadConfig = 0x20;
        private const byte CommandWriteConfig = 0x60;
        private const byte CommandDisablePort2 = 0xA7;
        private const byte CommandEnablePort1 = 0xAE;
        private const byte ConfigPort1Interrupt = 0x01;
        private const byte ConfigPort1ClockDisabled = 0x10;
        private const byte ConfigTranslation = 0x40;

        private const byte ReleasedBit = 0x80;
        private const byte ExtendedPrefix = 0xE0;
        private const byte LeftShift = 0x2A, RightShift = 0x36, Control = 0x1D, CapsLock = 0x3A;

        // Set 1 make codes 0x00-0x39 to characters; '\0' = no character.
        private const string Plain = "\0\x1b" + "1234567890-=\b\tqwertyuiop[]\n\0asdfghjkl;'`\0\\zxcvbnm,./\0*\0 ";
        private const string Shifted = "\0\x1b" + "!@#$%^&*()_+\b\tQWERTYUIOP{}\n\0ASDFGHJKL:\"~\0|ZXCVBNM<>?\0*\0 ";

        private static bool s_shift;
        private static bool s_control;
        private static bool s_capsLock;
        private static bool s_extended;

        public static void Initialize()
        {
            WriteCommand(CommandDisablePort2);
            while ((Cpu.In8(StatusCommandPort) & StatusOutputFull) != 0)
                Cpu.In8(DataPort);                                  // flush stale bytes

            WriteCommand(CommandReadConfig);
            byte config = ReadData();
            config |= ConfigPort1Interrupt | ConfigTranslation;
            config &= unchecked((byte)~ConfigPort1ClockDisabled);
            WriteCommand(CommandWriteConfig);
            WriteData(config);
            WriteCommand(CommandEnablePort1);

            Interrupts.SetHandler(Vector, &OnInterrupt);
            IoApic.RouteIsaIrq(IsaIrq, Vector);
        }

        private static void OnInterrupt(InterruptFrame* frame)
        {
            while ((Cpu.In8(StatusCommandPort) & StatusOutputFull) != 0)
                Decode(Cpu.In8(DataPort));
            LocalApic.EndOfInterrupt();
        }

        private static void Decode(byte scancode)
        {
            if (scancode == ExtendedPrefix)
            {
                s_extended = true;
                return;
            }
            bool released = (scancode & ReleasedBit) != 0;
            byte code = (byte)(scancode & ~ReleasedBit);
            bool extended = s_extended;
            s_extended = false;

            if (code == LeftShift || code == RightShift)
            {
                s_shift = !released;
                return;
            }
            if (code == Control)
            {
                s_control = !released;
                return;
            }
            if (released || extended)
                return;                                             // arrows and other extended keys: later
            if (code == CapsLock)
            {
                s_capsLock = !s_capsLock;
                return;
            }
            if (code >= Plain.Length)
                return;

            char c = StringData.At(s_shift ? Shifted : Plain, code);
            if (c == '\0')
                return;
            if (s_capsLock && c >= 'a' && c <= 'z' && !s_shift)
                c = (char)(c - 'a' + 'A');
            else if (s_capsLock && c >= 'A' && c <= 'Z' && s_shift)
                c = (char)(c - 'A' + 'a');
            if (s_control && char.IsAsciiLetter(c))
                c = (char)((c | 0x20) - 'a' + 1);                    // Ctrl+C = 0x03, whatever Caps Lock and Shift did
            else if (s_control && c == '\\')
                c = '\x1C';
            ConsoleInput.Push(c);
        }

        private static void WriteCommand(byte command)
        {
            WaitInputEmpty();
            Cpu.Out8(StatusCommandPort, command);
        }

        private static void WriteData(byte value)
        {
            WaitInputEmpty();
            Cpu.Out8(DataPort, value);
        }

        private static byte ReadData()
        {
            for (int i = 0; i < 100_000 && (Cpu.In8(StatusCommandPort) & StatusOutputFull) == 0; i++)
                Cpu.Pause();
            return Cpu.In8(DataPort);
        }

        private static void WaitInputEmpty()
        {
            for (int i = 0; i < 100_000 && (Cpu.In8(StatusCommandPort) & StatusInputFull) != 0; i++)
                Cpu.Pause();
        }
    }
}
