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
    }

    /// <summary>An event the engine dispatched: its target, the point in screen pixels, and the button (DOM numbering: 0 primary, 1 middle, 2 secondary).</summary>
    public readonly record struct UiEvent(UiEventType Type, Element Target, int X, int Y, int Button);

    /// <summary>
    /// Pointer input on a document (Interaction-Plan.md §4.2, §4.3, U3.1): each event is hit-tested against the display
    /// list, the hover chain (the hit element and its ancestors) and the active chain follow it, the style engine is told
    /// which states changed, and the event goes to its target. The next <see cref="DocumentView.Update"/> shows the result.
    /// </summary>
    /// <remarks>
    /// Hit tests read the display list as last painted: between an event that restyles and the next frame, a move is
    /// tested against the frame on the screen, which is what the person sees. Listeners and default actions come with
    /// U3.2; until then <see cref="Dispatched"/> reports each event.
    /// </remarks>
    public sealed class Interaction(DocumentView view, StyleEngine style)
    {
        public const int PrimaryButton = 0;

        private Element _hovered, _active, _pressed;
        private bool _overText;

        /// <summary>Every event dispatched, in order.</summary>
        public event Action<UiEvent> Dispatched;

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
                Dispatch(UiEventType.Click, clicked, x, y, button);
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
