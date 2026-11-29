using OsNet.Apps;
using OsNet.Runtime;
using OsNet.Samples.Greeting;

namespace OsNet.Kernel.HostTests;

/// <summary>
/// Copying calls between type universes (OS-Plan.md §3.11, D44) without the kernel's transport: requests as the generated
/// copying proxy encodes them, answered by a broker through the generated dispatcher.
/// </summary>
public sealed class CrossCallTests
{
    private const int Client = 5;

    private sealed class Greeter : IGreeter
    {
        public List<IGreetingListener> Listeners { get; } = new List<IGreetingListener>();
        public IList<string> Guests { get; } = new List<string> { "John Smith" };
        public int Count => Guests.Count;
        public string Greet(string name) => name.Length == 0 ? throw new ArgumentException("no name") : $"Hello, {name}";
        public Task<string> GreetAsync(string name, CancellationToken cancellationToken) => Task.FromResult(Greet(name));
        public GreetingCard Card(string name) => new GreetingCard(name, Greet(name), new DateTime(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc));
        public void Subscribe(IGreetingListener listener) => Listeners.Add(listener);
    }

    private static CrossReader Call(CrossBroker broker, int source, int handle, int member, Action<CrossWriter> arguments)
    {
        CrossWriter request = new CrossRemote(0, handle, "greeter").Begin(member);
        arguments(request);
        var reply = new CrossWriter(source);
        broker.Dispatch(source, request.Written.ToArray(), reply);
        var reader = new CrossReader(reply.Written.ToArray(), 0);
        CrossErrors.ThrowIfFailed(reader, "greeter");
        return reader;
    }

    [Fact]
    public void CopiesArgumentsAndResults()
    {
        var broker = new CrossBroker();
        var greeter = new Greeter();
        int handle = broker.Register(greeter, typeof(IGreeter), Client);

        Assert.Equal("Hello, Jane Doe", Call(broker, Client, handle, 0, w => w.WriteString("Jane Doe")).ReadString());
        Assert.Equal("Hello, async", Call(broker, Client, handle, 1, w => w.WriteString("async")).ReadString());

        CrossReader card = Call(broker, Client, handle, 2, w => w.WriteString("Jane Doe"));
        Assert.True(card.ReadBoolean());
        Assert.Equal("Jane Doe", card.ReadString());
        Assert.Equal("Hello, Jane Doe", card.ReadString());
        Assert.Equal(new DateTime(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc), card.ReadDateTime());

        List<string> guests = Call(broker, Client, handle, 3, _ => { }).ReadList(r => r.ReadString());
        Assert.Equal(["John Smith"], guests);
        Assert.Equal(1, Call(broker, Client, handle, 5, _ => { }).ReadInt32());
    }

    [Fact]
    public void ReportsFailuresAsExceptions()
    {
        var broker = new CrossBroker();
        int handle = broker.Register(new Greeter(), typeof(IGreeter), Client);
        Assert.Throws<ArgumentException>(() => Call(broker, Client, handle, 0, w => w.WriteString("")));
        Assert.Throws<ServiceRevokedException>(() => Call(broker, Client + 1, handle, 5, _ => { }));
        Assert.Throws<ServiceRevokedException>(() => Call(broker, Client, handle + 1, 5, _ => { }));
        Assert.Equal(1, broker.Forget(Client));
        Assert.Throws<ServiceRevokedException>(() => Call(broker, Client, handle, 5, _ => { }));
    }

    [Fact]
    public void RevokedServicesStayRevoked()
    {
        var broker = new CrossBroker();
        var revocable = new Revocable<IGreeter>(new Greeter(), owner: null, "greeter");
        int handle = broker.Register(revocable, typeof(IGreeter), Client);
        Assert.Equal(1, Call(broker, Client, handle, 5, _ => { }).ReadInt32());
        revocable.Revoke();
        Assert.Throws<ServiceRevokedException>(() => Call(broker, Client, handle, 5, _ => { }));
    }

    [Fact]
    public void PrivateObjectsDoNotCross()
    {
        var request = new CrossWriter(Client);
        Assert.Throws<ArgumentException>(() => request.WriteService<IGreetingListener>(new Listener()));
    }

    private sealed class Listener : IGreetingListener
    {
        public void Greeted(GreetingCard card)
        {
        }
    }
}
