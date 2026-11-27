using System.Runtime;
using System.Runtime.InteropServices;
using OsNet.Kernel.Memory;

namespace OsNet.Kernel.Threading
{
    /// <summary>
    /// Wait-on-address for CoreLib's <c>LowLevelFutex</c> (lock-free fast paths that park waiters here).
    /// Waiters hash into buckets by address. A wait returns early if the value changed first, so wake-ups are
    /// never lost.
    /// </summary>
    internal static unsafe class Futex
    {
        private const int BucketCount = 64;

        [StructLayout(LayoutKind.Sequential)]
        private struct Buckets { public fixed ulong Heads[BucketCount]; }

#pragma warning disable CS0169 // accessed through `fixed`
        private static Buckets s_buckets;
#pragma warning restore CS0169

        [RuntimeExport("SystemNative_LowLevelFutex_WaitOnAddress")]
        private static void WaitOnAddress(int* address, int comparand)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            if (*address == comparand)
            {
                Scheduler.Current->FutexAddress = address;
                Scheduler.Block(Bucket(address), WaitKind.UserBlock);
                Scheduler.Current->FutexAddress = null;
            }
            guard.Exit();
        }

        /// <returns>1 if woken or the value already differed, 0 on timeout.</returns>
        [RuntimeExport("SystemNative_LowLevelFutex_WaitOnAddressTimeout")]
        private static int WaitOnAddressTimeout(int* address, int comparand, int timeoutMilliseconds)
        {
            bool woken = true;
            InterruptGuard guard = InterruptGuard.Enter();
            if (*address == comparand)
            {
                Scheduler.Current->FutexAddress = address;
                woken = Scheduler.BlockWithTimeout(Bucket(address), (ulong)timeoutMilliseconds, WaitKind.UserBlock);
                Scheduler.Current->FutexAddress = null;
            }
            guard.Exit();
            return woken ? 1 : 0;
        }

        [RuntimeExport("SystemNative_LowLevelFutex_WakeByAddressSingle")]
        private static void WakeByAddressSingle(int* address)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            WaitQueue* bucket = Bucket(address);
            for (ThreadControlBlock* thread = bucket->Head; thread != null; thread = thread->Next)
            {
                if (thread->FutexAddress == address)
                {
                    bucket->Remove(thread);
                    WaitQueue single = default;
                    single.Enqueue(thread);
                    Scheduler.WakeOne(&single);
                    break;
                }
            }
            guard.Exit();
        }

        private static WaitQueue* Bucket(void* address)
        {
            fixed (ulong* heads = s_buckets.Heads)
                return (WaitQueue*)&heads[((ulong)address >> 2) % BucketCount];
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
            InterruptGuard guard = InterruptGuard.Enter();
            Lock(monitor);
            guard.Exit();
        }

        [RuntimeExport("SystemNative_LowLevelMonitor_Release")]
        private static void Release(Monitor* monitor)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            Unlock(monitor);
            guard.Exit();
        }

        [RuntimeExport("SystemNative_LowLevelMonitor_Wait")]
        private static void Wait(Monitor* monitor)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            Unlock(monitor);
            Scheduler.Block(&monitor->ConditionWaiters, WaitKind.UserBlock);
            Lock(monitor);
            guard.Exit();
        }

        /// <returns>1 if signalled, 0 on timeout (as the C implementation's bool).</returns>
        [RuntimeExport("SystemNative_LowLevelMonitor_TimedWait")]
        private static int TimedWait(Monitor* monitor, int timeoutMilliseconds)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            Unlock(monitor);
            bool signalled = Scheduler.BlockWithTimeout(&monitor->ConditionWaiters, (ulong)timeoutMilliseconds, WaitKind.UserBlock);
            Lock(monitor);
            guard.Exit();
            return signalled ? 1 : 0;
        }

        [RuntimeExport("SystemNative_LowLevelMonitor_Signal_Release")]
        private static void SignalRelease(Monitor* monitor)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            Scheduler.WakeOne(&monitor->ConditionWaiters);
            Unlock(monitor);
            guard.Exit();
        }

        private static void Lock(Monitor* monitor)
        {
            while (monitor->Locked)
                Scheduler.Block(&monitor->LockWaiters, WaitKind.UserBlock);
            monitor->Locked = true;
        }

        private static void Unlock(Monitor* monitor)
        {
            monitor->Locked = false;
            Scheduler.WakeOne(&monitor->LockWaiters);
        }
    }
}
