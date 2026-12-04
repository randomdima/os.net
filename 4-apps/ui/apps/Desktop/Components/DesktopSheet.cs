namespace Desktop;

/// <summary>
/// The desktop's own style sheet, over the theme's tokens (<see cref="ThemeSheet"/>). The engine has no CSS grid, so the
/// home screen's grid is a wrapping flex row; the widgets' bars move by <c>transform</c>, which repaints without layout.
/// One level of background per area (Desktop-Plan.md §3.4): the sidebar and the tab strip are the surface, and what sits on
/// them (widgets, tabs not shown, home's icons) has no background of its own until hovered. The shown tab is the page's
/// background, so it runs into its page with no edge; focus is an accent ring (<c>box-shadow</c>), which takes no space.
/// </summary>
/// <remarks>
/// The system tests read pixels at 100 %: the sidebar is 232 px wide (a rail of 45 px collapsed), the strip is 34 px high
/// with 200 px tabs from x = sidebar, a tab's top padding (y 0 to 6) shows its background alone, and home's tiles are
/// 124 px wide in steps of 136 from x = sidebar + 48, rows 112 px apart from y = 66 (Steps.cs, DriveDesktop, DriveViews;
/// <see cref="HomeScreen"/>'s arrow keys). Hover is the raised colour with a 1 px border ring (<c>box-shadow</c>, no layout).
/// </remarks>
public static class DesktopSheet
{
    public const string Css = """
        html, body { height: 100%; margin: 0; }
        body { display: flex; font-family: sans-serif; font-size: 14px; background: var(--os-background); color: var(--os-text); }
        button { font-family: sans-serif; color: var(--os-text); }

        .sidebar { display: flex; flex-direction: column; gap: 2px; width: 232px; flex-shrink: 0; box-sizing: border-box; padding: 12px 10px;
                   background: var(--os-surface); overflow: hidden; }
        .sidebar.rail { width: 45px; padding: 10px 2px; align-items: center; }
        .sidebar-head { display: flex; align-items: center; justify-content: space-between; padding: 0 2px 4px 12px; }
        .brand { font-weight: bold; font-size: 15px; color: var(--os-accent); }
        .toggle { width: 32px; height: 32px; padding: 0; border: 0; border-radius: 16px; background: transparent; color: var(--os-muted); font-size: 15px; }
        .toggle:hover { background: var(--os-raised); box-shadow: inset 0 0 0 1px var(--os-border); color: var(--os-text); }
        .widget { padding: 10px 12px; border-radius: 14px; background: transparent; }
        .widget.link:hover { background: var(--os-raised); box-shadow: inset 0 0 0 1px var(--os-border); }
        .widget.link:focus { box-shadow: inset 0 0 0 2px var(--os-accent); outline: none; }
        .widget .label { color: var(--os-muted); font-size: 12px; }
        .widget .value { font-size: 16px; margin-top: 2px; }
        .widget .detail { color: var(--os-muted); font-size: 12px; margin-top: 3px; overflow: hidden; white-space: nowrap; text-overflow: ellipsis; }
        .clock { padding: 6px 12px 14px 12px; }
        .clock .value { font-size: 34px; }
        .bar { height: 4px; margin-top: 8px; border-radius: 2px; background: var(--os-raised); overflow: hidden; }
        .widget.link:hover .bar { background: var(--os-border); }
        .bar .fill { height: 4px; border-radius: 2px; background: var(--os-accent); transform-origin: left center; }
        .readouts { display: flex; flex-direction: column; align-items: center; gap: 10px; margin-top: 12px; color: var(--os-muted); font-size: 10px;
                     white-space: nowrap; }
        .readouts .now { color: var(--os-text); font-size: 13px; }
        .readout { display: flex; flex-direction: column; align-items: center; }
        .readout b { color: var(--os-text); font-size: 13px; }

        .main { display: flex; flex-direction: column; flex: 1; min-width: 0; }
        .tabs { display: flex; align-items: center; background: var(--os-surface); }
        .tab { display: flex; align-items: center; gap: 8px; width: 200px; min-width: 0; box-sizing: border-box; padding: 6px 6px 6px 12px;
               background: transparent; color: var(--os-muted); cursor: default; }
        .tab:hover { background: var(--os-raised); box-shadow: inset 0 0 0 1px var(--os-border); color: var(--os-text); }
        .tab.active { background: var(--os-background); color: var(--os-text); }
        .tab .icon { width: 16px; height: 16px; }
        .tab .title { flex: 1; overflow: hidden; white-space: nowrap; text-overflow: ellipsis; }
        .tab .close { width: 22px; height: 22px; padding: 0; border: 0; border-radius: 11px; background: transparent; color: var(--os-muted); font-size: 15px; }
        .tab .close:hover { background: var(--os-border); color: var(--os-text); }
        .new-tab { width: 28px; height: 28px; margin: 0 4px; padding: 0; border: 0; border-radius: 14px; background: transparent; color: var(--os-muted); font-size: 18px; }
        .new-tab:hover { background: var(--os-raised); box-shadow: inset 0 0 0 1px var(--os-border); color: var(--os-text); }

        .content { position: relative; flex: 1; }
        .page { position: absolute; left: 0; top: 0; right: 0; bottom: 0; overflow: auto; }
        .page.hidden { display: none; }

        .home { min-height: 100%; box-sizing: border-box; padding: 32px 48px; }
        .home:focus { outline: none; }
        .query { margin-bottom: 20px; font-size: 22px; }
        .query .caret { display: inline-block; width: 2px; height: 24px; margin-left: 2px; vertical-align: text-bottom; background: var(--os-accent); }
        .grid { display: flex; flex-wrap: wrap; gap: 12px; }
        .tile { display: flex; flex-direction: column; align-items: center; gap: 8px; width: 124px; height: 100px; box-sizing: border-box; padding: 8px 4px;
                border: 0; border-radius: 16px; background: transparent; }
        .tile:hover { background: var(--os-raised); box-shadow: inset 0 0 0 1px var(--os-border); }
        .tile img, .tile .monogram { width: 60px; height: 60px; border-radius: 15px; }
        .tile:focus { outline: none; }
        .tile:focus img, .tile:focus .monogram { box-shadow: 0 0 0 3px var(--os-accent); }
        .monogram { display: flex; align-items: center; justify-content: center; width: 48px; height: 48px; border-radius: 12px;
                    background: var(--os-accent); color: var(--os-accent-text); font-size: 26px; font-weight: bold; }
        .tile .name { max-width: 116px; overflow: hidden; white-space: nowrap; text-overflow: ellipsis; font-size: 13px; }
        .hint { margin-top: 20px; color: var(--os-muted); font-size: 13px; }

        .app { display: flex; flex-direction: column; gap: 16px; height: 100%; box-sizing: border-box; padding: 24px 32px; }
        .app-head { display: flex; align-items: center; gap: 12px; }
        .app-head img { width: 32px; height: 32px; }
        .app-head .monogram { width: 32px; height: 32px; border-radius: 9px; font-size: 16px; }
        .app-title { font-size: 18px; font-weight: bold; }
        .app-state { color: var(--os-muted); }
        .stop, .reopen { padding: 7px 18px; border: 0; border-radius: 16px; background: var(--os-surface); }
        .stop { margin-left: auto; }
        .stop:hover, .reopen:hover { background: var(--os-accent); color: var(--os-accent-text); }
        .view { display: block; width: 100%; height: 100%; border: 0; background: var(--os-background); }
        .ended { display: flex; flex-direction: column; align-items: flex-start; gap: 14px; padding: 24px 32px; }
        .notice { margin: 0; color: var(--os-muted); }
        .output { flex: 1; margin: 0; padding: 14px 16px; overflow: auto; border-radius: 14px; background: var(--os-surface);
                  font-family: monospace; font-size: 13px; white-space: pre-wrap; }
        """;
}
