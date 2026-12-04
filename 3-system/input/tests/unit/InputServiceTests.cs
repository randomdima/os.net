using OsNet.Devices;
using OsNet.Host;

namespace OsNet.Kernel.HostTests;

/// <summary>The input port's routing (Input-Plan.md I1): to the newest queue while the screen is lent, releases where presses went.</summary>
public sealed class InputServiceTests
{
    private static InputEvent Key(InputEventKind kind, ushort code) => new InputEvent(kind, 0) { Code = code };

    private static List<InputEvent> Drain(IInputQueue queue)
    {
        var events = new List<InputEvent>();
        while (queue.TryRead(out InputEvent e))
            events.Add(e);
        return events;
    }

    [Fact]
    public void EventsGoToTheNewestQueueOnlyWhileTheScreenIsLent()
    {
        bool lent = false;
        var service = new InputService(() => lent, () => (640, 400));
        using IInputQueue older = service.Open(), newer = service.Open();
        service.Post(Key(InputEventKind.KeyDown, 4));
        Assert.Equal(1, service.Unrouted);
        lent = true;
        service.Post(new InputEvent(InputEventKind.PointerMove, 0) { X = 3, Y = 4 });
        Assert.Empty(Drain(older));
        Assert.Equal(InputEventKind.PointerMove, Assert.Single(Drain(newer)).Kind);
    }

    [Fact]
    public void AReleaseGoesWhereItsPressWentAndAQueueThatLosesFocusGetsItsKeysReleased()
    {
        var service = new InputService(() => true, () => (640, 400));
        IInputQueue first = service.Open();
        service.Post(Key(InputEventKind.KeyDown, 0x2C));
        service.Post(Key(InputEventKind.KeyDown, 0x04));
        service.Post(Key(InputEventKind.KeyUp, 0x04));
        Assert.Equal(3, Drain(first).Count);
        using IInputQueue second = service.Open();             // focus moves: space is still down in the first
        List<InputEvent> released = Drain(first);
        Assert.Equal(InputEventKind.KeyUp, Assert.Single(released).Kind);
        Assert.Equal(0x2C, released[0].Code);
        service.Post(Key(InputEventKind.KeyUp, 0x2C));        // already released: nothing stuck, nothing duplicated
        Assert.Empty(Drain(first));
        service.Post(Key(InputEventKind.KeyDown, 0x05));
        first.Dispose();
        Assert.Single(Drain(second));
    }

    [Fact]
    public void EventsGoToTheScreenOwnersNewestQueueAndToNoneIfItOpenedNone()
    {
        int opening = 0, owner = 1;
        var service = new InputService(() => true, () => (640, 400)) { CurrentApp = () => opening, ScreenOwner = () => owner };
        opening = 1;
        using IInputQueue desktop = service.Open();
        opening = 2;
        using IInputQueue app = service.Open();
        service.Post(Key(InputEventKind.KeyDown, 4));
        Assert.Single(Drain(desktop));                         // the newest queue is the app's, but the screen is the desktop's
        Assert.Empty(Drain(app));
        owner = 2;
        service.Post(Key(InputEventKind.KeyUp, 4));            // the release follows its press
        Assert.Single(Drain(desktop));
        service.Post(Key(InputEventKind.KeyDown, 5));
        Assert.Single(Drain(app));
        owner = 3;                                             // a screen holder that reads no input: nobody gets keys
        service.Post(Key(InputEventKind.KeyDown, 6));
        Assert.Empty(Drain(desktop));
        Assert.Empty(Drain(app));
    }

    [Fact]
    public void CtrlAltBackspaceAsksToReturnOncePerPressAndReachesNoQueue()
    {
        int returns = 0;
        var service = new InputService(() => true, () => (640, 400)) { ReturnRequested = () => returns++ };
        using IInputQueue queue = service.Open();
        service.Key(0xE0, true);                               // left Ctrl
        service.Key(0xE2, true);                               // left Alt
        Drain(queue);
        service.Key(0x2A, true);                               // Backspace
        service.Post(new InputEvent(InputEventKind.KeyDown, 0) { Code = 0x2A, Key = NamedKey.Backspace, Modifiers = KeyModifiers.Control | KeyModifiers.Alt });
        service.Key(0x2A, false);
        Assert.Equal(1, returns);
        Assert.Empty(Drain(queue));
        service.Key(0xE2, false);
        service.Key(0xE0, false);
        Drain(queue);
        service.Key(0x2A, true);                               // without the modifiers it is a key again
        Assert.Equal(1, returns);
        Assert.Single(Drain(queue));
    }

    [Fact]
    public void AFullQueueDropsTheOldestAndCountsThem()
    {
        var service = new InputService(() => true, () => (640, 400));
        using IInputQueue queue = service.Open();
        for (int i = 0; i < 600; i++)
            service.Post(new InputEvent(InputEventKind.PointerMove, i) { X = i });
        List<InputEvent> events = Drain(queue);
        Assert.Equal(512, events.Count);
        Assert.Equal(88, queue.Dropped);
        Assert.Equal(88, events[0].X);
    }
}

/// <summary>Keys no app takes type into the console (Input-Plan.md I3): text, control characters, editing keys as ANSI sequences.</summary>
public sealed class ConsoleTypingTests
{
    private static string Typed(Action<InputService> keys)
    {
        var typed = new System.Text.StringBuilder();
        var service = new InputService(() => false, () => (640, 400), c => typed.Append(c));
        keys(service);
        return typed.ToString();
    }

    private static void Tap(InputService service, ushort usage)
    {
        service.Key(usage, down: true);
        service.Key(usage, down: false);
    }

    [Fact]
    public void TextShiftAndCapsLock()
    {
        Assert.Equal("aB1!", Typed(s =>
        {
            Tap(s, 0x04);
            s.Key(0xE1, true);
            Tap(s, 0x05);
            s.Key(0xE1, false);
            Tap(s, 0x1E);
            s.Key(0xE5, true);
            Tap(s, 0x1E);
            s.Key(0xE5, false);
        }));
        Assert.Equal("Aa", Typed(s =>
        {
            Tap(s, 0x39);                   // Caps Lock on
            Tap(s, 0x04);
            Tap(s, 0x39);
            Tap(s, 0x04);
        }));
    }

    [Fact]
    public void EditingKeysAndControlCharacters()
    {
        Assert.Equal("\x1b[D\x1b[H\x1b[3~\n\b\x03", Typed(s =>
        {
            Tap(s, 0x50);                   // left
            Tap(s, 0x4A);                   // Home
            Tap(s, 0x4C);                   // Delete
            Tap(s, 0x28);                   // Enter
            Tap(s, 0x2A);                   // Backspace
            s.Key(0xE0, true);              // Ctrl+C
            Tap(s, 0x06);
            s.Key(0xE0, false);
        }));
    }

    /// <summary>A chord's key carries the character it names on the layout, as a browser's <c>KeyboardEvent.key</c> (the desktop's Ctrl+W); the console types none of them.</summary>
    [Fact]
    public void AChordNamesItsCharacterByTheLayoutAndTypesNothing()
    {
        var service = new InputService(() => true, () => (640, 400)) { InitialLayout = "de" };
        using IInputQueue queue = service.Open();
        service.Key(0xE0, true);                // Ctrl+ the US Y key, Ctrl+Shift+1
        service.Key(0x1C, true);
        service.Key(0x1C, false);
        service.Key(0xE1, true);
        service.Key(0x1E, true);
        service.Key(0x1E, false);
        service.Key(0xE1, false);
        service.Key(0xE0, false);
        List<int> texts = [];
        while (queue.TryRead(out InputEvent e))
        {
            if (e.Kind == InputEventKind.KeyDown && e.Key == NamedKey.Character)
                texts.Add(e.Text);
        }
        Assert.Equal(['z', '!'], texts);
        Assert.Equal("", Typed(s =>
        {
            s.Key(0xE2, true);                  // Alt+a
            Tap(s, 0x04);
            s.Key(0xE2, false);
        }));
    }

    [Fact]
    public void ReleasingEveryKeyAfterAnOverflowClearsTheModifiers()
    {
        var service = new InputService(() => true, () => (640, 400));
        using IInputQueue queue = service.Open();
        service.Key(0xE1, true);
        service.Key(0x04, true);
        service.ReleaseAllKeys();
        Assert.Equal(KeyModifiers.None, service.Modifiers);
        int releases = 0;
        while (queue.TryRead(out InputEvent e))
            releases += e.Kind == InputEventKind.KeyUp ? 1 : 0;
        Assert.Equal(2, releases);
    }
}

/// <summary>Layouts as data, dead keys and the host's repeat (Input-Plan.md I4).</summary>
public sealed class LayoutAndRepeatTests
{
    private static string Typed(string layout, Action<InputService> keys)
    {
        var typed = new System.Text.StringBuilder();
        var service = new InputService(() => false, () => (640, 400), c => typed.Append(c)) { InitialLayout = layout };
        keys(service);
        return typed.ToString();
    }

    private static void Tap(InputService service, ushort usage)
    {
        service.Key(usage, down: true);
        service.Key(usage, down: false);
    }

    private static void With(InputService service, ushort modifier, ushort usage)
    {
        service.Key(modifier, down: true);
        Tap(service, usage);
        service.Key(modifier, down: false);
    }

    [Fact]
    public void GermanSwapsZAndYAndTypesAltGraphAndShiftLevels()
    {
        Assert.Equal("yz@\"ß?", Typed("de", s =>
        {
            Tap(s, 0x1D);                   // the US Z key
            Tap(s, 0x1C);                   // the US Y key
            With(s, 0xE6, 0x14);            // AltGr+Q
            With(s, 0xE1, 0x1F);            // Shift+2
            Tap(s, 0x2D);
            With(s, 0xE1, 0x2D);
        }));
    }

    [Theory]
    [InlineData("us", 0x2D)]
    [InlineData("de", 0x38)]
    public void MinusTypesMinusAndShiftUnderscore(string layout, ushort minusKey)
    {
        Assert.Equal("-_", Typed(layout, s =>
        {
            Tap(s, minusKey);
            With(s, 0xE1, minusKey);
        }));
    }

    [Fact]
    public void DeadKeysComposeAndCapsLockShiftsUmlauts()
    {
        Assert.Equal("éê´Ü", Typed("de", s =>
        {
            Tap(s, 0x2E);                   // ´
            Tap(s, 0x08);                   // e
            Tap(s, 0x35);                   // ^
            Tap(s, 0x08);
            Tap(s, 0x2E);                   // ´ then space: the accent itself
            Tap(s, 0x2C);
            Tap(s, 0x39);                   // Caps Lock
            Tap(s, 0x2F);                   // ü
        }));
    }

    [Fact]
    public void AHeldKeyRepeatsAfterTheDelayUntilReleased()
    {
        var service = new InputService(() => true, () => (640, 400)) { RepeatDelayMilliseconds = 50, RepeatIntervalMilliseconds = 10 };
        using IInputQueue queue = service.Open();
        service.Key(0x04, down: true);
        Thread.Sleep(200);
        service.Key(0x04, down: false);
        int repeats = 0, after = 0;
        bool released = false;
        while (queue.TryRead(out InputEvent e))
        {
            if (e.Kind == InputEventKind.KeyUp)
                released = true;
            else if (e.Repeat)
                (repeats, after) = (repeats + 1, after + (released ? 1 : 0));
        }
        Assert.InRange(repeats, 5, 20);
        Assert.Equal(0, after);
    }
}

/// <summary>The pointer's image and position for the cursor (Input-Plan.md I5).</summary>
public sealed class CursorTests
{
    private static PointerCursor Square(int size) => new PointerCursor(size, size, 0, 0, new uint[size * size]);

    [Fact]
    public void TheCursorIsTheHoldersWhileTheScreenIsLentAndTheArrowOtherwise()
    {
        bool lent = true;
        var service = new InputService(() => lent, () => (640, 400));
        int changes = 0;
        service.CursorChanged += () => changes++;
        Assert.Null(service.Cursor);
        IInputQueue older = service.Open();
        PointerCursor image = Square(8);
        older.SetCursor(image);
        Assert.Same(image, service.Cursor);
        using IInputQueue newer = service.Open();
        Assert.Null(service.Cursor);                               // the newer holder has not set one: the arrow
        older.SetCursor(PointerCursor.Hidden);                     // not the holder: no change shows
        Assert.Null(service.Cursor);
        newer.SetCursor(PointerCursor.Hidden);
        Assert.Same(PointerCursor.Hidden, service.Cursor);
        lent = false;
        Assert.Null(service.Cursor);
        lent = true;
        newer.Dispose();
        Assert.Same(PointerCursor.Hidden, service.Cursor);         // the older queue's, set while it did not hold the input
        Assert.Equal(5, changes);                                  // two opens, two sets by the holder, a close
        older.Dispose();
    }

    [Fact]
    public void PointerMovesAreReportedInScreenPixelsWithinTheScreen()
    {
        var service = new InputService(() => false, () => (640, 400));
        var moves = new List<(int, int)>();
        service.PointerMoved += (x, y) => moves.Add((x, y));
        service.PointerAbsolute(0.5f, 0.25f);
        service.PointerRelative(1000, -1000);
        Assert.Equal([(320, 100), (639, 0)], moves);
    }

    [Fact]
    public void ACursorImageIsAtMostSixtyFourPixelsWithItsHotSpotInside()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Square(65));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PointerCursor(4, 4, 4, 0, new uint[16]));
        Assert.Throws<ArgumentException>(() => new PointerCursor(4, 4, 0, 0, new uint[15]));
        Assert.Equal(64, Square(64).Width);
    }
}
