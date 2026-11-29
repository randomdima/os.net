using Microsoft.Extensions.DependencyInjection;
using OsNet.Apps;
using OsNet.Runtime;
using OsNet.Samples.Greeting;

// Imports "greeter" and exchanges objects with it: strings, an immutable record, a mutable list and a callback of its own
// wrapped in a revocable proxy. Trusted, they cross by reference; isolated (`run -i greetclient`), by copy, through the
// same contract. With "watch", it only greets until the greeter is revoked (its app stopped), and checks that it still
// runs afterwards; with "bench N", it times N calls. Exit code: 0 if everything held.
var exports = App.Services.GetRequiredService<IServiceExports>();
IGreeter greeter = exports.Import<IGreeter>("greeter");
if (greeter == null)
{
    Console.WriteLine("greetclient: no greeter exported");
    return 1;
}
if (args.Length != 0 && args[0] == "watch")
    return Watch(greeter);
if (args.Length == 2 && args[0] == "bench" && int.TryParse(args[1], out int calls))
    return Bench(greeter, calls);
bool byReference = !App.Isolated;
var heard = new List<GreetingCard>();
greeter.Subscribe(exports.Wrap<IGreetingListener>(new Listener(heard)));
Console.WriteLine($"greetclient: {greeter.Greet("Jane Doe")}");
GreetingCard card = greeter.Card("John Smith");
bool heardCard = byReference ? ReferenceEquals(card, heard.FirstOrDefault()) : card.Equals(heard.FirstOrDefault()) && !ReferenceEquals(card, heard.FirstOrDefault());
Console.WriteLine($"greetclient: card for {card.To}: {card.Text}; heard {heard.Count}, {(byReference ? "the same object" : "an equal copy")}: {heardCard}");
Console.WriteLine($"greetclient: {await greeter.GreetAsync("async", CancellationToken.None)}");
IList<string> guests = greeter.Guests;
Console.WriteLine($"greetclient: guests {string.Join(", ", guests)} ({greeter.Count} greetings)");
try
{
    greeter.Subscribe(new Listener(heard));
    Console.WriteLine("greetclient: a private object crossed unwrapped");
    return 2;
}
catch (ArgumentException)
{
    Console.WriteLine("greetclient: a private object is refused unwrapped");
}
return heardCard ? 0 : 3;

static int Bench(IGreeter greeter, int calls)
{
    int sum = 0;
    for (int i = 0; i < 100; i++)
        sum += greeter.Count;
    var watch = System.Diagnostics.Stopwatch.StartNew();
    for (int i = 0; i < calls; i++)
        sum += greeter.Count;
    double perCall = watch.Elapsed.TotalMicroseconds / calls;
    Console.WriteLine($"greetclient: {calls} calls, {perCall:F2} us per call ({(App.Isolated ? "copying" : "forwarding")} proxy)");
    return sum >= 0 ? 0 : 5;
}

static int Watch(IGreeter greeter)
{
    Console.WriteLine("greetclient: watching");
    IList<string> guests = greeter.Guests;
    int calls = 0;
    while (true)
    {
        try
        {
            greeter.Greet("watcher");
            calls++;
        }
        catch (ServiceRevokedException)
        {
            Console.WriteLine($"greetclient: greeter revoked after {calls} calls; still running");
            break;
        }
        Thread.Sleep(50);
    }
    // The list stays: it is of a shared type, and this app still references it.
    Console.WriteLine($"greetclient: {guests.Count} guests kept after the greeter left");
    return calls > 0 && guests.Count > 0 ? 0 : 4;
}

internal sealed class Listener(List<GreetingCard> heard) : IGreetingListener
{
    public void Greeted(GreetingCard card)
    {
        lock (heard)
            heard.Add(card);
    }
}
