using System;
using System.Collections.Generic;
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

        /// <summary>A control's checkedness changed, or a text control's value as it lost the focus.</summary>
        Change,

        /// <summary>A text control's value changed by an edit.</summary>
        Input,

        /// <summary>The wheel turned over the target; its default action scrolls.</summary>
        Wheel,

        /// <summary>The pointer came onto the target (it is the hit element now), bubbling; <see cref="PointerOut"/> left it.</summary>
        PointerOver,
        PointerOut,

        /// <summary>The pointer came into the element or a descendant (its hover chain gained it); not bubbling.</summary>
        PointerEnter,
        PointerLeave,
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

        /// <summary>Pixels a wheel notch scrolls, and an arrow key (Interaction-Plan.md §4.6).</summary>
        public const int WheelStep = 60, ArrowStep = 40;

        private Element _hovered, _active, _pressed, _focused, _focusWithin, _target;
        private bool _overText;

        // A scrollbar thumb being dragged: its scroller, which way, and where the pointer and the offset were when it went down.
        private (Element Scroller, bool Vertical, int Pointer, int Offset, int Track, int Thumb)? _drag;
        private readonly int _tabIndex = view.Document.Atoms.Intern("tabindex"), _for = view.Document.Atoms.Intern("for");

        /// <summary>Every event dispatched, in order.</summary>
        public event Action<UiEvent> Dispatched;

        /// <summary>
        /// A link was followed (its default action, by a click or Enter): the <c>href</c> as written, for the viewer to load
        /// relative to the document. A link to a fragment of this document is not raised: it sets <c>:target</c> here.
        /// </summary>
        public event Action<string> NavigationRequested;

        /// <summary>The pointer is a finger (the platform's touch gestures drive it), so its events say <c>touch</c>.</summary>
        public bool Touch { get; set; }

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
            if (_drag is { } drag)
            {
                // Captured by the thumb: the offset follows the pointer along the track, whatever is under it.
                (int rangeX, int rangeY) = view.Scroll.Range(drag.Scroller);
                int range = drag.Vertical ? rangeY : rangeX, moved = (drag.Vertical ? y : x) - drag.Pointer;
                int offset = drag.Offset + (int)((long)moved * range / Math.Max(1, drag.Track - drag.Thumb));
                (int ox, int oy) = view.Scroll.Offset(drag.Scroller);
                view.Scroll.ScrollTo(drag.Scroller, drag.Vertical ? ox : offset, drag.Vertical ? offset : oy);
                return;
            }
            if (_selecting != null)
            {
                PlaceCaret(_selecting, x, y, extend: true);              // captured by the text it is selecting
                return;
            }
            Element target = Hover(x, y);
            Dispatch(UiEventType.PointerMove, target, x, y, -1);
        }

        public void PointerDown(int button, int x, int y)
        {
            ForgetRemoved();
            HitResult hit = view.List.HitTest(x, y);
            if (button == PrimaryButton && hit.Part is HitPart.VerticalThumb or HitPart.HorizontalThumb)
            {
                bool vertical = hit.Part == HitPart.VerticalThumb;
                (int ox, int oy) = view.Scroll.Offset(hit.Element);
                int track = (vertical ? ClientHeight(hit.Element) : ClientWidth(hit.Element)) - 2 * ScrollState.ThumbInset;
                _drag = (hit.Element, vertical, vertical ? y : x, vertical ? oy : ox, track, vertical ? hit.Rect.Height : hit.Rect.Width);
                return;
            }
            Element target = Hover(x, y);
            if (button == PrimaryButton)
            {
                SetChain(ref _active, target, ElementState.Active);
                _pressed = target;
            }
            bool proceed = Dispatch(UiEventType.PointerDown, target, x, y, button);
            if (button == PrimaryButton && proceed)
            {
                // HTML's focusing steps on a press: the nearest focusable, or none. A text control shows its focus however it got it.
                Element focus = FocusableAncestor(target);
                bool text = focus != null && FormControl.Of(focus)?.IsText == true;
                Focus(focus, visible: text);
                long now = Clock();
                bool second = now - _lastPress.Time <= DoubleClickMilliseconds
                              && Math.Abs(x - _lastPress.X) <= DoubleClickSlop && Math.Abs(y - _lastPress.Y) <= DoubleClickSlop;
                _lastPress = second ? (long.MinValue / 2, 0, 0) : (now, x, y);
                if (text)
                {
                    FormControl control = FormControl.Of(focus);
                    if (second)
                    {
                        (int start, int end) = control.WordAt(PositionAt(control, x, y));
                        control.SelectRange(start, end);
                    }
                    else
                    {
                        PlaceCaret(control, x, y, extend: false);
                        _selecting = control;
                    }
                }
            }
        }

        /// <summary>A button went up; <paramref name="click"/> false for a touch that was dragged, which is no tap.</summary>
        public void PointerUp(int button, int x, int y, bool click = true)
        {
            if (_drag != null && button == PrimaryButton)
            {
                _drag = null;
                Hover(x, y);
                return;
            }
            if (button == PrimaryButton)
                _selecting = null;
            Element target = Hover(x, y);
            Dispatch(UiEventType.PointerUp, target, x, y, button);
            if (button != PrimaryButton)
                return;
            SetChain(ref _active, null, ElementState.Active);
            Element clicked = _pressed != null && target != null ? CommonAncestor(_pressed, target) : null;
            _pressed = null;
            if (clicked != null && click)
                Click(clicked, x, y);
        }

        /// <summary>
        /// A key went down. Tab and Shift+Tab move the focus along the sequential order; Enter activates a focused link or
        /// button; Space a focused button on its release (HTML §6.6, §4.10.6).
        /// </summary>
        public void KeyDown(UiKey key, UiModifiers modifiers, int text = 0)
        {
            ForgetRemoved();
            Element target = _focused ?? view.Document.DocumentElement;
            if (!Dispatch(UiEventType.KeyDown, target, button: (int)key, key: key, modifiers: modifiers, text: text))
                return;                                                 // a listener prevented the key's default action
            if (key == UiKey.Tab && (modifiers & (UiModifiers.Control | UiModifiers.Alt | UiModifiers.Meta)) == 0)
            {
                Focus(NextInOrder(_focused, backwards: (modifiers & UiModifiers.Shift) != 0), visible: true);
                if (_focused != null && FormControl.Of(_focused) is { IsText: true } tabbed)
                    tabbed.SelectRange(0, tabbed.Value.Length);         // focus by Tab selects the text, as browsers do
            }
            else if (_focused != null && FormControl.Of(_focused) is { IsText: true, Disabled: false } editing)
                Edit(editing, key, modifiers, text);
            else if (key == UiKey.Enter && _focused != null && (IsLink(_focused) || _focused.Tag == KnownAtoms.Button || FormControl.Of(_focused)?.Kind == ControlKind.InputButton))
                Click(_focused, 0, 0);
            else if (!(key == UiKey.Space && _focused != null && IsSpaceActivated(_focused)) && FormControl.Of(_focused ?? view.Document.DocumentElement)?.IsText != true)
                ScrollByKey(key, modifiers);        // a button keeps Space for itself, a text field its editing keys
        }

        // A text control whose selection the primary button is dragging, and the last press, for double clicks.
        private FormControl _selecting;
        private (long Time, int X, int Y) _lastPress = (long.MinValue / 2, 0, 0);

        /// <summary>The longest time between the presses of a double click, and how far apart they may be, in pixels.</summary>
        public const int DoubleClickMilliseconds = 500, DoubleClickSlop = 4;

        /// <summary>
        /// Puts a text control's caret (or the selection's focus, with <paramref name="extend"/>) at the character boundary
        /// nearest the point: on the line the point is on (the nearest line above or below the text), past the half of
        /// the character it is over. The point is mapped through where the control is painted and its scrolled text.
        /// </summary>
        private void PlaceCaret(FormControl control, int x, int y, bool extend)
        {
            control.Select(PositionAt(control, x, y), extend);
            _caretSince = Clock();
        }

        private int PositionAt(FormControl control, int x, int y)
        {
            Layout.LayoutBox box = view.Layout.BoxFor(control.Element);
            PixelRect? painted = null;
            foreach (HitRegion region in view.List.HitRegions)
            {
                if (region.Element == control.Element && region.Part == HitPart.Box)
                    painted = region.Rect;
            }
            if (box == null || painted == null || box.Children.Count == 0 || box.Children[0].Placeholder)
                return control.Value.Length;
            (int scrollX, int scrollY) = control.Kind == ControlKind.TextArea ? view.Scroll.Offset(control.Element) : (control.ScrollX, 0);
            int lx = (x - painted.Value.X + scrollX) * Layout.LayoutUnits.PerPixel, ly = (y - painted.Value.Y + scrollY) * Layout.LayoutUnits.PerPixel;
            var fragments = box.Children[0].Fragments;
            if (fragments.Count == 0)
                return 0;
            int line = fragments.FindIndex(f => ly < f.Rect.Y + f.Rect.Height);
            int lineY = fragments[line < 0 ? ^1 : line].Rect.Y;
            int best = control.Value.Length, bestDistance = int.MaxValue;
            foreach (Layout.TextFragment fragment in fragments)
            {
                if (fragment.Rect.Y != lineY)
                    continue;
                // Each boundary of the fragment, measured as the caret would be drawn there.
                float pen = 0;
                int first = fragment.Glyphs.Count > 0 ? fragment.Glyphs[0].Cluster : 0;
                for (int i = 0; ; i++)
                {
                    int boundaryX = fragment.Rect.X + Layout.LayoutUnits.FromPixels(pen);
                    int position = fragment.Start + (i < fragment.Glyphs.Count ? fragment.Glyphs[i].Cluster - first : fragment.End - fragment.Start);
                    int distance = Math.Abs(lx - boundaryX);
                    if (distance < bestDistance && position <= fragment.End)
                        (best, bestDistance) = (position, distance);
                    if (i >= fragment.Glyphs.Count)
                        break;
                    pen += fragment.Glyphs[i].Advance;
                }
            }
            return best;
        }

        /// <summary>The text cut or copied last, shared by every document in the process (a system clipboard is OS work, §4.7).</summary>
        public static string Clipboard { get; set; } = "";

        /// <summary>How long the caret blinks after the last key or move (then it stays on, and the page goes idle), and each phase.</summary>
        public const int BlinkMilliseconds = 10_000, BlinkPhaseMilliseconds = 500;

        /// <summary>The time in milliseconds the caret's blink follows; tests drive their own.</summary>
        public Func<long> Clock { get; set; } = () => Environment.TickCount64;

        private long _caretSince;
        private string _valueAtFocus;

        /// <summary>
        /// A key in a focused text control (Interaction-Plan.md §4.7): text replaces the selection; Backspace and Delete
        /// remove it or a character (a word with Ctrl); the arrows move the caret (by words with Ctrl, extending the
        /// selection with Shift); Home and End go to the line's ends (the text's with Ctrl), Up and Down to the lines
        /// around in a text area; Enter breaks a text area's line; Ctrl+A, C, X and V select all, copy, cut and paste.
        /// </summary>
        private void Edit(FormControl control, UiKey key, UiModifiers modifiers, int text)
        {
            bool shift = (modifiers & UiModifiers.Shift) != 0, control_ = (modifiers & UiModifiers.Control) != 0;
            string before = control.Value;
            int focus = control.Focus;
            if (control_ && text is 'a' or 'A')
                control.SelectRange(0, before.Length);
            else if (control_ && text is 'c' or 'C' or 'x' or 'X')
            {
                if (control.HasSelection)
                {
                    Clipboard = control.SelectedText;
                    if (text is 'x' or 'X')
                        control.Insert("");
                }
            }
            else if (control_ && text is 'v' or 'V')
                control.Insert(Clipboard);
            else if (text != 0 && (modifiers & (UiModifiers.Control | UiModifiers.Alt | UiModifiers.Meta)) == 0 && text >= ' ')
                control.Insert(char.ConvertFromUtf32(text));
            else
            {
                switch (key)
                {
                    case UiKey.Enter when control.Kind == ControlKind.TextArea:
                        control.Insert("\n");
                        break;
                    case UiKey.Backspace:
                        control.Delete(forward: false, word: control_);
                        break;
                    case UiKey.Delete:
                        control.Delete(forward: true, word: control_);
                        break;
                    case UiKey.ArrowLeft or UiKey.ArrowRight:
                    {
                        bool right = key == UiKey.ArrowRight;
                        int to = control.HasSelection && !shift && !control_ ? (right ? control.SelectionEnd : control.SelectionStart)
                            : control_ ? (right ? control.NextWord(focus) : control.PreviousWord(focus))
                            : right ? control.NextCharacter(focus) : control.PreviousCharacter(focus);
                        control.Select(to, extend: shift);
                        break;
                    }
                    case UiKey.Home or UiKey.End:
                    {
                        (int start, int end) = control_ ? (0, before.Length) : control.LineAt(focus);
                        control.Select(key == UiKey.Home ? start : end, extend: shift);
                        break;
                    }
                    case UiKey.ArrowUp or UiKey.ArrowDown:
                    {
                        // Up and Down keep the column in characters: line by line in a text area, to the ends in a field.
                        (int start, int end) = control.LineAt(focus);
                        int column = focus - start, to;
                        if (key == UiKey.ArrowUp)
                            to = start == 0 ? 0 : Math.Min(control.LineAt(start - 1).Start + column, start - 1);
                        else if (end >= before.Length)
                            to = before.Length;
                        else
                        {
                            (int nextStart, int nextEnd) = control.LineAt(end + 1);
                            to = Math.Min(nextStart + column, nextEnd);
                        }
                        control.Select(to, extend: shift);
                        break;
                    }
                    default:
                        return;
                }
            }
            _caretSince = Clock();
            if (control.Value != before)
                Dispatch(UiEventType.Input, control.Element, 0, 0, -1);
        }

        /// <summary>
        /// Advances the focused text control's caret blink (Interaction-Plan.md §4.7); returns the milliseconds until it next
        /// changes, or -1 when it does not blink now, so the viewer waits no longer than that and an idle page stays idle.
        /// </summary>
        public int Tick()
        {
            if (_focused == null || FormControl.Of(_focused) is not { IsText: true } control)
                return -1;
            long elapsed = Clock() - _caretSince;
            bool on = elapsed >= BlinkMilliseconds || elapsed / BlinkPhaseMilliseconds % 2 == 0;
            if (on != control.CaretVisible)
            {
                control.CaretVisible = on;
                control.Element.MarkDirty(NodeFlags.PaintDirty);
            }
            return elapsed >= BlinkMilliseconds ? -1 : (int)(BlinkPhaseMilliseconds - elapsed % BlinkPhaseMilliseconds);
        }

        public void KeyUp(UiKey key, UiModifiers modifiers)
        {
            Element target = _focused ?? view.Document.DocumentElement;
            if (!Dispatch(UiEventType.KeyUp, target, button: (int)key, key: key, modifiers: modifiers))
                return;
            if (key == UiKey.Space && _focused != null && IsSpaceActivated(_focused))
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
                if (FormControl.Of(old) is { IsText: true } left)
                {
                    left.Element.MarkDirty(NodeFlags.PaintDirty);        // its caret and selection go
                    if (left.Value != _valueAtFocus)
                        Dispatch(UiEventType.Change, old, 0, 0, -1);     // HTML commits a text control's value as it loses the focus
                }
                Dispatch(UiEventType.Blur, old, 0, 0, -1);
            }
            _focused = element;
            SetChain(ref _focusWithin, element, ElementState.FocusWithin);
            if (element == null)
                return;
            element.SetState(ElementState.Focus, true);
            element.SetState(ElementState.FocusVisible, visible);
            if (FormControl.Of(element) is { IsText: true } entered)
            {
                _valueAtFocus = entered.Value;
                _caretSince = Clock();
                entered.Element.MarkDirty(NodeFlags.PaintDirty);
            }
            style.StateChanged(element, ElementState.Focus | ElementState.FocusVisible);
            Dispatch(UiEventType.Focus, element, 0, 0, -1);
            if (visible)
                ScrollIntoView(element, start: false);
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
            if (next != null)
                ScrollIntoView(next, start: true);
        }

        /// <summary>
        /// A click and its default action (HTML's activation behaviour), from the target outwards: a checkbox toggles, a radio
        /// button is checked (and the others of its name not), a label passes the click on to its control, a link is followed.
        /// A disabled control gets no click at all.
        /// </summary>
        private void Click(Element target, int x, int y)
        {
            if (FormControl.Of(target) is { Disabled: true })
                return;
            if (!Dispatch(UiEventType.Click, target, x, y, PrimaryButton))
                return;                                                 // no activation: a link not followed, a box not toggled
            for (Element e = target; e != null; e = e.Parent as Element)
            {
                if (FormControl.Of(e) is { } control && !control.Disabled && control.Kind is ControlKind.Checkbox or ControlKind.Radio)
                {
                    Check(control, control.Kind == ControlKind.Checkbox ? !control.Checked : true);
                    return;
                }
                if (e.Tag == KnownAtoms.Label && LabelledControl(e) is { } labelled && labelled != target && !IsInside(target, labelled))
                {
                    if (IsFocusable(labelled))
                        Focus(labelled, visible: FormControl.Of(labelled)?.IsText == true);
                    Click(labelled, x, y);
                    return;
                }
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

        private void Check(FormControl control, bool on)
        {
            if (control.Checked == on)
                return;
            control.Checked = on;
            Dispatch(UiEventType.Change, control.Element, 0, 0, -1);
        }

        /// <summary>A label's control (HTML §4.10.4): the element its <c>for</c> names, else the first control inside it.</summary>
        private Element LabelledControl(Element label)
        {
            if (label.GetAttribute(_for) is { } id)
            {
                Element named = FindById(view.Document.DocumentElement, view.Document.Atoms.Intern(id));
                return named != null && (named.Tag == KnownAtoms.Button || FormControl.Of(named) != null) ? named : null;
            }
            return FirstControl(label);

            static Element FirstControl(Element e)
            {
                for (Element child = e.FirstElementChild; child != null; child = child.NextElementSibling)
                {
                    if (child.Tag == KnownAtoms.Button || FormControl.KindOf(child) is not (ControlKind.None or ControlKind.Hidden))
                        return child;
                    if (FirstControl(child) is { } inner)
                        return inner;
                }
                return null;
            }
        }

        private static bool IsInside(Element element, Element ancestor)
        {
            for (Element e = element; e != null; e = e.Parent as Element)
            {
                if (e == ancestor)
                    return true;
            }
            return false;
        }

        /// <summary>Space activates buttons, checkboxes and radio buttons, on its release.</summary>
        private static bool IsSpaceActivated(Element e)
            => e.Tag == KnownAtoms.Button || FormControl.Of(e)?.Kind is ControlKind.InputButton or ControlKind.Checkbox or ControlKind.Radio;

        private static bool IsLink(Element e) => e.Tag is KnownAtoms.A or KnownAtoms.Area && e.GetAttribute(KnownAtoms.Href) != null;

        /// <summary>The element's tabindex attribute as an integer, or null when it has none (or not a valid one).</summary>
        private int? TabIndex(Element e) => int.TryParse(e.GetAttribute(_tabIndex), out int index) ? index : null;

        /// <summary>Focusable (HTML §6.6.3): links, buttons, form fields and anything with a tabindex, when they are rendered.</summary>
        private bool IsFocusable(Element e)
            => (IsLink(e) || e.Tag is KnownAtoms.Button or KnownAtoms.Input or KnownAtoms.Textarea || TabIndex(e) != null)
               && !IsDisabled(e) && IsRendered(e);

        private bool IsDisabled(Element e) => e.Tag is KnownAtoms.Button or KnownAtoms.Input or KnownAtoms.Textarea && e.GetAttribute(_disabled) != null;

        private readonly int _disabled = view.Document.Atoms.Intern("disabled");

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
            view.EnsureLayout();                // elements made since the last frame have their boxes, so they count as rendered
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

        /// <summary>
        /// The wheel turned by (<paramref name="notchesX"/>, <paramref name="notchesY"/>), positive right and down, with the
        /// pointer at (<paramref name="x"/>, <paramref name="y"/>): the innermost scroller under it that can still move that
        /// way scrolls, else the next one out.
        /// </summary>
        public void Wheel(int notchesX, int notchesY, int x, int y)
        {
            Element target = Hover(x, y);
            if (Dispatch(UiEventType.Wheel, target, x, y, deltaX: notchesX, deltaY: notchesY))
                ScrollChain(target, notchesX * WheelStep, notchesY * WheelStep);
        }

        /// <summary>
        /// A finger dragged the content by (<paramref name="dx"/>, <paramref name="dy"/>) pixels, positive scrolling right and
        /// down, at (<paramref name="x"/>, <paramref name="y"/>): the scroller under it scrolls as the wheel's would, by exactly
        /// that much. No wheel event: a touch pans.
        /// </summary>
        public void Pan(int dx, int dy, int x, int y) => ScrollChain(view.List.HitTest(x, y).Element, dx, dy);

        /// <summary>
        /// Whether a touch at (<paramref name="x"/>, <paramref name="y"/>) moving <paramref name="horizontally"/> (else
        /// vertically) may pan (Pointer Events §9): <c>touch-action</c> of the element under it and its ancestors, up to the
        /// first scroller that can move that way, must all allow it. A drag that may not pan reaches the page as pointer events.
        /// </summary>
        public bool TouchPans(int x, int y, bool horizontally)
        {
            int forbidding = horizontally ? CssKeywords.PanY : CssKeywords.PanX;
            for (Element e = view.List.HitTest(x, y).Element ?? view.Document.DocumentElement; e != null; e = e.Parent as Element)
            {
                int action = e.Style?.TouchAction.Keyword ?? CssKeywords.Auto;
                if (action == CssKeywords.None || action == forbidding)
                    return false;
                (int rangeX, int rangeY) = view.Scroll.Range(e);
                if (view.Scroll.IsScroller(e) && (horizontally ? rangeX : rangeY) > 0)
                    return true;
            }
            return true;
        }

        /// <summary>Scrolls the first scroller from <paramref name="from"/> outwards that can move by (dx, dy); false when none can.</summary>
        private bool ScrollChain(Element from, int dx, int dy)
        {
            ScrollState scroll = view.Scroll;
            for (Element e = from ?? view.Document.DocumentElement; e != null; e = e.Parent as Element)
            {
                if (!scroll.IsScroller(e))
                    continue;
                (int ox, int oy) = scroll.Offset(e);
                if (scroll.ScrollTo(e, ox + dx, oy + dy))
                    return true;
            }
            return false;
        }

        /// <summary>The scroller the keyboard scrolls: the focused element's, else the hovered one's, else the viewport's.</summary>
        private bool ScrollByKey(UiKey key, UiModifiers modifiers)
        {
            Element from = _focused ?? _hovered ?? view.Document.DocumentElement;
            Element scroller = from;
            while (scroller != null && !view.Scroll.IsScroller(scroller))
                scroller = scroller.Parent as Element;
            if (scroller == null)
                return false;
            int page = Math.Max(ArrowStep, ClientHeight(scroller) - ArrowStep);
            (int maxX, int maxY) = view.Scroll.Range(scroller);
            (int dx, int dy) = key switch
            {
                UiKey.ArrowDown => (0, ArrowStep),
                UiKey.ArrowUp => (0, -ArrowStep),
                UiKey.ArrowRight => (ArrowStep, 0),
                UiKey.ArrowLeft => (-ArrowStep, 0),
                UiKey.PageDown => (0, page),
                UiKey.PageUp => (0, -page),
                UiKey.Space => (0, (modifiers & UiModifiers.Shift) != 0 ? -page : page),
                UiKey.Home => (0, -maxY),
                UiKey.End => (0, maxY),
                _ => (0, 0),
            };
            return (dx != 0 || dy != 0) && ScrollChain(scroller, dx, dy);
        }

        private int ClientWidth(Element scroller)
        {
            Layout.LayoutBox box = view.Layout.BoxFor(scroller);
            if (box == null)
                return 0;
            int units = box == view.Layout.Root ? view.Layout.ViewportWidth : box.Width - box.BorderLeft - box.BorderRight;
            return units / Layout.LayoutUnits.PerPixel;
        }

        /// <summary>The height of what a scroller shows, in pixels: the viewport's for the root, else its padding box's.</summary>
        private int ClientHeight(Element scroller)
        {
            Layout.LayoutBox box = view.Layout.BoxFor(scroller);
            if (box == null)
                return 0;
            int units = box == view.Layout.Root ? view.Layout.ViewportHeight : box.Height - box.BorderTop - box.BorderBottom;
            return units / Layout.LayoutUnits.PerPixel;
        }

        /// <summary>
        /// Scrolls every scroller around <paramref name="element"/>, innermost first, so it shows: its top at the top of
        /// each (<paramref name="start"/>, as a fragment does), or by the least that brings it into view (focus).
        /// </summary>
        public void ScrollIntoView(Element element, bool start)
        {
            Layout.LayoutRect box = view.Layout.BoxOf(element);
            int x = box.X / Layout.LayoutUnits.PerPixel, y = box.Y / Layout.LayoutUnits.PerPixel;
            int width = box.Width / Layout.LayoutUnits.PerPixel, height = box.Height / Layout.LayoutUnits.PerPixel;
            for (Element a = element.Parent as Element; a != null; a = a.Parent as Element)
            {
                if (!view.Scroll.IsScroller(a))
                    continue;
                Layout.LayoutBox scrollerBox = view.Layout.BoxFor(a);
                bool viewport = scrollerBox == view.Layout.Root;
                Layout.LayoutRect outer = view.Layout.BoxOf(a);
                int left = viewport ? 0 : (outer.X + scrollerBox.BorderLeft) / Layout.LayoutUnits.PerPixel;
                int top = viewport ? 0 : (outer.Y + scrollerBox.BorderTop) / Layout.LayoutUnits.PerPixel;
                int clientWidth = (viewport ? view.Layout.ViewportWidth : scrollerBox.Width - scrollerBox.BorderLeft - scrollerBox.BorderRight) / Layout.LayoutUnits.PerPixel;
                int clientHeight = ClientHeight(a);
                (int ox, int oy) = view.Scroll.Offset(a);
                int nx = Align(x - left, width, ox, clientWidth), ny = Align(y - top, height, oy, clientHeight);
                view.Scroll.ScrollTo(a, nx, ny);
                (int fx, int fy) = view.Scroll.Offset(a);
                x -= fx;                                            // where it now shows, for the scrollers further out
                y -= fy;
            }

            int Align(int position, int size, int offset, int client)
                => start ? position : position < offset ? position : position + size > offset + client ? position + size - client : offset;
        }

        /// <summary>
        /// HTML's focusing fix-up (§6.6.4): an element the document no longer holds (a handler removed it) is neither focused
        /// nor hovered nor pressed; focus falls back to none, and Tab starts again from the start.
        /// </summary>
        private void ForgetRemoved()
        {
            if (_focused != null && !Connected(_focused))
                (_focused, _focusWithin) = (null, null);
            if (_hovered != null && !Connected(_hovered))
                _hovered = null;
            if (_active != null && !Connected(_active))
                _active = null;
            if (_pressed != null && !Connected(_pressed))
                _pressed = null;

            static bool Connected(Element element)
            {
                ParentNode node = element;
                while (node.Parent != null)
                    node = node.Parent;
                return node is Document;
            }
        }

        /// <summary>
        /// The system took the pointer (a touch that became a scroll): what it pressed is released without a click, and a
        /// scrollbar drag or text selection it began ends where it is (Pointer Events §4.1.3.4, pointercancel).
        /// </summary>
        public void PointerCancel()
        {
            _drag = null;
            _selecting = null;
            SetChain(ref _active, null, ElementState.Active);
            _pressed = null;
        }

        /// <summary>The pointer left the screen (or the document lost it): nothing is hovered or pressed any more.</summary>
        public void PointerLeave()
        {
            ForgetRemoved();
            SetChain(ref _hovered, null, ElementState.Hover);
            SetChain(ref _active, null, ElementState.Active);
            _pressed = null;
            _overText = false;
        }

        /// <summary>The element at the point (the root where nothing is: the canvas belongs to it), made the hover chain's start.</summary>
        private Element Hover(int x, int y)
        {
            ForgetRemoved();                                            // no leave events at elements a handler removed
            HitResult hit = view.List.HitTest(x, y);
            Element target = hit.Element ?? view.Document.DocumentElement;
            _overText = hit.OverText;
            Element previous = _hovered;
            if (previous == target)
                return target;
            // pointerout, pointerleave up the old chain, pointerover, pointerenter down the new one (Pointer Events §4.1.3).
            Dispatch(UiEventType.PointerOut, previous, x, y);
            SetChain(ref _hovered, target, ElementState.Hover);
            Dispatch(UiEventType.PointerOver, target, x, y);
            for (int i = _entered.Count - 1; i >= 0; i--)
                Dispatch(UiEventType.PointerEnter, _entered[i], x, y);
            _entered.Clear();
            return target;
        }

        // The elements the hover chain just gained, innermost first, for pointerenter (outermost first).
        private readonly List<Element> _entered = new List<Element>();

        /// <summary>Moves a chain's start from <paramref name="current"/> to <paramref name="next"/>: the state leaves the elements only the old chain has and reaches those only the new one has.</summary>
        private void SetChain(ref Element current, Element next, ElementState state)
        {
            if (current == next)
                return;
            Element common = current != null && next != null ? CommonAncestor(current, next) : null;
            for (Element e = current; e != null && e != common; e = e.Parent as Element)
            {
                if (e.SetState(state, false))
                    Changed(e, state);
                if (state == ElementState.Hover)
                    Dispatch(UiEventType.PointerLeave, e);
            }
            for (Element e = next; e != null && e != common; e = e.Parent as Element)
            {
                if (e.SetState(state, true))
                    Changed(e, state);
                if (state == ElementState.Hover && view.Document.ListenerCount > 0)
                    _entered.Add(e);
            }
            current = next;
        }

        /// <summary>A state changed: restyle what selectors say; a scroller's hover also shows or hides its scrollbars.</summary>
        private void Changed(Element element, ElementState state)
        {
            style.StateChanged(element, state);
            if (state == ElementState.Hover && view.Scroll.IsScroller(element) && view.Scroll.Range(element) != default)
                element.MarkDirty(NodeFlags.PaintDirty);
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

        // One event object per dispatch depth: a listener may cause a dispatch (focusing in a click handler) before its own ends.
        private readonly List<UiEventArgs> _events = new List<UiEventArgs>();
        private readonly List<List<Element>> _paths = new List<List<Element>>();
        private int _depth;

        /// <summary>
        /// Dispatches an event to the listeners along the target's path (DOM §2.9): capturing from the root down to the
        /// target's parent, at the target, then bubbling back up, until one stops it. Reports it through
        /// <see cref="Dispatched"/>. Returns whether the engine's default action should follow (no listener prevented it).
        /// </summary>
        private bool Dispatch(UiEventType type, Element target, int x = 0, int y = 0, int button = -1,
            UiKey key = UiKey.Other, UiModifiers modifiers = UiModifiers.None, int text = 0, int deltaX = 0, int deltaY = 0)
        {
            if (target == null)
                return true;
            Dispatched?.Invoke(new UiEvent(type, target, x, y, button));
            if (view.Document.ListenerCount == 0)
                return true;
            if (_depth == _events.Count)
            {
                _events.Add(new UiEventArgs());
                _paths.Add(new List<Element>());
            }
            UiEventArgs e = _events[_depth];
            List<Element> path = _paths[_depth];
            _depth++;
            try
            {
                e.Reset(type, target);
                (e.X, e.Y, e.Button, e.Key, e.Modifiers, e.Text, e.DeltaX, e.DeltaY) = (x, y, button, key, modifiers, text, deltaX, deltaY);
                e.Touch = Touch;
                path.Clear();
                for (Element element = target; element != null; element = element.Parent as Element)
                    path.Add(element);
                e.Phase = EventPhase.Capturing;
                for (int i = path.Count - 1; i >= 1 && !e.PropagationStopped; i--)
                    Invoke(e, path[i], capture: true);
                e.Phase = EventPhase.AtTarget;
                if (!e.PropagationStopped)
                    Invoke(e, target, capture: null);
                e.Phase = EventPhase.Bubbling;
                for (int i = 1; i < path.Count && e.Bubbles && !e.PropagationStopped; i++)
                    Invoke(e, path[i], capture: false);
                e.Phase = EventPhase.None;
                e.CurrentTarget = null;
                return !e.DefaultPrevented;
            }
            finally
            {
                _depth--;
            }
        }

        /// <summary>The element's listeners for the event in this phase (at the target, capturing ones first, then the rest).</summary>
        private static void Invoke(UiEventArgs e, Element element, bool? capture)
        {
            EventListener[] listeners = element.Listeners;
            if (listeners.Length == 0)
                return;
            e.CurrentTarget = element;
            for (int pass = capture == null ? 0 : 1; pass < 2; pass++)
            {
                bool capturing = capture ?? pass == 0;
                foreach (EventListener listener in listeners)
                {
                    if (listener.Type == e.Type && listener.Capture == capturing)
                        listener.Handler(e);
                }
                if (capture != null)
                    break;
            }
        }
    }
}
