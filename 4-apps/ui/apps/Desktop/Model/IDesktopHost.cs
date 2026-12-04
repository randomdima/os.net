using Microsoft.AspNetCore.Components;

namespace Desktop;

/// <summary>
/// What the desktop's page needs beyond HTML and Blazor (Desktop-Plan.md §4.1, Blazor Native's Hosting-Model-Plan §2): its
/// shortcuts, taken before anything on the page sees the keys; the theme every view follows; an element's width.
/// </summary>
/// <remarks>Implemented at native startup (<c>NativeDesktopHost</c>); the web build (Desktop-Plan DT9) implements it over the browser.</remarks>
public interface IDesktopHost
{
    /// <summary>One of the desktop's shortcuts was pressed, wherever the focus was. Raised on the UI thread.</summary>
    event Action<DesktopShortcut> Shortcut;

    /// <summary>
    /// The theme every document on the desktop's site follows: the theme sheet at <see cref="ThemeSheet.Url"/> and the
    /// colour scheme views' media features see. The desktop's own page renders <see cref="ThemeSheet.Css"/> itself.
    /// </summary>
    void SetTheme(DesktopTheme theme);

    /// <summary>The element's border-box width in CSS px, as the DOM's <c>getBoundingClientRect().width</c>; 0 before its first layout.</summary>
    double WidthOf(ElementReference element);

    /// <summary>Completes once the page has been laid out: in a browser at once, natively after the page's first frame.</summary>
    /// <remarks>
    /// Blazor Native drops <c>ElementReference.FocusAsync</c> asked for before a whole-document page's first layout (the
    /// first render's <c>OnAfterRenderAsync</c>), where a browser focuses: a first focus awaits this (Desktop-Plan §9, DT1).
    /// </remarks>
    Task LaidOut();
}

public enum DesktopAction
{
    NewTab,
    CloseTab,
    NextTab,
    PreviousTab,

    /// <summary>The tab at <see cref="DesktopShortcut.Index"/>, from 0; past the last, the last.</summary>
    SelectTab,

    MoveTabLeft,
    MoveTabRight,
    ToggleSidebar,
}

/// <param name="Index">For <see cref="DesktopAction.SelectTab"/>: the tab's place, from 0; <see cref="int.MaxValue"/> for the last.</param>
public readonly record struct DesktopShortcut(DesktopAction Action, int Index = 0);
