using AngleSharp;
using AngleSharp.Css;
using AngleSharp.Css.Dom;
using AngleSharp.Css.Parser;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using HtmlSpike;
using Mini = HtmlSpike.Mini;

// htmlspike [SCALE] [ITERATIONS] [parse|text|style|layout [FONTDIR]]: the U1 spike's document and style workloads
// (UI-Plan.md §3.2); with a mode, only the engine's stage (UI-Engine-Plan.md U1.1-U1.7).
int scale = args.Length > 0 ? int.Parse(args[0]) : 4;
int iterations = args.Length > 1 ? int.Parse(args[1]) : 9;
const string P = "htmlspike";

var corpus = new Corpus(scale);
Console.WriteLine($"{P}: {corpus.ElementCount} elements, {corpus.RuleCount} rules, html {corpus.Html.Length / 1024} KiB, " +
                  $"css {corpus.Css.Length / 1024} KiB, {Environment.ProcessorCount} CPUs");

if (args.Length > 3 && args[2] == "page")
{
    // The page as a file with its stylesheet, for htmlview (Interaction-Plan.md U3.0's change measurements).
    File.WriteAllText(args[3], "<!DOCTYPE html>" + corpus.Html);
    Console.WriteLine($"{P}: page written to {args[3]}");
    return 0;
}

if (args.Length > 2 && args[2] == "parse")
{
    Bench.Run(P, "mini.parse_html", iterations, () => Mini.HtmlParser.Parse(corpus.Html, new Mini.Atoms()).ElementCount);
    Bench.Run(P, "ui.parse_html", iterations, () =>
    {
        var diagnostics = new OsNet.Ui.Diagnostics();
        OsNet.Ui.Dom.Document parsed = OsNet.Ui.Parsing.MarkupParser.Parse(corpus.Html, "corpus", new OsNet.Ui.AtomTable(), diagnostics);
        return parsed != null ? diagnostics.Count : throw new InvalidOperationException(diagnostics[0].ToString());
    });
    return 0;
}

if (args.Length > 2 && args[2] == "text")
{
    // The FontSpike's workload: 100 paragraphs of 100 characters, shaped cold (no cache), in Liberation Sans.
    string fonts = args.Length > 3 ? args[3] : Path.Combine(AppContext.BaseDirectory, "../../../../../../third_party/fonts/liberation");
    var errors = new List<string>();
    OsNet.Ui.Text.FontSet set = OsNet.Ui.Text.FontSet.Load(fonts, errors);
    OsNet.Ui.Text.Font sans = set.Match(["sans-serif"], 400, false).Font;
    var random = new Random(7);
    string[] words = ["display", "settings", "network", "window", "panel", "AVA", "Typography", "office", "refresh", "light", "Wave", "To"];
    var paragraphs = new string[100];
    for (int p = 0; p < paragraphs.Length; p++)
    {
        var text = new System.Text.StringBuilder();
        while (text.Length < 100)
            text.Append(words[random.Next(words.Length)]).Append(' ');
        paragraphs[p] = text.ToString(0, 100);
    }
    var glyphs = new List<OsNet.Ui.Text.ShapedGlyph>(128);
    Bench.Run(P, "ui.shape_10k_chars", iterations, () =>
    {
        long sum = 0;
        foreach (string paragraph in paragraphs)
        {
            OsNet.Ui.Text.Shaper.Shape(sans, paragraph, glyphs);
            sum += glyphs.Count;
        }
        return sum;
    });
    var breaks = new List<OsNet.Ui.Text.BreakOpportunity>(64);
    Bench.Run(P, "ui.break_10k_chars", iterations, () =>
    {
        long sum = 0;
        foreach (string paragraph in paragraphs)
        {
            OsNet.Ui.Text.LineBreaker.FindBreaks(paragraph, breaks);
            sum += breaks.Count;
        }
        return sum;
    });
    var rasterizer = new OsNet.Ui.Text.GlyphRasterizer();
    Bench.Run(P, "ui.rasterize_94_glyphs_16px", iterations, () =>
    {
        long sum = 0;
        for (char c = '!'; c <= '~'; c++)
            sum += rasterizer.Rasterize(sans, sans.GlyphFor(c), 16)?.Width ?? 0;
        return sum;
    });
    return 0;
}

if (args.Length > 2 && args[2] == "layout")
{
    // Layout and paint of the styled page at 1280x800 (UI-Engine-Plan.md U1.5-U1.7); fonts as in "text".
    string fonts = args.Length > 3 ? args[3] : Path.Combine(AppContext.BaseDirectory, "../../../../../../third_party/fonts/liberation");
    var layoutAtoms = new OsNet.Ui.AtomTable();
    var layoutDiagnostics = new OsNet.Ui.Diagnostics();
    OsNet.Ui.Dom.Document page = OsNet.Ui.Parsing.MarkupParser.Parse(corpus.Html, "corpus", layoutAtoms, layoutDiagnostics);
    var layoutSheets = new List<OsNet.Ui.Css.CssStyleSheet>
    {
        OsNet.Ui.Css.UserAgentStyleSheet.Parse(layoutAtoms, layoutDiagnostics),
        OsNet.Ui.Css.CssStyleSheet.Parse(corpus.Css, "corpus", OsNet.Ui.Css.CssOrigin.Author, layoutAtoms, layoutDiagnostics),
    };
    new OsNet.Ui.Style.StyleEngine(layoutAtoms, layoutSheets, 1280, 800, layoutDiagnostics).Style(page);
    var pageLayout = new OsNet.Ui.Layout.LayoutEngine(OsNet.Ui.Text.TextPort.Load(fonts), layoutDiagnostics);
    Bench.Run(P, "ui.layout", iterations, () =>
    {
        pageLayout.Layout(page, 1280, 800);
        return pageLayout.Root.Height;
    });
    var displayList = new OsNet.Ui.Paint.DisplayList();
    var painter = new OsNet.Ui.Paint.Painter(pageLayout);
    Bench.Run(P, "ui.paint", iterations, () =>
    {
        painter.Paint(displayList);
        return displayList.Commands.Count;
    });
    Console.WriteLine($"{P}: {displayList.Commands.Count} commands, {displayList.Glyphs.Count} glyphs, {displayList.Partitions.Count} partitions, layoutDiagnostics {layoutDiagnostics.Count}");
    return 0;
}

if (args.Length > 2 && args[2] == "style")
{
    var uiAtoms = new OsNet.Ui.AtomTable();
    var uiDiagnostics = new OsNet.Ui.Diagnostics();
    OsNet.Ui.Dom.Document uiDocument = OsNet.Ui.Parsing.MarkupParser.Parse(corpus.Html, "corpus", uiAtoms, uiDiagnostics);
    OsNet.Ui.Css.CssStyleSheet authored = null;
    Bench.Run(P, "ui.parse_css", iterations, () =>
    {
        authored = OsNet.Ui.Css.CssStyleSheet.Parse(corpus.Css, "corpus", OsNet.Ui.Css.CssOrigin.Author, uiAtoms, new OsNet.Ui.Diagnostics());
        return authored.Rules.Length;
    });
    var sheets = new List<OsNet.Ui.Css.CssStyleSheet> { OsNet.Ui.Css.UserAgentStyleSheet.Parse(uiAtoms, uiDiagnostics), authored };
    var uiEngine = new OsNet.Ui.Style.StyleEngine(uiAtoms, sheets, 1280, 800, uiDiagnostics);
    Bench.Run(P, "ui.style_all", iterations, () =>
    {
        uiEngine.SetViewport(1280, 800, uiDocument);        // every element dirty, the cache empty: a cold pass
        int before = uiEngine.ElementsStyled;
        uiEngine.Style(uiDocument);
        return uiEngine.ElementsStyled - before;
    });
    Console.WriteLine($"{P}: ui filter rejected {uiEngine.SelectorsRejectedByFilter}, matched {uiEngine.SelectorsMatched}, cache hits {uiEngine.CacheHits}");
    OsNet.Ui.Dom.Element toggle = null;
    var pending = new Stack<OsNet.Ui.Dom.Element>();
    pending.Push(uiDocument.DocumentElement);
    while (toggle == null && pending.Count > 0)
    {
        OsNet.Ui.Dom.Element element = pending.Pop();
        if (element.Id == uiAtoms.Find(corpus.ToggleId))
            toggle = element;
        for (OsNet.Ui.Dom.Element child = element.FirstElementChild; child != null; child = child.NextElementSibling)
            pending.Push(child);
    }
    string classes = toggle.GetAttribute(OsNet.Ui.KnownAtoms.Class) ?? "";
    bool uiToggled = false;
    Bench.Run(P, "ui.restyle_subtree", iterations, () =>
    {
        uiToggled = !uiToggled;
        toggle.SetAttribute(OsNet.Ui.KnownAtoms.Class, uiToggled ? classes + " active" : classes);
        int before = uiEngine.ElementsStyled;
        uiEngine.Style(uiDocument);
        return uiEngine.ElementsStyled - before;
    });
    Console.WriteLine($"{P}: ui diagnostics {uiDiagnostics.Count}");
    return 0;
}

// AngleSharp: parsing only, then the stylesheet alone, then a document with CSS enabled and every element's computed style.
var htmlParser = new HtmlParser();
Bench.Run(P, "anglesharp.parse_html", iterations, () => htmlParser.ParseDocument(corpus.Html).All.Length);
var cssParser = new CssParser();
Bench.Run(P, "anglesharp.parse_css", iterations, () => cssParser.ParseStyleSheet(corpus.Css).Rules.Length);

var context = BrowsingContext.New(Configuration.Default.WithCss());
IDocument document = context.OpenAsync(r => r.Content(corpus.Html)).GetAwaiter().GetResult();
IElement[] all = document.All.ToArray();
Bench.Run(P, "anglesharp.compute_all", Math.Min(iterations, 3), () =>
{
    long sum = 0;
    foreach (IElement e in all)
        sum += document.DefaultView.GetComputedStyle(e).GetPropertyValue("color").Length;
    return sum;
});
IElement toggled = document.GetElementById(corpus.ToggleId);
IElement[] subtree = toggled.QuerySelectorAll("*").Prepend(toggled).ToArray();
Bench.Run(P, "anglesharp.restyle_subtree", Math.Min(iterations, 3), () =>
{
    toggled.ClassList.Toggle("active");
    long sum = 0;
    foreach (IElement e in subtree)
        sum += document.DefaultView.GetComputedStyle(e).GetPropertyValue("color").Length;
    return sum;
});
Console.WriteLine($"{P}: anglesharp restyle covers {subtree.Length} elements");
// The same through the cascade that reuses the parent's result (one level per element instead of the whole ancestor chain).
var styles = document.DefaultView.GetStyleCollection(context.GetService<AngleSharp.Css.IRenderDevice>() ?? new AngleSharp.Css.DefaultRenderDevice());
long WalkWithParent(IElement e, ICssStyleDeclaration parent)
{
    ICssStyleDeclaration declarations = styles.ComputeDeclarationsWithParent(e, parent);
    long sum = declarations.GetPropertyValue("color").Length;
    foreach (IElement child in e.Children)
        sum += WalkWithParent(child, declarations);
    return sum;
}
Bench.Run(P, "anglesharp.compute_all_with_parent", Math.Min(iterations, 5), () => WalkWithParent(document.DocumentElement, null));
ICssStyleDeclaration toggledParent = styles.ComputeDeclarations(toggled.ParentElement);
Bench.Run(P, "anglesharp.restyle_subtree_with_parent", Math.Min(iterations, 5), () =>
{
    toggled.ClassList.Toggle("active");
    return WalkWithParent(toggled, toggledParent);
});


// The prototype: strict parser, sealed DOM, typed declarations, rules bucketed by atom, style sharing.
Mini.Atoms atoms = null;
Mini.Document mini = null;
Bench.Run(P, "mini.parse_html", iterations, () =>
{
    atoms = new Mini.Atoms();
    mini = Mini.HtmlParser.Parse(corpus.Html, atoms);
    return mini.ElementCount;
});
Mini.StyleSheet sheet = null;
Bench.Run(P, "mini.parse_css", iterations, () =>
{
    sheet = Mini.StyleSheet.Parse(mini.StyleText, atoms);
    sheet.BuildIndex(atoms.Count);
    return sheet.Selectors.Count;
});
var engine = new Mini.StyleEngine(sheet, atoms.Get("inline"), atoms.Count + 1);
int active = atoms.Get("active");
Mini.Element target = Mini.StyleEngine.Find(mini.Root, atoms.Get(corpus.ToggleId));
int[] targetClasses = target.Classes;
foreach (bool filter in new[] { false, true })
{
    engine.UseAncestorFilter = filter;
    target.Classes = targetClasses;
    string variant = filter ? "mini.filtered" : "mini";
    Bench.Run(P, variant + ".compute_all", iterations, () =>
    {
        engine.Shared = engine.Computed = engine.MatchedRules = 0;
        engine.StyleTree(mini.Root);
        return Mini.StyleEngine.Checksum(mini.Root);
    });
    Console.WriteLine($"{P}: {variant} computed {engine.Computed}, shared {engine.Shared}, " +
                      $"{(double)engine.MatchedRules / Math.Max(1, engine.Computed):0.0} rules matched per computed style");
    Bench.Run(P, variant + ".restyle_subtree", iterations, () =>
    {
        target.Classes = target.HasClass(active) ? target.Classes.Where(c => c != active).ToArray() : [.. target.Classes, active];
        engine.Restyle(target);
        return Mini.StyleEngine.Checksum(target);
    });
}
Console.WriteLine($"{P}: done, {GC.CollectionCount(0)} gen0 / {GC.CollectionCount(2)} gen2 collections");
return 0;
