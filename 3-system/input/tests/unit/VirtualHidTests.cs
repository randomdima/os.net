using System.Text;
using OsNet.Devices;
using OsNet.Host;

namespace OsNet.Kernel.HostTests;

/// <summary>The virtual HID (GPU-Device-Plan.md R12): commands delivered as a device's, routed and logged.</summary>
public sealed class VirtualHidTests
{
    private static List<InputEvent> Drain(IInputQueue queue)
    {
        var events = new List<InputEvent>();
        while (queue.TryRead(out InputEvent e))
            events.Add(e);
        return events;
    }

    private static (InputService Service, VirtualHid Hid, List<string> Log) Make(bool lent, Action<char> console = null, string layout = "us", Action returned = null)
    {
        var log = new List<string>();
        var service = new InputService(() => lent, () => (2560, 1440), console) { InitialLayout = layout, ReturnRequested = returned };
        return (service, new VirtualHid(service, log.Add), log);
    }

    [Fact]
    public void TextIsTypedThroughTheLayoutIntoTheConsoleWhenNoAppHoldsTheScreen()
    {
        var typed = new StringBuilder();
        (_, VirtualHid hid, List<string> log) = Make(lent: false, c => typed.Append(c));
        Assert.Equal("input: typed 12 characters: 30 events injected", hid.Run("type echo Hi, A!\\n"));
        Assert.Equal("echo Hi, A!\n", typed.ToString());
        string line = Assert.Single(log);
        Assert.StartsWith("input: injected: key 0x08 down, key 0x08 up, key 0x06 down", line);
        Assert.Contains("key 0xe1 down, key 0x0b down, key 0x0b up, key 0xe1 up", line);   // H with Shift
    }

    [Fact]
    public void TheGermanLayoutTypesByItsOwnKeys()
    {
        var typed = new StringBuilder();
        (_, VirtualHid hid, List<string> log) = Make(lent: false, c => typed.Append(c), layout: "de");
        hid.Run("type yz@");
        Assert.Equal("yz@", typed.ToString());
        Assert.StartsWith("input: injected: key 0x1d down, key 0x1d up, key 0x1c down, key 0x1c up, key 0xe6 down, key 0x14 down", log[0]);
    }

    [Fact]
    public void ACharacterTheLayoutLacksRefusesTheWholeCommand()
    {
        var typed = new StringBuilder();
        (_, VirtualHid hid, List<string> log) = Make(lent: false, c => typed.Append(c));
        Assert.StartsWith("input: refused: layout us has no key for '€'", hid.Run("type ab€"));
        Assert.Empty(typed.ToString());
        Assert.Empty(log);
        Assert.StartsWith("input: refused: ", hid.Run("key ctrl+nosuchkey"));
        Assert.StartsWith("input: usage: ", hid.Run("move 1"));
        Assert.StartsWith("input: usage: ", hid.Run("click 1 2 3"));
    }

    [Fact]
    public void KeysAndThePointerGoToTheAppHoldingTheScreenAsADevicesDo()
    {
        (InputService service, VirtualHid hid, List<string> log) = Make(lent: true);
        using IInputQueue queue = service.Open();
        hid.Run("key shift+a");
        hid.Run("click 100 200");
        hid.Run("move-by -5 3");
        hid.Run("wheel 2");
        hid.Run("button right down");
        List<InputEvent> events = Drain(queue);
        Assert.Equal(
            [InputEventKind.KeyDown, InputEventKind.KeyDown, InputEventKind.KeyUp, InputEventKind.KeyUp,
             InputEventKind.PointerMove, InputEventKind.ButtonDown, InputEventKind.ButtonUp, InputEventKind.PointerMove, InputEventKind.Wheel,
             InputEventKind.ButtonDown],
            events.Select(e => e.Kind));
        Assert.Equal('A', events[1].Text);
        Assert.Equal(KeyModifiers.Shift, events[1].Modifiers);
        Assert.Equal((100, 200), (events[4].X, events[4].Y));
        Assert.Equal((100, 200, PointerButton.Left), (events[5].X, events[5].Y, events[5].Button));
        Assert.Equal((95, 203), (events[7].X, events[7].Y));
        Assert.Equal((0, 2), (events[8].DeltaX, events[8].DeltaY));
        Assert.Equal(PointerButton.Right, events[9].Button);
        Assert.Equal(5, log.Count);
        Assert.Equal("input: injected: pointer to 100,200, button Left down at 100,200, button Left up at 100,200", log[1]);
    }

    [Fact]
    public void TheCornersOfTheScreenAreReachedExactlyAndMovesStayOnIt()
    {
        (InputService service, VirtualHid hid, _) = Make(lent: true);
        Assert.Equal("input: pointer at 2559,1439", hid.Run("move 2559 1439"));
        Assert.Equal("input: pointer at 1279,719", hid.Run("move 1279 719"));
        Assert.Equal("input: pointer at 0,0", hid.Run("move -40 -40"));
        Assert.Equal("input: pointer at 2559,0", hid.Run("move-by 99999 0"));
        Assert.Equal((2559, 0), service.Pointer);
    }

    [Fact]
    public void CtrlAltBackspaceIsTheHostsAndNoAppSeesIt()
    {
        int returns = 0;
        (InputService service, VirtualHid hid, _) = Make(lent: true, returned: () => returns++);
        using IInputQueue queue = service.Open();
        hid.Run("key ctrl+alt+backspace");
        Assert.Equal(1, returns);
        Assert.DoesNotContain(Drain(queue), e => e.Key == NamedKey.Backspace);
        Assert.Equal(KeyModifiers.None, service.Modifiers & (KeyModifiers.Control | KeyModifiers.Alt));
    }

    [Fact]
    public void AHeldKeyStaysDownUntilReleased()
    {
        (InputService service, VirtualHid hid, _) = Make(lent: true);
        using IInputQueue queue = service.Open();
        Assert.Equal("input: key shift down: 1 events injected", hid.Run("key shift down"));
        hid.Run("key b");
        Assert.Equal("input: key shift up: 1 events injected", hid.Run("key shift up"));
        hid.Run("key 0x28");
        hid.Run("key f5");
        hid.Run("key ctrl++");
        List<InputEvent> events = Drain(queue);
        Assert.Equal('B', events[1].Text);
        Assert.Equal(NamedKey.Enter, events[4].Key);
        Assert.Equal(NamedKey.F5, events[6].Key);
        Assert.Equal((ushort)0xE0, events[8].Code);
        Assert.Equal([(ushort)0xE1, (ushort)0x2E], events.Skip(9).Take(2).Select(e => e.Code));   // '+' is Shift and '='
    }
}
