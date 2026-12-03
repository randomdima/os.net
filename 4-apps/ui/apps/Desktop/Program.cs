using Microsoft.Extensions.DependencyInjection;
using OsNet.Apps;
using OsNet.Devices;
using BlazorNative.Components;

// desktop [SECONDS] [--measure]: os.net's system UI (System-UI-Plan.md U5.2): the installed apps to start, the running ones with
// their state and a Stop, and the captured output of the one selected. Razor components (DesktopRoot) on the engine.
const string App = "desktop";
int seconds = args.Length > 0 && int.TryParse(args[0], out int s) ? s : 0;
Desktop.Measure.Enabled = args.Contains("--measure");

const string Shell = """
    <!DOCTYPE html>
    <html><head><style>
    body { margin: 0; font-family: sans-serif; font-size: 15px; background: #0f172a; color: #e2e8f0; }
    .desktop { display: flex; flex-direction: column; min-height: 100vh; }
    header { display: flex; justify-content: space-between; padding: 10px 18px; background: #1e293b; border-bottom: 1px solid #334155; }
    .brand { font-weight: bold; }
    .summary, .status { color: #94a3b8; }
    .light, .light body { background: #f1f5f9; color: #0f172a; }
    .light header { background: #e2e8f0; border-color: #cbd5e1; }
    .light .panel { background: #ffffff; border-color: #cbd5e1; }
    .light h2 { color: #334155; }
    .setting { margin-bottom: 6px; }
    .layout, .scale { margin-left: 6px; padding: 1px 8px; }
    .layout.chosen, .scale.chosen { font-weight: bold; }
    main { display: flex; gap: 16px; padding: 16px; }
    .panel { background: #1e293b; border: 1px solid #334155; border-radius: 8px; padding: 12px; }
    #launcher { width: 260px; }
    #running { width: 420px; }
    .column { display: flex; flex-direction: column; gap: 16px; flex-grow: 1; }
    /* The list and the output take what the viewport leaves, so the settings stay on screen at 1280x720 CSS px (a QHD
       monitor at the default 200 %); at 1280x800 they are the 560 and 160 px they were. */
    #output pre { height: calc(100vh - 640px); min-height: 60px; }
    .terminal { height: 270px; overflow: hidden; font-family: monospace; font-size: 13px; white-space: pre; }
    .line { height: 15px; }
    #command { width: 100%; font-family: monospace; margin-top: 6px; }
    h2 { margin: 0 0 10px 0; font-size: 16px; color: #cbd5e1; }
    #filter { width: 220px; margin-bottom: 8px; }
    .apps { height: calc(100vh - 240px); overflow: auto; }
    .launch { display: block; width: 220px; margin-bottom: 4px; text-align: left; padding: 3px 8px; }
    .row { display: flex; gap: 10px; padding: 4px 6px; border-bottom: 1px solid #334155; }
    .row.selected { background: #334155; }
    .id { width: 32px; color: #94a3b8; }
    .name { width: 120px; }
    .state { width: 150px; color: #94a3b8; }
    pre { margin: 0; font-family: monospace; font-size: 13px; white-space: pre-wrap; height: 560px; overflow: auto; }
    </style></head>
    <body><div id="app"></div></body></html>
    """;

IServiceProvider host = OsNet.Runtime.App.Services;
int exitCode = RazorHost.Run<Desktop.DesktopRoot>(App, Shell, seconds, started: page => { if (Desktop.Measure.Enabled) Desktop.Measure.Watch(page); },
    configureServices: services => services.AddSingleton((IAppManager)host.GetService(typeof(IAppManager)))
        .AddSingleton((IShell)host.GetService(typeof(IShell))).AddSingleton((IInput)host.GetService(typeof(IInput)))
        .AddSingleton((IDisplaySettings)host.GetService(typeof(IDisplaySettings)))
        .AddSingleton((ISystemStatus)host.GetService(typeof(ISystemStatus))).AddSingleton((IAppEnvironment)host.GetService(typeof(IAppEnvironment))));
if (Desktop.Measure.Enabled)
    Desktop.Measure.Report();
return exitCode;
