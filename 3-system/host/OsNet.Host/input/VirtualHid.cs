using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using OsNet.Devices;
using OsNet.Drivers.Input;

namespace OsNet.Host
{
    /// <summary>
    /// A keyboard and a pointer driven by commands instead of hands (GPU-Device-Plan.md R12): the shell's
    /// <c>input key|type|move|move-by|click|button|wheel|wait</c>, the admin service's <c>POST /input</c> and
    /// <c>osnet-remote</c>'s commands over it. It delivers to the input service as a device driver does
    /// (<see cref="IInputSink"/>): physical keys as HID usages, so modifiers, the layout, the lease's routing and
    /// Ctrl+Alt+Backspace all apply as for a keyboard plugged in.
    /// </summary>
    /// <remarks>
    /// Each command's events are logged as one line, <c>input: injected: …</c>, so the log tells injected input from a
    /// person's. A character is typed by the key the current layout gives it, with Shift or AltGr held as it needs; one the
    /// layout cannot type refuses the whole command before any key goes down. No authentication: whoever reaches the shell
    /// may type (Remote-Diagnostics-Plan.md §4).
    /// </remarks>
    /// <param name="log">Where the injected events' lines go; the nucleus log in the host.</param>
    internal sealed class VirtualHid(InputService input, Action<string> log)
    {
        public const string Usage = "input key CHORD [down|up] | type TEXT | move X Y | move-by DX DY | click [X Y] [BUTTON] | button BUTTON down|up | wheel DY [DX] | wait MS";

        private const int MaxWaitMilliseconds = 60_000;

        private static readonly Dictionary<string, ushort> s_keys = new(StringComparer.OrdinalIgnoreCase)
        {
            ["enter"] = 0x28, ["return"] = 0x28, ["esc"] = 0x29, ["escape"] = 0x29, ["backspace"] = 0x2A, ["tab"] = 0x2B, ["space"] = 0x2C,
            ["capslock"] = 0x39, ["printscreen"] = 0x46, ["scrolllock"] = 0x47, ["pause"] = 0x48, ["insert"] = 0x49, ["home"] = 0x4A,
            ["pageup"] = 0x4B, ["delete"] = 0x4C, ["del"] = 0x4C, ["end"] = 0x4D, ["pagedown"] = 0x4E, ["right"] = 0x4F, ["left"] = 0x50,
            ["down"] = 0x51, ["up"] = 0x52, ["numlock"] = 0x53, ["menu"] = 0x65,
            ["ctrl"] = KeyUsages.LeftControl, ["control"] = KeyUsages.LeftControl, ["shift"] = KeyUsages.LeftShift, ["alt"] = KeyUsages.LeftAlt,
            ["meta"] = KeyUsages.LeftMeta, ["super"] = KeyUsages.LeftMeta, ["rctrl"] = KeyUsages.RightControl, ["rshift"] = KeyUsages.RightShift,
            ["altgr"] = KeyUsages.RightAlt, ["rmeta"] = KeyUsages.RightMeta,
        };

        /// <summary>Whether <paramref name="verb"/> is one of the virtual HID's commands (after the shell's <c>input</c>).</summary>
        public static bool IsCommand(string verb) => verb is "key" or "type" or "move" or "move-by" or "click" or "button" or "wheel" or "wait";

        /// <summary>
        /// Runs one command (<see cref="Usage"/>, without <c>input</c>) and returns its line for the shell: what was
        /// injected, or <c>input: usage: …</c> / <c>input: refused: …</c> with nothing injected.
        /// </summary>
        public string Run(string command)
        {
            string[] words = command.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string verb = words.Length == 0 ? "" : words[0], rest = words.Length > 1 ? words[1] : "";
            string[] arguments = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var events = new List<string>();
            string result = verb switch
            {
                "key" => Key(arguments, events),
                "type" => Type(rest, events),
                "move" when Integers(arguments, 2, 2) is [int x, int y] => MoveTo(x, y, events),
                "move-by" when Integers(arguments, 2, 2) is [int dx, int dy] => MoveBy(dx, dy, events),
                "click" => Click(arguments, events),
                "button" when arguments.Length == 2 && TryButton(arguments[0], out PointerButton button) && arguments[1] is "down" or "up"
                    => Button(button, arguments[1] == "down", events),
                "wheel" when Integers(arguments, 1, 2) is { } notches => Wheel(notches.Length > 1 ? notches[1] : 0, notches[0], events),
                "wait" when Integers(arguments, 1, 1) is [int milliseconds] && milliseconds is >= 0 and <= MaxWaitMilliseconds => Wait(milliseconds),
                _ => "input: usage: " + Usage,
            };
            if (events.Count != 0)
                log("input: injected: " + string.Join(", ", events));
            return result;
        }

        private string Key(string[] arguments, List<string> events)
        {
            if (arguments.Length is 0 or > 2 || arguments.Length == 2 && arguments[1] is not ("down" or "up"))
                return "input: usage: input key CHORD [down|up] (CHORD: keys joined by +, each a name, 0xUSAGE or a character; e.g. ctrl+alt+backspace)";
            if (!TryChord(arguments[0], out List<ushort> keys, out string error))
                return "input: refused: " + error;
            bool press = arguments.Length == 1 || arguments[1] == "down", release = arguments.Length == 1 || arguments[1] == "up";
            if (press)
            {
                foreach (ushort usage in keys)
                    Press(usage, true, events);
            }
            if (release)
            {
                for (int i = keys.Count - 1; i >= 0; i--)
                    Press(keys[i], false, events);
            }
            return $"input: key {arguments[0]}{(press && release ? "" : press ? " down" : " up")}: {events.Count} events injected";
        }

        /// <summary>
        /// Types <paramref name="text"/>, in which <c>\n</c> is Enter, <c>\t</c> Tab, <c>\s</c> a space (the shell trims the
        /// line's ends) and <c>\\</c> a backslash.
        /// </summary>
        private string Type(string text, List<string> events)
        {
            if (text.Length == 0)
                return "input: usage: input type TEXT (\\n Enter, \\t Tab, \\s a space, \\\\ a backslash)";
            var strokes = new List<List<ushort>>();
            for (int i = 0; i < text.Length; i++)
            {
                int c = text[i];
                if (c == '\\' && i + 1 < text.Length)
                {
                    c = text[++i] switch { 'n' => '\n', 't' => '\t', 's' => ' ', '\\' => '\\', _ => -1 };
                    if (c < 0)
                        return $"input: refused: \\{text[i]} is not an escape this knows (\\n, \\t, \\s, \\\\)";
                }
                else if (char.IsHighSurrogate(text, i) && i + 1 < text.Length)
                {
                    c = char.ConvertToUtf32(text, i++);
                }
                if (!TryCharacter(c, out List<ushort> stroke))
                    return $"input: refused: layout {input.Layout} has no key for '{char.ConvertFromUtf32(c)}' (U+{c:X4})";
                strokes.Add(stroke);
            }
            foreach (List<ushort> stroke in strokes)
            {
                foreach (ushort usage in stroke)
                    Press(usage, true, events);
                for (int k = stroke.Count - 1; k >= 0; k--)
                    Press(stroke[k], false, events);
            }
            return $"input: typed {strokes.Count} characters: {events.Count} events injected";
        }

        private string MoveTo(int x, int y, List<string> events)
        {
            (int width, int height) = input.ScreenSize;
            input.PointerAbsolute(x / (float)Math.Max(width - 1, 1), y / (float)Math.Max(height - 1, 1));
            (int atX, int atY) = input.Pointer;
            events.Add($"pointer to {atX},{atY}");
            return $"input: pointer at {atX},{atY}";
        }

        private string MoveBy(int dx, int dy, List<string> events)
        {
            input.PointerRelative(dx, dy);
            (int atX, int atY) = input.Pointer;
            events.Add($"pointer by {dx},{dy} to {atX},{atY}");
            return $"input: pointer at {atX},{atY}";
        }

        /// <summary><c>click [X Y] [BUTTON]</c>: a move first when a place is given, then the button's press and release (left by default).</summary>
        private string Click(string[] arguments, List<string> events)
        {
            PointerButton button = PointerButton.Left;
            int[] place = arguments.Length >= 2 ? Integers(arguments[..2], 2, 2) : null;
            int next = place == null ? 0 : 2;
            if (arguments.Length - next > 1 || arguments.Length - next == 1 && !TryButton(arguments[next], out button))
                return "input: usage: input click [X Y] [left|right|middle|back|forward]";
            if (place != null)
                MoveTo(place[0], place[1], events);
            Button(button, true, events);
            Button(button, false, events);
            (int x, int y) = input.Pointer;
            return $"input: click {button} at {x},{y}";
        }

        private string Button(PointerButton button, bool down, List<string> events)
        {
            input.Button(button, down);
            (int x, int y) = input.Pointer;
            events.Add($"button {button} {(down ? "down" : "up")} at {x},{y}");
            return $"input: button {button} {(down ? "down" : "up")} at {x},{y}";
        }

        private string Wheel(int dx, int dy, List<string> events)
        {
            input.Wheel(dx, dy);
            (int x, int y) = input.Pointer;
            events.Add($"wheel {dx},{dy} at {x},{y}");
            return $"input: wheel {dx},{dy} at {x},{y}";
        }

        private static string Wait(int milliseconds)
        {
            Thread.Sleep(milliseconds);
            return $"input: waited {milliseconds} ms";
        }

        private void Press(ushort usage, bool down, List<string> events)
        {
            input.Key(usage, down);
            events.Add($"key 0x{usage:x2} {(down ? "down" : "up")}");
        }

        /// <summary>Keys joined by <c>+</c>, pressed in order: names, <c>0xUSAGE</c>, or a character with the modifiers it needs (<c>ctrl++</c> is Ctrl and the plus key).</summary>
        private bool TryChord(string chord, out List<ushort> keys, out string error)
        {
            keys = [];
            error = null;
            List<string> parts = chord == "+" ? ["+"] : chord.EndsWith("++", StringComparison.Ordinal) ? [.. chord[..^2].Split('+'), "+"] : [.. chord.Split('+')];
            foreach (string part in parts)
            {
                if (s_keys.TryGetValue(part, out ushort named))
                    keys.Add(named);
                else if (part.Length is 2 or 3 && (part[0] is 'f' or 'F') && int.TryParse(part.AsSpan(1), out int function) && function is >= 1 and <= 12)
                    keys.Add((ushort)(0x3A + function - 1));
                else if (part.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    && ushort.TryParse(part.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort usage) && usage is > 0 and < 256)
                    keys.Add(usage);
                else if (part.Length > 0 && part.Length == (char.IsSurrogatePair(part, 0) ? 2 : 1) && TryCharacter(char.ConvertToUtf32(part, 0), out List<ushort> stroke))
                    keys.AddRange(stroke);
                else
                {
                    error = part.Length == 0 ? $"{chord}: an empty key" : $"{chord}: no key named {part} (a name, 0xUSAGE, or a character layout {input.Layout} has)";
                    return false;
                }
            }
            return true;
        }

        /// <summary>The keys that type <paramref name="c"/> in the current layout, modifiers first: plain before Shift before AltGr.</summary>
        private bool TryCharacter(int c, out List<ushort> stroke)
        {
            stroke = null;
            if (c == '\n' || c == '\t')
            {
                stroke = [c == '\n' ? (ushort)0x28 : (ushort)0x2B];
                return true;
            }
            KeyboardLayout layout = input.KeyboardLayout;
            bool capsLock = (input.Modifiers & KeyModifiers.CapsLock) != 0;
            foreach ((bool shift, bool altGraph) in new[] { (false, false), (true, false), (false, true), (true, true) })
            {
                for (ushort usage = 4; usage < 256; usage++)
                {
                    if (KeyUsages.Name(usage) != NamedKey.Character || layout.Text(usage, shift, altGraph, capsLock) != c)
                        continue;
                    stroke = [];
                    if (altGraph)
                        stroke.Add(KeyUsages.RightAlt);
                    if (shift)
                        stroke.Add(KeyUsages.LeftShift);
                    stroke.Add(usage);
                    return true;
                }
            }
            return false;
        }

        private static bool TryButton(string name, out PointerButton button)
        {
            button = name switch
            {
                "left" => PointerButton.Left,
                "right" => PointerButton.Right,
                "middle" => PointerButton.Middle,
                "back" => PointerButton.Back,
                "forward" => PointerButton.Forward,
                _ => PointerButton.None,
            };
            return button != PointerButton.None;
        }

        /// <summary>Between <paramref name="least"/> and <paramref name="most"/> integers; null when the words are not.</summary>
        private static int[] Integers(string[] words, int least, int most)
        {
            if (words.Length < least || words.Length > most)
                return null;
            var values = new int[words.Length];
            for (int i = 0; i < words.Length; i++)
            {
                if (!int.TryParse(words[i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out values[i]))
                    return null;
            }
            return values;
        }
    }
}
