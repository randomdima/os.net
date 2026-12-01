using System;
using OsNet.Devices;
using OsNet.Drivers.Input;

namespace OsNet.Drivers.Usb
{
    /// <summary>
    /// A boot-protocol keyboard's reports (HID 1.11 Appendix B.1): a modifier byte, a reserved byte and up to six key
    /// usages held down. Each report is compared with the last, and what changed goes to the sink as key presses and
    /// releases; the keyboard repeats nothing, the input service does (Input-Plan.md §4).
    /// </summary>
    internal sealed class BootKeyboard(IInputSink sink)
    {
        private const int KeySlots = 6;
        /// <summary>ErrorRollOver, POSTFail and ErrorUndefined: too many keys down, the report says nothing about which.</summary>
        private const byte FirstErrorUsage = 1, LastErrorUsage = 3;

        private byte _modifiers;
        private readonly byte[] _keys = new byte[KeySlots];

        public void Report(ReadOnlySpan<byte> report)
        {
            if (report.Length < 3)
                return;
            ReadOnlySpan<byte> keys = report.Slice(2, Math.Min(KeySlots, report.Length - 2));
            foreach (byte usage in keys)
            {
                if (usage is >= FirstErrorUsage and <= LastErrorUsage)
                    return;
            }
            byte modifiers = report[0];
            for (int bit = 0; bit < 8; bit++)
            {
                bool was = (_modifiers & (1 << bit)) != 0, now = (modifiers & (1 << bit)) != 0;
                if (was != now)
                    sink.Key((ushort)(KeyUsages.LeftControl + bit), now);
            }
            _modifiers = modifiers;
            foreach (byte usage in _keys)
            {
                if (usage != 0 && keys.IndexOf(usage) < 0)
                    sink.Key(usage, false);
            }
            foreach (byte usage in keys)
            {
                if (usage != 0 && Array.IndexOf(_keys, usage) < 0)
                    sink.Key(usage, true);
            }
            _keys.AsSpan().Clear();
            keys.CopyTo(_keys);
        }
    }

    /// <summary>
    /// A boot-protocol mouse's reports (HID 1.11 Appendix B.2): buttons, then X and Y as signed bytes, and on most mice a
    /// wheel byte after them. Motion goes before the buttons that changed in the same report.
    /// </summary>
    internal sealed class BootMouse(IInputSink sink)
    {
        private static readonly PointerButton[] s_buttons = [PointerButton.Left, PointerButton.Right, PointerButton.Middle, PointerButton.Back, PointerButton.Forward];

        private byte _buttons;

        public void Report(ReadOnlySpan<byte> report)
        {
            if (report.Length < 3)
                return;
            int dx = (sbyte)report[1], dy = (sbyte)report[2];
            if (dx != 0 || dy != 0)
                sink.PointerRelative(dx, dy);
            if (report.Length >= 4 && report[3] != 0)
                sink.Wheel(0, -(sbyte)report[3]);               // HID's wheel is positive away from the user: up
            byte buttons = report[0];
            for (int bit = 0; bit < s_buttons.Length; bit++)
            {
                bool was = (_buttons & (1 << bit)) != 0, now = (buttons & (1 << bit)) != 0;
                if (was != now)
                    sink.Button(s_buttons[bit], now);
            }
            _buttons = buttons;
        }
    }
}
