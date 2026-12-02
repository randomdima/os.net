using System;
using System.Collections.Generic;
using System.Linq;

namespace OsNet.Tools.AmdGen
{
    /// <summary>
    /// One selected name. For a register: <c>#</c> in <see cref="Name"/> stands for a unit number (a family such as
    /// <c>OTG#_OTG_CONTROL</c>); <see cref="Fields"/> is empty for the offset only, <c>*</c> for every field, or the
    /// fields' names; <see cref="FieldsOnly"/> asks for the fields of a register reached some other way (the SMN).
    /// </summary>
    public sealed record Selected(string Name, IReadOnlyList<string> Fields, bool FieldsOnly, int Line)
    {
        public bool AllFields => Fields.Count == 1 && Fields[0] == "*";
    }

    /// <summary>selection.txt: per generated class (<c>[Class]</c>), the names it takes, in the order they are emitted.</summary>
    public sealed class Selection
    {
        private readonly Dictionary<string, List<Selected>> _sections = [];

        public IReadOnlyList<Selected> Of(string section)
            => _sections.TryGetValue(section, out List<Selected> names) ? names : throw new FormatException($"selection.txt: no [{section}]");

        public IEnumerable<string> Sections => _sections.Keys;

        public static Selection Parse(string text)
        {
            var selection = new Selection();
            List<Selected> current = null;
            int number = 0;
            foreach (string raw in text.Split('\n'))
            {
                number++;
                // '#' also marks a family's unit number: a comment needs a space or the line's start before it.
                int comment = raw.IndexOf(" #", StringComparison.Ordinal);
                string line = (comment >= 0 ? raw[..comment] : raw).Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                    continue;
                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    current = [];
                    if (!selection._sections.TryAdd(line[1..^1], current))
                        throw new FormatException($"selection.txt:{number}: {line} twice");
                    continue;
                }
                if (current == null)
                    throw new FormatException($"selection.txt:{number}: a name before any [section]");
                string[] w = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                bool fieldsOnly = w[0] == "fields";
                if (fieldsOnly && w.Length < 3)
                    throw new FormatException($"selection.txt:{number}: 'fields NAME FIELD...' names no field");
                string name = fieldsOnly ? w[1] : w[0];
                if (current.Any(s => s.Name == name))
                    throw new FormatException($"selection.txt:{number}: {name} twice in its section");
                current.Add(new Selected(name, w.Skip(fieldsOnly ? 2 : 1).ToList(), fieldsOnly, number));
            }
            return selection;
        }
    }
}
