using System.Text;

namespace HtmlSpike;

/// <summary>A deterministic page shaped like an OS UI (panels, cards, rows, buttons, text) and its stylesheet.</summary>
/// <remarks>The markup is the strict subset UI-Plan.md §4.6 assumes: quoted attributes, explicit end tags, no entities.</remarks>
sealed class Corpus
{
    public const int ClassCount = 60;
    public readonly string Html;
    public readonly string Css;
    public readonly int ElementCount;
    public readonly int RuleCount;
    /// <summary>The id of the element whose class the restyle workload toggles; it has a few hundred descendants.</summary>
    public readonly string ToggleId;

    static readonly string[] Words =
    [
        "system", "network", "storage", "apps", "running", "stopped", "memory", "cpu", "display", "settings",
        "update", "terminal", "files", "kernel", "service", "device", "status", "online", "idle", "queue",
    ];

    static readonly string[] Properties =
    [
        "color: #{0:x6}", "background-color: #{0:x6}", "padding: {1}px {2}px", "margin: {1}px", "font-size: {3}px",
        "border: 1px solid #{0:x6}", "border-radius: {1}px", "display: block", "display: inline-block", "display: flex",
        "font-weight: bold", "line-height: 1.4", "width: {4}px", "height: {5}px", "opacity: 0.9", "text-align: center",
        "flex-direction: column", "gap: {1}px", "white-space: nowrap", "overflow: hidden", "position: relative",
        "--accent: #{0:x6}", "color: var(--accent)",
    ];

    public Corpus(int scale)
    {
        var random = new Random(42);
        var html = new StringBuilder();
        int elements = 0;
        html.Append("<html><head><title>spike</title></head><body>");
        int toggle = scale / 2;
        for (int panel = 0; panel < 4 * scale; panel++)
        {
            string id = panel == toggle ? " id=\"toggle\"" : random.Next(20) == 0 ? $" id=\"p{panel}\"" : "";
            html.Append($"<section class=\"panel c{random.Next(ClassCount)}\"{id}><header class=\"title c{random.Next(ClassCount)}\">");
            AppendWords(html, random, 3);
            html.Append("</header>");
            elements += 2;
            for (int card = 0; card < 8; card++)
            {
                html.Append($"<div class=\"card c{random.Next(ClassCount)} c{random.Next(ClassCount)}\"><ul class=\"rows\">");
                elements += 2;
                for (int row = 0; row < 6; row++)
                {
                    html.Append($"<li class=\"row c{random.Next(ClassCount)}\"><span class=\"label\">");
                    AppendWords(html, random, 2);
                    html.Append($"</span><span class=\"value c{random.Next(ClassCount)}\">");
                    AppendWords(html, random, 1);
                    html.Append("</span></li>");
                    elements += 3;
                }
                html.Append($"</ul><p class=\"text\">");
                AppendWords(html, random, 24);
                html.Append($"</p><a class=\"button c{random.Next(ClassCount)}\" href=\"#\">");
                AppendWords(html, random, 1);
                html.Append("</a></div>");
                elements += 2;
            }
            html.Append("</section>");
        }
        html.Append("</body></html>");
        Html = html.ToString();
        ElementCount = elements + 4;
        ToggleId = "toggle";

        var css = new StringBuilder();
        int rules = 0;
        void Rule(string selector)
        {
            css.Append(selector).Append(" { ");
            int count = 1 + random.Next(4);
            for (int i = 0; i < count; i++)
                css.AppendFormat(Properties[random.Next(Properties.Length)], random.Next(0x1000000), random.Next(2, 16),
                    random.Next(2, 24), random.Next(11, 24), random.Next(40, 400), random.Next(16, 120)).Append("; ");
            css.Append("}\n");
            rules++;
        }
        Rule("body"); Rule("section"); Rule("header"); Rule("ul"); Rule("li"); Rule("p"); Rule("a"); Rule("span");
        Rule(".panel"); Rule(".card"); Rule(".row"); Rule(".label"); Rule(".value"); Rule(".button"); Rule(".text");
        for (int i = 0; i < ClassCount; i++)
        {
            Rule($".c{i}");
            Rule($".card.c{i}");
            Rule($".panel.c{i} .label");
            Rule($"li.c{i} > span");
            Rule($".c{random.Next(ClassCount)} .c{i}");
        }
        for (int i = 0; i < 20; i++)
            Rule($"#p{random.Next(4 * scale)} .card");
        Rule(".active .card"); Rule(".active .row > .value"); Rule(".active header"); Rule("section.active");
        Rule("li:first-child"); Rule("ul > li:first-child .label");
        Css = css.ToString();
        RuleCount = rules;

        Html = Html.Replace("<head><title>spike</title></head>", $"<head><title>spike</title><style>{Css}</style></head>");
    }

    static void AppendWords(StringBuilder html, Random random, int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (i > 0)
                html.Append(' ');
            html.Append(Words[random.Next(Words.Length)]);
        }
    }
}
