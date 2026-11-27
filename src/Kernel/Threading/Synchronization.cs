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
        private static void WaitOnAddress(int* address, int comparand)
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
        private static int WaitOnAddressTimeout(int* address, int comparand, int timeoutMilliseconds)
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
        private static void* Create() => NativeHeap.AllocateZeroed((ulong)sizeof(Monitor));

        [RuntimeExport("SystemNative_LowLevelMonitor_Destroy")]
        private static void Destroy(Monitor* monitor) => NativeHeap.Free(monitor);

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
