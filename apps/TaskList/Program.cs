using OsNet.Ui;
using OsNet.Ui.App;
using OsNet.Ui.Dom;

// tasklist [SECONDS]: a task list on the engine's DOM API (Components-Plan.md U4.2). Its items are elements the code makes:
// Enter in the new-task field (or Add) appends one, typing in the filter shows only the matching ones as you type, and
// each item's × removes it. Every change prints what is shown.
const string App = "tasklist";
int seconds = args.Length > 0 && int.TryParse(args[0], out int s) ? s : 0;

const string Markup = """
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
    <body><div class="panel">
    <h1>Tasks</h1>
    <div class="row"><input id="new" placeholder="New task"> <button id="add">Add</button></div>
    <div class="row"><input id="filter" placeholder="Filter"></div>
    <ul id="list"></ul>
    <div id="count"></div>
    </div></body></html>
    """;

(var text, var glyphs) = UiHost.LoadText();
var page = new UiPage(Path.Combine(AppContext.BaseDirectory, "tasklist.html"), Markup, text, glyphs);
foreach (Diagnostic diagnostic in page.Diagnostics)
    Console.WriteLine($"{App}: {diagnostic}");
Document document = page.Document;
Element list = document.GetElementById("list"), count = document.GetElementById("count");
Element newTask = document.GetElementById("new"), filter = document.GetElementById("filter");
var tasks = new List<string> { "Write report", "Buy bread", "Call Jane", "Water plants" };

// The list is made anew from the tasks and the filter: an li per shown task, with its × button.
void Render(string change)
{
    while (list.FirstChild != null)
        list.RemoveChild(list.FirstChild);
    string wanted = filter.Control.Value;
    var shown = tasks.Where(t => t.Contains(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
    foreach (string task in shown)
    {
        Element item = document.CreateElement("li");
        item.AppendChild(document.CreateText(task));
        Element remove = document.CreateElement("button");
        remove.AddClass("remove");
        remove.TextContent = "×";
        remove.AddEventListener(UiEventType.Click, _ =>
        {
            tasks.Remove(task);
            Render($"removed {task}");
        });
        item.AppendChild(remove);
        list.AppendChild(item);
    }
    count.TextContent = $"{shown.Count} of {tasks.Count} shown";
    Console.WriteLine($"{App}: {change}; shown {shown.Count} of {tasks.Count}: {string.Join(", ", shown)}");
}

void Add()
{
    string task = newTask.Control.Value.Trim();
    if (task.Length == 0)
        return;
    tasks.Add(task);
    newTask.Control.Value = "";
    Render($"added {task}");
}

document.GetElementById("add").AddEventListener(UiEventType.Click, _ => Add());
newTask.AddEventListener(UiEventType.KeyDown, e =>
{
    if (e.Key == UiKey.Enter)
        Add();
});
filter.AddEventListener(UiEventType.Input, _ => Render($"filter '{filter.Control.Value}'"));
Render("started");
return UiHost.Run(App, page, seconds);
