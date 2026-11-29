using OsNet.Devices;
using OsNet.Runtime;

// inputecho [SECONDS] [--count N]: takes the screen (when there is one), opens an input queue and prints each event,
// one line each, until SECONDS pass (default 10) or N events arrived, or the app is stopped.
int seconds = args.Length > 0 && int.TryParse(args[0], out int s) ? s : 10;
int limit = Array.IndexOf(args, "--count") is int at and >= 0 && at + 1 < args.Length && int.TryParse(args[at + 1], out int n) ? n : int.MaxValue;

var screen = (IScreen)App.Services.GetService(typeof(IScreen));
var input = (IInput)App.Services.GetService(typeof(IInput));
if (input == null)
{
    Console.WriteLine("inputecho: no input port");
    return 2;
}
using IScreenLease lease = screen?.TryAcquire();
using IInputQueue queue = input.Open();
Console.WriteLine($"inputecho: listening {(lease != null ? "with the screen" : "without the screen")}");
var clock = System.Diagnostics.Stopwatch.StartNew();
CancellationToken stopping = App.Current?.Stopping ?? CancellationToken.None;
int count = 0;
while (count < limit && clock.Elapsed.TotalSeconds < seconds && !stopping.IsCancellationRequested)
{
    if (!queue.Wait(100))
        continue;
    while (count < limit && queue.TryRead(out InputEvent e))
    {
        count++;
        Console.WriteLine(e.Kind switch
        {
            InputEventKind.KeyDown or InputEventKind.KeyUp =>
                $"inputecho: {e.Kind} code {e.Code:x2} key {e.Key}{(e.Text != 0 ? $" text {char.ConvertFromUtf32(e.Text)}" : "")} modifiers {e.Modifiers}{(e.Repeat ? " repeat" : "")}",
            InputEventKind.Wheel => $"inputecho: Wheel {e.DeltaX},{e.DeltaY} at {e.X},{e.Y}",
            InputEventKind.PointerMove => $"inputecho: PointerMove {e.X},{e.Y}",
            _ => $"inputecho: {e.Kind} {e.Button} at {e.X},{e.Y}",
        });
    }
}
Console.WriteLine($"inputecho: {count} events, {queue.Dropped} dropped");
return 0;
