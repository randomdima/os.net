using OsNet.Ui.Layout;

namespace OsNet.Ui.Tests;

[Collection(TextPorts.Collection)]
public class LayoutDebug
{
    [Fact(Skip = "debugging aid: prints the box tree of a page")]
    public void Dump()
    {
        (_, LayoutEngine engine) = LayoutTests.Layout("02-text");
        void Walk(LayoutBox box, string indent)
        {
            Console.WriteLine(indent + box + (box.Text != null ? " \"" + box.Text.Data.Replace("\n", "\\n") + "\"" : ""));
            foreach (LayoutBox child in box.Children)
                Walk(child, indent + "  ");
        }
        Walk(engine.Root, "");
    }
}
