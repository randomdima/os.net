using System.Runtime;
using System.Runtime.InteropServices;
using OsNet.Kernel.Memory;

namespace OsNet.Kernel.Threading
{
    /// <summary>
    /// Wait-on-address for CoreLib's <c>LowLevelFutex</c> (lock-free fast paths that park waiters here).
    /// Waiters hash into buckets by address, each with its own lock. A wait returns early if the value changed first, so
    /// wake-ups are never lost.
    /// </summary>
    internal static unsafe class Futex
    {
        private const int BucketCount = 64;

        [StructLayout(LayoutKind.Sequential)]
        private struct Bucket
        {
            public SpinLock Lock;
            public WaitQueue Waiters;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Buckets { public fixed byte Bytes[BucketCount * 24]; }

#pragma warning disable CS0169 // accessed through `fixed`
        private static Buckets s_buckets;
#pragma warning restore CS0169

        [RuntimeExport("SystemNative_LowLevelFutex_WaitOnAddress")]
        internal static void WaitOnAddress(int* address, int comparand)
        {
            Bucket* bucket = BucketOf(address);
            ulong flags = bucket->Lock.Acquire();
            if (*address == comparand)
            {
                Scheduler.Current->FutexAddress = address;
                Scheduler.Block(&bucket->Waiters, &bucket->Lock, WaitKind.UserBlock);
                Scheduler.Current->FutexAddress = null;
            }
            bucket->Lock.Release(flags);
        }

        /// <returns>1 if woken or the value already differed, 0 on timeout.</returns>
        [RuntimeExport("SystemNative_LowLevelFutex_WaitOnAddressTimeout")]
        internal static int WaitOnAddressTimeout(int* address, int comparand, int timeoutMilliseconds)
        {
            bool woken = true;
            Bucket* bucket = BucketOf(address);
            ulong flags = bucket->Lock.Acquire();
            if (*address == comparand)
            {
                Scheduler.Current->FutexAddress = address;
                woken = Scheduler.BlockWithTimeout(&bucket->Waiters, &bucket->Lock, (ulong)timeoutMilliseconds, WaitKind.UserBlock);
                Scheduler.Current->FutexAddress = null;
            }
            bucket->Lock.Release(flags);
            return woken ? 1 : 0;
        }

        [RuntimeExport("SystemNative_LowLevelFutex_WakeByAddressSingle")]
        private static void WakeByAddressSingle(int* address)
        {
            Bucket* bucket = BucketOf(address);
            ulong flags = bucket->Lock.Acquire();
            ThreadControlBlock* thread = bucket->Waiters.Head;
            while (thread != null)
            {
                ThreadControlBlock* next = thread->Next;
                if (thread->FutexAddress == address)
                {
                    bucket->Waiters.Remove(thread);
                    if (Scheduler.TryWake(thread))
                        break;
                }
                thread = next;
            }
            bucket->Lock.Release(flags);
        }

        private static Bucket* BucketOf(void* address)
        {
            fixed (byte* bytes = s_buckets.Bytes)
                return (Bucket*)bytes + ((ulong)address >> 2) % BucketCount;
        }
    }

    /// <summary>
    /// Mutex plus condition variable behind CoreLib's <c>LowLevelMonitor</c> (the Lock slow path, waits, the
    /// thread pool). Allocated in native memory: CoreLib holds only the pointer.
    /// </summary>
    internal static unsafe class LowLevelMonitor
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Monitor
        {
            /// <summary>Guards the rest; held only inside these calls, never while the monitor is merely owned.</summary>
            public SpinLock Lock;
            public bool Locked;
            public WaitQueue LockWaiters;
            public WaitQueue ConditionWaiters;
        }

        [RuntimeExport("SystemNative_LowLevelMonitor_Create")]
        internal static void* Create() => NativeHeap.AllocateZeroed((ulong)sizeof(Monitor));

        [RuntimeExport("SystemNative_LowLevelMonitor_Destroy")]
        internal static void Destroy(void* monitor) => NativeHeap.Free(monitor);

        [RuntimeExport("SystemNative_LowLevelMonitor_Acquire")]
        private static void Acquire(Monitor* monitor)
        {
            ulong flags = monitor->Lock.Acquire();
            Lock(monitor);
            monitor->Lock.Release(flags);
        }

        [RuntimeExport("SystemNative_LowLevelMonitor_Release")]
        private static void Release(Monitor* monitor)
        {
            ulong flags = monitor->Lock.Acquire();
            Unlock(monitor);
            monitor->Lock.Release(flags);
        }

        [RuntimeExport("SystemNative_LowLevelMonitor_Wait")]
        private static void Wait(Monitor* monitor)
        {
            ulong flags = monitor->Lock.Acquire();
            Unlock(monitor);
            Scheduler.Block(&monitor->ConditionWaiters, &monitor->Lock, WaitKind.UserBlock);
            Lock(monitor);
            monitor->Lock.Release(flags);
        }

        /// <returns>1 if signalled, 0 on timeout (as the C implementation's bool).</returns>
        [RuntimeExport("SystemNative_LowLevelMonitor_TimedWait")]
        private static int TimedWait(Monitor* monitor, int timeoutMilliseconds)
        {
            ulong flags = monitor->Lock.Acquire();
            Unlock(monitor);
            bool signalled = Scheduler.BlockWithTimeout(&monitor->ConditionWaiters, &monitor->Lock, (ulong)timeoutMilliseconds, WaitKind.UserBlock);
            Lock(monitor);
            monitor->Lock.Release(flags);
            return signalled ? 1 : 0;
        }

        /// <summary>
        /// <see cref="Acquire"/> for a thread of an isolated universe (<c>Execution.Isolation</c>): gives up, not holding the
        /// monitor, once the thread is doomed.
        /// </summary>
        internal static bool AcquireOrDoom(void* handle)
        {
            var monitor = (Monitor*)handle;
            ulong flags = monitor->Lock.Acquire();
            bool locked = LockOrDoom(monitor);
            monitor->Lock.Release(flags);
            return locked;
        }

        /// <summary>
        /// <see cref="Wait"/> (<paramref name="timeoutMilliseconds"/> -1) or <see cref="TimedWait"/> for a thread of an
        /// isolated universe: a teardown ends the wait like a timeout, and the monitor is then not taken again.
        /// </summary>
        /// <returns>1 if signalled, 0 on timeout; -1 if the thread is doomed (the monitor is not held).</returns>
        internal static int WaitOrDoom(void* handle, int timeoutMilliseconds)
        {
            var monitor = (Monitor*)handle;
            ulong flags = monitor->Lock.Acquire();
            Unlock(monitor);
            ulong timeout = timeoutMilliseconds < 0 ? ulong.MaxValue : (ulong)timeoutMilliseconds;
            bool signalled = Scheduler.BlockWithTimeout(&monitor->ConditionWaiters, &monitor->Lock, timeout, WaitKind.UserBlock);
            int result = Scheduler.Current->Doomed != 0 || !LockOrDoom(monitor) ? -1 : signalled ? 1 : 0;
            monitor->Lock.Release(flags);
            return result;
        }

        private static bool LockOrDoom(Monitor* monitor)
        {
            while (monitor->Locked)
            {
                if (Scheduler.Current->Doomed != 0)
                    return false;
                Scheduler.Block(&monitor->LockWaiters, &monitor->Lock, WaitKind.UserBlock);
            }
            monitor->Locked = true;
            return true;
        }

        [RuntimeExport("SystemNative_LowLevelMonitor_Signal_Release")]
        private static void SignalRelease(Monitor* monitor)
        {
            ulong flags = monitor->Lock.Acquire();
            Scheduler.WakeOne(&monitor->ConditionWaiters);
            Unlock(monitor);
            monitor->Lock.Release(flags);
        }

        private static void Lock(Monitor* monitor)
        {
            while (monitor->Locked)
                Scheduler.Block(&monitor->LockWaiters, &monitor->Lock, WaitKind.UserBlock);
            monitor->Locked = true;
        }

        private static void Unlock(Monitor* monitor)
        {
            monitor->Locked = false;
            Scheduler.WakeOne(&monitor->LockWaiters);
        }
    }
}
