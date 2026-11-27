using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Memory
{
    /// <summary>
    /// Unmanaged allocations (CoreLib's NativeMemory, OS-ABI malloc, runtime structures): first-fit over an
    /// address-ordered free list with coalescing, in a reserved range committed on demand.
    /// </summary>
    /// <remarks>
    /// <para>Every block has a 16-byte header holding its size, so payloads are 16-byte aligned.</para>
    /// <para>The range is near the kernel image, with the JIT code heap: NativeAOT's runtime data structures hold 32-bit
    /// relative pointers between MethodTables, LSDAs, reflection tables and code, all of which live in one of these.</para>
    /// </remarks>
    internal static unsafe class NativeHeap
    {
        private const ulong ReservedBytes = 256UL * 1024 * 1024;
        private const ulong HeaderBytes = 16;
        private const ulong Granule = 16;
        private const ulong CommitChunkBytes = 64 * 1024;

        private struct FreeBlock
        {
            public ulong Size;          // including the header
            public FreeBlock* Next;
        }

        private static ulong s_start;
        private static ulong s_end;
        private static ulong s_committedEnd;
        private static FreeBlock* s_free;
        private static ulong s_used;

        /// <summary>Bytes in allocated blocks, headers included.</summary>
        public static ulong UsedBytes => System.Threading.Volatile.Read(ref s_used);

        /// <summary>The size of the block <paramref name="pointer"/> starts, header included.</summary>
        public static ulong SizeOf(void* pointer) => pointer == null ? 0 : *(ulong*)((ulong)pointer - HeaderBytes);

        public static void Initialize()
        {
            s_start = KernelAddressSpace.ReserveNearKernel(ReservedBytes);
            s_end = s_start;
            s_committedEnd = s_start;
        }

        public static void* Allocate(ulong bytes)
        {
            ulong size = ((bytes + Granule - 1) & ~(Granule - 1)) + HeaderBytes;
            InterruptGuard guard = InterruptGuard.Enter();
            ulong block = TakeFree(size);
            if (block == 0)
            {
                block = s_end;
                ulong end = block + size;
                if (end > s_start + ReservedBytes)
                {
                    guard.Exit();
                    return null;
                }
                while (s_committedEnd < end)
                {
                    KernelAddressSpace.Commit(s_committedEnd, s_committedEnd + CommitChunkBytes);
                    s_committedEnd += CommitChunkBytes;
                }
                s_end = end;
                *(ulong*)block = size;
            }
            s_used += *(ulong*)block;
            guard.Exit();
            return (void*)(block + HeaderBytes);
        }

        public static void* AllocateZeroed(ulong bytes)
        {
            byte* p = (byte*)Allocate(bytes);
            if (p != null)
                Runtime.MemoryOps.Zero(p, (nuint)bytes);
            return p;
        }

        /// <summary>Over-allocates and keeps the original pointer just below the payload (for any alignment, so <see cref="FreeAligned"/> needs none).</summary>
        public static void* AllocateAligned(ulong alignment, ulong bytes)
        {
            if (alignment < sizeof(ulong))
                alignment = sizeof(ulong);
            byte* raw = (byte*)Allocate(bytes + alignment + sizeof(ulong));
            if (raw == null)
                return null;
            ulong aligned = ((ulong)raw + sizeof(ulong) + alignment - 1) & ~(alignment - 1);
            ((ulong*)aligned)[-1] = (ulong)raw;
            return (void*)aligned;
        }

        public static void FreeAligned(void* pointer)
        {
            if (pointer != null)
                Free((void*)((ulong*)pointer)[-1]);
        }

        public static void Free(void* pointer)
        {
            if (pointer == null)
                return;
            ulong block = (ulong)pointer - HeaderBytes;
            if (block < s_start || block >= s_end)
                Panic.Halt("NativeHeap.Free of a pointer it did not allocate");

            InterruptGuard guard = InterruptGuard.Enter();
            var freed = (FreeBlock*)block;
            freed->Size = *(ulong*)block;
            s_used -= freed->Size;

            FreeBlock* previous = null;
            FreeBlock* next = s_free;
            while (next != null && (ulong)next < block)
            {
                previous = next;
                next = next->Next;
            }
            freed->Next = next;
            if (next != null && block + freed->Size == (ulong)next)
            {
                freed->Size += next->Size;
                freed->Next = next->Next;
            }
            if (previous != null && (ulong)previous + previous->Size == block)
            {
                previous->Size += freed->Size;
                previous->Next = freed->Next;
            }
            else if (previous != null)
            {
                previous->Next = freed;
            }
            else
            {
                s_free = freed;
            }
            guard.Exit();
        }

        private static ulong TakeFree(ulong size)
        {
            fixed (FreeBlock** head = &s_free)
            {
                for (FreeBlock** link = head; *link != null; link = &(*link)->Next)
                {
                    FreeBlock* block = *link;
                    if (block->Size < size)
                        continue;
                    if (block->Size - size >= HeaderBytes + Granule)
                    {
                        var rest = (FreeBlock*)((ulong)block + size);
                        rest->Size = block->Size - size;
                        rest->Next = block->Next;
                        *link = rest;
                    }
                    else
                    {
                        size = block->Size;
                        *link = block->Next;
                    }
                    *(ulong*)block = size;
                    return (ulong)block;
                }
            }
            return 0;
        }
    }
}
