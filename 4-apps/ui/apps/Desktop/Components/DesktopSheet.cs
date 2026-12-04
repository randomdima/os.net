namespace Desktop;

/// <summary>
/// The desktop's own style sheet, over the theme's tokens (<see cref="ThemeSheet"/>). The engine has no CSS grid, so the
/// home screen's grid is a wrapping flex row; the widgets' bars move by <c>transform</c>, which repaints without layout.
/// Areas are told apart by their backgrounds, not borders: the shown tab is the page's background, so it runs into its page
/// with no edge; focus is an accent ring (<c>box-shadow</c>), which takes no space.
/// </summary>
/// <remarks>
/// The system tests read pixels at 100 %: the sidebar is 232 px wide (a rail of 56 px collapsed), tabs are 200 px wide
/// from x = sidebar + 8, and a tab's top padding (y 6 to 12) shows its background alone (Steps.cs, DriveDesktop).
/// </remarks>
public static class DesktopSheet
{
    public const string Css = """
        html, body { height: 100%; margin: 0; }
        body { display: flex; font-family: sans-serif; font-size: 14px; background: var(--os-background); color: var(--os-text); }
        button { font-family: sans-serif; color: var(--os-text); }

        .sidebar { display: flex; flex-direction: column; gap: 8px; width: 232px; flex-shrink: 0; box-sizing: border-box; padding: 12px 10px;
                   background: var(--os-surface); overflow: hidden; }
        .sidebar.rail { width: 56px; padding: 10px 6px; align-items: center; }
        .sidebar-head { display: flex; align-items: center; justify-content: space-between; padding: 0 2px 4px 4px; }
        .brand { font-weight: bold; font-size: 15px; color: var(--os-accent); }
        .toggle { width: 32px; height: 28px; padding: 0; border: 0; border-radius: 8px; background: transparent; color: var(--os-muted); font-size: 15px; }
        .toggle:hover { background: var(--os-raised); color: var(--os-text); }
        .widget { padding: 10px 12px; border-radius: 10px; background: var(--os-raised); }
        .widget.link:hover { background: var(--os-accent-soft); }
        .widget.link:focus { box-shadow: inset 0 0 0 2px var(--os-accent); outline: none; }
        .widget .label { color: var(--os-muted); font-size: 12px; }
        .widget .value { font-size: 15px; margin-top: 3px; }
        .widget .detail { color: var(--os-muted); font-size: 12px; margin-top: 3px; overflow: hidden; white-space: nowrap; text-overflow: ellipsis; }
        .clock { background: transparent; padding: 4px 12px 8px 12px; }
        .clock .value { font-size: 28px; }
        .bar { height: 6px; margin-top: 8px; border-radius: 3px; background: var(--os-surface); overflow: hidden; }
        .bar .fill { height: 6px; border-radius: 3px; background: var(--os-accent); transform-origin: left center; }
        .rail-tabs { display: flex; flex-direction: column; gap: 6px; margin-top: 6px; }
        .rail-tab { width: 40px; height: 40px; padding: 0; display: flex; align-items: center; justify-content: center; border: 0;
                    border-radius: 10px; background: transparent; }
        .rail-tab:hover { background: var(--os-raised); }
        .rail-tab.active { background: var(--os-accent-soft); }
        .rail-tab img { width: 24px; height: 24px; }
        .readouts { display: flex; flex-direction: column; align-items: center; gap: 6px; margin-top: auto; padding-bottom: 4px; color: var(--os-muted); font-size: 12px; }
        .readouts .now { color: var(--os-text); font-size: 13px; }
        .readouts .remote { display: flex; flex-direction: column; align-items: center; }
        .readouts .remote b { color: var(--os-text); font-size: 13px; }
        .readouts .remote .unit { font-size: 10px; }

        .main { display: flex; flex-direction: column; flex: 1; min-width: 0; }
        .tabs { display: flex; align-items: flex-end; gap: 4px; padding: 6px 8px 0 8px; background: var(--os-surface); }
        .tab { display: flex; align-items: center; gap: 8px; width: 200px; min-width: 0; box-sizing: border-box; padding: 6px 6px 8px 12px;
               border-radius: 10px 10px 0 0; background: var(--os-raised); color: var(--os-muted); cursor: default; }
        .tab:hover { color: var(--os-text); }
        .tab.active { background: var(--os-background); color: var(--os-text); }
        .tab .icon { width: 16px; height: 16px; }
        .tab .title { flex: 1; overflow: hidden; white-space: nowrap; text-overflow: ellipsis; }
        .tab .close { width: 22px; height: 22px; padding: 0; border: 0; border-radius: 6px; background: transparent; color: var(--os-muted); font-size: 15px; }
        .tab .close:hover { background: var(--os-accent-soft); color: var(--os-text); }
        .new-tab { width: 30px; height: 28px; margin: 0 0 4px 4px; padding: 0; border: 0; border-radius: 8px; background: transparent; color: var(--os-muted); font-size: 18px; }
        .new-tab:hover { background: var(--os-raised); color: var(--os-text); }

        .content { position: relative; flex: 1; }
        .page { position: absolute; left: 0; top: 0; right: 0; bottom: 0; overflow: auto; }
        .page.hidden { display: none; }

        .home { padding: 40px 48px; }
        .filter { width: 440px; box-sizing: border-box; padding: 10px 16px; font-size: 15px; border: 0; border-radius: 10px;
                  background: var(--os-surface); color: var(--os-text); }
        .filter:focus { box-shadow: 0 0 0 2px var(--os-accent); outline: none; }
        .grid { display: flex; flex-wrap: wrap; gap: 12px; margin-top: 28px; }
        .tile { display: flex; flex-direction: column; align-items: center; gap: 10px; width: 124px; box-sizing: border-box; padding: 16px 6px 14px 6px;
                border: 0; border-radius: 14px; background: var(--os-surface); }
        .tile:hover { background: var(--os-raised); box-shadow: 0 4px 12px var(--os-shadow); }
        .tile:focus { background: var(--os-accent-soft); box-shadow: inset 0 0 0 2px var(--os-accent); outline: none; }
        .tile img { width: 48px; height: 48px; }
        .monogram { display: flex; align-items: center; justify-content: center; width: 48px; height: 48px; border-radius: 12px;
                    background: var(--os-accent-soft); color: var(--os-accent); font-size: 22px; font-weight: bold; }
        .rail-tab .monogram { width: 24px; height: 24px; border-radius: 6px; font-size: 13px; background: transparent; }
        .tile .name { max-width: 108px; overflow: hidden; white-space: nowrap; text-overflow: ellipsis; font-size: 13px; }
        .hint { margin-top: 20px; color: var(--os-muted); font-size: 13px; }

        .app { display: flex; flex-direction: column; gap: 16px; height: 100%; box-sizing: border-box; padding: 24px 32px; }
        .app-head { display: flex; align-items: center; gap: 12px; }
        .app-head img { width: 32px; height: 32px; }
        .app-head .monogram { width: 32px; height: 32px; border-radius: 8px; font-size: 16px; }
        .app-title { font-size: 18px; font-weight: bold; }
        .app-state { color: var(--os-muted); }
        .stop, .reopen { padding: 6px 16px; border: 0; border-radius: 8px; background: var(--os-raised); }
        .stop { margin-left: auto; }
        .stop:hover, .reopen:hover { background: var(--os-accent); color: var(--os-accent-text); }
        .view { display: block; width: 100%; height: 100%; border: 0; background: var(--os-background); }
        .ended { display: flex; flex-direction: column; align-items: flex-start; gap: 14px; padding: 24px 32px; }
        .notice { margin: 0; color: var(--os-muted); }
        .output { flex: 1; margin: 0; padding: 14px 16px; overflow: auto; border-radius: 10px; background: var(--os-surface);
                  font-family: monospace; font-size: 13px; white-space: pre-wrap; }
        """;
}
