using System;

namespace OsNet.Ui.Dom
{
    /// <summary>
    /// What interaction makes true of an element (Interaction-Plan.md §4.2): read by the interactive pseudo-classes, set by
    /// input routing and behaviours, never through the document's API.
    /// </summary>
    [Flags]
    public enum ElementState : byte
    {
        None = 0,

        /// <summary>The pointer is over it or a descendant: <c>:hover</c>.</summary>
        Hover = 1,

        /// <summary>It, or a descendant, is being activated (a button held down on it): <c>:active</c>.</summary>
        Active = 2,
        Focus = 4,

        /// <summary>Focused, and the focus should show (moved by the keyboard): <c>:focus-visible</c>.</summary>
        FocusVisible = 8,

        /// <summary>It or a descendant has the focus: <c>:focus-within</c>.</summary>
        FocusWithin = 16,

        /// <summary>The document's URL fragment names it: <c>:target</c>.</summary>
        Target = 32,

        /// <summary>A checkbox or radio button that is checked: <c>:checked</c>.</summary>
        Checked = 64,
    }

    /// <summary>
    /// An element: its tag, and its attributes as atom names with string values (UI-Engine-Plan.md §4.2). The id and the
    /// classes are kept as atoms too, since selectors match on them.
    /// </summary>
    /// <remarks>
    /// Attributes live in two small parallel arrays in the order set: elements have few, and a linear scan of ints beats
    /// any map at that size. Behaviour beyond styling (what an image loads) lives in behaviour objects found by tag (U1.9),
    /// not in subclasses.
    /// </remarks>
    public sealed partial class Element : ParentNode
    {
        private static readonly int[] NoClasses = [];

        private int[] _names = [];
        private string[] _values = [];
        private int _count;

        internal Element(Document document, int tag) : base(document) => Tag = tag;

        public int Tag { get; }

        /// <summary>The computed style, set by the style engine; null before the first style pass.</summary>
        public Style.ComputedStyle Style { get; internal set; }

        /// <summary>The style attribute's declarations as last parsed, and the text they came from (re-parsed when it changes).</summary>
        internal Css.CssDeclaration[] StyleAttributeDeclarations;
        internal string StyleAttributeText;

        /// <summary>The id attribute's atom; <see cref="AtomTable.None"/> without one.</summary>
        public int Id { get; private set; } = AtomTable.None;

        /// <summary>The class attribute's names as atoms, in order, without repeats.</summary>
        public int[] Classes { get; private set; } = NoClasses;

        public ElementState State { get; private set; }

        /// <summary>The element's form-control state when it is a control (made on first use); null for any other element.</summary>
        public FormControl Control => ControlState ?? FormControl.Of(this);

        internal FormControl ControlState;

        /// <summary>Sets or clears <paramref name="state"/>; true when that changed it. The caller tells the style engine (StyleEngine.StateChanged).</summary>
        internal bool SetState(ElementState state, bool on)
        {
            ElementState next = on ? State | state : State & ~state;
            if (next == State)
                return false;
            State = next;
            return true;
        }

        public int AttributeCount => _count;
        public int AttributeName(int index) => _names[index];
        public string AttributeValue(int index) => _values[index];

        public bool HasClass(int atom) => Array.IndexOf(Classes, atom) >= 0;

        /// <summary>The value of the attribute named <paramref name="name"/>, or null.</summary>
        public string GetAttribute(int name)
        {
            int index = Array.IndexOf(_names, name, 0, _count);
            return index >= 0 ? _values[index] : null;
        }

        public void SetAttribute(int name, string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            int index = Array.IndexOf(_names, name, 0, _count);
            if (index < 0)
            {
                if (_count == _names.Length)
                {
                    Array.Resize(ref _names, Math.Max(4, _count * 2));
                    Array.Resize(ref _values, _names.Length);
                }
                index = _count++;
                _names[index] = name;
            }
            else if (_values[index] == value)
                return;
            _values[index] = value;
            Reflect(name, value);
            MarkDirty(NodeFlags.StyleDirty);
        }

        /// <summary>The parser's attribute: not set yet (the parser checked), and the element is new, so already dirty.</summary>
        internal void AddParsedAttribute(int name, string value)
        {
            if (_count == _names.Length)
            {
                Array.Resize(ref _names, Math.Max(2, _count * 2));
                Array.Resize(ref _values, _names.Length);
            }
            _names[_count] = name;
            _values[_count++] = value;
            Reflect(name, value);
        }

        public bool RemoveAttribute(int name)
        {
            int index = Array.IndexOf(_names, name, 0, _count);
            if (index < 0)
                return false;
            _count--;
            Array.Copy(_names, index + 1, _names, index, _count - index);
            Array.Copy(_values, index + 1, _values, index, _count - index);
            _values[_count] = null;
            Reflect(name, null);
            MarkDirty(NodeFlags.StyleDirty);
            return true;
        }

        /// <summary>Keeps the id and class atoms in step with their attributes.</summary>
        private void Reflect(int name, string value)
        {
            if (name == KnownAtoms.Id)
                Id = string.IsNullOrEmpty(value) ? AtomTable.None : Document.Atoms.Intern(value);
            else if (name == KnownAtoms.Class)
                Classes = value == null ? NoClasses : SplitClasses(Document.Atoms, value);
            else if (name == KnownAtoms.Type && ControlState != null)
            {
                ControlState = null;                                    // another kind of control: made anew on its next use
                MarkDirty(NodeFlags.LayoutDirty);
            }
        }

        /// <summary>The class list: names separated by ASCII white space, repeats dropped.</summary>
        private static int[] SplitClasses(AtomTable atoms, string value)
        {
            int tokens = 0;
            for (int i = 0; i < value.Length; i++)
            {
                if (!IsSpace(value[i]) && (i == 0 || IsSpace(value[i - 1])))
                    tokens++;
            }
            if (tokens == 0)
                return NoClasses;
            var classes = new int[tokens];
            int count = 0;
            for (int start = 0; start < value.Length;)
            {
                if (IsSpace(value[start]))
                {
                    start++;
                    continue;
                }
                int end = start;
                while (end < value.Length && !IsSpace(value[end]))
                    end++;
                int atom = atoms.Intern(value.AsSpan(start, end - start));
                if (Array.IndexOf(classes, atom, 0, count) < 0)
                    classes[count++] = atom;
                start = end;
            }
            return count == tokens ? classes : classes[..count];
        }

        internal static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\f' or '\r';
    }
}
