using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace OsNet.Apps.Bcl
{
    /// <summary>Library areas beyond collections: math, time, text encodings, numerics, regex.</summary>
    public static partial class Program
    {
        private static void LibraryChecks()
        {
            Check("Math", MathFunctions);
            Check("DateTime and TimeSpan", DateTimes);
            Check("Guid and Random", GuidRandom);
            Check("UTF-8, Base64 and BitConverter", Encodings);
            Check("Stopwatch", Stopwatches);
            Check("BigInteger", BigIntegers);
            Check("Lazy<T>", Lazies);
            Check("ConcurrentDictionary", Concurrent);
            Check("ImmutableArray", Immutable);
            Check("Uri", Uris);
            Check("Regex", Regexes);
            Check("GZip, ZLib and Deflate streams", Compression);
            Check("GC under allocation pressure", AllocationPressure);
            Check("GC.Collect and WeakReference", WeakReferences);
            Check("GC.GetAllocatedBytesForCurrentThread", AllocatedBytesForCurrentThread);
            Check("finalizers", Finalizers);
        }

        /// <summary>System.IO.Compression over os.net's shim of its native zlib (3-system/host/OsNet.Platform/CompressionNative.cs): a round trip through each wrapper.</summary>
        public static bool Compression()
        {
            byte[] data = System.Text.Encoding.ASCII.GetBytes(string.Concat(System.Linq.Enumerable.Repeat("os.net compresses its own streams. ", 400)));
            foreach (int kind in new[] { 0, 1, 2 })
            {
                var packed = new System.IO.MemoryStream();
                using (System.IO.Stream writer = kind switch
                {
                    0 => new System.IO.Compression.GZipStream(packed, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true),
                    1 => new System.IO.Compression.ZLibStream(packed, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true),
                    _ => new System.IO.Compression.DeflateStream(packed, System.IO.Compression.CompressionLevel.SmallestSize, leaveOpen: true),
                })
                    writer.Write(data);
                if (packed.Length >= data.Length / 4)
                    return false;
                packed.Position = 0;
                var unpacked = new System.IO.MemoryStream();
                using (System.IO.Stream reader = kind switch
                {
                    0 => new System.IO.Compression.GZipStream(packed, System.IO.Compression.CompressionMode.Decompress),
                    1 => new System.IO.Compression.ZLibStream(packed, System.IO.Compression.CompressionMode.Decompress),
                    _ => new System.IO.Compression.DeflateStream(packed, System.IO.Compression.CompressionMode.Decompress),
                })
                    reader.CopyTo(unpacked);
                if (!unpacked.ToArray().AsSpan().SequenceEqual(data))
                    return false;
            }
            return true;
        }

        public static bool MathFunctions()
            => Math.Sqrt(16) == 4 && Math.Abs(Math.Sin(Math.PI / 2) - 1) < 1e-12 && Math.Pow(2, 10) == 1024
               && Math.Round(2.5) == 2 && Math.Round(2.5, MidpointRounding.AwayFromZero) == 3 && Math.Clamp(15, 0, 10) == 10
               && double.IsNaN(Math.Log(-1)) && Math.Floor(-1.5) == -2 && MathF.Max(1f, 2f) == 2f;

        public static bool DateTimes()
        {
            var date = new DateTime(2024, 2, 28, 13, 45, 0, DateTimeKind.Utc);
            DateTime next = date.AddDays(2);
            TimeSpan span = TimeSpan.FromMinutes(90);
            return next.Month == 3 && next.Day == 1 && date.DayOfWeek == DayOfWeek.Wednesday
                && date.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) == "2024-02-28 13:45"
                && span.ToString() == "01:30:00" && DateTime.UtcNow.Year >= 2024
                && DateTime.Parse("2024-02-28T13:45:00Z", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal) == date;
        }

        public static bool GuidRandom()
        {
            Guid a = Guid.NewGuid();
            Guid parsed = Guid.Parse(a.ToString());
            var random = new Random(1234);
            int roll = random.Next(1, 7);
            var bytes = new byte[16];
            Random.Shared.NextBytes(bytes);
            return a != Guid.Empty && parsed == a && a != Guid.NewGuid() && roll >= 1 && roll <= 6;
        }

        public static bool Encodings()
        {
            byte[] utf8 = Encoding.UTF8.GetBytes("héllo €");
            byte[] number = BitConverter.GetBytes(0x01020304);
            return utf8.Length == 10 && Encoding.UTF8.GetString(utf8) == "héllo €"
                && Convert.ToBase64String(Encoding.ASCII.GetBytes("os.net")) == "b3MubmV0"
                && number[0] == 4 && BitConverter.ToInt32(number) == 0x01020304 && Convert.ToHexString(new byte[] { 0xAB, 1 }) == "AB01";
        }

        public static bool Stopwatches()
        {
            var watch = Stopwatch.StartNew();
            System.Threading.Thread.Sleep(20);
            watch.Stop();
            return watch.ElapsedMilliseconds >= 15 && watch.ElapsedMilliseconds < 5000 && Stopwatch.Frequency > 0;
        }

        public static bool BigIntegers()
        {
            BigInteger factorial = BigInteger.One;
            for (int i = 2; i <= 30; i++)
                factorial *= i;
            return factorial.ToString() == "265252859812191058636308480000000" && BigInteger.Pow(2, 100) % 1000 == 376;
        }

        public static bool Lazies()
        {
            int created = 0;
            var lazy = new Lazy<string>(() => { created++; return "value"; });
            return !lazy.IsValueCreated && lazy.Value == "value" && lazy.Value == "value" && created == 1;
        }

        public static bool Concurrent()
        {
            var counts = new ConcurrentDictionary<string, int>();
            foreach (string word in "a b a c a b".Split(' '))
                counts.AddOrUpdate(word, 1, (_, n) => n + 1);
            var queue = new ConcurrentQueue<int>();
            queue.Enqueue(1);
            return counts["a"] == 3 && counts["b"] == 2 && counts.Count == 3 && queue.TryDequeue(out int one) && one == 1;
        }

        public static bool Immutable()
        {
            ImmutableArray<int> first = ImmutableArray.Create(1, 2, 3);
            ImmutableArray<int> second = first.Add(4).RemoveAt(0);
            return first.Length == 3 && second.Length == 3 && second[0] == 2 && second[2] == 4;
        }

        public static bool Uris()
        {
            var uri = new Uri("https://example.org:8443/path/to/page?q=1#top");
            return uri.Host == "example.org" && uri.Port == 8443 && uri.AbsolutePath == "/path/to/page" && uri.Query == "?q=1"
                && Uri.EscapeDataString("a b&c") == "a%20b%26c";
        }

        private sealed class Node
        {
            public Node Next;
            public byte[] Payload;
        }

        /// <summary>About 400 MB allocated in total (more than the machine's RAM) while a small linked list stays live.</summary>
        public static bool AllocationPressure()
        {
            Node live = null;
            long checksum = 0;
            for (int i = 0; i < 4000; i++)
            {
                var garbage = new byte[100_000];
                garbage[i % garbage.Length] = (byte)i;
                checksum += garbage[i % garbage.Length];
                if (i % 100 == 0)
                    live = new Node { Next = live, Payload = new byte[16] { (byte)(i / 100), 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 } };
            }
            int count = 0;
            int expected = 39;
            for (Node n = live; n != null; n = n.Next, expected--)
            {
                if (n.Payload[0] != expected)
                    return false;
                count++;
            }
            long expectedChecksum = 0;
            for (int i = 0; i < 4000; i++)
                expectedChecksum += (byte)i;
            return count == 40 && checksum == expectedChecksum;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static WeakReference MakeWeak() => new WeakReference(new object());

        public static bool WeakReferences()
        {
            var strong = new object();
            var toStrong = new WeakReference(strong);
            WeakReference toGarbage = MakeWeak();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            bool collected = !toGarbage.IsAlive;
            return toStrong.IsAlive && toStrong.Target == strong && collected && GC.GetTotalMemory(false) > 0;
        }

        /// <summary>The count grows by what the thread allocates, and not without allocating.</summary>
        public static bool AllocatedBytesForCurrentThread()
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            long unchanged = GC.GetAllocatedBytesForCurrentThread();
            byte[] block = new byte[100_000];
            long after = GC.GetAllocatedBytesForCurrentThread();
            return unchanged == before && after - before >= block.Length && after - before < 2 * block.Length;
        }

        private sealed class Finalizable
        {
            public static int Finalized;
            ~Finalizable() => System.Threading.Interlocked.Increment(ref Finalized);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void MakeFinalizable(int count)
        {
            for (int i = 0; i < count; i++)
                _ = new Finalizable();
        }

        private sealed class Suppressed
        {
            public static int Finalized;
            public Suppressed() => GC.SuppressFinalize(this);
            ~Suppressed() => Finalized++;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void MakeSuppressed(int count)
        {
            for (int i = 0; i < count; i++)
                _ = new Suppressed();
        }

        /// <summary>Most of 100 unreachable objects are finalized (conservative stack scanning may keep a few); suppressed ones never.</summary>
        public static bool Finalizers()
        {
            MakeFinalizable(100);
            MakeSuppressed(100);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            return Finalizable.Finalized >= 90 && Suppressed.Finalized == 0;
        }

        public static bool Regexes()
        {
            var date = new Regex(@"(?<year>\d{4})-(?<month>\d{2})");
            Match match = date.Match("released 2024-06, patched 2024-09");
            return match.Success && match.Groups["year"].Value == "2024" && match.Groups["month"].Value == "06"
                && date.Matches("2024-06 2024-09").Count == 2 && Regex.Replace("a1b22c333", @"\d+", "#") == "a#b#c#"
                && Regex.IsMatch("Hello", "^h", RegexOptions.IgnoreCase);
        }
    }
}
