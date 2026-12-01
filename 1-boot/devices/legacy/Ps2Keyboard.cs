using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Console;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Runtime;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Drivers
{
    /// <summary>
    /// PS/2 keyboard on the i8042 controller (port 1, IRQ 1), scancode set 1 as produced by the controller's
    /// translation. While the host has claimed key events (Input-Plan.md I3) every key goes to <see cref="KeyEvents"/>
    /// as a USB HID usage, press and release, E0-extended keys and Pause included, fake shifts and the keyboard's own
    /// repeat left out. Otherwise (boot, the recovery shell) it types into <see cref="ConsoleInput"/>, US layout.
    /// </summary>
    /// <remarks>
    /// Bytes are taken on IRQ 1 and also by a thread that polls the controller every <see cref="PollMilliseconds"/>: on
    /// the Ryzen 7 255 mini PC the 8042 that answers is USB legacy support's emulation in SMM, which answered the probe
    /// but delivered no keys (Hardware-Plan.md §9, H1). Both take bytes under one lock, so they stay in order. The poller
    /// reports what arrives which way (<see cref="Report"/>), and stops if the controller goes away, as an emulated one
    /// does once a USB driver takes the controllers from firmware.
    /// </remarks>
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
        /// <summary>Bytes a keyboard may have queued before boot; a controller still full after them is not one.</summary>
        private const int MaxStaleBytes = 64;
        /// <summary>For an 8042 that USB legacy support emulates in SMM, each port access is a trap into firmware.</summary>
        private const ulong ProbeTimeoutMicroseconds = 50_000;
        private const ulong PollMilliseconds = 10;
        /// <summary>The poller logs the counts this often while they change, and once at the first report regardless.</summary>
        private const ulong ReportMilliseconds = 5000;
        private const byte KeyboardEnableScanning = 0xF4;

        private const byte ReleasedBit = 0x80;
        private const byte ExtendedPrefix = 0xE0;
        private const byte LeftShift = 0x2A, RightShift = 0x36, Control = 0x1D, CapsLock = 0x3A;

        // Set 1 make codes 0x00-0x39 to characters; '\0' = no character.
        private const string Plain = "\0\x1b" + "1234567890-=\b\tqwertyuiop[]\n\0asdfghjkl;'`\0\\zxcvbnm,./\0*\0 ";
        private const string Shifted = "\0\x1b" + "!@#$%^&*()_+\b\tQWERTYUIOP{}\n\0ASDFGHJKL:\"~\0|ZXCVBNM<>?\0*\0 ";

        private const byte PausePrefix = 0xE1;

        // Keyboard commands and their answers (on the data port, interleaved with scancodes).
        private const byte CommandSetLeds = 0xED;
        private const byte Acknowledge = 0xFA, Resend = 0xFE;

        /// <summary>
        /// The Set LEDs exchange, driven by the keyboard's answers in the interrupt handler: 0xED, its acknowledgement, the
        /// mask, its acknowledgement. A request made meanwhile is sent once the exchange ends.
        /// </summary>
        private enum LedStep : byte { Idle, CommandSent, MaskSent }
        private static LedStep s_ledStep;
        private static byte s_ledMask;
        private static int s_ledRequested = -1;
        private static int s_ledReports;

        /// <summary>LED masks the keyboard acknowledged.</summary>
        public static int LedReports => System.Threading.Volatile.Read(ref s_ledReports);
#pragma warning disable CS0649 // accessed through `fixed`
        private static SpinLock s_ledLock;
#pragma warning restore CS0649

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

#pragma warning disable CS0649 // accessed through `fixed`
        private static SpinLock s_dataLock;
#pragma warning restore CS0649
        private static ulong s_interrupts, s_bytesByInterrupt, s_bytesByPolling;
        private static byte s_lastByte;
        private static bool s_gone;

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

        /// <summary>Whether an 8042 answered at boot; without one nothing touches its ports again.</summary>
        public static bool IsPresent { get; private set; }

        /// <summary>
        /// Probes the controller and, if it answers, enables port 1 and its interrupt. Firmware may declare an 8042 that
        /// is not there (the Ryzen 7 255 mini PC's FADT does, Hardware-Plan.md §1.1), so only an answer counts: a status
        /// port that reads all ones (nothing decodes it), output that never drains, or no reply to Read Configuration
        /// means none.
        /// </summary>
        public static void Initialize()
        {
            if (Cpu.In8(StatusCommandPort) == 0xFF)
                return;
            WriteCommand(CommandDisablePort2);
            for (int i = 0; i < MaxStaleBytes && (Cpu.In8(StatusCommandPort) & StatusOutputFull) != 0; i++)
                Cpu.In8(DataPort);
            if ((Cpu.In8(StatusCommandPort) & StatusOutputFull) != 0)
                return;
            WriteCommand(CommandReadConfig);
            if (!WaitOutputFull(ProbeTimeoutMicroseconds))
                return;
            byte found = Cpu.In8(DataPort);

            IsPresent = true;
            s_down = (ulong*)Memory.KernelAddressSpace.AllocateZeroed(4 * sizeof(ulong));
            byte config = (byte)((found | ConfigPort1Interrupt | ConfigTranslation) & ~ConfigPort1ClockDisabled);
            WriteCommand(CommandWriteConfig);
            WriteData(config);
            WriteCommand(CommandEnablePort1);
            WriteCommand(CommandReadConfig);
            byte readBack = WaitOutputFull(ProbeTimeoutMicroseconds) ? Cpu.In8(DataPort) : (byte)0;
            WriteData(KeyboardEnableScanning);                      // its acknowledgement is decoded as an answer no LED exchange waits for

            Interrupts.SetHandler(Vector, &OnInterrupt);
            bool routed = IoApic.RouteIsaIrq(IsaIrq, Vector);
            Log.Write("ps2: configuration ");
            Log.WriteHexShort(found);
            Log.Write(", wrote ");
            Log.WriteHexShort(config);
            Log.Write(", reads back ");
            Log.WriteHexShort(readBack);
            Log.Write(routed ? "; IRQ 1 at GSI " : "; IRQ 1 not routed, GSI ");
            Log.WriteDecimal(Platform.Acpi.Madt.Layout.IsaGsi(IsaIrq));
            Log.Write(", I/O APIC entry ");
            Log.WriteHexShort(IoApic.IsaEntry(IsaIrq));
            Log.WriteLine("; polling too");
            Scheduler.Create(&Poll, null, joinable: false);
        }

        private static void Poll(void* argument)
        {
            ulong reportedBytes = ulong.MaxValue, nextReport = ReportMilliseconds;
            for (ulong elapsed = 0; ; elapsed += PollMilliseconds)
            {
                Scheduler.Sleep(PollMilliseconds);
                TakeBytes(byInterrupt: false);
                if (System.Threading.Volatile.Read(ref s_gone))
                {
                    Report();
                    Log.WriteLine("ps2: the controller is gone (all ones); no longer polled");
                    return;
                }
                if (elapsed < nextReport)
                    continue;
                nextReport += ReportMilliseconds;
                ulong bytes = s_bytesByInterrupt + s_bytesByPolling + s_interrupts;
                if (bytes != reportedBytes)
                {
                    reportedBytes = bytes;
                    Report();
                }
            }
        }

        /// <summary>One line: IRQ 1's count, the bytes each way took, the last byte and the status port now.</summary>
        public static void Report()
        {
            if (!IsPresent)
                return;
            Log.Write("ps2: ");
            Log.WriteDecimal(System.Threading.Volatile.Read(ref s_interrupts));
            Log.Write(" interrupts; bytes by interrupt ");
            Log.WriteDecimal(System.Threading.Volatile.Read(ref s_bytesByInterrupt));
            Log.Write(", by polling ");
            Log.WriteDecimal(System.Threading.Volatile.Read(ref s_bytesByPolling));
            Log.Write(", last ");
            Log.WriteHexShort(s_lastByte);
            Log.Write("; status ");
            Log.WriteHexShort(s_gone ? 0xFFUL : Cpu.In8(StatusCommandPort));
            Log.WriteChar('\n');
        }

        /// <summary>Decodes what the controller holds, under the data lock; at most <see cref="MaxStaleBytes"/>, so a controller that reads all ones cannot hold a CPU.</summary>
        private static void TakeBytes(bool byInterrupt)
        {
            fixed (SpinLock* guard = &s_dataLock)
            {
                ulong flags = guard->Acquire();
                for (int i = 0; i < MaxStaleBytes && !s_gone; i++)
                {
                    byte status = Cpu.In8(StatusCommandPort);
                    if (status == 0xFF)
                        s_gone = true;
                    else if ((status & StatusOutputFull) == 0)
                        break;
                    else
                    {
                        s_lastByte = Cpu.In8(DataPort);
                        if (byInterrupt)
                            s_bytesByInterrupt++;
                        else
                            s_bytesByPolling++;
                        Decode(s_lastByte);
                    }
                }
                guard->Release(flags);
            }
        }

        private static bool WaitOutputFull(ulong microseconds)
        {
            ulong deadline = Time.Tsc.Now + microseconds * (Time.Tsc.Frequency / 1_000_000);
            while ((Cpu.In8(StatusCommandPort) & StatusOutputFull) == 0)
            {
                if (Time.Tsc.Now > deadline)
                    return false;
                Cpu.Pause();
            }
            return true;
        }

        private static void OnInterrupt(InterruptFrame* frame)
        {
            s_interrupts++;
            TakeBytes(byInterrupt: true);
            LocalApic.EndOfInterrupt();
        }

        /// <summary>
        /// Shows <paramref name="mask"/> on the keyboard's LEDs (bit 0 Scroll Lock, 1 Num Lock, 2 Caps Lock). Returns at once;
        /// the keyboard's answers complete it from the interrupt handler.
        /// </summary>
        public static void SetLeds(byte mask)
        {
            if (!IsPresent || s_gone)
                return;
            fixed (SpinLock* guard = &s_ledLock)
            {
                ulong flags = guard->Acquire();
                s_ledRequested = mask;
                if (s_ledStep == LedStep.Idle)
                    StartLedExchange();
                guard->Release(flags);
            }
        }

        /// <summary>Under the LED lock: sends the latest request's command, if there is one.</summary>
        private static void StartLedExchange()
        {
            if (s_ledRequested < 0)
                return;
            s_ledMask = (byte)s_ledRequested;
            s_ledRequested = -1;
            s_ledStep = LedStep.CommandSent;
            WriteData(CommandSetLeds);
        }

        /// <summary>From the interrupt handler: the keyboard's answer to the byte last sent.</summary>
        private static void OnLedAnswer(byte answer)
        {
            fixed (SpinLock* guard = &s_ledLock)
            {
                ulong flags = guard->Acquire();
                if (answer == Resend && s_ledStep != LedStep.Idle)
                    WriteData(s_ledStep == LedStep.CommandSent ? CommandSetLeds : s_ledMask);
                else if (s_ledStep == LedStep.CommandSent)
                {
                    s_ledStep = LedStep.MaskSent;
                    WriteData(s_ledMask);
                }
                else if (s_ledStep == LedStep.MaskSent)
                {
                    s_ledReports++;
                    s_ledStep = LedStep.Idle;
                    StartLedExchange();
                }
                guard->Release(flags);
            }
        }

        private static void Decode(byte scancode)
        {
            if (scancode is Acknowledge or Resend)
            {
                OnLedAnswer(scancode);                              // never a set 1 scancode
                return;
            }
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

        private static void WaitInputEmpty()
        {
            for (int i = 0; i < 100_000 && (Cpu.In8(StatusCommandPort) & StatusInputFull) != 0; i++)
                Cpu.Pause();
        }
    }
}
