using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace OsNet.Drivers.Input
{
    /// <summary>
    /// A keyboard layout as data (Input-Plan.md §4, I4): what each HID usage types plain, with Shift, with AltGr and with
    /// both, read from <c>Input/Layouts/NAME.txt</c>; dead keys compose with the next key through <c>compose.txt</c>.
    /// Caps Lock shifts letters only.
    /// </summary>
    public sealed class KeyboardLayout
    {
        private const int Usages = 256;
        private const string Extension = ".kbd", ComposeName = "compose";
        private static readonly string[] s_directories = ["/system", AppContext.BaseDirectory];   // before s_compose: it reads through them
        private static readonly Dictionary<(int Dead, int Base), int> s_compose = ReadCompose();

        /// <summary>Per usage, per level (plain, Shift, AltGr, Shift+AltGr): a code point, or a dead key as its negated code point; 0 for nothing.</summary>
        private readonly int[,] _levels = new int[Usages, 4];

        private KeyboardLayout(string name) => Name = name;

        public string Name { get; }

        /// <summary>A layout that types nothing, for when no layout file is there.</summary>
        public static KeyboardLayout None { get; } = new KeyboardLayout("none");

        /// <summary>The layouts there are, by name.</summary>
        public static IReadOnlyList<string> Available
        {
            get
            {
                var names = new SortedSet<string>(StringComparer.Ordinal);
                foreach (string directory in s_directories)
                {
                    if (!Directory.Exists(directory))
                        continue;
                    foreach (string file in Directory.EnumerateFiles(directory, "*" + Extension))
                        if (Path.GetFileNameWithoutExtension(file) is string name and not ComposeName)
                            names.Add(name);
                }
                return [.. names];
            }
        }

        /// <summary>The layout named <paramref name="name"/>; null when there is none.</summary>
        public static KeyboardLayout Load(string name)
        {
            if (name == ComposeName || name.AsSpan().IndexOfAny('/', '\\') >= 0)
                return null;
            string text = ReadFile(name);
            if (text == null)
                return null;
            var layout = new KeyboardLayout(name);
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.Length == 0 || line[0] == '#')
                    continue;
                string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                int usage = int.Parse(fields[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                for (int level = 0; level < 4 && level + 1 < fields.Length; level++)
                    layout._levels[usage, level] = Value(fields[level + 1]);
            }
            return layout;
        }

        private static int Value(string field)
        {
            if (field == "-")
                return 0;
            if (field.StartsWith("dead:", StringComparison.Ordinal))
                return -char.ConvertToUtf32(field, 5);
            if (field.StartsWith("U+", StringComparison.Ordinal))
                return int.Parse(field.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return char.ConvertToUtf32(field, 0);
        }

        /// <summary>
        /// What <paramref name="usage"/> types at these modifiers: a code point, a dead key (negative: the dead character
        /// negated), or 0.
        /// </summary>
        public int Text(ushort usage, bool shift, bool altGraph, bool capsLock)
        {
            if (usage >= Usages)
                return 0;
            int plain = _levels[usage, altGraph ? 2 : 0];
            bool letter = plain > 0 && System.Text.Rune.IsValid(plain) && System.Text.Rune.IsLetter(new System.Text.Rune(plain));
            bool shifted = shift ^ (capsLock && letter);
            int value = _levels[usage, (altGraph ? 2 : 0) + (shifted ? 1 : 0)];
            return value != 0 || !shifted ? value : plain;
        }

        /// <summary>A dead key's character composed with the next key's text; the base alone when they do not compose (a space gives the dead character).</summary>
        public static int Compose(int dead, int next)
        {
            if (next == ' ')
                return dead;
            return s_compose.TryGetValue((dead, next), out int composed) ? composed : next;
        }

        private static Dictionary<(int, int), int> ReadCompose()
        {
            var compose = new Dictionary<(int, int), int>();
            string text = ReadFile(ComposeName) ?? "";
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.Length == 0 || line[0] == '#')
                    continue;
                string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                int dead = char.ConvertToUtf32(fields[0], 0);
                for (int i = 1; i < fields.Length; i++)
                {
                    int next = char.ConvertToUtf32(fields[i], 0);
                    compose[(dead, next)] = char.ConvertToUtf32(fields[i], char.IsSurrogatePair(fields[i], 0) ? 2 : 1);
                }
            }
            return compose;
        }

        private static string ReadFile(string name)
        {
            foreach (string directory in s_directories)
            {
                string path = Path.Combine(directory, name + Extension);
                if (File.Exists(path))
                    return File.ReadAllText(path);
            }
            return null;
        }
    }
}
