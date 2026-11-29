using System;

namespace OsNet.Devices
{
    public enum InputEventKind : byte
    {
        KeyDown,
        KeyUp,

        /// <summary>The pointer moved: <see cref="InputEvent.X"/> and <see cref="InputEvent.Y"/> are its new position on the screen.</summary>
        PointerMove,
        ButtonDown,
        ButtonUp,

        /// <summary>The wheel turned: <see cref="InputEvent.DeltaX"/> and <see cref="InputEvent.DeltaY"/> in notches, positive right and down.</summary>
        Wheel,
    }

    [Flags]
    public enum KeyModifiers : ushort
    {
        None = 0,
        Shift = 1,
        Control = 2,
        Alt = 4,
        Meta = 8,
        AltGraph = 16,
        CapsLock = 32,
        NumLock = 64,
    }

    public enum PointerButton : byte
    {
        None,
        Left,
        Right,
        Middle,
        Back,
        Forward,
    }

    /// <summary>Keys that produce no text, as the layout names them (Input-Plan.md §4); <see cref="Character"/> when the key's meaning is its text.</summary>
    public enum NamedKey : byte
    {
        Unidentified,
        Character,
        Enter,
        Tab,
        Backspace,
        Escape,
        Delete,
        Insert,
        Home,
        End,
        PageUp,
        PageDown,
        ArrowLeft,
        ArrowRight,
        ArrowUp,
        ArrowDown,
        Shift,
        Control,
        Alt,
        AltGraph,
        Meta,
        CapsLock,
        NumLock,
        ScrollLock,
        Pause,
        PrintScreen,
        ContextMenu,
        F1, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12,

        /// <summary>A dead key: its text combines with the next key's.</summary>
        Dead,
    }

    /// <summary>
    /// One input event (Input-Plan.md §3.3, §4): a key with its physical code (a USB HID keyboard usage, layout-independent),
    /// its meaning after the layout and its text; or the pointer's position, a button or the wheel. A small value, queued
    /// without allocation.
    /// </summary>
    public readonly record struct InputEvent(InputEventKind Kind, long Timestamp)
    {
        /// <summary>The key's USB HID usage (page 7): 4 is A, 0x28 Enter, 0x4F the right arrow.</summary>
        public ushort Code { get; init; }

        public NamedKey Key { get; init; }

        /// <summary>The code point the key produces, or 0.</summary>
        public int Text { get; init; }

        public KeyModifiers Modifiers { get; init; }

        /// <summary>A key held down repeats as KeyDown events with this set.</summary>
        public bool Repeat { get; init; }

        /// <summary>The pointer's position in screen pixels, on every pointer event.</summary>
        public int X { get; init; }
        public int Y { get; init; }

        public PointerButton Button { get; init; }
        public int DeltaX { get; init; }
        public int DeltaY { get; init; }

        public bool IsKey => Kind is InputEventKind.KeyDown or InputEventKind.KeyUp;
    }

    /// <summary>
    /// The input port (Input-Plan.md §3.3): events go to the newest open queue while the screen is lent, the console's
    /// otherwise. An app that shows its UI full screen opens one.
    /// </summary>
    public interface IInput
    {
        /// <summary>A queue of this app's events, until disposed (or the app stops).</summary>
        IInputQueue Open();
    }

    /// <summary>Events in arrival order, read on the app's UI thread; full, it drops the oldest and counts them.</summary>
    public interface IInputQueue : IDisposable
    {
        bool TryRead(out InputEvent inputEvent);

        /// <summary>Waits up to <paramref name="milliseconds"/> (-1: without limit) for an event; true when one is there.</summary>
        bool Wait(int milliseconds);

        /// <summary>Events lost to a full queue.</summary>
        long Dropped { get; }
    }
}
