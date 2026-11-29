using System;
using System.Collections.Generic;
using OsNet.Kernel.Execution.Caching;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Runtime.Jit;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// Tier-0 code of the shared context that optimized code replaced (Tech-Debt E14): freed, with its call-counting stub
    /// and frames, once a collection's stack scan finds no word pointing into it.
    /// </summary>
    /// <remarks>
    /// <para>Once the precode's cell leads to the optimized code nothing new reaches the tier-0 code or its stub: direct
    /// calls, vtables, delegates and function pointers go to precodes, and a precode is rebound only to code never retired.
    /// What still can is a thread inside it, or about to return or jump into it, and every such address is on a stack
    /// (return addresses, saved registers) that the conservative scan reads.
    /// A collection arms the ranges retired before it, the scan marks those hit, and its end frees what was armed and
    /// not hit (<see cref="Reclaim"/>, on the collector's reclaimer thread).</para>
    /// <para>The range table is native memory read with the world stopped; it changes with interrupts off, so a
    /// collection never sees it half-written. An app's tier-0 code is not retired: it goes with its context.</para>
    /// </remarks>
    internal static unsafe class RetiredCode
    {
        private const int Capacity = 4096;
        private const int StateNew = 0, StateArmed = 1, StateHit = 2, StateFree = 3;

        private struct Range
        {
            public nint Start;
            public nint End;
            public int Item;
            public int State;
        }

        private sealed class Item
        {
            public MethodRecord Code;
            public byte* Stub;
            public int* Counter;
        }

        private static Range* s_ranges;
        private static int s_count;
        private static int s_freeable;
        private static readonly Dictionary<int, Item> s_items = new Dictionary<int, Item>();
        private static int s_nextItem;
        private static readonly System.Threading.Lock s_lock = new System.Threading.Lock();

        /// <summary>Methods whose tier-0 code was freed, and its bytes.</summary>
        public static long FreedMethods, FreedBytes;

        public static void Initialize() => s_ranges = (Range*)NativeHeap.AllocateZeroed((ulong)(Capacity * sizeof(Range)));

        /// <summary>Whether a stack scan should look for retired code.</summary>
        public static bool Scanning => s_count != 0;

        /// <summary>The tier-0 code <paramref name="code"/> and its counting stub, superseded: freed once no stack holds them.</summary>
        public static void Retire(MethodRecord code, byte* stub, int* counter)
        {
            lock (s_lock)
            {
                if (s_ranges == null || s_count + code.Chunks.Length + 1 > Capacity)
                    return;                     // kept for good, as before tier-0 code was reclaimed
                int item = s_nextItem++;
                s_items.Add(item, new Item { Code = code, Stub = stub, Counter = counter });
                ulong flags = Arch.X64.Cpu.ReadRflags();
                Arch.X64.Cpu.DisableInterrupts();
                foreach (CodeChunk chunk in code.Chunks)
                    s_ranges[s_count++] = new Range { Start = chunk.Start, End = chunk.Start + (nint)chunk.Size, Item = item };
                if (stub != null)
                    s_ranges[s_count++] = new Range { Start = (nint)stub, End = (nint)stub + MethodEntryPoints.CountingStubBytes, Item = item };
                if ((flags & 0x200) != 0)
                    Arch.X64.Cpu.EnableInterrupts();
            }
            ContextCollector.EnsureReclaimer();
        }

        // ---- with the world stopped ----

        /// <summary>Before a collection's stack scan: what was retired before it is tried; the ranges are sorted for the scan.</summary>
        public static void BeginCollection()
        {
            Sort();
            for (int i = 0; i < s_count; i++)
            {
                if (s_ranges[i].State == StateNew)
                    s_ranges[i].State = StateArmed;
            }
        }

        /// <summary>Shell sort by start, in place: no allocation with the world stopped. Ranges never overlap.</summary>
        private static void Sort()
        {
            for (int gap = s_count / 2; gap > 0; gap /= 2)
            {
                for (int i = gap; i < s_count; i++)
                {
                    Range range = s_ranges[i];
                    int j = i;
                    for (; j >= gap && s_ranges[j - gap].Start > range.Start; j -= gap)
                        s_ranges[j] = s_ranges[j - gap];
                    s_ranges[j] = range;
                }
            }
        }

        /// <summary>A stack word into the code heap: retired code it points into stays.</summary>
        public static void NoteCodeWord(nint word)
        {
            int low = 0, high = s_count - 1;
            while (low <= high)
            {
                int mid = (low + high) / 2;
                if (word < s_ranges[mid].Start)
                    high = mid - 1;
                else if (word >= s_ranges[mid].End)
                    low = mid + 1;
                else
                {
                    s_ranges[mid].State = StateHit;
                    return;
                }
            }
        }

        /// <summary>After the scan: armed and not hit is free; hit is tried again by the next collection.</summary>
        public static void EndCollection()
        {
            for (int i = 0; i < s_count; i++)
            {
                if (s_ranges[i].State == StateArmed)
                {
                    s_ranges[i].State = StateFree;
                    s_freeable++;
                }
                else if (s_ranges[i].State == StateHit)
                {
                    s_ranges[i].State = StateNew;
                }
            }
        }

        public static bool HasFreeable => s_freeable != 0;

        // ---- the reclaimer ----

        /// <summary>Frees every item all of whose ranges a collection found free.</summary>
        public static void Reclaim()
        {
            var freed = new List<Item>();
            lock (s_lock)
            {
                var kept = new HashSet<int>();
                for (int i = 0; i < s_count; i++)
                {
                    if (s_ranges[i].State != StateFree)
                        kept.Add(s_ranges[i].Item);
                }
                ulong flags = Arch.X64.Cpu.ReadRflags();
                Arch.X64.Cpu.DisableInterrupts();
                int remaining = 0;
                for (int i = 0; i < s_count; i++)
                {
                    Range range = s_ranges[i];
                    if (kept.Contains(range.Item))
                    {
                        if (range.State == StateFree)
                            range.State = StateNew;
                        s_ranges[remaining++] = range;
                    }
                }
                s_count = remaining;
                s_freeable = 0;
                if ((flags & 0x200) != 0)
                    Arch.X64.Cpu.EnableInterrupts();
                var gone = new List<int>();
                foreach (KeyValuePair<int, Item> item in s_items)
                {
                    if (!kept.Contains(item.Key))
                    {
                        gone.Add(item.Key);
                        freed.Add(item.Value);
                    }
                }
                foreach (int key in gone)
                    s_items.Remove(key);
            }
            if (freed.Count == 0)
                return;

            var ranges = new List<(nint Start, nint End)>();
            var frameMethods = new int[freed.Count];
            for (int i = 0; i < freed.Count; i++)
            {
                foreach (CodeChunk chunk in freed[i].Code.Chunks)
                    ranges.Add((chunk.Start, chunk.Start + (nint)chunk.Size));
                frameMethods[i] = freed[i].Code.FrameMethod;
            }
            ranges.Sort((a, b) => a.Start.CompareTo(b.Start));
            var sorted = (nint*)NativeHeap.Allocate((ulong)(2 * ranges.Count * sizeof(nint)));
            for (int i = 0; i < ranges.Count; i++)
            {
                sorted[2 * i] = ranges[i].Start;
                sorted[2 * i + 1] = ranges[i].End;
            }
            lock (CodeCache.CodeLock)
            {
                JitFrames.NoteFreed(sorted, ranges.Count);
                Runtime.Unwinding.FrameIterator.UnregisterDynamic(sorted, ranges.Count);
                JitFrames.Forget(frameMethods);
                foreach (Item item in freed)
                {
                    MethodRecord code = item.Code;
                    foreach (CodeChunk chunk in code.Chunks)
                    {
                        CodeHeap.Free((byte*)chunk.Start, chunk.Size);
                        FreedBytes += chunk.Size;
                    }
                    if (item.Stub != null)
                        CodeHeap.Free(item.Stub, MethodEntryPoints.CountingStubBytes);
                    if (item.Counter != null)
                        NativeHeap.Free(item.Counter);
                    foreach (JitFrames.Region region in code.Regions)
                        NativeHeap.Free(region.Cfi);
                    if (code.GcInfo != null)
                        NativeHeap.Free(code.GcInfo);
                    foreach (nint lsda in code.Lsdas ?? Array.Empty<nint>())
                        NativeHeap.Free((void*)lsda);
                    FreedMethods++;
                }
            }
            NativeHeap.Free(sorted);
        }
    }
}
