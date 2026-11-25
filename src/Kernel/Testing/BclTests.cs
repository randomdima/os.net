using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Testing
{
    /// <summary>The real System.Private.CoreLib and BCL running in the kernel world.</summary>
    internal static unsafe class BclTests
    {
        public static void Register(ref TestRun run)
        {
            run.Run("bcl.collections", &Collections);
            run.Run("bcl.string_formatting", &StringFormatting);
            run.Run("bcl.linq", &Linq);
            run.Run("bcl.span", &Spans);
            run.Run("bcl.exception_messages", &ExceptionMessages);
            run.Run("bcl.lock_contention", &LockContention);
            run.Run("bcl.thread_statics", &ThreadStaticsArePerThread);
        }

        private static void Collections()
        {
            var list = new List<int>();
            for (int i = 0; i < 1000; i++)
                list.Add(i * i);
            list.RemoveAll(x => x % 2 == 1);
            Assert.Equal(500, (ulong)list.Count, "List<T> add/remove");

            var map = new Dictionary<string, int>();
            for (int i = 0; i < 200; i++)
                map["key" + i] = i;
            Assert.True(map.TryGetValue("key123", out int value) && value == 123, "Dictionary lookup");
            Assert.Equal(200, (ulong)map.Count, "Dictionary count");

            var set = new HashSet<long> { 1, 2, 3, 2, 1 };
            var queue = new Queue<string>(new[] { "a", "b" });
            Assert.True(set.Count == 3 && queue.Dequeue() == "a", "HashSet and Queue");
        }

        private static void StringFormatting()
        {
            var sb = new StringBuilder();
            sb.Append("os").Append('.').Append("net").Append(' ').Append(42).Append(' ').Append(-7L);
            Assert.True(sb.ToString() == "os.net 42 -7", "StringBuilder");

            string text = $"{1.5:F2}|{255:X4}|{"pad",5}|{12345.678:N1}";
            Assert.True(text == "1.50|00FF|  pad|12,345.7", "interpolation with format specifiers (invariant culture)");
            Assert.True(int.Parse("-1234") == -1234 && double.Parse("2.5") == 2.5, "parsing");
            Assert.True(string.Join(",", new[] { "x", "y", "z" }) == "x,y,z", "string.Join");
            Assert.True("Hello World".ToUpperInvariant().Replace("WORLD", "os.net") == "HELLO os.net", "string operations");
        }

        private static void Linq()
        {
            int[] numbers = Enumerable.Range(1, 100).ToArray();
            int sumOfEvenSquares = numbers.Where(n => n % 2 == 0).Select(n => n * n).Sum();
            Assert.Equal(171700, (ulong)sumOfEvenSquares, "Where/Select/Sum");
            var groups = numbers.GroupBy(n => n % 3).OrderBy(g => g.Key).Select(g => g.Count()).ToList();
            Assert.True(groups.Count == 3 && groups[0] == 33 && groups[1] == 34, "GroupBy/OrderBy");
            Assert.True(numbers.Reverse().First() == 100 && numbers.Max() == 100, "Reverse/First/Max");
        }

        private static void Spans()
        {
            Span<byte> buffer = stackalloc byte[64];
            buffer.Fill(0xAB);
            Assert.True(buffer.IndexOf((byte)0xAB) == 0 && buffer.LastIndexOf((byte)0xAB) == 63, "Span fill and search");
            ReadOnlySpan<char> text = "key=value".AsSpan();
            int equals = text.IndexOf('=');
            Assert.True(text.Slice(0, equals).SequenceEqual("key") && text.Slice(equals + 1).ToString() == "value", "span slicing");
            int[] sorted = { 5, 3, 9, 1, 7 };
            Array.Sort(sorted);
            Assert.True(sorted.AsSpan().SequenceEqual(new[] { 1, 3, 5, 7, 9 }), "Array.Sort");
        }

        private static void ExceptionMessages()
        {
            string message = null;
            try
            {
                throw new InvalidOperationException($"state {7} is invalid");
            }
            catch (InvalidOperationException e)
            {
                message = e.Message;
            }
            Assert.True(message == "state 7 is invalid", "exception carries its formatted message");

            bool argumentCaught = false;
            try
            {
                new List<int>().Insert(5, 1);
            }
            catch (ArgumentOutOfRangeException)
            {
                argumentCaught = true;
            }
            Assert.True(argumentCaught, "BCL argument validation throws");
        }

        private static readonly object s_lock = new object();
        private static int s_shared;

        private static void IncrementUnderLock(void* argument)
        {
            for (int i = 0; i < 2000; i++)
            {
                lock (s_lock)
                {
                    int value = s_shared;
                    if (i % 50 == 0)
                        Scheduler.Yield();   // force contention: another thread runs while the lock is held
                    s_shared = value + 1;
                }
            }
        }

        private static void LockContention()
        {
            s_shared = 0;
            ThreadControlBlock* a = Scheduler.Create(&IncrementUnderLock, null, joinable: true);
            ThreadControlBlock* b = Scheduler.Create(&IncrementUnderLock, null, joinable: true);
            ThreadControlBlock* c = Scheduler.Create(&IncrementUnderLock, null, joinable: true);
            Scheduler.Join(a);
            Scheduler.Join(b);
            Scheduler.Join(c);
            Assert.Equal(6000, (ulong)s_shared, "no lost updates under contended lock");
        }

        [ThreadStatic]
        private static int t_value;
        [ThreadStatic]
        private static string t_name;

        private static int s_threadStaticMismatches;

        private static void UseThreadStatics(void* argument)
        {
            int me = (int)(nint)argument;
            t_value = me;
            t_name = "thread" + me;
            for (int i = 0; i < 20; i++)
            {
                Scheduler.Yield();
                if (t_value != me || t_name != "thread" + me)
                    s_threadStaticMismatches++;
            }
        }

        private static void ThreadStaticsArePerThread()
        {
            s_threadStaticMismatches = 0;
            t_value = -1;
            ThreadControlBlock* a = Scheduler.Create(&UseThreadStatics, (void*)1, joinable: true);
            ThreadControlBlock* b = Scheduler.Create(&UseThreadStatics, (void*)2, joinable: true);
            Scheduler.Join(a);
            Scheduler.Join(b);
            Assert.Equal(0, (ulong)s_threadStaticMismatches, "each thread saw only its own thread statics");
            Assert.True(t_value == -1, "the main thread's value was untouched");
        }
    }
}
