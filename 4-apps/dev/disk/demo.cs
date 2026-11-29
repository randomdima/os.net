// A tour of os.net, compiled on os.net by Roslyn: `run csc /disk/demo.cs`, then `run demo`.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

Console.WriteLine("os.net demo: C# compiled and JIT-compiled inside the OS");
Console.WriteLine($"  {Environment.ProcessorCount} CPUs, {Environment.OSVersion}, .NET {Environment.Version}");
Console.WriteLine($"  UTC now {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}");

// Records, LINQ and pattern matching.
var planets = new List<Planet>
{
    new("Mercury", 0.39, 0), new("Venus", 0.72, 0), new("Earth", 1.00, 1),
    new("Mars", 1.52, 2), new("Jupiter", 5.20, 95), new("Saturn", 9.58, 146),
};
foreach (var group in planets.GroupBy(p => p.Kind).OrderBy(g => g.Key))
    Console.WriteLine($"  {group.Key,-8} {string.Join(", ", group.Select(p => p.Name))}");
Console.WriteLine($"  moons in all: {planets.Sum(p => p.Moons)}");

// Work spread over the CPUs through the thread pool.
var clock = Stopwatch.StartNew();
const int Limit = 200_000;
int chunks = Environment.ProcessorCount * 2;
var counts = await Task.WhenAll(Enumerable.Range(0, chunks).Select(chunk => Task.Run(() =>
{
    int found = 0;
    for (int n = chunk; n < Limit; n += chunks)
        if (IsPrime(n))
            found++;
    return found;
})));
Console.WriteLine($"  {counts.Sum()} primes below {Limit:N0} in {clock.ElapsedMilliseconds} ms on {chunks} pool tasks");

// async/await with timers.
clock.Restart();
string[] replies = await Task.WhenAll(Reply("alpha", 300), Reply("beta", 200), Reply("gamma", 100));
Console.WriteLine($"  awaited {string.Join(" ", replies)} in {clock.ElapsedMilliseconds} ms (one after another: 600 ms)");

// Threads and a lock.
int shared = 0;
var gate = new object();
var threads = Enumerable.Range(0, 4).Select(_ => new Thread(() =>
{
    for (int i = 0; i < 10_000; i++)
        lock (gate)
            shared++;
})).ToList();
threads.ForEach(t => t.Start());
threads.ForEach(t => t.Join());
Console.WriteLine($"  4 threads counted to {shared:N0} under a lock");

// Files on the FAT32 data disk.
string path = "/disk/demo-output.txt";
File.WriteAllLines(path, planets.Select(p => $"{p.Name} {p.Distance} AU"));
Console.WriteLine($"  wrote {new FileInfo(path).Length} bytes to {path}; first line: {File.ReadLines(path).First()}");

return 0;

static bool IsPrime(int n)
{
    if (n < 2)
        return false;
    for (int d = 2; d * d <= n; d++)
        if (n % d == 0)
            return false;
    return true;
}

static async Task<string> Reply(string name, int milliseconds)
{
    await Task.Delay(milliseconds);
    return name;
}

record Planet(string Name, double Distance, int Moons)
{
    public string Kind => Distance switch
    {
        < 1.6 => "rocky",
        _ => "giant",
    };
}
