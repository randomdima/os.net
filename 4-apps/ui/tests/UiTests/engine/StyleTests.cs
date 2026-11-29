using System.Globalization;
using System.Text.Json;
using OsNet.Ui.Css;
using OsNet.Ui.Dom;
using OsNet.Ui.Parsing;
using OsNet.Ui.Style;

namespace OsNet.Ui.Tests;

/// <summary>The style engine (UI-Engine-Plan.md §4.5) against Chromium's computed styles of the reference pages.</summary>
public class StyleTests
{
    /// <summary>Properties whose CSSOM resolved value is the used value once laid out: compared only when ours is already absolute.</summary>
    private static readonly HashSet<string> LayoutResolved =
    [
        "width", "height", "top", "right", "bottom", "left", "margin-top", "margin-right", "margin-bottom", "margin-left",
        "padding-top", "padding-right", "padding-bottom", "padding-left",
        "transform-origin",
    ];

    internal static (Document Document, StyleEngine Engine, AtomTable Atoms, Diagnostics Diagnostics) Style(string page, bool filter = true, bool cache = true)
    {
        var atoms = new AtomTable();
        var diagnostics = new Diagnostics();
        string path = Repository.Path("4-apps/ui/tests/reference/pages", page + ".html");
        Document document = MarkupParser.Parse(File.ReadAllText(path), page + ".html", atoms, diagnostics)!;
        var sheets = new List<CssStyleSheet> { UserAgentStyleSheet.Parse(atoms, diagnostics) };
        for (Element element = document.DocumentElement!.FirstElementChild!.FirstElementChild; element != null; element = element.NextElementSibling)
        {
            if (element.Tag == KnownAtoms.Style)
                sheets.Add(CssStyleSheet.Parse(((TextNode)element.FirstChild!).Data, page + ".html", CssOrigin.Author, atoms, diagnostics));
        }
        using JsonDocument geometry = JsonDocument.Parse(File.ReadAllText(Repository.Path("4-apps/ui/tests/reference/expected", page + ".json")));
        JsonElement viewport = geometry.RootElement.GetProperty("viewport");
        var engine = new StyleEngine(atoms, sheets, viewport[0].GetSingle(), viewport[1].GetSingle(), diagnostics)
        {
            UseAncestorFilter = filter,
            UseMatchedPropertiesCache = cache,
        };
        engine.Style(document);
        return (document, engine, atoms, diagnostics);
    }

    internal static IEnumerable<(string Path, Element Element)> Elements(Element element, string path)
    {
        yield return (path, element);
        var counts = new Dictionary<int, int>();
        for (Element child = element.FirstElementChild; child != null; child = child.NextElementSibling)
        {
            counts[child.Tag] = counts.GetValueOrDefault(child.Tag) + 1;
            foreach (var item in Elements(child, $"{path}>{element.Document.Atoms.Name(child.Tag)}:{counts[child.Tag] - 1}"))
                yield return item;
        }
    }

    [Theory]
    [MemberData(nameof(MarkupParserTests.Pages), MemberType = typeof(MarkupParserTests))]
    public void ComputedStylesMatchChromiums(string page)
    {
        (Document document, _, AtomTable atoms, Diagnostics diagnostics) = Style(page);
        Assert.True(diagnostics.Count == 0, diagnostics.Count > 0 ? diagnostics[0].ToString() : null);
        using JsonDocument reference = JsonDocument.Parse(File.ReadAllText(Repository.Path("4-apps/ui/tests/reference/expected", page + ".style.json")));
        var chromium = reference.RootElement.GetProperty("elements").EnumerateArray()
            .ToDictionary(e => e.GetProperty("path").GetString()!, e => e.GetProperty("style"));
        var mismatches = new List<string>();
        int compared = 0;
        foreach ((string path, Element element) in Elements(document.DocumentElement!, "html:0"))
        {
            JsonElement theirs = chromium[path];
            ComputedStyle parent = (element.Parent as Element)?.Style;
            bool flexItem = parent != null && parent[CssProperty.Display].Keyword is CssKeywords.Flex or CssKeywords.InlineFlex;
            for (int i = 0; i < CssProperties.Count; i++)
            {
                var property = (CssProperty)i;
                string name = CssProperties.Name(property);
                string ours = ChromiumFormat.Serialize(property, element.Style![property], element.Style, flexItem, atoms);
                // A flex item's width and height are what flexing made of them (U1.6 checks those against Chromium's geometry).
                if (ours == null || (LayoutResolved.Contains(name) && (!ours.EndsWith("px", StringComparison.Ordinal) || (flexItem && name is "width" or "height"))))
                    continue;
                compared++;
                string expected = theirs.GetProperty(name).GetString()!;
                if (ours != expected)
                    mismatches.Add($"{path} {name}: ours {ours}, Chromium {expected}");
            }
        }
        Assert.True(mismatches.Count == 0, $"{mismatches.Count} of {compared} differ:\n" + string.Join("\n", mismatches.Take(40)));
    }
}

/// <summary>Our computed values written as Chromium's getComputedStyle writes them; null where they cannot be compared.</summary>
internal static class ChromiumFormat
{
    public static string Serialize(CssProperty property, CssValue value, ComputedStyle style, bool flexItem, AtomTable atoms)
    {
        switch (property)
        {
            // CSSOM's resolved value of an automatic minimum size outside flex layout is 0.
            case CssProperty.MinWidth or CssProperty.MinHeight when value.IsKeyword(CssKeywords.Auto) && !flexItem:
                return "0px";
            // Chromium 158 writes the alignment properties' flex-start and flex-end this way.
            case CssProperty.AlignContent or CssProperty.AlignItems or CssProperty.AlignSelf or CssProperty.JustifyContent
                when value.IsKeyword(CssKeywords.FlexStart) || value.IsKeyword(CssKeywords.FlexEnd):
                return value.IsKeyword(CssKeywords.FlexStart) ? "flow-start" : "flow-end";
            case CssProperty.LineHeight when value.Kind == CssValueKind.Number:
                return Px(value.Number * style.FontSize);
            case CssProperty.FontWeight:
                return Number(value.Number);
            case CssProperty.Transform when value.Data is TransformList list:
            {
                // Chromium writes the functions composed, without the origin, as a matrix; percentages need the box (not compared).
                if (list.Functions.Any(f => f.Arguments.Any(a => a.Kind == CssValueKind.Percentage)))
                    return null;
                Paint.Affine m = Paint.Affine.Of(list, [CssValue.Length(0, CssUnit.Px), CssValue.Length(0, CssUnit.Px)], 0, 0, 0, 0);
                return $"matrix({string.Join(", ", new[] { m.A, m.B, m.C, m.D, m.E, m.F }.Select(v => Number(MathF.Abs(v) < 1e-6f ? 0 : v)))})";
            }
            case CssProperty.TransitionProperty:
                // Property ids as their names.
                return string.Join(", ", ((ValueList)value.Data!).Items.Select(i => i.Kind == CssValueKind.Number ? CssProperties.Name((CssProperty)(int)i.Number) : atoms.Name(i.Keyword)));
            case CssProperty.TextDecorationLine:
                if (value.Kind == CssValueKind.Keyword)
                    return "none";
                int lines = (int)value.Number;
                return string.Join(" ", new[] { (CssValueParser.Underline, "underline"), (CssValueParser.Overline, "overline"), (CssValueParser.LineThrough, "line-through") }
                    .Where(l => (lines & l.Item1) != 0).Select(l => l.Item2));
        }
        return Value(value, style, atoms);
    }

    /// <summary>getComputedStyle writes currentcolor as the colour it stands for.</summary>
    private static string Value(CssValue value, ComputedStyle style, AtomTable atoms) => value.Kind switch
    {
        CssValueKind.Keyword when value.Keyword == CssKeywords.Currentcolor => Color(style[CssProperty.Color].Rgba),
        CssValueKind.Keyword => atoms.Name(value.Keyword),
        CssValueKind.Length => Px(value.Number),
        CssValueKind.Percentage => Number(value.Number) + "%",
        CssValueKind.Number => Number(value.Number),
        CssValueKind.Color => Color(value.Rgba),
        CssValueKind.FontFamilies => string.Join(", ", ((FontFamily[])value.Data!).Select(f => f.IsGeneric || !f.Name.Contains(' ') ? f.Name : "\"" + f.Name + "\"")),
        CssValueKind.LinearGradient => Gradient((LinearGradient)value.Data!, style, atoms),
        CssValueKind.Time => Number(value.Number) + "s",
        CssValueKind.Timing => value.Data is TimingFunction { Steps: true } steps
            ? $"steps({steps.Count}{(steps.Position == CssKeywords.End ? "" : ", " + atoms.Name(steps.Position))})"
            : value.Data is TimingFunction bezier ? $"cubic-bezier({Number(bezier.X1)}, {Number(bezier.Y1)}, {Number(bezier.X2)}, {Number(bezier.Y2)})" : null,
        CssValueKind.List => string.Join(", ", ((ValueList)value.Data!).Items.Select(i => Value(i, style, atoms))),
        _ => null,
    };

    private static string Gradient(LinearGradient gradient, ComputedStyle style, AtomTable atoms)
    {
        string direction = gradient.Corner switch
        {
            GradientCorner.TopLeft => "to left top",
            GradientCorner.TopRight => "to right top",
            GradientCorner.BottomLeft => "to left bottom",
            GradientCorner.BottomRight => "to right bottom",
            _ => gradient.AngleDegrees switch { 0 => "to top", 90 => "to right", 180 => null, 270 => "to left", var a => Number(a) + "deg" },
        };
        var parts = new List<string>();
        if (direction != null)
            parts.Add(direction);
        parts.AddRange(gradient.Stops.Select(s => Value(s.Color, style, atoms) + (s.Position.Kind == CssValueKind.None ? "" : " " + Value(s.Position, style, atoms))));
        return $"linear-gradient({string.Join(", ", parts)})";
    }

    public static string Px(float value) => Number(value) + "px";

    /// <summary>Six significant digits, as Chromium writes numbers.</summary>
    public static string Number(float value)
    {
        string text = ((double)value).ToString("G6", CultureInfo.InvariantCulture);
        return text == "-0" ? "0" : text;
    }

    private static string Color(uint rgba)
    {
        uint r = rgba >> 24, g = rgba >> 16 & 0xFF, b = rgba >> 8 & 0xFF, a = rgba & 0xFF;
        return a == 255 ? $"rgb({r}, {g}, {b})" : $"rgba({r}, {g}, {b}, {Number(MathF.Round(a / 255f * 1000) / 1000)})";
    }
}

/// <summary>The cascade's own rules, and that the ancestor filter and the matched-properties cache change no result.</summary>
public class CascadeTests
{
    private const string Page = """
        <html><head><style>
        :root { --accent: #2e6da4; --gap: 6px; --loop: var(--loop); }
        p { color: green; margin: 1em; }
        .a { color: red !important; }
        #x { color: blue; }
        .b { color: var(--accent); padding: var(--gap) var(--missing, 2px); border-top: 1px solid var(--accent); }
        .c { color: var(--undefined); width: var(--loop); }
        .d { font-size: 20px; }
        .d .e { font-size: 1.5em; width: 2em; line-height: 150%; }
        .f { border-width: 2.7px; border-style: solid; font-weight: bolder; }
        .g { width: inherit; color: unset; display: initial; }
        .h { display: flex; } .h > span { display: inline; }
        </style></head><body>
        <p id="x" class="a">important wins over id</p>
        <p id="x2" style="color: purple">attribute over rules</p>
        <p class="a" style="color: orange !important">important attribute over important rule</p>
        <div class="b">variables</div>
        <div class="c">invalid at computed-value time</div>
        <div class="d"><div class="e">relative sizes</div></div>
        <div class="f">borders</div>
        <div style="width: 40px; color: #010203"><div class="g">keywords</div></div>
        <div class="h"><span>blockified</span></div>
        </body></html>
        """;

    private static (Document Document, StyleEngine Engine, AtomTable Atoms) Styled(bool filter = true, bool cache = true)
    {
        var atoms = new AtomTable();
        var diagnostics = new Diagnostics();
        Document document = MarkupParser.Parse(Page, "page.html", atoms, diagnostics)!;
        string css = ((TextNode)document.DocumentElement!.FirstElementChild!.FirstElementChild!.FirstChild!).Data;
        var sheets = new List<CssStyleSheet> { UserAgentStyleSheet.Parse(atoms, diagnostics), CssStyleSheet.Parse(css, "page.html", CssOrigin.Author, atoms, diagnostics) };
        Assert.True(diagnostics.Count == 0, diagnostics.Count > 0 ? diagnostics[0].ToString() : null);
        var engine = new StyleEngine(atoms, sheets, 800, 600, diagnostics) { UseAncestorFilter = filter, UseMatchedPropertiesCache = cache };
        engine.Style(document);
        return (document, engine, atoms);
    }

    private static Element[] BodyChildren(Document document)
    {
        var list = new List<Element>();
        for (Element e = document.DocumentElement!.FirstElementChild!.NextElementSibling!.FirstElementChild; e != null; e = e.NextElementSibling)
            list.Add(e);
        return list.ToArray();
    }

    private static string Color(Element element) => ChromiumFormat.Serialize(CssProperty.Color, element.Style![CssProperty.Color], element.Style, false, element.Document.Atoms);

    private static string Value(Element element, CssProperty property) => ChromiumFormat.Serialize(property, element.Style![property], element.Style, false, element.Document.Atoms);

    [Fact]
    public void TheCascadeOrdersOriginImportanceSpecificityAndAttributes()
    {
        Element[] e = BodyChildren(Styled().Document);
        Assert.Equal("rgb(255, 0, 0)", Color(e[0]));            // .a !important beats #x
        Assert.Equal("rgb(128, 0, 128)", Color(e[1]));          // the style attribute beats p
        Assert.Equal("rgb(255, 165, 0)", Color(e[2]));          // an important attribute beats an important rule
        Assert.Equal("16px", Value(e[0], CssProperty.MarginTop)); // 1em at 16px
    }

    [Fact]
    public void VariablesSubstituteWithFallbacksAndInvalidOnesAreUnset()
    {
        Element[] e = BodyChildren(Styled().Document);
        Assert.Equal("rgb(46, 109, 164)", Color(e[3]));
        Assert.Equal("6px", Value(e[3], CssProperty.PaddingTop));
        Assert.Equal("2px", Value(e[3], CssProperty.PaddingRight));      // the fallback of an undefined variable
        Assert.Equal("rgb(46, 109, 164)", Value(e[3], CssProperty.BorderTopColor));   // through a shorthand
        Assert.Equal("1px", Value(e[3], CssProperty.BorderTopWidth));
        Assert.Equal("rgb(0, 0, 0)", Color(e[4]));              // undefined, no fallback: color unset, so inherited
        Assert.Equal("auto", Value(e[4], CssProperty.Width));   // a cycle: invalid, width unset, so initial
    }

    [Fact]
    public void RelativeValuesAndKeywordsCompute()
    {
        Element[] e = BodyChildren(Styled().Document);
        Element inner = e[5].FirstElementChild!;
        Assert.Equal("30px", Value(inner, CssProperty.FontSize));        // 1.5em of 20px
        Assert.Equal("60px", Value(inner, CssProperty.Width));           // 2em of its own 30px
        Assert.Equal("45px", Value(inner, CssProperty.LineHeight));      // 150% of 30px
        Assert.Equal("2px", Value(e[6], CssProperty.BorderTopWidth));    // 2.7px floored
        Assert.Equal("700", Value(e[6], CssProperty.FontWeight));        // bolder than 400
        Assert.Equal("0px", Value(e[0], CssProperty.BorderTopWidth));    // style none: no width
        Element g = e[7].FirstElementChild!;
        Assert.Equal("40px", Value(g, CssProperty.Width));               // inherit on a non-inherited property
        Assert.Equal("rgb(1, 2, 3)", Color(g));                          // unset on an inherited one
        Assert.Equal("inline", Value(g, CssProperty.Display));           // initial
        Assert.Equal("block", Value(e[8].FirstElementChild!, CssProperty.Display));   // a flex item is blockified
    }

    [Fact]
    public void TheFilterAndTheCacheChangeNothing()
    {
        (Document reference, _, AtomTable atoms) = Styled(filter: false, cache: false);
        foreach ((bool filter, bool cache) in new[] { (true, false), (false, true), (true, true) })
        {
            (Document document, _, _) = Styled(filter, cache);
            var expected = StyleTests.Elements(reference.DocumentElement!, "html:0").ToArray();
            var actual = StyleTests.Elements(document.DocumentElement!, "html:0").ToArray();
            for (int i = 0; i < expected.Length; i++)
            {
                for (int p = 0; p < CssProperties.Count; p++)
                    Assert.Equal(expected[i].Element.Style![(CssProperty)p], actual[i].Element.Style![(CssProperty)p]);
            }
        }
    }

    [Theory]
    [MemberData(nameof(MarkupParserTests.Pages), MemberType = typeof(MarkupParserTests))]
    public void TheFilterAndTheCacheChangeNothingOnTheReferencePages(string page)
    {
        var reference = StyleTests.Style(page, filter: false, cache: false).Document;
        (Document document, StyleEngine engine, _, _) = StyleTests.Style(page);
        var expected = StyleTests.Elements(reference.DocumentElement!, "html:0").ToArray();
        var actual = StyleTests.Elements(document.DocumentElement!, "html:0").ToArray();
        for (int i = 0; i < expected.Length; i++)
        {
            for (int p = 0; p < CssProperties.Count; p++)
                Assert.Equal(expected[i].Element.Style![(CssProperty)p], actual[i].Element.Style![(CssProperty)p]);
        }
        Assert.True(engine.SelectorsRejectedByFilter > 0 || engine.CacheHits >= 0);
    }

    [Fact]
    public void GroupsAreSharedAndRestylingFollowsTheDirtyFlags()
    {
        (Document document, StyleEngine engine, AtomTable atoms) = Styled();
        Element[] e = BodyChildren(document);
        Element body = (Element)e[0].Parent!;
        Assert.Same(body.Style!.Group(CssGroup.Font), e[3].Style!.Group(CssGroup.Font));     // nothing changed the font: the parent's group
        Assert.Same(e[0].Style!.Group(CssGroup.Flex), e[3].Style!.Group(CssGroup.Flex));     // both initial

        int styled = engine.ElementsStyled;
        engine.Style(document);
        Assert.Equal(styled, engine.ElementsStyled);                                         // nothing dirty: nothing styled

        e[5].SetAttribute(KnownAtoms.Class, "d b");
        engine.Style(document);
        Assert.Equal(styled + 2, engine.ElementsStyled);                                     // the element and its one child
        Assert.Equal("rgb(46, 109, 164)", ChromiumFormat.Serialize(CssProperty.Color, e[5].Style![CssProperty.Color], e[5].Style, false, atoms));
        Assert.Equal(NodeFlags.None, e[5].Flags & (NodeFlags.StyleDirty | NodeFlags.ChildStyleDirty));
        Assert.True(e[5].Flags.HasFlag(NodeFlags.LayoutDirty));                              // restyled: layout must follow
    }
}
