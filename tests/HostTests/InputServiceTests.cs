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
