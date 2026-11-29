using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Console;
using OsNet.Kernel.Runtime;

namespace OsNet.Kernel.Drivers
{
    /// <summary>
    /// PS/2 keyboard on the i8042 controller (port 1, IRQ 1), scancode set 1 as produced by the controller's
    /// translation. While the host has claimed key events (Input-Plan.md I3) every key goes to <see cref="KeyEvents"/>
    /// as a USB HID usage, press and release, E0-extended keys and Pause included, fake shifts and the keyboard's own
    /// repeat left out. Otherwise (boot, the recovery shell) it types into <see cref="ConsoleInput"/>, US layout.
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

        private const byte PausePrefix = 0xE1;

        // Set 1 make codes 0x00-0x58 to HID usages (as Linux's key codes, which equal them); '\0' = none.
        private const string Usages =
            "\0\x29\x1E\x1F\x20\x21\x22\x23\x24\x25\x26\x27\x2D\x2E\x2A\x2B" +
            "\x14\x1A\x08\x15\x17\x1C\x18\x0C\x12\x13\x2F\x30\x28\xE0\x04\x16" +
            "\x07\x09\x0A\x0B\x0D\x0E\x0F\x33\x34\x35\xE1\x31\x1D\x1B\x06\x19" +
            "\x05\x11\x10\x36\x37\x38\xE5\x55\xE2\x2C\x39\x3A\x3B\x3C\x3D\x3E" +
            "\x3F\x40\x41\x42\x43\x53\x47\x5F\x60\x61\x56\x5C\x5D\x5E\x57\x59" +
            "\x5A\x5B\x62\x63\0\0\x64\x44\x45";

        private static bool s_shift;
        private static bool s_control;
        private static bool s_capsLock;
        private static bool s_extended;
        private static int s_pauseBytes;
        private static ulong* s_down;                               // a bit per HID usage: down now (repeats are dropped)

        /// <summary>The HID usage of a set 1 make code, E0-extended or not; 0 for none (fake shifts, unknown codes).</summary>
        private static ushort Usage(byte code, bool extended)
        {
            if (!extended)
                return code < Usages.Length ? StringData.At(Usages, code) : (ushort)0;
            return code switch
            {
                0x1C => 0x58, 0x1D => 0xE4, 0x35 => 0x54, 0x37 => 0x46, 0x38 => 0xE6,
                0x47 => 0x4A, 0x48 => 0x52, 0x49 => 0x4B, 0x4B => 0x50, 0x4D => 0x4F, 0x4F => 0x4D,
                0x50 => 0x51, 0x51 => 0x4E, 0x52 => 0x49, 0x53 => 0x4C, 0x5B => 0xE3, 0x5C => 0xE7, 0x5D => 0x65,
                _ => 0,                                             // E0 2A and E0 36: the fake shifts around extended keys
            };
        }

        public static void Initialize()
        {
            s_down = (ulong*)Memory.KernelAddressSpace.AllocateZeroed(4 * sizeof(ulong));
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
            if (s_pauseBytes > 0)
            {
                s_pauseBytes--;                                     // E1 1D 45 E1 9D C5: Pause, which has no release
                return;
            }
            if (scancode == PausePrefix)
            {
                s_pauseBytes = 5;
                if (KeyEvents.Claimed)
                {
                    KeyEvents.Push(0x48, released: false);
                    KeyEvents.Push(0x48, released: true);
                }
                return;
            }
            if (scancode == ExtendedPrefix)
            {
                s_extended = true;
                return;
            }
            bool released = (scancode & ReleasedBit) != 0;
            byte code = (byte)(scancode & ~ReleasedBit);
            bool extended = s_extended;
            s_extended = false;

            ushort usage = Usage(code, extended);
            bool repeat = false;
            if (usage != 0)
            {
                ulong bit = 1UL << (usage & 63);
                repeat = !released && (s_down[usage >> 6] & bit) != 0;
                s_down[usage >> 6] = released ? s_down[usage >> 6] & ~bit : s_down[usage >> 6] | bit;
            }
            if (KeyEvents.Claimed)
            {
                if (usage != 0 && !repeat)
                    KeyEvents.Push(usage, released);
                return;
            }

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
                if (!repeat)
                    s_capsLock = !s_capsLock;                       // not on the keyboard's own repeat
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
