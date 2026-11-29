namespace OsNet.Ui
{
    /// <summary>
    /// The names every <see cref="AtomTable"/> starts with, so their atoms are the same constants everywhere: the elements
    /// the engine knows, then the attributes it reads. <see cref="Names"/> and the constants must stay in the same order
    /// (a test checks).
    /// </summary>
    public static class KnownAtoms
    {
        // Elements: the document's structure, text-level semantics, and what U1's pages use.
        public const int Html = 0, Head = 1, Body = 2, Title = 3, Meta = 4, Link = 5, Style = 6, Script = 7, Base = 8;
        public const int Div = 9, Span = 10, P = 11, A = 12, B = 13, I = 14, Strong = 15, Em = 16, Code = 17, Pre = 18;
        public const int Br = 19, Hr = 20, Img = 21, H1 = 22, H2 = 23, H3 = 24, H4 = 25, H5 = 26, H6 = 27;
        public const int Ul = 28, Ol = 29, Li = 30, Section = 31, Header = 32, Footer = 33, Nav = 34, Main = 35, Article = 36, Aside = 37;
        public const int Small = 38, Sub = 39, Sup = 40, U = 41, S = 42, Mark = 43, Label = 44, Button = 45, Input = 46, Textarea = 47;
        public const int Area = 48, Col = 49, Embed = 50, Source = 51, Track = 52, Wbr = 53, Blockquote = 54, Figure = 55, Figcaption = 56;

        /// <summary>The first atom that is not an element name.</summary>
        public const int FirstAttribute = 57;

        // Attributes; the style attribute is the style element's atom, as one name is one atom.
        public const int Id = 57, Class = 58, Href = 59, Src = 60, Rel = 61, Type = 62, Name = 63, Alt = 64;
        public const int Width = 65, Height = 66, Lang = 67, Content = 68, Charset = 69;

        /// <summary>How many there are: <see cref="Css.CssKeywords"/> come next.</summary>
        public const int Count = 70;

        public static readonly string[] Names =
        [
            "html", "head", "body", "title", "meta", "link", "style", "script", "base",
            "div", "span", "p", "a", "b", "i", "strong", "em", "code", "pre",
            "br", "hr", "img", "h1", "h2", "h3", "h4", "h5", "h6",
            "ul", "ol", "li", "section", "header", "footer", "nav", "main", "article", "aside",
            "small", "sub", "sup", "u", "s", "mark", "label", "button", "input", "textarea",
            "area", "col", "embed", "source", "track", "wbr", "blockquote", "figure", "figcaption",
            "id", "class", "href", "src", "rel", "type", "name", "alt",
            "width", "height", "lang", "content", "charset",
        ];

        public static bool IsKnownElement(int atom) => atom >= 0 && atom < FirstAttribute;

        /// <summary>HTML's void elements: no content and no end tag.</summary>
        public static bool IsVoid(int atom) => atom is Meta or Link or Base or Br or Hr or Img or Input or Area or Col or Embed or Source or Track or Wbr;
    }
}
