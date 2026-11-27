using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// Memory for an app load context's MethodTables and statics (OS-Plan.md §3.11): chunks of a range near the kernel
    /// image, committed when a context needs one and unmapped when it is unloaded.
    /// </summary>
    /// <remarks>
    /// <para>Addresses are never reused. Caches all over the runtime are keyed by MethodTable address (cast caches,
    /// interface dispatch cells, generic virtual call sites, reflection's); a dead type's entries then never match a new
    /// type, so none of them needs flushing when a context goes.</para>
    /// <para>Near the kernel, with the native and code heaps: LSDAs and sealed vtables hold 32-bit relative pointers to
    /// MethodTables and code.</para>
    /// </remarks>
    internal static unsafe class TypeHeap
    {
        public const ulong ChunkBytes = 64 * 1024;
        private const ulong ReservedBytes = 512UL * 1024 * 1024;

        private static ulong s_start;
        private static ulong s_next;
        private static ulong s_committed;

        /// <summary>Bytes mapped now, in every context's chunks.</summary>
        public static ulong CommittedBytes => System.Threading.Volatile.Read(ref s_committed);

        /// <summary>The context that owns each chunk-sized slice of the range (0: none); read by the collector, lock-free.</summary>
        private static int* s_owners;

        /// <summary>The id of the context whose chunk holds <paramref name="address"/>, or 0.</summary>
        public static int OwnerOf(nint address)
        {
            ulong offset = (ulong)address - s_start;
            return s_owners != null && offset < ReservedBytes ? s_owners[offset / ChunkBytes] : 0;
        }

        /// <summary>A fresh, zeroed chunk of at least <paramref name="bytes"/> for context <paramref name="owner"/>; 0 once the range is used up.</summary>
        public static ulong AllocateChunk(ulong bytes, int owner, out ulong size)
        {
            size = PhysicalMemory.AlignUp(bytes < ChunkBytes ? ChunkBytes : bytes, ChunkBytes);
            InterruptGuard guard = InterruptGuard.Enter();
            if (s_start == 0)
            {
                s_owners = (int*)NativeHeap.AllocateZeroed(ReservedBytes / ChunkBytes * sizeof(int));
                s_start = s_next = KernelAddressSpace.ReserveNearKernel(ReservedBytes);
            }
            ulong chunk = s_next;
            bool fits = chunk + size <= s_start + ReservedBytes;
            if (fits)
                s_next += size;
            guard.Exit();
            if (!fits)
                return 0;
            for (ulong slice = chunk; slice < chunk + size; slice += ChunkBytes)
                s_owners[(slice - s_start) / ChunkBytes] = owner;
            KernelAddressSpace.Commit(chunk, chunk + size);
            System.Threading.Interlocked.Add(ref s_committed, size);
            return chunk;
        }

        /// <summary>Unmaps a chunk (on every CPU) and frees its frames; its addresses stay unused.</summary>
        public static void FreeChunk(ulong chunk, ulong size)
        {
            KernelAddressSpace.Decommit(chunk, chunk + size);
            System.Threading.Interlocked.Add(ref s_committed, unchecked((ulong)-(long)size));
        }
    }
}
