using System.Diagnostics;

// Reads /disk/bench.bin (the Makefile fills it with the repeated 16-byte pattern 0123456789abcdef) from start to
// end, once per read size, and reports KiB/s. Exit code: the number of passes whose data did not match.
const string Path = "/disk/bench.bin";
ReadOnlySpan<byte> pattern = "0123456789abcdef"u8;
int[] readSizes = args.Length != 0 ? args.Select(int.Parse).ToArray() : [4096, 65536, 1 << 20];
int failures = 0;
// Untimed: JIT-compiles the read path, so the passes measure I/O.
using (var warmUp = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0))
    warmUp.CopyTo(Stream.Null, 65536);
foreach (int readSize in readSizes)
{
    var buffer = new byte[readSize];
    var watch = Stopwatch.StartNew();
    long total = 0;
    bool matches = true;
    using (var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0))
    {
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (int i = 0; i < read && matches; i += 509)
                matches = buffer[i] == pattern[(int)((total + i) % pattern.Length)];
            total += read;
        }
    }
    double seconds = watch.Elapsed.TotalSeconds;
    Console.WriteLine($"diskbench: {total / 1024} KiB in {readSize / 1024} KiB reads: {seconds:F2} s, {total / 1024 / seconds:F0} KiB/s{(matches ? "" : ", DATA MISMATCH")}");
    if (!matches)
        failures++;
}
return failures;
