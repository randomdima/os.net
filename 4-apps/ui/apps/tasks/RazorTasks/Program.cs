using OsNet.Ui.Components;
using RazorTasks;

// razortasks [SECONDS] | --bench N [FONTDIR]: 4-apps/ui/apps/tasks/TaskList's task list as a Razor component, rendered into the engine's DOM by DomRenderer
// (Components-Plan.md U4.3, U4.4). RazorHost reports what the first render cost, and at the end what the last event cost.
const string App = "razortasks";
if (args.Length >= 2 && args[0] == "--bench" && int.TryParse(args[1], out int changes) && changes > 0)
    return Bench.Run(App, changes, args.Length > 2 ? args[2] : null);
int seconds = args.Length > 0 && int.TryParse(args[0], out int s) ? s : 0;

const string Shell = """
    <!DOCTYPE html>
    <html><head><style>
    body { margin: 0; font-family: sans-serif; background: #f4f5f7; color: #111827; }
    .panel { width: 460px; margin: 40px; padding: 20px; border: 1px solid #d1d5db; border-radius: 8px; background: #ffffff; }
    h1 { margin: 0 0 16px 0; font-size: 22px; }
    .row { margin-bottom: 12px; }
    input { width: 300px; }
    ul { margin: 0; padding: 0; }
    li { padding: 6px 8px; border-bottom: 1px solid #e5e7eb; }
    li:hover { background: #eef4fb; }
    .remove { margin-left: 12px; padding: 0 6px; }
    #count { margin-top: 10px; color: #6b7280; }
    </style></head>
    <body><div id="app"></div></body></html>
    """;

return RazorHost.Run<TaskList>(App, Shell, seconds);
