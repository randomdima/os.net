namespace OsNet.Ui.Css
{
    /// <summary>
    /// The user-agent stylesheet (UI-Engine-Plan.md §4.4): the WHATWG HTML rendering section's rules (§15.3) for the
    /// elements U1 knows, in U1's subset. Lists render as blocks without markers (no list-item yet); form controls are U3's.
    /// </summary>
    public static class UserAgentStyleSheet
    {
        public const string Source = "(user agent)";

        public const string Text = """
            html, body, div, p, pre, blockquote, figure, figcaption, header, footer, nav, main, article, aside, section,
            h1, h2, h3, h4, h5, h6, ul, ol, li, hr { display: block; }
            head, title, meta, link, style, script, base { display: none; }
            [hidden] { display: none; }

            body { margin: 8px; }
            p, blockquote, figure, ul, ol, pre { margin-top: 1em; margin-bottom: 1em; }
            blockquote, figure { margin-left: 40px; margin-right: 40px; }
            ul, ol { padding-left: 40px; }

            h1 { font-size: 2em; margin-top: 0.67em; margin-bottom: 0.67em; }
            h2 { font-size: 1.5em; margin-top: 0.83em; margin-bottom: 0.83em; }
            h3 { font-size: 1.17em; margin-top: 1em; margin-bottom: 1em; }
            h4 { margin-top: 1.33em; margin-bottom: 1.33em; }
            h5 { font-size: 0.83em; margin-top: 1.67em; margin-bottom: 1.67em; }
            h6 { font-size: 0.67em; margin-top: 2.33em; margin-bottom: 2.33em; }
            h1, h2, h3, h4, h5, h6, b, strong { font-weight: bold; }
            b, strong { font-weight: bolder; }
            i, em { font-style: italic; }
            code, pre { font-family: monospace; }
            pre { white-space: pre; }
            small { font-size: smaller; }
            sub { vertical-align: sub; font-size: smaller; }
            sup { vertical-align: super; font-size: smaller; }
            u { text-decoration: underline; }
            s { text-decoration: line-through; }
            mark { background-color: yellow; color: black; }
            a[href] { color: #0000ee; text-decoration: underline; cursor: pointer; }
            :focus-visible { outline: 2px solid #101010; }
            hr { color: gray; border-style: inset; border-width: 1px; margin: 0.5em auto; }
            img { overflow: clip; }
            """;

        public static CssStyleSheet Parse(AtomTable atoms, Diagnostics diagnostics) => CssStyleSheet.Parse(Text, Source, CssOrigin.UserAgent, atoms, diagnostics);
    }
}
