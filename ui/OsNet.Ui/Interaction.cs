using System;
using OsNet.Ui.Css;
using OsNet.Ui.Dom;
using OsNet.Ui.Paint;
using OsNet.Ui.Style;

namespace OsNet.Ui
{
    public enum UiEventType : byte
    {
        PointerMove,
        PointerDown,
        PointerUp,

        /// <summary>A primary button pressed and released: on the nearest common ancestor of where it went down and up (UI Events §3.5).</summary>
        Click,

        /// <summary>A key went down, to the focused element (the root without one); <see cref="UiEvent.Button"/> holds the <see cref="UiKey"/>.</summary>
        KeyDown,
        KeyUp,
        Focus,
        Blur,
    }

    /// <summary>The keys the engine acts on; the rest arrive as <see cref="Other"/>, with their text when they have any.</summary>
    public enum UiKey : byte
    {
        Other,
        Tab,
        Enter,
        Escape,
        Space,
        Backspace,
        Delete,
        ArrowLeft,
        ArrowRight,
        ArrowUp,
        ArrowDown,
        Home,
        End,
        PageUp,
        PageDown,
    }

    [Flags]
    public enum UiModifiers : byte
    {
        None = 0,
        Shift = 1,
        Control = 2,
        Alt = 4,
        Meta = 8,
    }

    /// <summary>An event the engine dispatched: its target, the point in screen pixels, and the button (DOM numbering: 0 primary, 1 middle, 2 secondary).</summary>
    public readonly record struct UiEvent(UiEventType Type, Element Target, int X, int Y, int Button);

    /// <summary>
    /// Pointer and key input on a document (Interaction-Plan.md §4.2–§4.4, U3.1, U3.2): each event is hit-tested against the display
    /// list, the hover chain (the hit element and its ancestors) and the active chain follow it, the style engine is told
    /// which states changed, and the event goes to its target. The next <see cref="DocumentView.Update"/> shows the result.
    /// </summary>
    /// <remarks>
    /// Hit tests read the display list as last painted: between an event that restyles and the next frame, a move is
    /// tested against the frame on the screen, which is what the person sees. The engine's own default actions run here
    /// (focusing, following links); listeners, and with them cancelling a default action, are U4's. <see cref="Dispatched"/>
    /// reports each event.
    /// </remarks>
    public sealed class Interaction(DocumentView view, StyleEngine style)
    {
        public const int PrimaryButton = 0;

        private Element _hovered, _active, _pressed, _focused, _focusWithin, _target;
        private bool _overText;
        private readonly int _tabIndex = view.Document.Atoms.Intern("tabindex");

        /// <summary>Every event dispatched, in order.</summary>
        public event Action<UiEvent> Dispatched;

        /// <summary>
        /// A link was followed (its default action, by a click or Enter): the <c>href</c> as written, for the viewer to load
        /// relative to the document. A link to a fragment of this document is not raised: it sets <c>:target</c> here.
        /// </summary>
        public event Action<string> NavigationRequested;

        /// <summary>The element with the focus; null when none has it (keys then go to the root).</summary>
        public Element Focused => _focused;

        /// <summary>The element a fragment link or the document's URL named (<c>:target</c>), if any.</summary>
        public Element Target => _target;

        /// <summary>The element the pointer is over (its hover chain's start); null before the first move, or once it left.</summary>
        public Element Hovered => _hovered;

        /// <summary>
        /// The cursor keyword for where the pointer is (a <see cref="CssKeywords"/> atom): the hovered element's
        /// <c>cursor</c>, with <c>auto</c> resolved to <c>text</c> over text and <c>default</c> elsewhere (CSS UI 4 §5.1).
        /// </summary>
        public int Cursor
        {
            get
            {
                int keyword = _hovered?.Style?.Cursor.Keyword ?? CssKeywords.Auto;
                return keyword != CssKeywords.Auto ? keyword : _overText ? CssKeywords.Text : CssKeywords.Default;
            }
        }

        public void PointerMove(int x, int y)
        {
            Element target = Hover(x, y);
            Dispatch(UiEventType.PointerMove, target, x, y, -1);
        }

        public void PointerDown(int button, int x, int y)
        {
            Element target = Hover(x, y);
            if (button == PrimaryButton)
            {
                SetChain(ref _active, target, ElementState.Active);
                _pressed = target;
            }
            Dispatch(UiEventType.PointerDown, target, x, y, button);
            if (button == PrimaryButton)
                Focus(FocusableAncestor(target), visible: false);       // HTML's focusing steps on a press: the nearest focusable, or none
        }

        public void PointerUp(int button, int x, int y)
        {
            Element target = Hover(x, y);
            Dispatch(UiEventType.PointerUp, target, x, y, button);
            if (button != PrimaryButton)
                return;
            SetChain(ref _active, null, ElementState.Active);
            Element clicked = _pressed != null && target != null ? CommonAncestor(_pressed, target) : null;
            _pressed = null;
            if (clicked != null)
                Click(clicked, x, y);
        }

        /// <summary>
        /// A key went down. Tab and Shift+Tab move the focus along the sequential order; Enter activates a focused link or
        /// button; Space a focused button on its release (HTML §6.6, §4.10.6).
        /// </summary>
        public void KeyDown(UiKey key, UiModifiers modifiers)
        {
            Element target = _focused ?? view.Document.DocumentElement;
            Dispatch(UiEventType.KeyDown, target, 0, 0, (int)key);
            if (key == UiKey.Tab && (modifiers & (UiModifiers.Control | UiModifiers.Alt | UiModifiers.Meta)) == 0)
                Focus(NextInOrder(_focused, backwards: (modifiers & UiModifiers.Shift) != 0), visible: true);
            else if (key == UiKey.Enter && _focused != null && (IsLink(_focused) || _focused.Tag == KnownAtoms.Button))
                Click(_focused, 0, 0);
        }

        public void KeyUp(UiKey key, UiModifiers modifiers)
        {
            Element target = _focused ?? view.Document.DocumentElement;
            Dispatch(UiEventType.KeyUp, target, 0, 0, (int)key);
            if (key == UiKey.Space && _focused?.Tag == KnownAtoms.Button)
                Click(_focused, 0, 0);
        }

        /// <summary>
        /// Gives <paramref name="element"/> the focus (null: nobody), with <c>:focus-visible</c> when <paramref name="visible"/>
        /// (focus moved by the keyboard, HTML's heuristic); <c>:focus-within</c> follows on its ancestors.
        /// </summary>
        public void Focus(Element element, bool visible)
        {
            if (element == _focused)
            {
                if (element != null && element.SetState(ElementState.FocusVisible, visible))
                    style.StateChanged(element, ElementState.FocusVisible);
                return;
            }
            if (_focused != null)
            {
                Element old = _focused;
                if (old.SetState(ElementState.Focus | ElementState.FocusVisible, false))
                    style.StateChanged(old, ElementState.Focus | ElementState.FocusVisible);
                Dispatch(UiEventType.Blur, old, 0, 0, -1);
            }
            _focused = element;
            SetChain(ref _focusWithin, element, ElementState.FocusWithin);
            if (element == null)
                return;
            element.SetState(ElementState.Focus, true);
            element.SetState(ElementState.FocusVisible, visible);
            style.StateChanged(element, ElementState.Focus | ElementState.FocusVisible);
            Dispatch(UiEventType.Focus, element, 0, 0, -1);
        }

        /// <summary>Makes the element whose id is <paramref name="fragment"/> the <c>:target</c> (none when there is no such element).</summary>
        public void SetTarget(string fragment)
        {
            Element next = string.IsNullOrEmpty(fragment) ? null : FindById(view.Document.DocumentElement, view.Document.Atoms.Intern(fragment));
            if (next == _target)
                return;
            if (_target != null && _target.SetState(ElementState.Target, false))
                style.StateChanged(_target, ElementState.Target);
            _target = next;
            if (next != null && next.SetState(ElementState.Target, true))
                style.StateChanged(next, ElementState.Target);
        }

        /// <summary>A click and its default action: following the link it is in, if any.</summary>
        private void Click(Element target, int x, int y)
        {
            Dispatch(UiEventType.Click, target, x, y, PrimaryButton);
            for (Element e = target; e != null; e = e.Parent as Element)
            {
                if (!IsLink(e))
                    continue;
                string href = e.GetAttribute(KnownAtoms.Href);
                if (href.StartsWith('#'))
                    SetTarget(Uri.UnescapeDataString(href.Substring(1)));
                else
                    NavigationRequested?.Invoke(href);
                return;
            }
        }

        private static bool IsLink(Element e) => e.Tag is KnownAtoms.A or KnownAtoms.Area && e.GetAttribute(KnownAtoms.Href) != null;

        /// <summary>The element's tabindex attribute as an integer, or null when it has none (or not a valid one).</summary>
        private int? TabIndex(Element e) => int.TryParse(e.GetAttribute(_tabIndex), out int index) ? index : null;

        /// <summary>Focusable (HTML §6.6.3): links, buttons, form fields and anything with a tabindex, when they are rendered.</summary>
        private bool IsFocusable(Element e)
            => (IsLink(e) || e.Tag is KnownAtoms.Button or KnownAtoms.Input or KnownAtoms.Textarea || TabIndex(e) != null) && IsRendered(e);

        private bool IsRendered(Element e)
        {
            Layout.LayoutRect box = view.Layout.BoxOf(e);
            return box.Width > 0 || box.Height > 0;
        }

        private Element FocusableAncestor(Element element)
        {
            for (Element e = element; e != null; e = e.Parent as Element)
            {
                if (IsFocusable(e))
                    return e;
            }
            return null;
        }

        /// <summary>
        /// The next (or previous) element in the sequential focus order after <paramref name="current"/> (from the start, or
        /// the end, without one): positive tabindex values first, in increasing order and then document order; then the
        /// rest in document order; a negative tabindex never. Past the last it wraps to none, then the first, as a document alone does.
        /// </summary>
        private Element NextInOrder(Element current, bool backwards)
        {
            var order = new System.Collections.Generic.List<(int Key, int Position, Element Element)>();
            int position = 0;
            Collect(view.Document.DocumentElement);
            order.Sort((a, b) => a.Key != b.Key ? a.Key.CompareTo(b.Key) : a.Position.CompareTo(b.Position));
            int at = current == null ? -1 : order.FindIndex(o => o.Element == current);
            if (order.Count == 0)
                return null;
            if (at < 0)
                return order[backwards ? ^1 : 0].Element;
            int next = at + (backwards ? -1 : 1);
            return next >= 0 && next < order.Count ? order[next].Element : null;

            void Collect(Element e)
            {
                if (e == null)
                    return;
                int? index = TabIndex(e);
                if (IsFocusable(e) && (index ?? 0) >= 0)
                    order.Add((index is > 0 ? index.Value : int.MaxValue, position++, e));
                for (Element child = e.FirstElementChild; child != null; child = child.NextElementSibling)
                    Collect(child);
            }
        }

        private static Element FindById(Element element, int id)
        {
            if (element == null || element.Id == id)
                return element;
            for (Element child = element.FirstElementChild; child != null; child = child.NextElementSibling)
            {
                if (FindById(child, id) is { } found)
                    return found;
            }
            return null;
        }

        /// <summary>The pointer left the screen (or the document lost it): nothing is hovered or pressed any more.</summary>
        public void PointerLeave()
        {
            SetChain(ref _hovered, null, ElementState.Hover);
            SetChain(ref _active, null, ElementState.Active);
            _pressed = null;
            _overText = false;
        }

        /// <summary>The element at the point (the root where nothing is: the canvas belongs to it), made the hover chain's start.</summary>
        private Element Hover(int x, int y)
        {
            HitResult hit = view.List.HitTest(x, y);
            Element target = hit.Element ?? view.Document.DocumentElement;
            _overText = hit.OverText;
            SetChain(ref _hovered, target, ElementState.Hover);
            return target;
        }

        /// <summary>Moves a chain's start from <paramref name="current"/> to <paramref name="next"/>: the state leaves the elements only the old chain has and reaches those only the new one has.</summary>
        private void SetChain(ref Element current, Element next, ElementState state)
        {
            if (current == next)
                return;
            Element common = current != null && next != null ? CommonAncestor(current, next) : null;
            for (Element e = current; e != null && e != common; e = e.Parent as Element)
            {
                if (e.SetState(state, false))
                    style.StateChanged(e, state);
            }
            for (Element e = next; e != null && e != common; e = e.Parent as Element)
            {
                if (e.SetState(state, true))
                    style.StateChanged(e, state);
            }
            current = next;
        }

        private static Element CommonAncestor(Element a, Element b)
        {
            int depthA = Depth(a), depthB = Depth(b);
            for (; depthA > depthB; depthA--)
                a = (Element)a.Parent;
            for (; depthB > depthA; depthB--)
                b = (Element)b.Parent;
            while (a != b)
            {
                a = a.Parent as Element;
                b = b.Parent as Element;
            }
            return a;
        }

        private static int Depth(Element element)
        {
            int depth = 0;
            for (ParentNode p = element.Parent; p is Element parent; p = parent.Parent)
                depth++;
            return depth;
        }

        private void Dispatch(UiEventType type, Element target, int x, int y, int button)
        {
            if (target != null)
                Dispatched?.Invoke(new UiEvent(type, target, x, y, button));
        }
    }
}
