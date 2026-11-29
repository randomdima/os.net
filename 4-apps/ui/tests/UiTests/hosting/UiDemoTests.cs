using OsNet.Ui.Components;
using OsNet.Ui.Css;
using OsNet.Ui.Dom;
using OsNet.Ui.Parsing;
using OsNet.Ui.Vulkan;

namespace OsNet.Ui.Tests;

/// <summary>4-apps/ui/apps/UiDemo's tab panel and its examples, driven by pointer and keyboard as a person would.</summary>
[Collection(TextPorts.Collection)]
public class UiDemoTests
{
    private sealed class Demo : IDisposable
    {
        public readonly Document Document;
        public readonly DocumentView View;
        public readonly DomRenderer Razor;
        public readonly Interaction Interaction;
        public readonly int Width, Height;
        private long _now;

        public Demo(int width = 1280, int height = 800)
        {
            (Width, Height) = (width, height);
            (Document, View) = HitTestTests.Page(UiDemo.DemoShell.Html, view => view.Animations.Clock = () => _now);
            Razor = new DomRenderer(Document);
            Razor.AddComponentAsync<UiDemo.DemoRoot>(Document.GetElementById("app")).GetAwaiter().GetResult();
            View.Update(Width, Height);
            Interaction = new Interaction(View, View.Style);
        }

        public Element Id(string id) => Document.GetElementById(id) ?? throw new InvalidOperationException($"no #{id}");

        public IEnumerable<Element> Class(string name)
            => StyleTests.Elements(Document.DocumentElement!, "html:0").Select(e => e.Element).Where(e => e.HasClass(name));

        public string Text(string id) => Id(id).TextContent;

        /// <summary>Clicks the element's centre once what moves it (a toast sliding in) has settled.</summary>
        /// <remarks>Layout boxes are unscrolled: the offsets of the scrollers around the element are taken off.</remarks>
        public void Click(Element element)
        {
            _now += 1000;
            View.Update(Width, Height);
            Layout.LayoutRect box = View.Layout.BoxOf(element);
            int x = (box.X + box.Width / 2) / 64, y = (box.Y + box.Height / 2) / 64;
            for (Element a = element.Parent as Element; a != null; a = a.Parent as Element)
            {
                (int sx, int sy) = View.Scroll.Offset(a);
                x -= sx;
                y -= sy;
            }
            Interaction.PointerMove(x, y);
            Interaction.PointerDown(Interaction.PrimaryButton, x, y);
            Interaction.PointerUp(Interaction.PrimaryButton, x, y);
            View.Update(Width, Height);
        }

        /// <summary>Lets transitions and animations finish.</summary>
        public void Settle()
        {
            _now += 1000;
            View.Update(Width, Height);
        }

        public void Press(UiKey key, int text = 0)
        {
            Interaction.KeyDown(key, UiModifiers.None, text);
            Interaction.KeyUp(key, UiModifiers.None);
        }

        public void Type(Element field, string text)
        {
            Interaction.Focus(field, visible: true);
            foreach (char c in text)
                Interaction.KeyDown(c == ' ' ? UiKey.Space : UiKey.Other, UiModifiers.None, c);
        }

        public void Dispose() => ((IDisposable)Razor).Dispose();
    }

    private static IEnumerable<Element> Children(Element parent)
    {
        for (Element child = parent.FirstElementChild; child != null; child = child.NextElementSibling)
            yield return child;
    }

    [Fact]
    public void TheStyleSheetHasOnlyWhatTheEngineKnows()
    {
        var atoms = new AtomTable();
        var diagnostics = new Diagnostics();
        Document document = MarkupParser.Parse(UiDemo.DemoShell.Html, "uidemo.html", atoms, diagnostics)!;
        Element style = StyleTests.Elements(document.DocumentElement!, "html:0").Select(e => e.Element).Single(e => e.Tag == KnownAtoms.Style);
        CssStyleSheet.Parse(((TextNode)style.FirstChild!).Data, "uidemo.html", CssOrigin.Author, atoms, diagnostics);
        Assert.True(diagnostics.Count == 0, string.Join("\n", Enumerable.Range(0, diagnostics.Count).Select(i => diagnostics[i])));
    }

    [Fact]
    public void TabsSwitchByPointerArrowsAndDigits()
    {
        using var demo = new Demo();
        Assert.NotNull(demo.Document.GetElementById("page-dashboard"));
        demo.Click(demo.Id("tab-form"));
        Assert.NotNull(demo.Document.GetElementById("page-form"));
        Assert.Null(demo.Document.GetElementById("page-dashboard"));
        Assert.Equal("Form", demo.Text("current"));
        Assert.True(demo.Id("tab-form").HasClass("active"));

        demo.Interaction.Focus(demo.Id("tabs"), visible: true);
        demo.Press(UiKey.ArrowRight);
        Assert.NotNull(demo.Document.GetElementById("page-data"));
        demo.Press(UiKey.Other, '6');
        Assert.NotNull(demo.Document.GetElementById("page-scroll"));
        demo.Press(UiKey.ArrowRight);
        Assert.NotNull(demo.Document.GetElementById("page-dashboard"));
        demo.Press(UiKey.End);
        Assert.Equal("Scrolling", demo.Text("current"));
    }

    [Fact]
    public void TheDashboardRefreshesItsMeters()
    {
        using var demo = new Demo();
        Assert.Equal(4, demo.Class("stat").Count());
        Assert.Equal(48, demo.Class("bar").Count());
        string before = string.Join(",", demo.Class("meterpct").Select(e => e.TextContent));
        demo.Click(demo.Id("refresh"));
        Assert.NotEqual(before, string.Join(",", demo.Class("meterpct").Select(e => e.TextContent)));
    }

    [Fact]
    public void TheFormValidatesAsTypedAndCreatesTheAccount()
    {
        using var demo = new Demo();
        demo.Click(demo.Id("tab-form"));
        Assert.NotNull(demo.Id("create").GetAttribute(demo.Document.Atoms.Intern("disabled")));

        demo.Type(demo.Id("fullname"), "Jane Doe");
        Assert.Equal("jane-doe", demo.Id("username").Control.Value);
        Assert.Equal("Jane Doe", demo.Text("pname"));
        demo.Type(demo.Id("email"), "jane@");
        demo.Interaction.Focus(demo.Id("bio"), visible: true);          // leaving the address shows its error
        Assert.Contains(demo.Class("error"), e => e.TextContent.Contains("jane@example.com"));
        Assert.True(demo.Id("email").HasClass("invalid"));
        demo.Type(demo.Id("email"), "example.com");
        Assert.DoesNotContain(demo.Class("error"), e => e.TextContent.Contains("jane@example.com"));

        demo.Click(demo.Id("plan-Team"));
        demo.Click(demo.Id("more"));
        Assert.Equal("6", demo.Text("seats"));
        demo.Click(demo.Class("chip").First(e => e.TextContent == "Graphics"));
        Assert.Equal("1 to fix", demo.Text("missing"));
        demo.Click(demo.Id("terms"));
        Assert.Equal("Ready", demo.Text("missing"));
        demo.Click(demo.Id("create"));
        Assert.Equal("Created jane-doe (Jane Doe, jane@example.com) on Team with 6 seats; interests Graphics, UI", demo.Text("created"));

        demo.Click(demo.Id("reset"));
        Assert.Equal("", demo.Id("fullname").Control.Value);
        Assert.Null(demo.Document.GetElementById("created"));
    }

    [Fact]
    public void TheGridFiltersSortsPagesAndRemovesTheSelected()
    {
        using var demo = new Demo();
        demo.Click(demo.Id("tab-data"));
        Assert.Equal("30 of 30 services", demo.Text("shown"));
        Assert.Equal(8, demo.Class("gridrow").Count(e => !e.HasClass("head")));
        List<string> Names() => demo.Class("c-name").Skip(1).Select(e => e.TextContent).ToList();

        Element cpu = demo.Class("c-cpu").First();
        demo.Click(cpu);
        List<int> Cpus() => demo.Class("c-cpu").Skip(1).Select(e => int.Parse(e.TextContent.TrimEnd('%'))).ToList();
        Assert.Equal(Cpus().Order(), Cpus());
        demo.Click(demo.Class("c-cpu").First());
        Assert.Equal(Cpus().OrderDescending(), Cpus());
        Assert.EndsWith("▼", demo.Class("c-cpu").First().TextContent);

        demo.Click(demo.Id("next"));
        Assert.True(demo.Class("pagebtn").ElementAt(1).HasClass("on"));
        demo.Click(demo.Class("seg").First(e => e.TextContent == "db"));
        Assert.Equal("8 of 30 services", demo.Text("shown"));
        Assert.All(Names(), name => Assert.StartsWith("db-", name));
        demo.Type(demo.Id("search"), "1");
        Assert.All(Names(), name => Assert.Contains("1", name));
        int shown = Names().Count;

        demo.Click(demo.Class("gridrow").First(e => !e.HasClass("head")).FirstElementChild.NextElementSibling);
        Assert.Equal(Names()[0], demo.Id("details").FirstElementChild.TextContent);
        demo.Click(demo.Id("all"));
        Assert.Equal($"Remove {shown}", demo.Text("remove"));
        demo.Click(demo.Id("remove"));
        Assert.Equal($"0 of {30 - shown} services", demo.Text("shown"));
        Assert.Null(demo.Document.GetElementById("details"));
    }

    [Fact]
    public void WidgetsAnswerPointerAndKeys()
    {
        using var demo = new Demo();
        demo.Click(demo.Id("tab-widgets"));
        Assert.Single(demo.Class("foldbody"));
        demo.Click(demo.Class("foldhead").ElementAt(1));
        Assert.Contains("Vulkan", Assert.Single(demo.Class("foldbody")).TextContent);

        Assert.False(demo.Id("switch-bluetooth").HasClass("on"));
        demo.Interaction.Focus(demo.Id("switch-bluetooth"), visible: true);
        demo.Press(UiKey.Space, ' ');
        Assert.True(demo.Id("switch-bluetooth").HasClass("on"));

        string colour = demo.Text("colour");
        demo.Interaction.Focus(demo.Id("hue"), visible: true);
        demo.Press(UiKey.Home);
        Assert.Equal("rgb(217, 38, 38)", demo.Text("colour"));
        Assert.Equal(1, Children(demo.Id("hue")).Count(e => e.HasClass("lit")));
        demo.Click(Children(demo.Id("light")).Last());
        Assert.Equal("rgb(255, 255, 255)", demo.Text("colour"));
        Assert.NotEqual(colour, demo.Text("colour"));

        demo.Click(demo.Id("dialog"));
        Assert.NotNull(demo.Document.GetElementById("modal"));
        demo.Interaction.Focus(demo.Id("cancel"), visible: true);
        demo.Press(UiKey.Escape);
        Assert.Null(demo.Document.GetElementById("modal"));

        demo.Click(demo.Id("toast"));
        Assert.Single(demo.Class("toastitem"));
        demo.Click(demo.Class("close").Single());
        Assert.Empty(demo.Class("toastitem"));
    }

    [Fact]
    public void ThePadReportsPointerWheelAndKeys()
    {
        using var demo = new Demo();
        demo.Click(demo.Id("tab-events"));
        Layout.LayoutRect pad = demo.View.Layout.BoxOf(demo.Id("pad"));
        int x = pad.X / 64 + 100, y = pad.Y / 64 + 100;
        demo.Interaction.PointerMove(x, y);
        Assert.Equal(x.ToString(), demo.Text("px"));
        demo.Interaction.PointerDown(Interaction.PrimaryButton, x, y);
        demo.Interaction.PointerMove(x + 10, y + 5);
        demo.Interaction.PointerUp(Interaction.PrimaryButton, x + 10, y + 5);
        Assert.Equal(2, demo.Class("dotmark").Count());
        demo.View.Update(1280, 800);
        demo.Interaction.Wheel(0, 2, x, y);
        Assert.Equal("1", demo.Text("wheel"));
        demo.Press(UiKey.Other, 'q');
        Assert.Equal("q", demo.Text("key"));
        Assert.Contains(demo.Class("logline"), e => e.TextContent.EndsWith("key q"));
        demo.Click(demo.Id("clear"));
        Assert.Empty(demo.Class("dotmark"));
    }

    [Fact]
    public void ScrollersMoveByLinksKeysAndTheWheel()
    {
        using var demo = new Demo();
        demo.Click(demo.Id("tab-scroll"));
        Element article = demo.Id("article"), section = demo.Id("section-5");
        Assert.True(demo.View.Scroll.Range(article).Y > 0);

        demo.Click(demo.Class("toclink").ElementAt(5));
        Assert.True(section.State.HasFlag(ElementState.Target));
        Layout.LayoutRect top = demo.View.Layout.BoxOf(article), shown = demo.View.Layout.BoxOf(section);
        Assert.Equal(demo.View.Scroll.Offset(article).Y, (shown.Y - top.Y) / 64);
        demo.Click(demo.Class("totop").ElementAt(5));
        Assert.Equal(0, demo.View.Scroll.Offset(article).Y);

        demo.Click(demo.Id("more"));
        Assert.Equal("60 messages", demo.Text("messagecount"));
        demo.Type(demo.Id("message"), "hello");
        demo.Press(UiKey.Enter);
        Assert.Equal("hello", demo.Id("message-60").TextContent);
        demo.View.Update(1280, 800);
        demo.Click(demo.Class("toclink").Single(e => e.HasClass("inline")));
        Element messages = demo.Id("messages");
        Assert.Equal(demo.View.Scroll.Range(messages).Y, demo.View.Scroll.Offset(messages).Y);

        demo.Interaction.Focus(demo.Id("strip"), visible: true);
        demo.Press(UiKey.ArrowRight);
        Assert.True(demo.View.Scroll.Offset(demo.Id("strip")).X > 0);

        // The wheel over the inner box moves it to its end, then the outer box.
        Element inner = demo.Id("inner"), outer = demo.Id("outer");
        Layout.LayoutRect box = demo.View.Layout.BoxOf(inner);
        int x = (box.X + box.Width / 2) / 64, y = (box.Y + box.Height / 2) / 64;
        demo.Interaction.PointerMove(x, y);
        for (int i = 0; i < 40 && demo.View.Scroll.Offset(outer).Y == 0; i++)
        {
            demo.Interaction.Wheel(0, 1, x, y);
            demo.View.Update(1280, 800);
        }
        Assert.Equal(demo.View.Scroll.Range(inner).Y, demo.View.Scroll.Offset(inner).Y);
        Assert.True(demo.View.Scroll.Offset(outer).Y > 0);
    }

    /// <summary>
    /// With OSNET_RENDER_DUMP=1, each tab drawn to .tmp/ui-render/uidemo.TAB.WxH.png, to look at, at a desktop window's
    /// size, a narrow one's, and a phone's either way up; otherwise nothing.
    /// </summary>
    [Theory]
    [InlineData(1280, 800)]
    [InlineData(800, 700)]
    [InlineData(412, 860)]
    [InlineData(860, 380)]
    public void EachTabDrawsToAPngOnRequest(int width, int height)
    {
        if (Environment.GetEnvironmentVariable("OSNET_RENDER_DUMP") != "1" || RenderTests.Device.Value.Device is not { } device)
            return;
        using var demo = new Demo(width, height);
        string directory = Repository.Path(".tmp/ui-render");
        Directory.CreateDirectory(directory);
        foreach (string tab in new[] { "dashboard", "form", "data", "widgets", "events", "scroll" })
        {
            demo.Click(demo.Id("tab-" + tab));
            if (tab == "form")
                demo.Type(demo.Id("fullname"), "Jane Doe");
            demo.Interaction.Focus(demo.Id("tabs"), visible: true);
            demo.Settle();
            Png.Write(Path.Combine(directory, $"uidemo.{tab}.{width}x{height}.png"), width, height, RenderTests.Frame(device, demo.View));
        }
    }

    [Fact]
    public void ATouchSwipeOverTheContentSwitchesTabsAndAMouseDragDoesNot()
    {
        using var demo = new Demo(412, 860);
        Layout.LayoutRect body = demo.View.Layout.BoxOf(demo.Class("tabbody").Single());
        int x = (body.X + body.Width / 2) / 64, y = (body.Y + body.Height / 2) / 64;
        void Swipe(int dx)
        {
            demo.Interaction.PointerMove(x, y);
            demo.Interaction.PointerDown(Interaction.PrimaryButton, x, y);
            demo.Interaction.PointerMove(x + dx, y + 10);
            demo.Interaction.PointerUp(Interaction.PrimaryButton, x + dx, y + 10, click: false);
            demo.Settle();
        }
        demo.Interaction.Touch = true;
        Swipe(-120);
        Assert.Equal("Form", demo.Text("current"));
        Swipe(-120);
        Assert.Equal("Data", demo.Text("current"));
        Swipe(120);
        Assert.Equal("Form", demo.Text("current"));
        Swipe(30);                                                  // too short
        Assert.Equal("Form", demo.Text("current"));
        demo.Interaction.Touch = false;
        Swipe(120);
        Assert.Equal("Form", demo.Text("current"));
    }

    [Fact]
    public void ATabSwitchedAwayUnderThePointerTakesItsHandlersAlong()
    {
        using var demo = new Demo(412, 860);
        demo.Click(demo.Id("tab-events"));
        Layout.LayoutRect pad = demo.View.Layout.BoxOf(demo.Id("pad"));
        demo.Interaction.PointerMove((pad.X + pad.Width / 2) / 64, (pad.Y + pad.Height / 2) / 64);
        demo.Interaction.Focus(demo.Id("tabs"), visible: true);
        demo.Press(UiKey.Other, '4');                               // the pad goes, its pointerleave handler with it
        demo.Settle();
        demo.Interaction.PointerLeave();                            // a lifted finger
        demo.Interaction.PointerMove(10, 10);
        Assert.Equal("Widgets", demo.Text("current"));
    }

    [Fact]
    public void OnAPhoneTheSidePaneGoesBelowAndTheGridDropsColumns()
    {
        using var demo = new Demo(360, 760);
        demo.Click(demo.Id("tab-data"));
        Element side = demo.Class("side").Single();
        Layout.LayoutRect grid = demo.View.Layout.BoxOf(demo.Class("grid").Single()), pane = demo.View.Layout.BoxOf(side);
        Assert.True(pane.Y >= grid.Y + grid.Height, "the details pane is below the grid");
        Assert.True(grid.X + grid.Width <= 360 * 64 && pane.X + pane.Width <= 360 * 64, "nothing is wider than the phone");
        Assert.All(demo.Class("c-memory"), cell => Assert.Equal(0, demo.View.Layout.BoxOf(cell).Width));
        Assert.True(demo.View.Scroll.Range(demo.Id("tabs")).X > 0, "the tab strip scrolls sideways");
    }
}
