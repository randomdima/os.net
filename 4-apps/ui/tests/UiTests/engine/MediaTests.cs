using OsNet.Ui.Css;
using OsNet.Ui.Dom;

namespace OsNet.Ui.Tests;

/// <summary>@media (Media Queries Level 4's subset): which queries match a viewport, and rules that come and go with its size.</summary>
[Collection(TextPorts.Collection)]
public class MediaTests
{
    private static (CssMedia Media, Diagnostics Diagnostics) Parse(string prelude)
    {
        var diagnostics = new Diagnostics();
        CssStyleSheet sheet = CssStyleSheet.Parse($"@media {prelude} {{ p {{ color: red }} }}", "page.css", CssOrigin.Author, new AtomTable(), diagnostics);
        return (Assert.Single(sheet.Media), diagnostics);
    }

    [Theory]
    [InlineData("(max-width: 600px)", true, false)]
    [InlineData("(min-width: 37.5em)", false, true)]
    [InlineData("screen and (min-width: 500px) and (max-width: 1300px)", false, true)]
    [InlineData("(width < 600px)", true, false)]
    [InlineData("(600px <= width)", false, true)]
    [InlineData("(400px < width) and (height >= 500px)", false, true)]
    [InlineData("(orientation: portrait)", true, false)]
    [InlineData("only screen and (orientation: landscape)", false, true)]
    [InlineData("not all and (orientation: portrait)", false, true)]
    [InlineData("print, (max-height: 600px)", false, true)]
    [InlineData("all", true, true)]
    [InlineData("print", false, false)]
    public void AQueryMatchesThePhoneOrTheDesktop(string prelude, bool phone, bool desktop)
    {
        (CssMedia media, Diagnostics diagnostics) = Parse(prelude);
        Assert.Equal(0, diagnostics.Count);
        Assert.Equal(phone, media.Matches(400, 800));
        Assert.Equal(desktop, media.Matches(1200, 600));
    }

    [Theory]
    [InlineData("(hover: hover)")]
    [InlineData("(min-width: 50%)")]
    [InlineData("screen (min-width: 1px)")]
    [InlineData("(min-width: 1px) or (max-width: 2px)")]
    [InlineData("screen and")]
    public void AQueryOutsideTheSubsetIsReportedAndMatchesNothing(string prelude)
    {
        (CssMedia media, Diagnostics diagnostics) = Parse(prelude);
        Assert.Equal(1, diagnostics.Count);
        Assert.False(media.Matches(400, 800));
    }

    [Fact]
    public void RulesFollowTheViewportAndKeepTheirPlaceInTheCascade()
    {
        (Document document, DocumentView view) = HitTestTests.Page("""
            <!DOCTYPE html>
            <html><head><style>
            .box { width: 300px; }
            @media (max-width: 600px) { .box { width: 100px; } @media (orientation: landscape) { .box { width: 50px; } } }
            .box.fixed { width: 200px; }
            </style></head>
            <body><div class="box" id="a"></div><div class="box fixed" id="b"></div></body></html>
            """);
        Element a = HitTestTests.ById(document, "a"), b = HitTestTests.ById(document, "b");
        view.Update(800, 600);
        Assert.Equal((300f, 200f), (a.Style!.Width.Number, b.Style!.Width.Number));
        view.Update(500, 900);
        Assert.Equal((100f, 200f), (a.Style!.Width.Number, b.Style!.Width.Number));   // the later, more specific rule still wins
        view.Update(580, 400);
        Assert.Equal(50f, a.Style!.Width.Number);                                      // nested: both must match
        view.Update(1000, 400);
        Assert.Equal(300f, a.Style!.Width.Number);
    }
}
