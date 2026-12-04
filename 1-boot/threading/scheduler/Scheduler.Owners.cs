using OsNet.Kernel.Time;

namespace OsNet.Kernel.Threading
{
    /// <summary>
    /// CPU time and allocations by owner (Desktop-Plan.md DT5): each thread is charged to the owner the host gave it (an
    /// app's id) from when it got that owner; an exited thread's share stays with its owner in a small table until the
    /// host forgets the owner.
    /// </summary>
    /// <remarks>
    /// <para>Owners change only under the thread list's lock, and a thread's share moves into the table under it too, so a
    /// reading under that lock counts every thread once. A running thread's figures are read without stopping it: they
    /// may be off by what it did since its CPU last stored them, within a slice and an allocation context.</para>
    /// <para>The engine's own allocations on a thread (compiling, building types) are not the owner's: they go through
    /// another context (<c>Runtime.EngineAllocations</c>), and only the app's is read.</para>
    /// </remarks>
    internal static unsafe partial class Scheduler
    {
        /// <summary>Owners whose exited threads are remembered; beyond, the lowest owner but 0 makes room (the oldest app).</summary>
        private const int OwnerSlots = 256;

        private struct OwnerTable
        {
            public fixed int Owner[OwnerSlots];
            public fixed int Exited[OwnerSlots];
            public fixed ulong RunNanoseconds[OwnerSlots];
            public fixed long AllocatedBytes[OwnerSlots];
        }

#pragma warning disable CS0649 // accessed through `fixed`
        private static OwnerTable s_owners;
#pragma warning restore CS0649
        /// <summary>Slots in use: slot 0 is owner 0's, the system's, from the start.</summary>
        private static int s_ownerCount = 1;

        /// <summary>
        /// Gives the calling thread a new owner: what it ran and allocated so far stays with the old one. Its role decides
        /// for the shared threads (<see cref="PoolScheduling.SetRole"/>); the host names an app's first thread.
        /// </summary>
        public static void SetOwner(int owner)
        {
            ThreadControlBlock* self = Current;
            ulong flags = s_threadsLock.Acquire();
            if (self->Owner != owner && self->Owner >= 0)
            {
                ulong now = Tsc.NanosecondsSinceBoot;
                self->RunNanoseconds += now - self->RunningSince;
                self->RunningSince = now;
                long allocated = AllocatedBytes(self);
                Charge(self->Owner, self->RunNanoseconds - self->OwnerRunBase, allocated - self->OwnerAllocatedBase, exited: 0);
                self->OwnerRunBase = self->RunNanoseconds;
                self->OwnerAllocatedBase = allocated;
                self->Owner = owner;
            }
            s_threadsLock.Release(flags);
        }

        /// <summary>
        /// <paramref name="owner"/>'s live threads (idle threads aside) and its CPU time and allocated bytes, live and exited
        /// threads together, and how many of its threads exited.
        /// </summary>
        public static void OwnerUsage(int owner, out int threads, out ulong runNanoseconds, out long allocatedBytes, out int exited)
        {
            threads = 0;
            runNanoseconds = 0;
            allocatedBytes = 0;
            exited = 0;
            ulong flags = s_threadsLock.Acquire();
            ulong now = Tsc.NanosecondsSinceBoot;
            for (ThreadControlBlock* thread = s_live; thread != null; thread = thread->NextLive)
            {
                if (thread->Owner != owner || thread->Role == ThreadRole.Idle)
                    continue;
                threads++;
                ulong run = thread->RunNanoseconds;
                if (thread->State == ThreadState.Running)
                {
                    ulong since = thread->RunningSince;
                    run += now > since ? now - since : 0;
                }
                runNanoseconds += run > thread->OwnerRunBase ? run - thread->OwnerRunBase : 0;
                long allocated = AllocatedBytes(thread) - thread->OwnerAllocatedBase;
                allocatedBytes += allocated > 0 ? allocated : 0;
            }
            fixed (OwnerTable* table = &s_owners)
            {
                int slot = FindOwner(table, owner);
                if (slot >= 0)
                {
                    runNanoseconds += table->RunNanoseconds[slot];
                    allocatedBytes += table->AllocatedBytes[slot];
                    exited = table->Exited[slot];
                }
            }
            s_threadsLock.Release(flags);
        }

        /// <summary>Drops what exited threads left with <paramref name="owner"/> (the host's, once the app is gone); not owner 0's.</summary>
        public static void ForgetOwner(int owner)
        {
            if (owner <= 0)
                return;
            ulong flags = s_threadsLock.Acquire();
            fixed (OwnerTable* table = &s_owners)
            {
                int slot = FindOwner(table, owner);
                if (slot > 0)
                {
                    int last = --s_ownerCount;
                    table->Owner[slot] = table->Owner[last];
                    table->Exited[slot] = table->Exited[last];
                    table->RunNanoseconds[slot] = table->RunNanoseconds[last];
                    table->AllocatedBytes[slot] = table->AllocatedBytes[last];
                }
            }
            s_threadsLock.Release(flags);
        }

        /// <summary>The exiting thread's share goes to its owner's slot (interrupts off; before its allocation context retires).</summary>
        private static void Exited(ThreadControlBlock* self)
        {
            s_threadsLock.AcquireWithInterruptsOff();
            if (self->Owner >= 0)
            {
                ulong now = Tsc.NanosecondsSinceBoot;
                self->RunNanoseconds += now - self->RunningSince;
                self->RunningSince = now;
                if (self->Role != ThreadRole.Idle)
                    Charge(self->Owner, self->RunNanoseconds - self->OwnerRunBase, AllocatedBytes(self) - self->OwnerAllocatedBase, exited: 1);
                self->Owner = -1;
            }
            s_threadsLock.ReleaseKeepingInterruptsOff();
        }

        /// <summary>Adds to <paramref name="owner"/>'s slot, making one if needed. Under the thread list's lock.</summary>
        private static void Charge(int owner, ulong runNanoseconds, long allocatedBytes, int exited)
        {
            fixed (OwnerTable* table = &s_owners)
            {
                int slot = FindOwner(table, owner);
                if (slot < 0)
                {
                    if (s_ownerCount < OwnerSlots)
                        slot = s_ownerCount++;
                    else
                    {
                        slot = 1;
                        for (int i = 2; i < OwnerSlots; i++)
                        {
                            if (table->Owner[i] < table->Owner[slot])
                                slot = i;
                        }
                    }
                    table->Owner[slot] = owner;
                    table->Exited[slot] = 0;
                    table->RunNanoseconds[slot] = 0;
                    table->AllocatedBytes[slot] = 0;
                }
                table->Exited[slot] += exited;
                table->RunNanoseconds[slot] += runNanoseconds;
                table->AllocatedBytes[slot] += allocatedBytes > 0 ? allocatedBytes : 0;
            }
        }

        private static int FindOwner(OwnerTable* table, int owner)
        {
            for (int i = 0; i < s_ownerCount; i++)
            {
                if (table->Owner[i] == owner)
                    return i;
            }
            return -1;
        }

        /// <summary>
        /// What the thread's own allocation context was handed less what is left of it (upstream's formula, as
        /// <c>GC.GetAllocatedBytesForCurrentThread</c>); while the engine's context is swapped in, the thread's own is the other one.
        /// </summary>
        private static long AllocatedBytes(ThreadControlBlock* thread)
        {
            Runtime.GcAllocContext* context = thread->EngineAllocationDepth != 0 ? &thread->EngineAllocContext : &thread->AllocContext;
            ulong left = context->Limit > context->Pointer ? context->Limit - context->Pointer : 0;
            return context->Bytes + context->BytesUoh - (long)left;
        }
    }
}
