using System.Runtime.CompilerServices;

namespace HtmlSpike.Mini;

/// <summary>Interned names: tags, ids, classes and properties become dense ints, so buckets are arrays, not hash maps.</summary>
sealed class Atoms
{
    readonly Dictionary<string, int> _map = new();
    readonly Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> _lookup;
    public int Count => _map.Count;

    public Atoms() => _lookup = _map.GetAlternateLookup<ReadOnlySpan<char>>();

    public int Get(ReadOnlySpan<char> name)
    {
        if (_lookup.TryGetValue(name, out int atom))
            return atom;
        atom = _map.Count;
        _lookup[name] = atom;
        return atom;
    }
}

abstract class Node
{
    public Element Parent;
    public Node NextSibling;
}

sealed class TextNode(string text) : Node
{
    public readonly string Text = text;
}

sealed class Element(int tag) : Node
{
    public readonly int Tag = tag;
    public int Id = -1;
    public int[] Classes = [];
    public Node FirstChild;
    public Node LastChild;
    public Element PreviousElement;
    Element _lastElement;
    public Style Style;

    public void Append(Node child)
    {
        child.Parent = this;
        if (LastChild == null)
            FirstChild = child;
        else
            LastChild.NextSibling = child;
        LastChild = child;
        if (child is Element element)
        {
            element.PreviousElement = _lastElement;
            _lastElement = element;
        }
    }

    public bool HasClass(int atom)
    {
        foreach (int c in Classes)
            if (c == atom)
                return true;
        return false;
    }
}

sealed class Document
{
    public readonly Element Root;
    public readonly string StyleText;
    public readonly int ElementCount;

    public Document(Element root, string styleText, int elementCount)
    {
        Root = root;
        StyleText = styleText;
        ElementCount = elementCount;
    }
}

/// <summary>A strict tokenizer for well-formed markup (UI-Plan.md §4.6): errors throw with an offset, no recovery.</summary>
static class HtmlParser
{
    public static Document Parse(string html, Atoms atoms)
    {
        int classAtom = atoms.Get("class"), styleTag = atoms.Get("style");
        var root = new Element(atoms.Get("#document"));
        Element current = root;
        string styleText = null;
        int elements = 0, i = 0;
        var classes = new List<int>(4);
        while (i < html.Length)
        {
            if (html[i] != '<')
            {
                int end = html.IndexOf('<', i);
                if (end < 0)
                    end = html.Length;
                current.Append(new TextNode(html.Substring(i, end - i)));
                i = end;
                continue;
            }
            if (i + 1 < html.Length && html[i + 1] == '/')
            {
                int nameStart = i + 2, end = html.IndexOf('>', nameStart);
                int tag = atoms.Get(html.AsSpan(nameStart, end - nameStart));
                if (tag != current.Tag)
                    throw new FormatException($"unexpected end tag at {i}");
                current = current.Parent;
                i = end + 1;
                continue;
            }
            if (html[i + 1] == '!')
            {
                i = html.IndexOf('>', i) + 1;
                continue;
            }
            int p = i + 1;
            while (char.IsAsciiLetterOrDigit(html[p]))
                p++;
            var element = new Element(atoms.Get(html.AsSpan(i + 1, p - i - 1)));
            elements++;
            classes.Clear();
            while (true)
            {
                while (html[p] == ' ')
                    p++;
                if (html[p] == '>' || html[p] == '/')
                    break;
                int nameStart = p;
                while (html[p] != '=')
                    p++;
                ReadOnlySpan<char> name = html.AsSpan(nameStart, p - nameStart);
                if (html[p + 1] != '"')
                    throw new FormatException($"unquoted attribute at {p}");
                int valueStart = p + 2, valueEnd = html.IndexOf('"', valueStart);
                ReadOnlySpan<char> value = html.AsSpan(valueStart, valueEnd - valueStart);
                if (name.SequenceEqual("class"))
                {
                    foreach (Range r in value.Split(' '))
                        if (!value[r].IsEmpty)
                            classes.Add(atoms.Get(value[r]));
                }
                else if (name.SequenceEqual("id"))
                    element.Id = atoms.Get(value);
                p = valueEnd + 1;
            }
            _ = classAtom;
            element.Classes = classes.ToArray();
            current.Append(element);
            bool selfClosing = html[p] == '/';
            i = html.IndexOf('>', p) + 1;
            if (element.Tag == styleTag)
            {
                int end = html.IndexOf("</style>", i, StringComparison.Ordinal);
                styleText = html.Substring(i, end - i);
                i = end + "</style>".Length;
            }
            else if (!selfClosing)
                current = element;
        }
        if (current != root)
            throw new FormatException("unclosed element at end of input");
        return new Document(root, styleText, elements);
    }
}

enum Prop : byte
{
    Color, BackgroundColor, PaddingTop, PaddingRight, PaddingBottom, PaddingLeft, MarginTop, MarginRight, MarginBottom,
    MarginLeft, FontSize, FontWeight, LineHeight, Display, Width, Height, BorderWidth, BorderStyle, BorderColor, BorderRadius,
    Opacity, TextAlign, FlexDirection, Gap, WhiteSpace, Overflow, Position, Custom,
}

enum ValueKind : byte { Number, Px, Em, Color, Keyword, Var }

readonly struct Value(ValueKind kind, float number, int atom = 0)
{
    public readonly ValueKind Kind = kind;
    public readonly float Number = number;
    public readonly int Atom = atom;
}

readonly struct Declaration(Prop property, Value value, int customAtom = -1)
{
    public readonly Prop Property = property;
    public readonly Value Value = value;
    public readonly int CustomAtom = customAtom;
}

sealed class Compound
{
    public int Tag = -1;
    public int Id = -1;
    public int[] Classes = [];
    public bool FirstChild;
    /// <summary>How this compound relates to the one on its right: true for '>', false for descendant.</summary>
    public bool ChildOfNext;

    public bool Matches(Element e)
    {
        if (Tag >= 0 && e.Tag != Tag)
            return false;
        if (Id >= 0 && e.Id != Id)
            return false;
        foreach (int c in Classes)
            if (!e.HasClass(c))
                return false;
        if (FirstChild && e.PreviousElement != null)
            return false;
        return true;
    }
}

sealed class Selector(Compound[] compounds, int specificity, int rule)
{
    public readonly Compound[] Compounds = compounds;
    public readonly int Specificity = specificity;
    public readonly int Rule = rule;
    /// <summary>Every id, class and tag the compounds left of the rightmost one require of some ancestor.</summary>
    public readonly int[] AncestorAtoms = compounds[..^1].SelectMany(c => c.Classes.Append(c.Id).Append(c.Tag)).Where(a => a >= 0).Distinct().ToArray();

    /// <summary>False when an ancestor the selector needs is certainly absent: <paramref name="ancestors"/> counts each atom on the ancestor chain.</summary>
    public bool MayMatch(int[] ancestors)
    {
        foreach (int atom in AncestorAtoms)
            if (ancestors[atom] == 0)
                return false;
        return true;
    }

    public bool Matches(Element e) => Compounds[^1].Matches(e) && MatchesLeft(Compounds.Length - 2, e);

    bool MatchesLeft(int index, Element right)
    {
        if (index < 0)
            return true;
        Compound compound = Compounds[index];
        if (compound.ChildOfNext)
            return right.Parent != null && compound.Matches(right.Parent) && MatchesLeft(index - 1, right.Parent);
        for (Element a = right.Parent; a != null; a = a.Parent)
            if (compound.Matches(a) && MatchesLeft(index - 1, a))
                return true;
        return false;
    }
}

sealed class Rule(int firstDeclaration, int declarationCount)
{
    public readonly int FirstDeclaration = firstDeclaration;
    public readonly int DeclarationCount = declarationCount;
}

/// <summary>A stylesheet parsed into typed declarations, with selectors bucketed by their rightmost id, class or tag.</summary>
sealed class StyleSheet
{
    public readonly List<Rule> Rules = new();
    public readonly List<Declaration> Declarations = new();
    public readonly List<Selector> Selectors = new();
    Selector[][] _byId, _byClass, _byTag;
    Selector[] _universal;

    public static StyleSheet Parse(string css, Atoms atoms)
    {
        var sheet = new StyleSheet();
        int i = 0;
        while (true)
        {
            while (i < css.Length && char.IsWhiteSpace(css[i]))
                i++;
            if (i >= css.Length)
                break;
            int open = css.IndexOf('{', i), close = css.IndexOf('}', open);
            int ruleIndex = sheet.Rules.Count, first = sheet.Declarations.Count;
            foreach (Range r in css.AsSpan(i, open - i).Split(','))
                sheet.Selectors.Add(ParseSelector(css.AsSpan(i, open - i)[r].Trim(), atoms, ruleIndex));
            foreach (Range r in css.AsSpan(open + 1, close - open - 1).Split(';'))
                ParseDeclaration(css.AsSpan(open + 1, close - open - 1)[r].Trim(), atoms, sheet.Declarations);
            sheet.Rules.Add(new Rule(first, sheet.Declarations.Count - first));
            i = close + 1;
        }
        return sheet;
    }

    static Selector ParseSelector(ReadOnlySpan<char> text, Atoms atoms, int rule)
    {
        var compounds = new List<Compound>();
        int ids = 0, classes = 0, tags = 0, i = 0;
        bool child = false;
        while (i < text.Length)
        {
            if (text[i] == ' ')
            {
                i++;
                continue;
            }
            if (text[i] == '>')
            {
                child = true;
                i++;
                continue;
            }
            if (compounds.Count > 0)
                compounds[^1].ChildOfNext = child;
            child = false;
            var compound = new Compound();
            var classList = new List<int>();
            while (i < text.Length && text[i] != ' ' && text[i] != '>')
            {
                char c = text[i];
                int start = c is '.' or '#' or ':' ? i + 1 : i, end = start;
                while (end < text.Length && (char.IsAsciiLetterOrDigit(text[end]) || text[end] == '-'))
                    end++;
                ReadOnlySpan<char> name = text[start..end];
                if (c == '.') { classList.Add(atoms.Get(name)); classes++; }
                else if (c == '#') { compound.Id = atoms.Get(name); ids++; }
                else if (c == ':') { compound.FirstChild = name.SequenceEqual("first-child"); classes++; }
                else if (c == '*') { end = start + 1; }
                else { compound.Tag = atoms.Get(name); tags++; }
                i = end;
            }
            compound.Classes = classList.ToArray();
            compounds.Add(compound);
        }
        return new Selector(compounds.ToArray(), ids << 16 | classes << 8 | tags, rule);
    }

    static void ParseDeclaration(ReadOnlySpan<char> text, Atoms atoms, List<Declaration> output)
    {
        if (text.IsEmpty)
            return;
        int colon = text.IndexOf(':');
        ReadOnlySpan<char> name = text[..colon].Trim(), value = text[(colon + 1)..].Trim();
        Span<Value> values = stackalloc Value[4];
        int count = 0;
        foreach (Range r in value.Split(' '))
            if (count < 4 && !value[r].IsEmpty)
                values[count++] = ParseValue(value[r], atoms);
        if (name.StartsWith("--"))
        {
            output.Add(new Declaration(Prop.Custom, values[0], atoms.Get(name)));
            return;
        }
        switch (name)
        {
            case "padding": Box(Prop.PaddingTop, values[..count], output); return;
            case "margin": Box(Prop.MarginTop, values[..count], output); return;
            case "border":
                output.Add(new Declaration(Prop.BorderWidth, values[0]));
                output.Add(new Declaration(Prop.BorderStyle, values[1]));
                output.Add(new Declaration(Prop.BorderColor, values[2]));
                return;
        }
        Prop property = name switch
        {
            "color" => Prop.Color, "background-color" => Prop.BackgroundColor, "font-size" => Prop.FontSize,
            "font-weight" => Prop.FontWeight, "line-height" => Prop.LineHeight, "display" => Prop.Display,
            "width" => Prop.Width, "height" => Prop.Height, "border-radius" => Prop.BorderRadius, "opacity" => Prop.Opacity,
            "text-align" => Prop.TextAlign, "flex-direction" => Prop.FlexDirection, "gap" => Prop.Gap,
            "white-space" => Prop.WhiteSpace, "overflow" => Prop.Overflow, "position" => Prop.Position,
            _ => throw new FormatException("unknown property " + name.ToString()),
        };
        output.Add(new Declaration(property, values[0]));
    }

    static void Box(Prop top, ReadOnlySpan<Value> v, List<Declaration> output)
    {
        Value t = v[0], r = v.Length > 1 ? v[1] : t, b = v.Length > 2 ? v[2] : t, l = v.Length > 3 ? v[3] : r;
        output.Add(new Declaration(top, t));
        output.Add(new Declaration(top + 1, r));
        output.Add(new Declaration(top + 2, b));
        output.Add(new Declaration(top + 3, l));
    }

    static Value ParseValue(ReadOnlySpan<char> text, Atoms atoms)
    {
        if (text[0] == '#')
            return new Value(ValueKind.Color, int.Parse(text[1..], System.Globalization.NumberStyles.HexNumber));
        if (text.StartsWith("var("))
            return new Value(ValueKind.Var, 0, atoms.Get(text[4..^1]));
        if (char.IsAsciiDigit(text[0]) || text[0] == '.')
        {
            if (text.EndsWith("px"))
                return new Value(ValueKind.Px, float.Parse(text[..^2], System.Globalization.CultureInfo.InvariantCulture));
            if (text.EndsWith("em"))
                return new Value(ValueKind.Em, float.Parse(text[..^2], System.Globalization.CultureInfo.InvariantCulture));
            return new Value(ValueKind.Number, float.Parse(text, System.Globalization.CultureInfo.InvariantCulture));
        }
        return new Value(ValueKind.Keyword, 0, atoms.Get(text));
    }

    public void BuildIndex(int atomCount)
    {
        var byId = new List<Selector>[atomCount];
        var byClass = new List<Selector>[atomCount];
        var byTag = new List<Selector>[atomCount];
        var universal = new List<Selector>();
        foreach (Selector s in Selectors)
        {
            Compound right = s.Compounds[^1];
            List<Selector>[] buckets = right.Id >= 0 ? byId : right.Classes.Length > 0 ? byClass : right.Tag >= 0 ? byTag : null;
            int key = right.Id >= 0 ? right.Id : right.Classes.Length > 0 ? right.Classes[0] : right.Tag;
            if (buckets == null)
                universal.Add(s);
            else
                (buckets[key] ??= new()).Add(s);
        }
        _byId = Array.ConvertAll(byId, l => l?.ToArray());
        _byClass = Array.ConvertAll(byClass, l => l?.ToArray());
        _byTag = Array.ConvertAll(byTag, l => l?.ToArray());
        _universal = universal.ToArray();
    }

    /// <summary>The rules matching <paramref name="e"/>, as (specificity, rule) keys in cascade order, into <paramref name="matched"/>.</summary>
    /// <remarks><paramref name="ancestors"/>, when given, rejects selectors whose ancestors are absent before matching them.</remarks>
    public int Match(Element e, long[] matched, int[] ancestors)
    {
        int count = 0;
        if (e.Id >= 0 && e.Id < _byId.Length)
            count = Collect(_byId[e.Id], e, matched, count, ancestors);
        foreach (int c in e.Classes)
            if (c < _byClass.Length)
                count = Collect(_byClass[c], e, matched, count, ancestors);
        if (e.Tag < _byTag.Length)
            count = Collect(_byTag[e.Tag], e, matched, count, ancestors);
        count = Collect(_universal, e, matched, count, ancestors);
        // Insertion sort: a few to a few dozen entries, mostly in order already.
        for (int i = 1; i < count; i++)
        {
            long key = matched[i];
            int j = i - 1;
            while (j >= 0 && matched[j] > key)
            {
                matched[j + 1] = matched[j];
                j--;
            }
            matched[j + 1] = key;
        }
        return count;
    }

    static int Collect(Selector[] bucket, Element e, long[] matched, int count, int[] ancestors)
    {
        if (bucket == null)
            return count;
        foreach (Selector s in bucket)
            if ((ancestors == null || s.MayMatch(ancestors)) && s.Matches(e))
                matched[count++] = (long)s.Specificity << 32 | (uint)s.Rule;
        return count;
    }
}

/// <summary>Computed values, typed. Shared between elements whose matching is provably the same (siblings, below).</summary>
sealed class Style
{
    public uint Color, BackgroundColor, BorderColor;
    public float PaddingTop, PaddingRight, PaddingBottom, PaddingLeft, MarginTop, MarginRight, MarginBottom, MarginLeft;
    public float FontSize = 16, LineHeight = 1.2f, Width = float.NaN, Height = float.NaN, BorderWidth, BorderRadius, Opacity = 1, Gap;
    public int FontWeight = 400, Display, BorderStyle, TextAlign, FlexDirection, WhiteSpace, Overflow, Position;
    /// <summary>Custom properties in force: atom and value pairs, inherited by reference until one is declared.</summary>
    public (int Atom, Value Value)[] Customs = [];

    public void InheritFrom(Style parent)
    {
        Color = parent.Color;
        FontSize = parent.FontSize;
        FontWeight = parent.FontWeight;
        LineHeight = parent.LineHeight;
        TextAlign = parent.TextAlign;
        WhiteSpace = parent.WhiteSpace;
        Customs = parent.Customs;
    }
}

/// <summary>Matching, the cascade and style sharing over a document.</summary>
sealed class StyleEngine(StyleSheet sheet, int inlineAtom, int atomCount)
{
    readonly long[] _matched = new long[256];
    readonly Style _initial = new();
    readonly int[] _ancestorAtoms = new int[atomCount];
    public int Shared, Computed, MatchedRules;
    /// <summary>Keep counts of the ancestors' ids, classes and tags, and reject selectors before matching (Blink's ancestor Bloom filter; exact here, since atoms are dense).</summary>
    public bool UseAncestorFilter;

    public void StyleTree(Element root) => StyleSubtree(root, _initial);

    /// <summary>Restyles <paramref name="e"/> and its descendants, with the ancestor counts built for its position first.</summary>
    public void Restyle(Element e)
    {
        for (Element a = e.Parent; a != null; a = a.Parent)
            Count(a, 1);
        StyleSubtree(e, e.Parent.Style);
        for (Element a = e.Parent; a != null; a = a.Parent)
            Count(a, -1);
    }

    void StyleSubtree(Element e, Style parentStyle)
    {
        e.Style = TryShare(e) ?? Compute(e, parentStyle);
        if (UseAncestorFilter)
            Count(e, 1);
        for (Node n = e.FirstChild; n != null; n = n.NextSibling)
            if (n is Element child)
                StyleSubtree(child, e.Style);
        if (UseAncestorFilter)
            Count(e, -1);
    }

    void Count(Element e, int delta)
    {
        if (!UseAncestorFilter)
            return;
        _ancestorAtoms[e.Tag] += delta;
        if (e.Id >= 0)
            _ancestorAtoms[e.Id] += delta;
        foreach (int c in e.Classes)
            _ancestorAtoms[c] += delta;
    }

    /// <summary>
    /// The previous sibling's style when this element matches exactly the same rules: same tag, classes and no ids, and
    /// neither is a first child. With the subset's selectors (no sibling combinators, no nth-*) the ancestors are the same, so
    /// matching is too.
    /// </summary>
    Style TryShare(Element e)
    {
        Element p = e.PreviousElement;
        if (p?.Style == null || p.PreviousElement == null || p.Tag != e.Tag || p.Id >= 0 || e.Id >= 0)
            return null;
        if (!p.Classes.AsSpan().SequenceEqual(e.Classes))
            return null;
        Shared++;
        return p.Style;
    }

    Style Compute(Element e, Style parent)
    {
        Computed++;
        int count = sheet.Match(e, _matched, UseAncestorFilter ? _ancestorAtoms : null);
        MatchedRules += count;
        var style = new Style();
        style.InheritFrom(parent);
        // Font size and custom properties first: em lengths and var() resolve against them.
        for (int pass = 0; pass < 2; pass++)
            for (int m = 0; m < count; m++)
            {
                Rule rule = sheet.Rules[(int)(uint)_matched[m]];
                for (int d = rule.FirstDeclaration, end = d + rule.DeclarationCount; d < end; d++)
                {
                    Declaration decl = sheet.Declarations[d];
                    bool early = decl.Property is Prop.FontSize or Prop.Custom;
                    if (early == (pass == 0))
                        Apply(style, parent, decl);
                }
            }
        return style;
    }

    static void Apply(Style s, Style parent, in Declaration d)
    {
        Value v = d.Value;
        if (v.Kind == ValueKind.Var)
            v = Lookup(s.Customs, v.Atom);
        float length = v.Kind == ValueKind.Em ? v.Number * s.FontSize : v.Number;
        switch (d.Property)
        {
            case Prop.Custom: s.Customs = With(s.Customs, d.CustomAtom, v); break;
            case Prop.Color: s.Color = (uint)v.Number; break;
            case Prop.BackgroundColor: s.BackgroundColor = (uint)v.Number; break;
            case Prop.BorderColor: s.BorderColor = (uint)v.Number; break;
            case Prop.PaddingTop: s.PaddingTop = length; break;
            case Prop.PaddingRight: s.PaddingRight = length; break;
            case Prop.PaddingBottom: s.PaddingBottom = length; break;
            case Prop.PaddingLeft: s.PaddingLeft = length; break;
            case Prop.MarginTop: s.MarginTop = length; break;
            case Prop.MarginRight: s.MarginRight = length; break;
            case Prop.MarginBottom: s.MarginBottom = length; break;
            case Prop.MarginLeft: s.MarginLeft = length; break;
            case Prop.FontSize: s.FontSize = v.Kind == ValueKind.Em ? v.Number * parent.FontSize : v.Number; break;
            case Prop.LineHeight: s.LineHeight = length; break;
            case Prop.Width: s.Width = length; break;
            case Prop.Height: s.Height = length; break;
            case Prop.BorderWidth: s.BorderWidth = length; break;
            case Prop.BorderRadius: s.BorderRadius = length; break;
            case Prop.Opacity: s.Opacity = length; break;
            case Prop.Gap: s.Gap = length; break;
            default: Keyword(s, d.Property, v.Atom); break;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Keyword(Style s, Prop p, int atom)
    {
        switch (p)
        {
            case Prop.FontWeight: s.FontWeight = atom; break;
            case Prop.Display: s.Display = atom; break;
            case Prop.BorderStyle: s.BorderStyle = atom; break;
            case Prop.TextAlign: s.TextAlign = atom; break;
            case Prop.FlexDirection: s.FlexDirection = atom; break;
            case Prop.WhiteSpace: s.WhiteSpace = atom; break;
            case Prop.Overflow: s.Overflow = atom; break;
            case Prop.Position: s.Position = atom; break;
        }
    }

    static Value Lookup((int Atom, Value Value)[] customs, int atom)
    {
        for (int i = customs.Length - 1; i >= 0; i--)
            if (customs[i].Atom == atom)
                return customs[i].Value;
        return new Value(ValueKind.Color, 0);
    }

    static (int, Value)[] With((int Atom, Value Value)[] customs, int atom, Value v)
    {
        var copy = new (int, Value)[customs.Length + 1];
        customs.CopyTo(copy, 0);
        copy[^1] = (atom, v);
        return copy;
    }

    public static Element Find(Element e, int idAtom)
    {
        if (e.Id == idAtom)
            return e;
        for (Node n = e.FirstChild; n != null; n = n.NextSibling)
            if (n is Element child && Find(child, idAtom) is Element found)
                return found;
        return null;
    }

    public static long Checksum(Element e)
    {
        long sum = e.Style == null ? 0 : e.Style.Color + (long)e.Style.FontSize + (long)e.Style.PaddingLeft + e.Style.Display;
        for (Node n = e.FirstChild; n != null; n = n.NextSibling)
            if (n is Element child)
                sum += Checksum(child);
        return sum;
    }

    public int InlineAtom => inlineAtom;
}
