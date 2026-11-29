using System.Diagnostics;
using OsNet.Ui.App;
using OsNet.Ui.Components;
using OsNet.Ui.Dom;
using RazorTasks;

// razortasks [SECONDS]: apps/TaskList's task list as a Razor component, rendered into the engine's DOM by DomRenderer
// (Components-Plan.md U4.3). Reports what the first render cost, and at the end what the last event cost.
const string App = "razortasks";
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

(var text, var glyphs) = UiHost.LoadText();
var page = new UiPage(Path.Combine(AppContext.BaseDirectory, "razortasks.html"), Shell, text, glyphs);
long start = Stopwatch.GetTimestamp(), allocated = GC.GetAllocatedBytesForCurrentThread();
var renderer = new DomRenderer(page.Document);
renderer.AddComponentAsync<TaskList>(page.Document.GetElementById("app")).GetAwaiter().GetResult();
Console.WriteLine($"{App}: first render {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms, {(GC.GetAllocatedBytesForCurrentThread() - allocated) / 1024} KiB allocated");
page.BeforeFrame = renderer.Pump;
int code = UiHost.Run(App, page, seconds);
Console.WriteLine($"{App}: last event {renderer.LastEventMilliseconds:F3} ms, {renderer.LastEventAllocated} B allocated (handler, re-render, diff, DOM edits)");
return code;
