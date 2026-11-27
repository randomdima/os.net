using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Runtime
{
    /// <summary>
    /// Pause times and fragmentation of the collections since the last <see cref="Reset"/>, whichever collector runs:
    /// the measurement OS-Plan.md P7's exit criteria are judged by.
    /// </summary>
    /// <remarks>
    /// Fragmentation is the share of the heap's extent after a collection that is free space between live objects:
    /// <c>(heap - live) / heap</c>. Pauses keep the last <see cref="PauseHistory"/> for percentiles.
    /// </remarks>
    internal static unsafe class GcStatistics
    {
        private const int PauseHistory = 4096;

        private static uint* s_pausesMicroseconds;
        private static ulong s_count;
        private static ulong s_totalPauseNanoseconds;
        private static ulong s_maxPauseNanoseconds;
        private static ulong s_lastHeapBytes;
        private static ulong s_lastLiveBytes;
        /// <summary>Fragmentation in tenths of a percent.</summary>
        private static ulong s_lastFragmentation;
        private static ulong s_peakFragmentation;
        private static ulong s_peakHeapBytes;
        private static ulong s_gen0Count, s_gen1Count, s_gen2Count;

        /// <summary>Called by the collector with every CPU stopped.</summary>
        public static void Record(ulong pauseNanoseconds, int generation, ulong heapBytes, ulong liveBytes)
        {
            if (s_pausesMicroseconds == null)
                s_pausesMicroseconds = (uint*)PhysicalMemory.ToVirtual(PhysicalMemory.AllocateContiguous(PauseHistory * sizeof(uint) / PhysicalMemory.FrameSize, PhysicalMemory.FrameSize));
            ulong micro = pauseNanoseconds / 1000;
            s_pausesMicroseconds[s_count % PauseHistory] = micro > uint.MaxValue ? uint.MaxValue : (uint)micro;
            s_count++;
            s_totalPauseNanoseconds += pauseNanoseconds;
            if (pauseNanoseconds > s_maxPauseNanoseconds)
                s_maxPauseNanoseconds = pauseNanoseconds;
            if (generation == 0) s_gen0Count++;
            else if (generation == 1) s_gen1Count++;
            else s_gen2Count++;
            s_lastHeapBytes = heapBytes;
            s_lastLiveBytes = liveBytes;
            s_lastFragmentation = heapBytes == 0 || liveBytes >= heapBytes ? 0 : (heapBytes - liveBytes) * 1000 / heapBytes;
            if (s_lastFragmentation > s_peakFragmentation)
                s_peakFragmentation = s_lastFragmentation;
            if (heapBytes > s_peakHeapBytes)
                s_peakHeapBytes = heapBytes;
        }

        public static void Reset()
        {
            InterruptGuard guard = InterruptGuard.Enter();
            s_count = s_totalPauseNanoseconds = s_maxPauseNanoseconds = 0;
            s_peakFragmentation = s_peakHeapBytes = 0;
            s_gen0Count = s_gen1Count = s_gen2Count = 0;
            guard.Exit();
        }

        /// <summary>One line: collections by generation, pause total/max/median/p95, heap and fragmentation.</summary>
        public static int Format(char* buffer, int capacity)
        {
            var text = new TextBuffer(buffer, capacity);
            InterruptGuard guard = InterruptGuard.Enter();
            ulong count = s_count;
            int history = count < PauseHistory ? (int)count : PauseHistory;
            ulong median = 0, p95 = 0;
            if (history > 0)
            {
                var copy = (uint*)NativeHeap.Allocate((ulong)history * sizeof(uint));
                if (copy != null)
                {
                    for (int i = 0; i < history; i++)
                        copy[i] = s_pausesMicroseconds[i];
                    System.MemoryExtensions.Sort(new System.Span<uint>(copy, history));
                    median = copy[history / 2];
                    p95 = copy[(history * 95) / 100 < history ? (history * 95) / 100 : history - 1];
                    NativeHeap.Free(copy);
                }
            }
            text.Append("gc: ");
            text.AppendDecimal(count);
            text.Append(" collections (gen0 ");
            text.AppendDecimal(s_gen0Count);
            text.Append(", gen1 ");
            text.AppendDecimal(s_gen1Count);
            text.Append(", gen2 ");
            text.AppendDecimal(s_gen2Count);
            text.Append("); pauses total ");
            text.AppendMilliseconds(s_totalPauseNanoseconds / 1000);
            text.Append(" ms, max ");
            text.AppendMilliseconds(s_maxPauseNanoseconds / 1000);
            text.Append(" ms, median ");
            text.AppendMilliseconds(median);
            text.Append(" ms, p95 ");
            text.AppendMilliseconds(p95);
            text.Append(" ms; heap ");
            text.AppendDecimal(s_lastHeapBytes / 1024);
            text.Append(" KiB (peak ");
            text.AppendDecimal(s_peakHeapBytes / 1024);
            text.Append("), live ");
            text.AppendDecimal(s_lastLiveBytes / 1024);
            text.Append(" KiB, fragmentation ");
            text.AppendTenths(s_lastFragmentation);
            text.Append("% (peak ");
            text.AppendTenths(s_peakFragmentation);
            text.Append("%)");
            guard.Exit();
            return text.Length;
        }

        public static void LogReport(string prefix)
        {
            char* line = stackalloc char[256];
            int length = Format(line, 256);
            Log.Write(prefix);
            Log.Write(line, length);
            Log.WriteLine("");
        }

        private ref struct TextBuffer
        {
            private readonly char* _buffer;
            private readonly int _capacity;
            public int Length;

            public TextBuffer(char* buffer, int capacity)
            {
                _buffer = buffer;
                _capacity = capacity;
                Length = 0;
            }

            public void Append(string text)
            {
                foreach (char c in text)
                    Append(c);
            }

            private void Append(char c)
            {
                if (Length < _capacity)
                    _buffer[Length++] = c;
            }

            public void AppendDecimal(ulong value)
            {
                char* digits = stackalloc char[20];
                int n = 0;
                do
                {
                    digits[n++] = (char)('0' + value % 10);
                    value /= 10;
                } while (value != 0);
                while (n > 0)
                    Append(digits[--n]);
            }

            /// <summary>Microseconds as milliseconds with two decimals.</summary>
            public void AppendMilliseconds(ulong microseconds)
            {
                AppendDecimal(microseconds / 1000);
                Append('.');
                ulong hundredths = microseconds % 1000 / 10;
                Append((char)('0' + hundredths / 10));
                Append((char)('0' + hundredths % 10));
            }

            public void AppendTenths(ulong tenths)
            {
                AppendDecimal(tenths / 10);
                Append('.');
                Append((char)('0' + tenths % 10));
            }
        }
    }
}
