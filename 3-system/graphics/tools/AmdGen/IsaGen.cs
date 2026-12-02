using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace OsNet.Tools.AmdGen
{
    /// <summary>
    /// Instruction encoders from AMD's machine-readable ISA (GPUOpen's <c>amdgpu_isa_*.xml</c>, MIT): for each selected
    /// instruction and encoding, its fixed bits (the encoding identifier that carries its opcode) and a method that ORs
    /// the operand fields in; for each encoding used, its fields' places; for each selected operand type, its named
    /// values (<c>OPR_SRC</c>'s <c>s0</c>, <c>v0</c>, <c>NULL</c>, inline constants) or the fields of a partitioned one
    /// (<c>OPR_WAITCNT</c>). Nothing about an encoding is typed by hand: what the XML does not say is refused.
    /// </summary>
    /// <remarks>
    /// Selection (<c>[CLASS]</c>): <c>INSTRUCTION ENCODING [ENCODING...]</c> for an instruction's encoder in its first
    /// encoding, and the identifier bits of the others; <c>OPR_TYPE NAME...</c> for named operand values; <c>OPR_TYPE *</c> for a partitioned type's fields.
    /// A method's parameters are the instruction's explicit operands in the XML's order, then the encoding's other free
    /// fields, defaulting to 0, which is not always "none" (SMEM's <c>SOFFSET</c> 0 is s0, NULL is 124): the caller says.
    /// </remarks>
    public static partial class IsaGen
    {
        private sealed record Range(int Offset, int Count);

        private sealed record EncodingField(string Name, IReadOnlyList<Range> Ranges)
        {
            public int Bits => Ranges.Sum(r => r.Count);

            public ulong Mask => Ranges.Aggregate(0UL, (m, r) => m | ((r.Count == 64 ? ulong.MaxValue : (1UL << r.Count) - 1) << r.Offset));
        }

        private sealed record Encoding(string Name, int Bits, ulong IdentifierMask, IReadOnlyList<ulong> Identifiers,
            IReadOnlyList<EncodingField> Fields, string Description);

        [GeneratedRegex(@"<[^>]*>")]
        private static partial Regex Tag();

        public static string Generate(IsaSet set, Selection selection, Sources sources)
        {
            XElement isa = XDocument.Parse(sources.Text(set.Path)).Root?.Element("ISA")
                           ?? throw new FormatException($"{set.Path}: no <ISA>");
            string architecture = isa.Element("Architecture")?.Element("ArchitectureName")?.Value ?? "?";
            var encodings = new Dictionary<string, Encoding>(StringComparer.Ordinal);
            foreach (XElement e in isa.Element("Encodings")?.Elements("Encoding") ?? [])
            {
                Encoding encoding = ParseEncoding(e, set.Path);
                if (!encodings.TryAdd(encoding.Name, encoding))
                    throw new FormatException($"{set.Path}: encoding {encoding.Name} twice");
            }
            var instructions = new Dictionary<string, XElement>(StringComparer.Ordinal);
            foreach (XElement i in isa.Element("Instructions")?.Elements("Instruction") ?? [])
                instructions.TryAdd(Text(i, "InstructionName"), i);
            var operandTypes = (isa.Element("OperandTypes")?.Elements("OperandType") ?? [])
                .ToDictionary(o => Text(o, "OperandTypeName"), StringComparer.Ordinal);

            var w = CodeWriter.File($"{set.Class}: {architecture}'s instruction encoders, from AMD's machine-readable ISA.", [sources.Cite(set.Path)]);
            w.Open("namespace OsNet.Drivers.Amd.Shaders");
            w.Line("/// <summary>");
            w.Line($"/// {CodeWriter.Xml(architecture)}'s selected instructions as encoders over <see cref=\"IsaWriter\"/>, the encodings they use as field");
            w.Line("/// places, and the selected operand types' named values or fields (3-system/graphics/tools/AmdGen/selection.txt).");
            w.Line("/// </summary>");
            w.Open($"public static class {set.Class}");
            var used = new List<Encoding>();
            var members = new List<Action<CodeWriter>>();
            var instructionMembers = new List<Action<CodeWriter>>();
            foreach (Selected s in selection.Of(set.Class))
            {
                if (s.Name.StartsWith("OPR_", StringComparison.Ordinal))
                {
                    if (!operandTypes.TryGetValue(s.Name, out XElement type))
                        throw new FormatException($"selection.txt:{s.Line}: [{set.Class}] no operand type {s.Name} in {set.Path}");
                    members.Add(c => Operands(c, s, type, set));
                    continue;
                }
                if (s.Fields.Count == 0)
                    throw new FormatException($"selection.txt:{s.Line}: [{set.Class}] {s.Name}: name an encoding");
                if (!instructions.TryGetValue(s.Name, out XElement instruction))
                    throw new FormatException($"selection.txt:{s.Line}: [{set.Class}] no instruction {s.Name} in {set.Path}");
                for (int k = 0; k < s.Fields.Count; k++)
                {
                    if (!encodings.TryGetValue(s.Fields[k], out Encoding encoding))
                        throw new FormatException($"selection.txt:{s.Line}: [{set.Class}] no encoding {s.Fields[k]} in {set.Path}");
                    if (k == 0)
                        instructionMembers.Add(c => Instruction(c, s, instruction, encoding, set));
                    else
                        instructionMembers.Add(c => AlsoEncoded(c, s, instruction, encoding, set));
                    if (!used.Contains(encoding))
                        used.Add(encoding);
                }
            }
            members.AddRange(used.Select(e => (Action<CodeWriter>)(c => EncodingClass(c, e))));
            members.AddRange(instructionMembers);
            for (int i = 0; i < members.Count; i++)
            {
                if (i > 0)
                    w.Line();
                members[i](w);
            }
            w.Close();
            w.Close();
            return w.ToString();
        }

        private static Encoding ParseEncoding(XElement e, string path)
        {
            string name = Text(e, "EncodingName");
            int bits = int.Parse(Text(e, "BitCount"), CultureInfo.InvariantCulture);
            var fields = new List<EncodingField>();
            foreach (XElement f in e.Element("MicrocodeFormat")?.Element("BitMap")?.Elements("Field") ?? [])
                fields.Add(ParseField(f));
            if (bits > 64)
                return new Encoding(name, bits, 0, [], fields, "");
            ulong mask = Bits(Text(e, "EncodingIdentifierMask"), bits, path, name);
            var identifiers = (e.Element("EncodingIdentifiers")?.Elements("EncodingIdentifier") ?? [])
                .Select(i => Bits(i.Value, bits, path, name)).ToList();
            return new Encoding(name, bits, mask, identifiers, fields, Sentence(e.Element("Description")?.Value));
        }

        private static EncodingField ParseField(XElement f)
            => new(Text(f, "FieldName"), (f.Element("BitLayout")?.Elements("Range") ?? [])
                .OrderBy(r => int.Parse(r.Attribute("Order")?.Value ?? "0", CultureInfo.InvariantCulture))
                .Select(r => new Range(int.Parse(Text(r, "BitOffset"), CultureInfo.InvariantCulture), int.Parse(Text(r, "BitCount"), CultureInfo.InvariantCulture)))
                .ToList());

        /// <summary>The encoding's places: identifier mask, dwords, and each field's shift and mask (single-range fields) and packer.</summary>
        private static void EncodingClass(CodeWriter w, Encoding e)
        {
            w.Summary($"{e.Name}, {e.Bits} bits: {e.Description}");
            w.Open($"public static class {CodeWriter.Identifier(e.Name)}");
            w.Line($"public const int Dwords = {e.Bits / 32};");
            w.Line($"public const ulong IdentifierMask = {CodeWriter.Hex(e.IdentifierMask, 16)};");
            foreach (EncodingField f in e.Fields)
            {
                string id = CodeWriter.Identifier(f.Name);
                w.Line();
                if (f.Ranges.Count == 1)
                {
                    w.Line($"public const int {id}_Shift = {f.Ranges[0].Offset};");
                    w.Line($"public const ulong {id}_Mask = {CodeWriter.Hex(f.Mask, 16)};");
                    w.Line($"public static ulong {id}(uint value) => IsaWriter.Field(value, {f.Ranges[0].Offset}, {f.Ranges[0].Count}, \"{f.Name}\");");
                }
                else
                {
                    var parts = new List<string>();
                    int consumed = 0;
                    foreach (Range r in f.Ranges)
                    {
                        parts.Add($"IsaWriter.Field((value >> {consumed}) & {CodeWriter.Hex((1UL << r.Count) - 1)}, {r.Offset}, {r.Count}, \"{f.Name}\")");
                        consumed += r.Count;
                    }
                    w.Line($"public static ulong {id}(uint value) => IsaWriter.Fits(value, {f.Bits}, \"{f.Name}\") | {string.Join(" | ", parts)};");
                }
            }
            w.Close();
        }

        /// <summary>The instruction's form in <paramref name="encoding"/>, its opcode there, and the identifier bits that carry it.</summary>
        private static (XElement Form, uint Opcode, ulong Identifier) Form(Selected s, XElement instruction, Encoding encoding, IsaSet set)
        {
            XElement form = instruction.Element("InstructionEncodings")?.Elements("InstructionEncoding")
                                .FirstOrDefault(e => Text(e, "EncodingName") == encoding.Name)
                            ?? throw new FormatException($"selection.txt:{s.Line}: [{set.Class}] {s.Name} has no {encoding.Name} form");
            if (encoding.Bits > 64 || encoding.Bits % 32 != 0)
                throw new FormatException($"selection.txt:{s.Line}: [{set.Class}] {encoding.Name} is {encoding.Bits} bits; only 32 and 64 are encoded");
            uint opcode = uint.Parse(Text(form, "Opcode"), CultureInfo.InvariantCulture);
            EncodingField op = encoding.Fields.FirstOrDefault(f => f.Name == "OP" && f.Ranges.Count == 1)
                               ?? throw new FormatException($"{set.Path}: {encoding.Name} has no single-range OP field");
            var matching = encoding.Identifiers.Where(i => ((i & op.Mask) >> op.Ranges[0].Offset) == opcode).Distinct().ToList();
            if (matching.Count != 1)
                throw new FormatException($"{set.Path}: {encoding.Name} lists {matching.Count} identifiers for {s.Name}'s opcode {opcode}, not one");
            return (form, opcode, matching[0]);
        }

        /// <summary>
        /// A further encoding of a selected instruction (the selection line's second and later): only its identifier bits,
        /// <c>NAME_ENCODING_Bits</c>, for a decoder (the model's shader core reads RADV's VOP3 forms of VOPC compares).
        /// </summary>
        private static void AlsoEncoded(CodeWriter w, Selected s, XElement instruction, Encoding encoding, IsaSet set)
        {
            (_, uint opcode, ulong identifier) = Form(s, instruction, encoding, set);
            w.Summary($"{s.Name} in {encoding.Name} (opcode {opcode}): its identifier bits.");
            w.Line($"public const ulong {CodeWriter.Identifier(s.Name)}_{CodeWriter.Identifier(encoding.Name)}_Bits = {CodeWriter.Hex(identifier, encoding.Bits == 64 ? 16 : 8)};");
        }

        private static void Instruction(CodeWriter w, Selected s, XElement instruction, Encoding encoding, IsaSet set)
        {
            (XElement form, uint opcode, ulong identifier) = Form(s, instruction, encoding, set);
            var free = encoding.Fields.Where(f => (f.Mask & encoding.IdentifierMask) == 0).ToList();
            EncodingField partial = encoding.Fields.FirstOrDefault(f => (f.Mask & encoding.IdentifierMask) != 0 && (f.Mask & ~encoding.IdentifierMask) != 0);
            if (partial != null)
                throw new FormatException($"{set.Path}: {encoding.Name}'s field {partial.Name} lies partly in the identifier");

            var parameters = new List<EncodingField>();
            foreach (XElement operand in (form.Element("Operands")?.Elements("Operand") ?? [])
                         .Where(o => o.Attribute("IsImplicit")?.Value != "true" && o.Element("FieldName") != null)
                         .OrderBy(o => int.Parse(o.Attribute("Order")?.Value ?? "0", CultureInfo.InvariantCulture)))
            {
                string field = Text(operand, "FieldName");
                EncodingField f = free.FirstOrDefault(x => x.Name == field)
                                  ?? throw new FormatException($"{set.Path}: {s.Name}'s operand {field} is no free field of {encoding.Name}");
                if (!parameters.Contains(f))
                    parameters.Add(f);
            }
            var optional = free.Where(f => !parameters.Contains(f)).OrderBy(f => f.Name, StringComparer.Ordinal).ToList();

            string name = CodeWriter.Identifier(s.Name), enc = CodeWriter.Identifier(encoding.Name);
            w.Summary($"{s.Name} ({encoding.Name}, opcode {opcode}): {Sentence(instruction.Element("Description")?.Value)}");
            w.Line($"public const ulong {name}_Bits = {CodeWriter.Hex(identifier, encoding.Bits == 64 ? 16 : 8)};");
            w.Line();
            string args = string.Join(", ", parameters.Select(p => $"uint {Parameter(p.Name)}")
                .Concat(optional.Select(p => $"uint {Parameter(p.Name)} = 0")));
            string bits = string.Join(" | ", new[] { $"{name}_Bits" }.Concat(parameters.Concat(optional).Select(p => $"{enc}.{CodeWriter.Identifier(p.Name)}({Parameter(p.Name)})")));
            w.Summary($"Encodes {s.Name} into <paramref name=\"code\"/>; each operand is its field's value.");
            w.Line($"public static void {name}(IsaWriter code{(args.Length > 0 ? ", " + args : "")})");
            w.Line($"    => code.Emit({bits}, {enc}.Dwords);");
        }

        private static void Operands(CodeWriter w, Selected s, XElement type, IsaSet set)
        {
            w.Summary($"{s.Name}: {Sentence(type.Element("Description")?.Value)}");
            w.Open($"public static class {CodeWriter.Identifier(s.Name)}");
            if (s.AllFields)
            {
                if (type.Attribute("IsPartitioned")?.Value != "true")
                    throw new FormatException($"selection.txt:{s.Line}: [{set.Class}] {s.Name} is not partitioned; name its values");
                foreach (EncodingField f in (type.Element("MicrocodeFormat")?.Element("BitMap")?.Elements("Field") ?? []).Select(ParseField))
                {
                    if (f.Ranges.Count != 1)
                        throw new FormatException($"{set.Path}: {s.Name}'s field {f.Name} has {f.Ranges.Count} ranges");
                    w.Line($"public const int {CodeWriter.Identifier(f.Name)}_Shift = {f.Ranges[0].Offset};");
                    w.Line($"public const uint {CodeWriter.Identifier(f.Name)}_Mask = {CodeWriter.Hex(f.Mask)};");
                }
            }
            else
            {
                var values = (type.Element("OperandPredefinedValues")?.Elements("PredefinedValue") ?? [])
                    .GroupBy(v => Text(v, "Name"), StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
                foreach (string value in s.Fields)
                {
                    if (!values.TryGetValue(value, out XElement v))
                        throw new FormatException($"selection.txt:{s.Line}: [{set.Class}] {s.Name} has no value {value}");
                    w.Line($"public const uint {ValueName(value)} = {uint.Parse(Text(v, "Value"), CultureInfo.InvariantCulture)};");
                }
            }
            w.Close();
        }

        /// <summary>A value's name as an identifier: <c>-1</c> → <c>Neg1</c>, <c>0.5</c> → <c>_0_5</c>, <c>s0</c> stays.</summary>
        public static string ValueName(string name) => CodeWriter.Identifier(name.StartsWith('-') ? "Neg" + name[1..] : name);

        private static string Parameter(string field) => CodeWriter.Identifier(field.ToLowerInvariant());

        private static ulong Bits(string text, int count, string path, string encoding)
        {
            text = text.Trim();
            if (text.Length != count || text.Any(c => c is not ('0' or '1')))
                throw new FormatException($"{path}: {encoding}: '{text}' is not {count} binary digits");
            return Convert.ToUInt64(text, 2);
        }

        private static string Text(XElement e, string child)
            => e.Element(child)?.Value.Trim() ?? throw new FormatException($"<{e.Name}> has no <{child}>");

        /// <summary>A description's first sentence, without markup, on one line.</summary>
        private static string Sentence(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return "";
            text = Regex.Replace(Tag().Replace(text, " "), @"\s+", " ").Trim();
            int end = text.IndexOf(". ", StringComparison.Ordinal);
            return end > 0 ? text[..(end + 1)] : text;
        }
    }
}
