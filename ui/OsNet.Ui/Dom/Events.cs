using System;

namespace OsNet.Ui.Dom
{
    /// <summary>Where an event is on its way along the path (DOM §2.2).</summary>
    public enum EventPhase : byte
    {
        None,
        Capturing,
        AtTarget,
        Bubbling,
    }

    /// <summary>
    /// An event as listeners see it (Components-Plan.md §3.1, U4.0): its type, target, the element whose listener runs, the
    /// phase, the pointer or key data, and the means to stop it or prevent the engine's default action. One object serves a
    /// dispatch and is reused by the next, so listeners must not keep it.
    /// </summary>
    public sealed class UiEventArgs
    {
        public UiEventType Type { get; internal set; }
        public Element Target { get; internal set; }
        public Element CurrentTarget { get; internal set; }
        public EventPhase Phase { get; internal set; }

        /// <summary>The pointer's position in screen pixels (0 for events without one).</summary>
        public int X { get; internal set; }
        public int Y { get; internal set; }

        /// <summary>The button, DOM-numbered (0 primary, 1 middle, 2 secondary); -1 for events without one.</summary>
        public int Button { get; internal set; }
        public UiKey Key { get; internal set; }

        /// <summary>The code point a key types, or 0.</summary>
        public int Text { get; internal set; }
        public UiModifiers Modifiers { get; internal set; }

        /// <summary>The pointer is a finger (Pointer Events' pointerType <c>touch</c>), not a mouse.</summary>
        public bool Touch { get; internal set; }

        /// <summary>A wheel's notches, positive right and down.</summary>
        public int DeltaX { get; internal set; }
        public int DeltaY { get; internal set; }

        public bool Cancelable { get; internal set; }
        public bool Bubbles { get; internal set; }
        public bool DefaultPrevented { get; private set; }
        internal bool PropagationStopped { get; private set; }

        /// <summary>The engine skips its default action (a link not followed, a key not typed); only for <see cref="Cancelable"/> events.</summary>
        public void PreventDefault()
        {
            if (Cancelable)
                DefaultPrevented = true;
        }

        /// <summary>No listener further along the path runs (those of the current element still do).</summary>
        public void StopPropagation() => PropagationStopped = true;

        internal void Reset(UiEventType type, Element target)
        {
            (Type, Target, CurrentTarget, Phase) = (type, target, null, EventPhase.None);
            (X, Y, Button, Key, Text, Modifiers, DeltaX, DeltaY) = (0, 0, -1, UiKey.Other, 0, UiModifiers.None, 0, 0);
            Cancelable = type is UiEventType.PointerDown or UiEventType.PointerUp or UiEventType.Click or UiEventType.KeyDown or UiEventType.KeyUp or UiEventType.Wheel;
            Bubbles = type is not (UiEventType.Focus or UiEventType.Blur or UiEventType.PointerEnter or UiEventType.PointerLeave);
            DefaultPrevented = PropagationStopped = false;
        }
    }

    /// <summary>A listener: what it listens to, whether in the capture phase, and the handler.</summary>
    internal readonly record struct EventListener(UiEventType Type, Action<UiEventArgs> Handler, bool Capture);

    public sealed partial class Element
    {
        // ---- conveniences for code (Components-Plan.md §3.2): names as strings, classes, text ----

        public string GetAttribute(string name) => Document.Atoms.Find(name) is int atom and not AtomTable.None ? GetAttribute(atom) : null;

        public void SetAttribute(string name, string value) => SetAttribute(Document.Atoms.Intern(name), value);

        public bool RemoveAttribute(string name) => Document.Atoms.Find(name) is int atom and not AtomTable.None && RemoveAttribute(atom);

        public bool HasClass(string name) => Document.Atoms.Find(name) is int atom and not AtomTable.None && HasClass(atom);

        /// <summary>Adds <paramref name="name"/> to the class attribute, unless it is there.</summary>
        public void AddClass(string name)
        {
            if (!HasClass(name))
                SetAttribute(KnownAtoms.Class, string.IsNullOrEmpty(GetAttribute(KnownAtoms.Class)) ? name : GetAttribute(KnownAtoms.Class) + " " + name);
        }

        public void RemoveClass(string name)
        {
            string classes = GetAttribute(KnownAtoms.Class);
            if (classes == null || !HasClass(name))
                return;
            SetAttribute(KnownAtoms.Class, string.Join(' ', Array.FindAll(classes.Split(' ', StringSplitOptions.RemoveEmptyEntries), c => c != name)));
        }

        /// <summary>Adds or removes <paramref name="name"/>; returns whether it is there now.</summary>
        public bool ToggleClass(string name, bool? on = null)
        {
            bool wanted = on ?? !HasClass(name);
            if (wanted)
                AddClass(name);
            else
                RemoveClass(name);
            return wanted;
        }

        /// <summary>The text of the element's text descendants; setting it replaces every child with one text node.</summary>
        public string TextContent
        {
            get
            {
                var text = new System.Text.StringBuilder();
                Append(this, text);
                return text.ToString();

                static void Append(ParentNode node, System.Text.StringBuilder text)
                {
                    for (Node child = node.FirstChild; child != null; child = child.NextSibling)
                    {
                        if (child is TextNode t)
                            text.Append(t.Data);
                        else if (child is Element e)
                            Append(e, text);
                    }
                }
            }
            set
            {
                while (FirstChild != null)
                    RemoveChild(FirstChild);
                if (!string.IsNullOrEmpty(value))
                    AppendChild(Document.CreateText(value));
            }
        }

        private static readonly EventListener[] NoListeners = [];

        /// <summary>The element's listeners, replaced (never changed) on add and remove, so a dispatch runs the ones there when it began.</summary>
        internal EventListener[] Listeners { get; private set; } = NoListeners;

        /// <summary>Calls <paramref name="handler"/> for <paramref name="type"/> events at this element or, bubbling or captured, its descendants.</summary>
        public void AddEventListener(UiEventType type, Action<UiEventArgs> handler, bool capture = false)
        {
            ArgumentNullException.ThrowIfNull(handler);
            var listener = new EventListener(type, handler, capture);
            if (Array.IndexOf(Listeners, listener) >= 0)
                return;
            EventListener[] next = new EventListener[Listeners.Length + 1];
            Listeners.CopyTo(next, 0);
            next[^1] = listener;
            Listeners = next;
            Document.ListenerCount++;
        }

        public void RemoveEventListener(UiEventType type, Action<UiEventArgs> handler, bool capture = false)
        {
            int index = Array.IndexOf(Listeners, new EventListener(type, handler, capture));
            if (index < 0)
                return;
            EventListener[] next = new EventListener[Listeners.Length - 1];
            Array.Copy(Listeners, next, index);
            Array.Copy(Listeners, index + 1, next, index, next.Length - index);
            Listeners = next;
            Document.ListenerCount--;
        }
    }
}
