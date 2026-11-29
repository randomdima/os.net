using System.Diagnostics;

int Limit = args.Length > 0 ? int.Parse(args[0]) : 3_000_000;
const int Chunks = 64;

static bool IsPrime(int n)
{
    if (n < 2)
        return false;
    for (int d = 2; d * d <= n; d++)
    {
        if (n % d == 0)
            return false;
    }
    return true;
}

static int CountRange(int start, int end)
{
    int count = 0;
    for (int n = start; n < end; n++)
    {
        if (IsPrime(n))
            count++;
    }
    return count;
}

Console.WriteLine($"primes below {Limit:N0} on {Environment.ProcessorCount} CPUs");
CountRange(0, 1000);                                    // compile both paths before timing
Parallel.For(0, Chunks, chunk => CountRange(chunk * 10, chunk * 10 + 10));

var watch = Stopwatch.StartNew();
int sequential = CountRange(0, Limit);
long sequentialMs = watch.ElapsedMilliseconds;

watch.Restart();
int parallel = 0;
var threadsUsed = new System.Collections.Concurrent.ConcurrentDictionary<int, bool>();
Parallel.For(0, Chunks, chunk =>
{
    threadsUsed[Environment.CurrentManagedThreadId] = true;
    int start = (int)((long)Limit * chunk / Chunks);
    int end = (int)((long)Limit * (chunk + 1) / Chunks);
    Interlocked.Add(ref parallel, CountRange(start, end));
});
long parallelMs = watch.ElapsedMilliseconds;

Console.WriteLine($"  sequential: {sequential:N0} primes in {sequentialMs} ms");
Console.WriteLine($"  parallel:   {parallel:N0} primes in {parallelMs} ms on {threadsUsed.Count} threads ({(double)sequentialMs / Math.Max(parallelMs, 1):F1}x)");
return sequential == parallel ? 0 : 1;
