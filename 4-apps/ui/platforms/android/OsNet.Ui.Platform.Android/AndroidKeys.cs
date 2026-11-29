using Android.Views;

namespace OsNet.Ui.Platform.Android;

/// <summary>Android's key codes and meta state as the engine's keys and modifiers.</summary>
internal static class AndroidKeys
{
    public static UiKey KeyOf(Keycode code) => code switch
    {
        Keycode.Tab => UiKey.Tab,
        Keycode.Enter or Keycode.NumpadEnter => UiKey.Enter,
        Keycode.Escape => UiKey.Escape,
        Keycode.Space => UiKey.Space,
        Keycode.Del => UiKey.Backspace,                         // Android's DEL is Backspace; FORWARD_DEL is Delete
        Keycode.ForwardDel => UiKey.Delete,
        Keycode.DpadLeft => UiKey.ArrowLeft,
        Keycode.DpadRight => UiKey.ArrowRight,
        Keycode.DpadUp => UiKey.ArrowUp,
        Keycode.DpadDown => UiKey.ArrowDown,
        Keycode.MoveHome => UiKey.Home,
        Keycode.MoveEnd => UiKey.End,
        Keycode.PageUp => UiKey.PageUp,
        Keycode.PageDown => UiKey.PageDown,
        _ => UiKey.Other,
    };

    public static UiModifiers ModifiersOf(MetaKeyStates meta)
        => (meta.HasFlag(MetaKeyStates.ShiftOn) ? UiModifiers.Shift : 0)
           | (meta.HasFlag(MetaKeyStates.CtrlOn) ? UiModifiers.Control : 0)
           | (meta.HasFlag(MetaKeyStates.AltOn) ? UiModifiers.Alt : 0)
           | (meta.HasFlag(MetaKeyStates.MetaOn) ? UiModifiers.Meta : 0);
}
