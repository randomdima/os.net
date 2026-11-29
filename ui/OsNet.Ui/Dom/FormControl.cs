namespace OsNet.Ui.Dom
{
    /// <summary>What a form control is (Interaction-Plan.md §3.4, U3.4).</summary>
    public enum ControlKind : byte
    {
        None,

        /// <summary>A single-line text field: <c>input</c> of type text (the default), search, email, url, tel, password or number.</summary>
        TextField,
        TextArea,
        Checkbox,
        Radio,

        /// <summary><c>input</c> of type button, submit or reset: its value is its label.</summary>
        InputButton,

        /// <summary><c>input type=hidden</c>: no box, nothing to do.</summary>
        Hidden,
    }

    /// <summary>
    /// A form control's own state, apart from its attributes (HTML §4.10): the value it holds and whether it is checked.
    /// They start from the <c>value</c> (or a text area's text) and <c>checked</c> attributes and then follow the person,
    /// as HTML's dirty value and dirty checkedness do. The behaviour object of U1.9's registry idea, kept on the element.
    /// </summary>
    public sealed class FormControl
    {
        private string _value;

        private FormControl(Element element, ControlKind kind)
        {
            Element = element;
            Kind = kind;
            Document document = element.Document;
            _value = kind == ControlKind.TextArea ? TextOf(element) : element.GetAttribute(document.Atoms.Intern("value")) ?? (kind is ControlKind.Checkbox or ControlKind.Radio ? "on" : "");
            if (kind is ControlKind.Checkbox or ControlKind.Radio && element.GetAttribute(document.Atoms.Intern("checked")) != null)
                element.SetState(ElementState.Checked, true);
        }

        public Element Element { get; }
        public ControlKind Kind { get; }

        public string Value
        {
            get => _value;
            set
            {
                _value = value ?? "";
                Element.MarkDirty(NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
            }
        }

        public bool Checked => (Element.State & ElementState.Checked) != 0;

        public bool IsText => Kind is ControlKind.TextField or ControlKind.TextArea;

        /// <summary>A text control shows its placeholder while it holds nothing.</summary>
        public bool ShowsPlaceholder => IsText && _value.Length == 0 && Placeholder != null;

        public string Placeholder => Element.GetAttribute(Element.Document.Atoms.Intern("placeholder"));

        /// <summary>The <c>disabled</c> attribute: no focus, no activation, <c>:disabled</c>.</summary>
        public bool Disabled => Element.GetAttribute(Element.Document.Atoms.Intern("disabled")) != null;

        /// <summary>The element's control, made on first use; null for an element that is not one.</summary>
        public static FormControl Of(Element element)
        {
            if (element.Control != null)
                return element.Control;
            ControlKind kind = KindOf(element);
            return kind == ControlKind.None ? null : element.Control = new FormControl(element, kind);
        }

        public static ControlKind KindOf(Element element)
        {
            if (element.Tag == KnownAtoms.Textarea)
                return ControlKind.TextArea;
            if (element.Tag != KnownAtoms.Input)
                return ControlKind.None;
            return element.GetAttribute(KnownAtoms.Type)?.ToLowerInvariant() switch
            {
                "checkbox" => ControlKind.Checkbox,
                "radio" => ControlKind.Radio,
                "button" or "submit" or "reset" => ControlKind.InputButton,
                "hidden" => ControlKind.Hidden,
                _ => ControlKind.TextField,
            };
        }

        /// <summary>Makes every control of the document, so the <c>checked</c> attributes are in the state before the first style.</summary>
        public static void Initialize(Document document)
        {
            if (document.DocumentElement != null)
                Visit(document.DocumentElement);

            static void Visit(Element element)
            {
                Of(element);
                for (Element child = element.FirstElementChild; child != null; child = child.NextElementSibling)
                    Visit(child);
            }
        }

        private static string TextOf(Element element)
        {
            var text = new System.Text.StringBuilder();
            for (Node child = element.FirstChild; child != null; child = child.NextSibling)
            {
                if (child is TextNode node)
                    text.Append(node.Data);
            }
            string value = text.ToString();
            return value.StartsWith('\n') ? value[1..] : value;         // HTML drops a text area's first newline
        }
    }
}
