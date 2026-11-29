using System.Text;
using Android.Runtime;
using Android.Views;
using Android.Views.InputMethods;
using Java.Lang;

namespace OsNet.Ui.Platform.Android;

/// <summary>
/// What the on-screen keyboard types, as keys. The engine has no composition (IME preedit), so the word a keyboard composes
/// is typed as it changes: Backspace over what differs from the last version, then the rest of the new one. Text it commits
/// replaces the composed word the same way.
/// </summary>
internal sealed class TextConnection(UiSurfaceView view) : BaseInputConnection(view, fullEditor: false)
{
    private string _composing = "";

    public override bool CommitText(ICharSequence text, int newCursorPosition)
    {
        Replace(text?.ToString() ?? "");
        _composing = "";
        return true;
    }

    public override bool SetComposingText(ICharSequence text, int newCursorPosition)
    {
        string composing = text?.ToString() ?? "";
        Replace(composing);
        _composing = composing;
        return true;
    }

    public override bool FinishComposingText()
    {
        _composing = "";
        return true;
    }

    public override bool DeleteSurroundingText(int beforeLength, int afterLength)
    {
        for (int i = 0; i < beforeLength; i++)
            view.Press(UiKey.Backspace);
        for (int i = 0; i < afterLength; i++)
            view.Press(UiKey.Delete);
        return true;
    }

    public override bool SendKeyEvent(KeyEvent e)
    {
        if (e != null)
            view.Key(e, down: e.Action == KeyEventActions.Down);
        return true;
    }

    /// <summary>The keyboard's action key (Done): Enter, which submits a form.</summary>
    public override bool PerformEditorAction([GeneratedEnum] ImeAction actionCode)
    {
        view.Press(UiKey.Enter);
        return true;
    }

    /// <summary>Types <paramref name="text"/> in place of the composed word: Backspace over what differs, then the rest.</summary>
    private void Replace(string text)
    {
        Rune[] old = [.. _composing.EnumerateRunes()], updated = [.. text.EnumerateRunes()];
        int same = 0;
        while (same < old.Length && same < updated.Length && old[same] == updated[same])
            same++;
        for (int i = same; i < old.Length; i++)
            view.Press(UiKey.Backspace);
        for (int i = same; i < updated.Length; i++)
        {
            int c = updated[i].Value;
            if (c == '\n')
                view.Press(UiKey.Enter);
            else
                view.Press(c == ' ' ? UiKey.Space : UiKey.Other, c);
        }
    }
}
