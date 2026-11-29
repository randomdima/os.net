using System;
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
                Anchor = Focus = _value.Length;
                Element.MarkDirty(NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
            }
        }

        /// <summary>A checkbox's or radio button's checkedness. Setting it fires no event, as in HTML; checking a radio button unchecks the others of its name.</summary>
        public bool Checked
        {
            get => (Element.State & ElementState.Checked) != 0;
            set
            {
                if (Checked == value)
                    return;
                SetChecked(Element, value);
                if (value && Kind == ControlKind.Radio && Element.GetAttribute(KnownAtoms.Name) is { Length: > 0 } name && Element.Document.DocumentElement is { } root)
                    UncheckGroup(root, Element, name);
            }
        }

        private static void UncheckGroup(Element e, Element keep, string group)
        {
            if (e != keep && Of(e) is { Kind: ControlKind.Radio, Checked: true } other && e.GetAttribute(KnownAtoms.Name) == group)
                SetChecked(other.Element, false);
            for (Element child = e.FirstElementChild; child != null; child = child.NextElementSibling)
                UncheckGroup(child, keep, group);
        }

        private static void SetChecked(Element element, bool on)
        {
            if (!element.SetState(ElementState.Checked, on))
                return;
            element.Document.StateChanged(element, ElementState.Checked);
            element.MarkDirty(NodeFlags.PaintDirty);                 // its mark, whatever the selectors say
        }

        // ---- editing (Interaction-Plan.md §4.7, U3.5): a selection from an anchor to a focus, in UTF-16 positions ----

        /// <summary>Where a selection started; the caret is at <see cref="Focus"/>, and they are equal when nothing is selected.</summary>
        public int Anchor { get; private set; }
        public int Focus { get; private set; }

        public int SelectionStart => System.Math.Min(Anchor, Focus);
        public int SelectionEnd => System.Math.Max(Anchor, Focus);
        public bool HasSelection => Anchor != Focus;
        public string SelectedText => _value[SelectionStart..SelectionEnd];

        /// <summary>Whether the blinking caret is drawn now (Interaction's timer turns it on and off).</summary>
        public bool CaretVisible { get; internal set; } = true;

        /// <summary>A field's text moved left by this many pixels so the caret shows; the painter keeps it so when <see cref="RevealCaret"/>.</summary>
        public int ScrollX { get; internal set; }

        /// <summary>The painter should move the text so the caret shows (after an edit or a caret move).</summary>
        public bool RevealCaret { get; internal set; }

        /// <summary>Puts the caret at <paramref name="position"/>, or moves the selection's focus there with <paramref name="extend"/>.</summary>
        public void Select(int position, bool extend = false)
        {
            Focus = System.Math.Clamp(SnapToCharacter(position), 0, _value.Length);
            if (!extend)
                Anchor = Focus;
            Changed();
        }

        public void SelectRange(int anchor, int focus)
        {
            Anchor = System.Math.Clamp(SnapToCharacter(anchor), 0, _value.Length);
            Focus = System.Math.Clamp(SnapToCharacter(focus), 0, _value.Length);
            Changed();
        }

        /// <summary>Replaces the selection with <paramref name="text"/> (a field drops line breaks), the caret after it.</summary>
        public void Insert(string text)
        {
            if (Kind == ControlKind.TextField)
                text = text.Replace("\r", "").Replace("\n", "");
            int start = SelectionStart;
            _value = string.Concat(_value.AsSpan(0, start), text, _value.AsSpan(SelectionEnd));
            Anchor = Focus = start + text.Length;
            Element.MarkDirty(NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
            Changed();
        }

        /// <summary>Deletes the selection, or the character before (<paramref name="forward"/> false) or after the caret; false when there was nothing.</summary>
        public bool Delete(bool forward, bool word = false)
        {
            if (!HasSelection)
            {
                int to = forward ? (word ? NextWord(Focus) : NextCharacter(Focus)) : (word ? PreviousWord(Focus) : PreviousCharacter(Focus));
                if (to == Focus)
                    return false;
                Anchor = to;
            }
            Insert("");
            return true;
        }

        /// <summary>The position one character (a surrogate pair counted as one) after or before <paramref name="position"/>.</summary>
        public int NextCharacter(int position) => position >= _value.Length ? _value.Length
            : position + (char.IsHighSurrogate(_value[position]) && position + 1 < _value.Length ? 2 : 1);

        public int PreviousCharacter(int position) => position <= 0 ? 0
            : position - (position >= 2 && char.IsLowSurrogate(_value[position - 1]) && char.IsHighSurrogate(_value[position - 2]) ? 2 : 1);

        /// <summary>
        /// The end of the next word: past spaces and punctuation, then past letters and digits. Word boundaries are this simple
        /// rule, not UAX 29 (Interaction-Plan.md §8).
        /// </summary>
        public int NextWord(int position)
        {
            while (position < _value.Length && !IsWordCharacter(_value[position]))
                position++;
            while (position < _value.Length && IsWordCharacter(_value[position]))
                position++;
            return position;
        }

        public int PreviousWord(int position)
        {
            while (position > 0 && !IsWordCharacter(_value[position - 1]))
                position--;
            while (position > 0 && IsWordCharacter(_value[position - 1]))
                position--;
            return position;
        }

        /// <summary>The word around <paramref name="position"/> (for a double click): its start and end, or the run of other characters there.</summary>
        public (int Start, int End) WordAt(int position)
        {
            position = System.Math.Clamp(position, 0, _value.Length);
            bool word = position < _value.Length ? IsWordCharacter(_value[position]) : position > 0 && IsWordCharacter(_value[position - 1]);
            int start = position, end = position;
            while (start > 0 && IsWordCharacter(_value[start - 1]) == word)
                start--;
            while (end < _value.Length && IsWordCharacter(_value[end]) == word)
                end++;
            return (start, end);
        }

        /// <summary>The start and end of the line <paramref name="position"/> is on: the whole value in a field, between line breaks in a text area.</summary>
        public (int Start, int End) LineAt(int position)
        {
            if (Kind != ControlKind.TextArea)
                return (0, _value.Length);
            int start = position > 0 ? _value.LastIndexOf('\n', position - 1) + 1 : 0;
            int end = _value.IndexOf('\n', position);
            return (start, end < 0 ? _value.Length : end);
        }

        private static bool IsWordCharacter(char c) => char.IsLetterOrDigit(c) || c == '_' || char.IsSurrogate(c);

        private int SnapToCharacter(int position)
            => position > 0 && position < _value.Length && char.IsLowSurrogate(_value[position]) && char.IsHighSurrogate(_value[position - 1]) ? position - 1 : position;

        /// <summary>The selection or caret moved: show the caret at once, keep it in view, repaint.</summary>
        private void Changed()
        {
            CaretVisible = true;
            RevealCaret = true;
            Element.MarkDirty(NodeFlags.PaintDirty);
        }

        public bool IsText => Kind is ControlKind.TextField or ControlKind.TextArea;

        /// <summary>A text control shows its placeholder while it holds nothing.</summary>
        public bool ShowsPlaceholder => IsText && _value.Length == 0 && Placeholder != null;

        public string Placeholder => Element.GetAttribute(Element.Document.Atoms.Intern("placeholder"));

        /// <summary>The <c>disabled</c> attribute: no focus, no activation, <c>:disabled</c>.</summary>
        public bool Disabled => Element.GetAttribute(Element.Document.Atoms.Intern("disabled")) != null;

        /// <summary>The element's control, made on first use; null for an element that is not one.</summary>
        public static FormControl Of(Element element)
        {
            if (element.ControlState != null)
                return element.ControlState;
            ControlKind kind = KindOf(element);
            return kind == ControlKind.None ? null : element.ControlState = new FormControl(element, kind);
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
