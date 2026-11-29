using OsNet.Ui.Components;
using RazorSettings;

// razorsettings [SECONDS]: 4-apps/ui/apps/settings/Settings's panel as a Razor component (Components-Plan.md U4.4): the same controls and
// output, the theme and sizes as component state, the form read through @bind.
const string App = "razorsettings";
int seconds = args.Length > 0 && int.TryParse(args[0], out int s) ? s : 0;

const string Shell = """
    <!DOCTYPE html>
    <html><head><style>
    body { margin: 0; font-family: sans-serif; }
    .app { min-height: 100vh; overflow: hidden; background: #f4f5f7; color: #111827; }
    .app.dark { background: #111827; color: #f9fafb; }
    .panel { width: 420px; margin: 40px; padding: 20px; border: 1px solid #d1d5db; border-radius: 8px; background: #ffffff; }
    .dark .panel { background: #1f2937; border-color: #374151; }
    h1 { margin: 0 0 16px 0; font-size: 22px; }
    .row { margin-bottom: 14px; }
    label { margin-left: 6px; }
    .size { display: inline-block; width: 28px; text-align: center; }
    button { padding: 4px 10px; }
    #preview { margin: 8px 0; padding: 8px; border: 1px dashed #9ca3af; }
    #status { margin-top: 12px; color: #2e6da4; }
    </style></head>
    <body><div id="app"></div></body></html>
    """;

return RazorHost.Run<SettingsPanel>(App, Shell, seconds);
