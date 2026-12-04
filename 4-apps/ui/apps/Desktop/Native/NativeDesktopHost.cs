using BlazorNative;
using BlazorNative.Components;
using BlazorNative.Css;
using Microsoft.AspNetCore.Components;

namespace Desktop;

/// <summary>
/// <see cref="IDesktopHost"/> on Blazor Native's public API: the shortcuts as a key filter on the page's interaction, which
/// sees keys before any element, a view's included (Mirror-Plan N2); the theme sheet served by the page itself
/// (<see cref="BlazorNative.App.UiPage.Hosted"/>), which views link, and the theme's colour scheme as the media features
/// of every view's frame (<see cref="DocumentFrames.SetPreferences"/>), so a view that links no sheet follows it too.
/// </summary>
public sealed class NativeDesktopHost : IDesktopHost, IDisposable
{
    private readonly UiWindow _window;
    private readonly BlazorNativeViews _views;
    private readonly UiKeyFilter _filter;
    private Interaction _interaction;
    private (DesktopTheme Theme, DesktopAccent Accent)? _theme;

    public NativeDesktopHost(UiWindow window, BlazorNativeViews views)
    {
        _window = window;
        _views = views;
        _views.Changed += OnViewChanged;
        _filter = Filter;
        // A page rendered as a whole document is made after its first render, which makes this: filter from its first frame.
        if (window.Page != null)
            Attach();
        else
            window.RequestAnimationFrame(_ => Attach());
    }

    public event Action<DesktopShortcut> Shortcut;

    /// <summary>The media features the views' documents see for the theme; the desktop's own page follows the platform's.</summary>
    public MediaPreferences ViewPreferences { get; private set; }

    private void Attach()
    {
        _interaction = _window.Page.Interaction;
        _interaction.AddKeyFilter(_filter);
        if (_theme is { } theme)
            SetTheme(theme.Theme, theme.Accent);
    }

    public void SetTheme(DesktopTheme theme, DesktopAccent accent)
    {
        _theme = (theme, accent);
        ViewPreferences = new MediaPreferences(theme == DesktopTheme.Light ? PreferredColorScheme.Light : PreferredColorScheme.Dark);
        _window.Page?.Hosted.Set(ThemeSheet.Url, ThemeSheet.Css(theme, accent));
        foreach (UiView view in _views.Views)
            Prefer(view);
    }

    /// <summary>A view opened or changed: its frame, once it has one, sees the theme's colour scheme.</summary>
    private void OnViewChanged(UiView view) => Prefer(view);

    private void Prefer(UiView view)
    {
        if (_window.Page is { } page && view.Applier.Frame is { } frame && _theme != null)
            page.View.Frames.SetPreferences(frame, ViewPreferences);
    }

    public double WidthOf(ElementReference element) => _window.Page == null ? 0 : element.GetBoundingClientRect().Width;

    private bool Filter(UiKey key, UiModifiers modifiers, int text, bool down)
    {
        if (ShortcutOf(key, modifiers, text) is not { } shortcut)
            return false;
        if (down)
            Shortcut?.Invoke(shortcut);
        return true;
    }

    /// <summary>
    /// The desktop's shortcuts, a short set as browsers have them: Ctrl+T, Ctrl+W, Ctrl+Tab and Ctrl+PageDown, Ctrl+Shift+Tab
    /// and Ctrl+PageUp, Ctrl+1 to Ctrl+8 and Ctrl+9 for the last, Ctrl+Shift+PageUp and PageDown to move a tab, Ctrl+B for the
    /// sidebar. Every other key reaches the page. A key's text is the character it types without Control (Input-Plan, os.net's
    /// input service), so a release, which types nothing, is matched by its key only where it has one.
    /// </summary>
    public static DesktopShortcut? ShortcutOf(UiKey key, UiModifiers modifiers, int text)
    {
        const UiModifiers Control = UiModifiers.Control, ControlShift = UiModifiers.Control | UiModifiers.Shift;
        return (key, modifiers) switch
        {
            (UiKey.Tab, Control) or (UiKey.PageDown, Control) => new DesktopShortcut(DesktopAction.NextTab),
            (UiKey.Tab, ControlShift) or (UiKey.PageUp, Control) => new DesktopShortcut(DesktopAction.PreviousTab),
            (UiKey.PageUp, ControlShift) => new DesktopShortcut(DesktopAction.MoveTabLeft),
            (UiKey.PageDown, ControlShift) => new DesktopShortcut(DesktopAction.MoveTabRight),
            (UiKey.Other, Control) => char.ToLowerInvariant((char)text) switch
            {
                't' => new DesktopShortcut(DesktopAction.NewTab),
                'w' => new DesktopShortcut(DesktopAction.CloseTab),
                'b' => new DesktopShortcut(DesktopAction.ToggleSidebar),
                >= '1' and <= '8' => new DesktopShortcut(DesktopAction.SelectTab, text - '1'),
                '9' => new DesktopShortcut(DesktopAction.SelectTab, int.MaxValue),
                _ => null,
            },
            _ => null,
        };
    }

    public void Dispose()
    {
        _views.Changed -= OnViewChanged;
        _interaction?.RemoveKeyFilter(_filter);
    }
}
