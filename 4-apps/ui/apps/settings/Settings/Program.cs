using OsNet.Ui;
using OsNet.Ui.App;
using OsNet.Ui.Dom;

// settings [SECONDS]: a settings panel in C# on the engine's DOM API (Components-Plan.md U4.1). The markup is the panel's
// structure; the code wires its controls: a checkbox switches the dark theme, two buttons change the preview's font size,
// and Save reads the form and prints what it saved.
const string App = "settings";
int seconds = args.Length > 0 && int.TryParse(args[0], out int s) ? s : 0;

const string Markup = """
    <!DOCTYPE html>
    <html><head><style>
    body { margin: 0; font-family: sans-serif; background: #f4f5f7; color: #111827; }
    .dark body { background: #111827; color: #f9fafb; }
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
    <body><div class="panel">
    <h1>Settings</h1>
    <div class="row"><input type="checkbox" id="dark"><label for="dark">Dark theme</label></div>
    <div class="row"><input type="checkbox" id="notify" checked><label for="notify">Notifications</label></div>
    <div class="row">Text size <button id="smaller">&#8722;</button> <span class="size" id="size">16</span> <button id="larger">+</button></div>
    <div id="preview" style="font-size: 16px">The quick brown fox</div>
    <div class="row">Name <input id="name" value="Jane Doe"></div>
    <button id="save">Save</button>
    <div id="status"></div>
    </div></body></html>
    """;

(var text, var glyphs) = UiHost.LoadText();
var page = new UiPage(Path.Combine(AppContext.BaseDirectory, "settings.html"), Markup, text, glyphs);
foreach (Diagnostic diagnostic in page.Diagnostics)
    Console.WriteLine($"{App}: {diagnostic}");
Document document = page.Document;
Element Find(string id) => document.GetElementById(id);

int size = 16;
Element preview = Find("preview"), sizeLabel = Find("size"), status = Find("status");
Find("dark").AddEventListener(UiEventType.Change, e =>
{
    bool dark = document.DocumentElement.ToggleClass("dark", Find("dark").State.HasFlag(ElementState.Checked));
    Console.WriteLine($"{App}: theme {(dark ? "dark" : "light")}");
});
void Resize(int by)
{
    size = Math.Clamp(size + by, 10, 32);
    sizeLabel.TextContent = size.ToString();
    preview.SetAttribute("style", $"font-size: {size}px");
}
Find("smaller").AddEventListener(UiEventType.Click, _ => Resize(-2));
Find("larger").AddEventListener(UiEventType.Click, _ => Resize(2));
Find("save").AddEventListener(UiEventType.Click, _ =>
{
    string name = Find("name").Control.Value;
    bool dark = Find("dark").State.HasFlag(ElementState.Checked), notify = Find("notify").State.HasFlag(ElementState.Checked);
    string saved = $"{name}, {size} px, {(dark ? "dark" : "light")}, notifications {(notify ? "on" : "off")}";
    status.TextContent = "Saved: " + saved;
    Console.WriteLine($"{App}: saved {saved}");
});
return UiHost.Run(App, page, seconds);
