using OsNet.Ui.Css;
using OsNet.Ui.Dom;

namespace OsNet.Ui.Tests;

/// <summary>Transitions and animations (Interaction-Plan.md U3.6): parsing, timing, interpolation and the frames they ask for.</summary>
[Collection(TextPorts.Collection)]
public class AnimationTests
{
    private const string Markup = """
        <!DOCTYPE html>
        <html><head><style>
        body { margin: 0; }
        #fade { width: 100px; height: 20px; background-color: #ff0000; transition: background-color 1s linear, width 2s ease-in 0.5s; }
        #fade.on { background-color: #0000ff; width: 300px; }
        @keyframes pulse { from { opacity: 0 } 50% { opacity: 0.8 } to { opacity: 1 } }
        @keyframes tint { to { color: #00ff00 } }
        #pulse { height: 10px; animation: pulse 2s linear 2 alternate; }
        #held { height: 10px; animation: pulse 1s linear 1s both; }
        #parent { animation: tint 1s linear forwards; color: #000000; }
        </style></head>
        <body><div id="fade"></div><div id="pulse"></div><div id="held"></div><div id="parent"><p id="child">text</p></div></body></html>
        """;

    private static (Document Document, DocumentView View, Func<long, long> Advance) Setup()
    {
        long now = 0;
        (Document document, DocumentView view) = HitTestTests.Page(Markup, view => view.Animations.Clock = () => now);
        return (document, view, ms => now += ms);
    }

    private static Element Id(Document d, string id) => HitTestTests.ById(d, id);

    [Fact]
    public void TheShorthandsExpandIntoListsAndKeyframesParse()
    {
        var atoms = new AtomTable();
        var diagnostics = new Diagnostics();
        CssStyleSheet sheet = CssStyleSheet.Parse("a { transition: color 200ms, width 1s steps(4, jump-start) 100ms; animation: spin 3s infinite reverse both; } "
                                                  + "@keyframes spin { from, 50% { opacity: 0 } to { opacity: 1; animation-duration: 9s } } b { transition-duration: -1s }",
            "test.css", CssOrigin.Author, atoms, diagnostics);
        CssDeclaration[] declarations = sheet.Rules[0].Declarations;
        ValueList durations = (ValueList)declarations.Single(d => d.Property == CssProperty.TransitionDuration).Value.Data!;
        Assert.Equal([0.2f, 1f], durations.Items.Select(i => i.Number));
        ValueList timings = (ValueList)declarations.Single(d => d.Property == CssProperty.TransitionTimingFunction).Value.Data!;
        Assert.Equal(new TimingFunction(true, 0, 0, 0, 0, 4, CssKeywords.JumpStart), timings.Items[1].Data);
        ValueList counts = (ValueList)declarations.Single(d => d.Property == CssProperty.AnimationIterationCount).Value.Data!;
        Assert.True(counts.Items[0].IsKeyword(CssKeywords.Infinite));
        Assert.Equal(atoms.Intern("spin"), ((ValueList)declarations.Single(d => d.Property == CssProperty.AnimationName).Value.Data!).Items[0].Keyword);
        Keyframes spin = Assert.Single(sheet.Keyframes);
        Assert.Equal([0f, 0.5f, 1f], spin.Frames.Select(f => f.Offset));
        Assert.Single(spin.Frames[2].Declarations);                     // animation-duration inside a keyframe is ignored
        Assert.Contains("a negative time is not allowed here", diagnostics[0].ToString());
    }

    [Fact]
    public void ATransitionItemNamingAShorthandBecomesOneItemPerLonghand()
    {
        var atoms = new AtomTable();
        var diagnostics = new Diagnostics();
        CssStyleSheet sheet = CssStyleSheet.Parse("a { transition: border-color 150ms ease-in, opacity 1s; }", "test.css", CssOrigin.Author, atoms, diagnostics);
        Assert.Equal(0, diagnostics.Count);
        CssDeclaration[] declarations = sheet.Rules[0].Declarations;
        ValueList properties = (ValueList)declarations.Single(d => d.Property == CssProperty.TransitionProperty).Value.Data!;
        Assert.Equal([CssProperty.BorderTopColor, CssProperty.BorderRightColor, CssProperty.BorderBottomColor, CssProperty.BorderLeftColor, CssProperty.Opacity],
            properties.Items.Select(i => (CssProperty)(int)i.Number));
        ValueList durations = (ValueList)declarations.Single(d => d.Property == CssProperty.TransitionDuration).Value.Data!;
        Assert.Equal([0.15f, 0.15f, 0.15f, 0.15f, 1f], durations.Items.Select(i => i.Number));
    }

    [Fact]
    public void EasingFunctionsGiveTheirCurves()
    {
        Assert.Equal(0.8024f, Animation.Easing.Apply(CssValue.FromKeyword(CssKeywords.Ease), 0.5f), 3);
        Assert.Equal(0.5f, Animation.Easing.Apply(CssValue.FromKeyword(CssKeywords.Linear), 0.5f));
        Assert.Equal(0.25f, Animation.Easing.Apply(CssValue.Timing(new TimingFunction(true, 0, 0, 0, 0, 4, CssKeywords.End)), 0.3f));
        Assert.Equal(0.5f, Animation.Easing.Apply(CssValue.Timing(new TimingFunction(true, 0, 0, 0, 0, 4, CssKeywords.JumpStart)), 0.3f));
    }

    [Fact]
    public void ATransitionRunsFromTheOldValueToTheNewAndEnds()
    {
        (Document document, DocumentView view, Func<long, long> advance) = Setup();
        Element fade = Id(document, "fade");
        fade.SetAttribute(document.Atoms.Intern("class"), "on");
        view.Update(400, 300);
        Assert.True(view.NeedsFrames);
        Assert.Equal(0xFF0000FFu, fade.Style!.BackgroundColor.Rgba);       // starts where it was
        advance(500);
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));        // the colour moves, the width waits out its delay
        Assert.Equal(0x800080FFu, fade.Style!.BackgroundColor.Rgba);
        Assert.Equal(100, fade.Style.Width.Number);
        advance(1000);
        Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));          // 1 of 2 s into the width's ease-in
        Assert.Equal(0x0000FFFFu, fade.Style!.BackgroundColor.Rgba);
        Assert.InRange(fade.Style.Width.Number, 100 + 200 * 0.25f, 100 + 200 * 0.4f);
        advance(1500);
        view.Update(400, 300);
        Assert.Equal(300, fade.Style!.Width.Number);
        advance(5000);                                                   // the page's animations end too (or hold)
        view.Update(400, 300);
        Assert.False(view.NeedsFrames);
        Assert.Equal(ViewChange.None, view.Update(400, 300));
    }

    [Fact]
    public void AnAnimationAlternatesThenEndsAndFillModesHoldItsEnds()
    {
        (Document document, DocumentView view, Func<long, long> advance) = Setup();
        Element pulse = Id(document, "pulse"), held = Id(document, "held");
        view.Update(400, 300);
        Assert.Equal(0, pulse.Style!.Opacity.Number);
        Assert.Equal(0, held.Style!.Opacity.Number);                    // in its delay, filling backwards
        advance(500);
        view.Update(400, 300);
        Assert.Equal(0.4f, pulse.Style!.Opacity.Number, 3);              // a quarter through: half of the first half
        advance(2000);
        view.Update(400, 300);
        Assert.Equal(0.9f, pulse.Style!.Opacity.Number, 3);              // the second iteration runs backwards from 1
        Assert.Equal(1f, held.Style!.Opacity.Number, 3);                // 1.5 s past its delay: its end, held (both)
        advance(2000);
        view.Update(400, 300);
        Assert.Equal(1, pulse.Style!.Opacity.Number);                    // ended, fill none: the cascade's value
        Assert.Equal(1, held.Style!.Opacity.Number);
        Assert.False(view.NeedsFrames);
    }

    [Fact]
    public void AnAnimatedInheritedValueReachesTheDescendants()
    {
        (Document document, DocumentView view, Func<long, long> advance) = Setup();
        view.Update(400, 300);
        advance(500);
        view.Update(400, 300);
        Assert.Equal(0x008000FFu, Id(document, "child").Style!.Color.Rgba & 0xFFFFFFFF);
        advance(1000);
        view.Update(400, 300);
        Assert.Equal(0x00FF00FFu, Id(document, "child").Style!.Color.Rgba);  // forwards: it stays
    }

    [Fact]
    public void AnAnimatedFrameAllocatesNothingOnceWarm()
    {
        (Document document, DocumentView view, Func<long, long> advance) = Setup();
        Id(document, "fade").SetAttribute(document.Atoms.Intern("class"), "x");
        Id(document, "held").RemoveAttribute(document.Atoms.Intern("id"));
        view.Update(400, 300);
        for (int i = 0; i < 20; i++)
        {
            advance(16);
            view.Update(400, 300);
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 20; i++)
        {
            advance(16);
            view.Update(400, 300);
        }
        Assert.True(view.NeedsFrames);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void ATransformTransitionsFunctionByFunctionAndOnlyRepaints()
    {
        long now = 0;
        (Document document, DocumentView view) = HitTestTests.Page("""
            <!DOCTYPE html>
            <html><head><style>#slide { width: 50px; height: 50px; transition: transform 1s linear; } #slide.on { transform: translateX(100px) rotate(90deg); }</style></head>
            <body><div id="slide"></div></body></html>
            """, v => v.Animations.Clock = () => now);
        Element slide = Id(document, "slide");
        slide.SetAttribute(document.Atoms.Intern("class"), "on");
        view.Update(400, 300);
        now += 500;
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));
        TransformFunction[] functions = ((TransformList)slide.Style![CssProperty.Transform].Data!).Functions;
        Assert.Equal(50, functions[0].Arguments[0].Number);            // none to the list: from its identity
        Assert.Equal(45, functions[1].Arguments[0].Number);
        Assert.Contains(view.List.Commands, c => c.Kind == Paint.DisplayCommandKind.PushTransform);
    }

    [Fact]
    public void ASpinningTransformAllocatesNothingPerFrameOnceWarm()
    {
        long now = 0;
        (Document document, DocumentView view) = HitTestTests.Page("""
            <!DOCTYPE html>
            <html><head><style>@keyframes spin { from { transform: rotate(0deg) } to { transform: rotate(360deg) } }
            #spin { width: 40px; height: 40px; background-color: #336699; animation: spin 2s linear infinite; }</style></head>
            <body><div id="spin">spin</div></body></html>
            """, v => v.Animations.Clock = () => now);
        for (int i = 0; i < 200; i++)
        {
            now += 16;
            view.Update(400, 300);
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        int repainted = 0;
        for (int i = 0; i < 20; i++)
        {
            now += 16;
            repainted += view.Update(400, 300) == ViewChange.Repainted ? 1 : 0;     // no assertion inside: xunit's comparer allocates
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(20, repainted);
        float angle = ((TransformList)Id(document, "spin").Style![CssProperty.Transform].Data!).Functions[0].Arguments[0].Number;
        Assert.Equal(360f * (220 * 16 % 2000) / 2000, angle, 2);
    }
}
