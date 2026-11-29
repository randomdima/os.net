using System;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Runtime
{
    /// <summary>
    /// Pause times, their split into phases, and fragmentation of the collections since the last <see cref="Reset"/>:
    /// the measurement OS-Plan.md P7's exit criteria and Runtime-Perf-Plan.md S4 are judged by.
    /// </summary>
    /// <remarks>
    /// Fragmentation is the share of the heap's extent after a collection that is free space between live objects:
    /// <c>(heap - live) / heap</c>. The last <see cref="History"/> collections are kept for percentiles.
    /// </remarks>
    internal static unsafe class GcStatistics
    {
        private const int History = 2048;

        /// <summary>One collection, as <see cref="GcEnvironment"/> measured it; durations in nanoseconds.</summary>
        public struct Collection
        {
            public int Generation;
            /// <summary>Upstream's gc_reason (gc.h): 0 a small allocation, 1 induced, 4 a large allocation, ...</summary>
            public byte Reason;
            public bool Compacted;
            /// <summary>Upstream's gc_heap_compact_reason (gcrecord.h), -1 for none recorded (not enough space for gen0 after a sweep), -2 when it swept.</summary>
            public sbyte CompactReason;
            /// <summary>Threads whose stacks and TLS were scanned.</summary>
            public uint Threads;
            /// <summary>Words scanned conservatively (stacks, saved registers, TLS).</summary>
            public uint Words;
            /// <summary>Of <see cref="Words"/>, those pointing into the heap: each one a call into the GC's find_object and marking.</summary>
            public uint HeapWords;
            /// <summary>What survived in the condemned generations, and of it what survived pinned where it was.</summary>
            public uint SurvivedKiB, PinnedKiB;
            /// <summary>From the stop request to the restart.</summary>
            public uint Pause;
            /// <summary>Until every other CPU parked.</summary>
            public uint Stop;
            /// <summary>From the stop to marking: the GC's own setup.</summary>
            public uint Start;
            /// <summary>Marking from every root, handle and card, finalization and weak handles excluded.</summary>
            public uint Mark;
            /// <summary>Of <see cref="Mark"/>, the kernel's roots (stacks, TLS, statics) and what is marked through them.</summary>
            public uint Roots;
            /// <summary>Of <see cref="Roots"/>, the conservative part: stacks, saved registers and TLS.</summary>
            public uint Stacks;
            /// <summary>Of <see cref="Stacks"/>, inside the GC's promotion of a root (<c>gc-roots-timed</c> only).</summary>
            public uint Promotes;
            /// <summary>Finalization and weak handles, then planning, and the sweep when the collection does not compact.</summary>
            public uint Plan;
            /// <summary>Relocation and compaction.</summary>
            public uint Compact;
            /// <summary>After the handles were aged: the GC's bookkeeping, decommit and the kernel's unload decision.</summary>
            public uint Finish;
        }

        private const int Fields = 10;

        private static uint Field(Collection* c, int field) => field switch
        {
            0 => c->Pause,
            1 => c->Stop,
            2 => c->Start,
            3 => c->Mark,
            4 => c->Roots,
            5 => c->Stacks,
            6 => c->Plan,
            7 => c->Compact,
            8 => c->Finish,
            _ => c->Promotes,
        };

        private static string FieldName(int field) => field switch
        {
            0 => "pause",
            1 => "stop",
            2 => "start",
            3 => "mark",
            4 => "roots",
            5 => "stacks",
            6 => "plan",
            7 => "compact",
            8 => "finish",
            _ => "promotes",
        };

        private static Collection* s_history;
        private static ulong s_count;
        private static ulong s_since;
        private static ulong s_totalPauseNanoseconds;
        private static ulong s_maxPauseNanoseconds;
        private static ulong s_lastHeapBytes;
        private static ulong s_lastLiveBytes;
        /// <summary>Fragmentation in tenths of a percent.</summary>
        private static ulong s_lastFragmentation;
        private static ulong s_peakFragmentation;
        private static ulong s_peakHeapBytes;
        private static ulong s_gen0Count, s_gen1Count, s_gen2Count, s_inducedCount;

        /// <summary>Called by the collector with every CPU stopped.</summary>
        public static void Record(Collection* collection, ulong heapBytes, ulong liveBytes)
        {
            if (s_history == null)
            {
                ulong frames = (ulong)(History * sizeof(Collection)) / PhysicalMemory.FrameSize + 1;
                s_history = (Collection*)PhysicalMemory.ToVirtual(PhysicalMemory.AllocateContiguous(frames, PhysicalMemory.FrameSize));
            }
            s_history[s_count % History] = *collection;
            s_count++;
            s_totalPauseNanoseconds += collection->Pause;
            if (collection->Pause > s_maxPauseNanoseconds)
                s_maxPauseNanoseconds = collection->Pause;
            if (collection->Generation == 0) s_gen0Count++;
            else if (collection->Generation == 1) s_gen1Count++;
            else s_gen2Count++;
            if (IsInduced(collection))
                s_inducedCount++;
            s_lastHeapBytes = heapBytes;
            s_lastLiveBytes = liveBytes;
            s_lastFragmentation = heapBytes == 0 || liveBytes >= heapBytes ? 0 : (heapBytes - liveBytes) * 1000 / heapBytes;
            if (s_lastFragmentation > s_peakFragmentation)
                s_peakFragmentation = s_lastFragmentation;
            if (heapBytes > s_peakHeapBytes)
                s_peakHeapBytes = heapBytes;
        }

        /// <summary>The heap's size after the last collection.</summary>
        public static ulong LastHeapBytes => s_lastHeapBytes;

        public static void Reset()
        {
            InterruptGuard guard = InterruptGuard.Enter();
            s_count = s_totalPauseNanoseconds = s_maxPauseNanoseconds = 0;
            s_peakFragmentation = s_peakHeapBytes = 0;
            s_gen0Count = s_gen1Count = s_gen2Count = s_inducedCount = 0;
            s_since = Time.Tsc.NanosecondsSinceBoot;
            guard.Exit();
        }

        /// <summary>
        /// A summary line (collections by generation, pause total, share of the time since the reset, max, median and p95,
        /// heap and fragmentation), then a line per generation collected: percentiles of each phase of the pause, and
        /// what the conservative scan read. Lines end with a newline.
        /// </summary>
        public static int Format(char* buffer, int capacity)
        {
            var copy = (Collection*)NativeHeap.Allocate((ulong)(History * sizeof(Collection)));
            var values = (uint*)NativeHeap.Allocate(History * sizeof(uint));
            InterruptGuard guard = InterruptGuard.Enter();
            ulong count = s_count, gen0 = s_gen0Count, gen1 = s_gen1Count, gen2 = s_gen2Count, induced = s_inducedCount;
            ulong total = s_totalPauseNanoseconds, max = s_maxPauseNanoseconds;
            ulong heap = s_lastHeapBytes, peakHeap = s_peakHeapBytes, live = s_lastLiveBytes;
            ulong fragmentation = s_lastFragmentation, peakFragmentation = s_peakFragmentation;
            ulong window = Time.Tsc.NanosecondsSinceBoot - s_since;
            int history = count < History ? (int)count : History;
            for (int i = 0; i < history; i++)
                copy[i] = s_history[i];
            guard.Exit();

            for (int i = 0; i < history; i++)
                values[i] = copy[i].Pause;
            Sort(values, history);
            ulong median = history == 0 ? 0 : values[history / 2];
            ulong p95 = history == 0 ? 0 : values[Math.Min(history * 95 / 100, history - 1)];

            var text = new TextBuffer(buffer, capacity);
            text.Append("gc: ");
            text.AppendDecimal(count);
            text.Append(" collections (gen0 ");
            text.AppendDecimal(gen0);
            text.Append(", gen1 ");
            text.AppendDecimal(gen1);
            text.Append(", gen2 ");
            text.AppendDecimal(gen2);
            text.Append("; induced ");
            text.AppendDecimal(induced);
            text.Append("); pauses total ");
            text.AppendMilliseconds(total / 1000, 2);
            text.Append(" ms (");
            text.AppendTenths(window == 0 ? 0 : total * 1000 / window);
            text.Append("% of ");
            text.AppendMilliseconds(window / 1_000_000, 1);
            text.Append(" s), max ");
            text.AppendMilliseconds(max / 1000, 2);
            text.Append(" ms, median ");
            text.AppendMilliseconds(median / 1000, 2);
            text.Append(" ms, p95 ");
            text.AppendMilliseconds(p95 / 1000, 2);
            text.Append(" ms; heap ");
            text.AppendDecimal(heap / 1024);
            text.Append(" KiB (peak ");
            text.AppendDecimal(peakHeap / 1024);
            text.Append("), live ");
            text.AppendDecimal(live / 1024);
            text.Append(" KiB, fragmentation ");
            text.AppendTenths(fragmentation);
            text.Append("% (peak ");
            text.AppendTenths(peakFragmentation);
            text.Append("%)\n");
            for (int generation = 0; generation <= 2; generation++)
                FormatGeneration(ref text, copy, history, values, generation);

            NativeHeap.Free(values);
            NativeHeap.Free(copy);
            return text.Length;
        }

        private static void FormatGeneration(ref TextBuffer text, Collection* history, int count, uint* values, int generation)
        {
            int n = 0, induced = 0, compacted = 0;
            ulong threads = 0, words = 0, heapWords = 0, promotes = 0, survived = 0, pinned = 0;
            for (int i = 0; i < count; i++)
            {
                Collection* c = &history[i];
                if (c->Generation != generation)
                    continue;
                n++;
                induced += IsInduced(c) ? 1 : 0;
                compacted += c->Compacted ? 1 : 0;
                threads += c->Threads;
                words += c->Words;
                heapWords += c->HeapWords;
                promotes += c->Promotes;
                survived += c->SurvivedKiB;
                pinned += c->PinnedKiB;
            }
            if (n == 0)
                return;
            text.Append("gc: gen");
            text.AppendDecimal((ulong)generation);
            text.Append(' ');
            text.AppendDecimal((ulong)n);
            text.Append(" (");
            text.AppendDecimal((ulong)induced);
            text.Append(" induced, ");
            text.AppendDecimal((ulong)compacted);
            text.Append(" compacting");
            for (int reason = -1, listed = 0; compacted != 0 && reason <= 11; reason++)
            {
                int k = 0;
                for (int i = 0; i < count; i++)
                    k += history[i].Generation == generation && history[i].Compacted && history[i].CompactReason == reason ? 1 : 0;
                if (k == 0)
                    continue;
                text.Append(listed++ == 0 ? ": " : ", ");
                text.Append(CompactReasonName(reason));
                text.Append(' ');
                text.AppendDecimal((ulong)k);
            }
            text.Append("; by reason");
            for (int reason = 0, listed = 0; reason <= 17; reason++)
            {
                int k = 0;
                for (int i = 0; i < count; i++)
                    k += history[i].Generation == generation && history[i].Reason == reason ? 1 : 0;
                if (k == 0)
                    continue;
                text.Append(listed++ == 0 ? " " : ", ");
                text.Append(ReasonName(reason));
                text.Append(' ');
                text.AppendDecimal((ulong)k);
            }
            text.Append("), ms p50/p99/max:");
            for (int field = 0; field < Fields; field++)
            {
                if (field == Fields - 1 && promotes == 0)
                    break;
                int m = 0;
                for (int i = 0; i < count; i++)
                {
                    if (history[i].Generation == generation)
                        values[m++] = Field(&history[i], field);
                }
                Sort(values, m);
                text.Append(field == 0 ? " " : ", ");
                text.Append(FieldName(field));
                text.Append(' ');
                text.AppendMilliseconds(values[m / 2] / 1000, 3);
                text.Append('/');
                text.AppendMilliseconds(values[Math.Min(m * 99 / 100, m - 1)] / 1000, 3);
                text.Append('/');
                text.AppendMilliseconds(values[m - 1] / 1000, 3);
            }
            text.Append("; mean ");
            text.AppendDecimal(threads / (ulong)n);
            text.Append(" threads, ");
            text.AppendDecimal(words * sizeof(ulong) / 1024 / (ulong)n);
            text.Append(" KiB scanned, ");
            text.AppendDecimal(heapWords / (ulong)n);
            text.Append(" words into the heap; ");
            text.AppendDecimal(survived / (ulong)n);
            text.Append(" KiB survived, ");
            text.AppendDecimal(pinned / (ulong)n);
            text.Append(" KiB of it pinned\n");
        }

        private static string ReasonName(int reason) => reason switch
        {
            0 => "allocation",
            1 => "induced",
            4 => "large allocation",
            5 => "out of space",
            6 => "out of large space",
            7 => "induced (not forced)",
            8 => "stress",
            10 => "induced (compacting)",
            2 or 9 or 11 or 13 => "low memory",
            12 => "provisional",
            _ => "other",
        };

        private static string CompactReasonName(int reason) => reason switch
        {
            -1 => "gen0 space",
            0 => "low ephemeral",
            1 => "high fragmentation",
            2 => "no gaps",
            3 => "LOH forced",
            4 => "last before OOM",
            5 => "induced",
            6 => "fragmented gen0",
            7 or 8 or 9 => "high memory",
            _ => "other",
        };

        /// <summary>Asked for (GC.Collect, the host after an app ends, GC stress), not triggered by an allocation budget.</summary>
        private static bool IsInduced(Collection* c) => c->Reason is 1 or 7 or 8 or 10 or 17;

        /// <summary>Shell sort: the kernel lock is not held, but the GC's own entry points must not need it either.</summary>
        private static void Sort(uint* values, int count)
        {
            for (int gap = count / 2; gap > 0; gap /= 2)
            {
                for (int i = gap; i < count; i++)
                {
                    uint value = values[i];
                    int j = i;
                    for (; j >= gap && values[j - gap] > value; j -= gap)
                        values[j] = values[j - gap];
                    values[j] = value;
                }
            }
        }

        /// <summary>Writes <see cref="Format"/>'s lines to the log, each after <paramref name="prefix"/>.</summary>
        public static void LogReport(string prefix)
        {
            const int Capacity = 4096;
            var text = (char*)NativeHeap.Allocate(Capacity * sizeof(char));
            int length = Format(text, Capacity);
            int start = 0;
            for (int i = 0; i < length; i++)
            {
                if (text[i] != '\n')
                    continue;
                Log.Write(prefix);
                Log.Write(text + start, i - start);
                Log.WriteLine("");
                start = i + 1;
            }
            NativeHeap.Free(text);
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

            public void Append(char c)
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

            /// <summary>A thousandth of a unit (microseconds, nanoseconds) in the unit, with <paramref name="decimals"/> decimals.</summary>
            public void AppendMilliseconds(ulong thousandths, int decimals)
            {
                AppendDecimal(thousandths / 1000);
                Append('.');
                ulong fraction = thousandths % 1000;
                for (int i = 0, divisor = 100; i < decimals; i++, divisor /= 10)
                    Append((char)('0' + fraction / (ulong)divisor % 10));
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
