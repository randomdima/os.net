using System;
using System.Collections.Generic;
using OsNet.Devices;
using OsNet.Drivers.Input;

namespace OsNet.Drivers.Usb
{
    /// <summary>What a HID interface's report descriptor gives the input service.</summary>
    [Flags]
    public enum HidRoles
    {
        None = 0,
        Keyboard = 1,
        Mouse = 2,
        Tablet = 4,
        ConsumerKeys = 8,
    }

    /// <summary>
    /// A HID interface in report protocol (HID 1.11 §5, §8): its input reports read through the fields of its report
    /// descriptor, by report ID, into the input sink; keyboards' LEDs written as its output report.
    /// </summary>
    /// <remarks>
    /// <para>Taken: keyboard usages (page 7) as variables (modifier bits, bitmap keyboards) or arrays; the consumer keys that
    /// have a keyboard-page twin; X and Y, relative or absolute, the wheel, AC Pan and buttons 1–5 inside a mouse or
    /// pointer application collection (HID Usage Tables 1.4 §4, §10, §15). Joysticks, digitizers and vendor pages are left out.</para>
    /// <para>Each report ID keeps its own keys and buttons: a combined receiver's keyboard report does not release what its
    /// consumer report holds down.</para>
    /// </remarks>
    internal sealed class HidReportDevice
    {
        private const ushort PageGenericDesktop = 0x01, PageKeyboard = 0x07, PageLed = 0x08, PageButton = 0x09, PageConsumer = 0x0C;
        private const uint UsagePointer = 0x01_0001, UsageMouse = 0x01_0002;
        private const uint UsageX = 0x01_0030, UsageY = 0x01_0031, UsageWheel = 0x01_0038, UsagePan = 0x0C_0238;
        private const uint LedNumLock = 0x08_0001, LedCapsLock = 0x08_0002, LedScrollLock = 0x08_0003;

        /// <summary>ErrorRollOver, POSTFail and ErrorUndefined: too many keys down, the report says nothing about which.</summary>
        private const ushort FirstErrorUsage = 1, LastErrorUsage = 3;

        private static readonly PointerButton[] s_buttons = [PointerButton.Left, PointerButton.Right, PointerButton.Middle, PointerButton.Back, PointerButton.Forward];

        private readonly IInputSink _sink;
        private readonly bool _reportIds;
        private readonly InputReport[] _reports = new InputReport[256];
        private readonly List<(HidField Field, int Index, uint Usage)> _leds = [];
        private readonly int _ledReportBytes;

        public HidReportDevice(HidReportDescriptor descriptor, IInputSink sink)
        {
            _sink = sink;
            _reportIds = descriptor.UsesReportIds;
            foreach (HidField field in descriptor.Fields)
            {
                if (field.Kind == HidReportKind.Output && field.IsVariable && field.HasPage(PageLed))
                {
                    for (int i = 0; i < field.Count; i++)
                    {
                        uint usage = field.Usage(i);
                        if (usage is LedNumLock or LedCapsLock or LedScrollLock && (_leds.Count == 0 || _leds[0].Field.ReportId == field.ReportId))
                            _leds.Add((field, i, usage));
                    }
                }
                if (field.Kind != HidReportKind.Input || field.IsConstant)
                    continue;
                InputReport report = _reports[field.ReportId] ??= new InputReport();
                bool pointer = field.Application is UsageMouse or UsagePointer;
                if (!field.IsVariable)
                {
                    if (field.HasPage(PageKeyboard) || field.HasPage(PageConsumer))
                    {
                        report.KeyArrays.Add(field);
                        Roles |= field.HasPage(PageKeyboard) ? HidRoles.Keyboard : HidRoles.ConsumerKeys;
                    }
                    continue;
                }
                for (int i = 0; i < field.Count; i++)
                {
                    uint usage = field.Usage(i);
                    if (usage >> 16 == PageButton && pointer && (usage & 0xFFFF) is >= 1 and <= 5)
                        report.Buttons.Add((field, i, s_buttons[(usage & 0xFFFF) - 1]));
                    else if (usage is UsageX && pointer)
                        report.X = (field, i);
                    else if (usage is UsageY && pointer)
                        report.Y = (field, i);
                    else if (usage is UsageWheel && pointer && field.IsRelative)
                        report.Wheel = (field, i);
                    else if (usage is UsagePan && field.IsRelative)
                        report.Pan = (field, i);
                    else if (KeyUsage(usage) != 0)
                    {
                        report.KeyBits.Add((field, i, KeyUsage(usage)));
                        Roles |= usage >> 16 == PageKeyboard ? HidRoles.Keyboard : HidRoles.ConsumerKeys;
                    }
                }
                if (report.X != null && report.Y != null)
                    Roles |= report.X.Value.Field.IsRelative ? HidRoles.Mouse : HidRoles.Tablet;
            }
            if (_leds.Count != 0)
                _ledReportBytes = descriptor.ReportBytes(HidReportKind.Output, LedReportId);
        }

        public HidRoles Roles { get; }

        /// <summary>The keyboard has Num, Caps or Scroll Lock LEDs in an output report.</summary>
        public bool HasLeds => _leds.Count != 0;

        /// <summary>The roles as the shell lists them.</summary>
        public static string Describe(HidRoles roles)
        {
            var parts = new List<string>();
            if ((roles & HidRoles.Keyboard) != 0)
                parts.Add("keyboard");
            if ((roles & HidRoles.Mouse) != 0)
                parts.Add("mouse");
            if ((roles & HidRoles.Tablet) != 0)
                parts.Add("tablet");
            if ((roles & HidRoles.ConsumerKeys) != 0)
                parts.Add("consumer keys");
            return string.Join(", ", parts);
        }

        /// <summary>One input report as the interrupt endpoint delivered it, its ID byte first when the descriptor declares IDs.</summary>
        public void Report(ReadOnlySpan<byte> bytes)
        {
            byte id = 0;
            if (_reportIds)
            {
                if (bytes.IsEmpty)
                    return;
                id = bytes[0];
                bytes = bytes[1..];
            }
            if (_reports[id] is not { } report)
                return;
            if (report.X != null && report.Y != null)
                Pointer(report, bytes);
            if (report.KeyArrays.Count != 0 || report.KeyBits.Count != 0)
                Keys(report, bytes);
            if (report.Buttons.Count != 0)
                Buttons(report, bytes);
        }

        private void Pointer(InputReport report, ReadOnlySpan<byte> bytes)
        {
            (HidField xField, int xIndex) = report.X.Value;
            (HidField yField, int yIndex) = report.Y.Value;
            long x = xField.Value(bytes, xIndex), y = yField.Value(bytes, yIndex);
            if (xField.IsRelative)
            {
                if (x != 0 || y != 0)
                    _sink.PointerRelative((int)x, (int)y);
            }
            else if (x != report.LastX || y != report.LastY)
            {
                report.LastX = x;
                report.LastY = y;
                _sink.PointerAbsolute(Fraction(xField, x), Fraction(yField, y));
            }
            int wheel = report.Wheel is var (wf, wi) ? (int)wf.Value(bytes, wi) : 0;
            int pan = report.Pan is var (pf, pi) ? (int)pf.Value(bytes, pi) : 0;
            if (wheel != 0 || pan != 0)
                _sink.Wheel(pan, -wheel);                           // HID's wheel is positive away from the user: up
        }

        private static float Fraction(HidField field, long value)
        {
            long range = field.LogicalMaximum - field.LogicalMinimum;
            return range <= 0 ? 0 : Math.Clamp((float)(value - field.LogicalMinimum) / range, 0f, 1f);
        }

        private void Keys(InputReport report, ReadOnlySpan<byte> bytes)
        {
            Span<ulong> down = stackalloc ulong[4];
            foreach (HidField field in report.KeyArrays)
            {
                for (int i = 0; i < field.Count; i++)
                {
                    uint usage = field.ArrayUsage(field.Value(bytes, i));
                    if (usage >> 16 == PageKeyboard && (usage & 0xFFFF) is >= FirstErrorUsage and <= LastErrorUsage)
                        return;
                    ushort key = KeyUsage(usage);
                    if (key != 0)
                        down[key >> 6] |= 1UL << (key & 63);
                }
            }
            foreach ((HidField field, int index, ushort key) in report.KeyBits)
            {
                if (field.Value(bytes, index) != 0)
                    down[key >> 6] |= 1UL << (key & 63);
            }
            const ulong modifiers = 0xFFUL << (KeyUsages.LeftControl & 63);  // E0..E7, in word 3
            Changes(report.Down, down, modifiersOnly: true, released: true, pressed: true);
            Changes(report.Down, down, modifiersOnly: false, released: true, pressed: false);
            Changes(report.Down, down, modifiersOnly: false, released: false, pressed: true);
            down.CopyTo(report.Down);

            // Modifiers first, then releases, then presses, as the boot keyboard reports them.
            void Changes(ulong[] was, ReadOnlySpan<ulong> now, bool modifiersOnly, bool released, bool pressed)
            {
                for (int word = 0; word < 4; word++)
                {
                    ulong mask = word == 3 ? (modifiersOnly ? modifiers : ~modifiers) : (modifiersOnly ? 0 : ~0UL);
                    for (ulong changed = (was[word] ^ now[word]) & mask; changed != 0; changed &= changed - 1)
                    {
                        int bit = System.Numerics.BitOperations.TrailingZeroCount(changed);
                        bool after = (now[word] & 1UL << bit) != 0;
                        if (after ? pressed : released)
                            _sink.Key((ushort)(word * 64 + bit), after);
                    }
                }
            }
        }

        private void Buttons(InputReport report, ReadOnlySpan<byte> bytes)
        {
            int buttons = 0;
            for (int i = 0; i < report.Buttons.Count; i++)
            {
                (HidField field, int index, _) = report.Buttons[i];
                if (field.Value(bytes, index) != 0)
                    buttons |= 1 << i;
            }
            for (int i = 0; i < report.Buttons.Count; i++)
            {
                bool was = (report.ButtonsDown & 1 << i) != 0, now = (buttons & 1 << i) != 0;
                if (was != now)
                    _sink.Button(report.Buttons[i].Button, now);
            }
            report.ButtonsDown = buttons;
        }

        /// <summary>
        /// The output report that shows the lock keys (HID Usage Tables 1.4 §11), into <paramref name="report"/>: the ID
        /// byte first when the descriptor declares IDs. Bits of the report that are not these LEDs stay 0.
        /// </summary>
        /// <returns>The report's length; 0 when the keyboard has no LEDs or <paramref name="report"/> is too short.</returns>
        public int LedReport(bool numLock, bool capsLock, bool scrollLock, Span<byte> report)
        {
            int length = _ledReportBytes;
            if (_leds.Count == 0 || length > report.Length)
                return 0;
            Span<byte> data = report[..length];
            data.Clear();
            if (_reportIds)
            {
                data[0] = LedReportId;
                data = data[1..];
            }
            foreach ((HidField field, int index, uint usage) in _leds)
            {
                bool on = usage switch { LedNumLock => numLock, LedCapsLock => capsLock, _ => scrollLock };
                HidReportDescriptor.WriteBits(data, field.BitOffset + index * field.BitSize, field.BitSize, on ? 1u : 0u);
            }
            return length;
        }

        /// <summary>The report ID of the LEDs' output report; 0 without IDs or LEDs.</summary>
        public byte LedReportId => _leds.Count != 0 ? _leds[0].Field.ReportId : (byte)0;

        /// <summary>
        /// The keyboard-page usage (what <see cref="IInputSink.Key"/> takes) of a keyboard or consumer usage; 0 for none.
        /// Consumer keys are mapped where the keyboard page has the same key (HID Usage Tables 1.4 §10, §15).
        /// </summary>
        public static ushort KeyUsage(uint usage)
        {
            ushort id = (ushort)usage;
            return (usage >> 16) switch
            {
                PageKeyboard when id is > LastErrorUsage and <= KeyUsages.RightMeta => id,
                PageConsumer => id switch
                {
                    0x0040 => 0x76,                                 // Menu
                    0x0095 => 0x75,                                 // Help
                    0x00E2 => 0x7F,                                 // Mute
                    0x00E9 => 0x80,                                 // Volume Increment: Volume Up
                    0x00EA => 0x81,                                 // Volume Decrement: Volume Down
                    0x021A => 0x7A,                                 // AC Undo
                    0x021B => 0x7C,                                 // AC Copy
                    0x021C => 0x7B,                                 // AC Cut
                    0x021D => 0x7D,                                 // AC Paste
                    0x0221 => 0x7E,                                 // AC Search: Find
                    0x0226 => 0x78,                                 // AC Stop
                    _ => 0,
                },
                _ => 0,
            };
        }

        /// <summary>What one report ID carries, and the keys and buttons it holds down.</summary>
        private sealed class InputReport
        {
            public readonly List<HidField> KeyArrays = [];
            public readonly List<(HidField Field, int Index, ushort Key)> KeyBits = [];
            public readonly List<(HidField Field, int Index, PointerButton Button)> Buttons = [];
            public (HidField Field, int Index)? X, Y, Wheel, Pan;
            public readonly ulong[] Down = new ulong[4];
            public int ButtonsDown;
            public long LastX = -1, LastY = -1;
        }
    }
}
