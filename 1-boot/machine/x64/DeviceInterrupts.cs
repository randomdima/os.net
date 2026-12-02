using System;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Arch.X64
{
    /// <summary>
    /// Vectors for message-signalled device interrupts, each owned by an <see cref="InterruptLine"/>. Lines are
    /// allocated and freed at run time: a driver that stops gives its vectors back.
    /// </summary>
    /// <remarks>
    /// No class constructor: <see cref="Unowned"/> runs in interrupt context from the moment a CPU first takes interrupts,
    /// and a class constructor run there allocates, which panics. On the device a stray interrupt reached an AP at its start
    /// and did exactly that (Remote-Diagnostics-Plan.md §9, A9), so the line table is made by the first <see cref="Allocate"/>.
    /// </remarks>
    internal static unsafe class DeviceInterrupts
    {
        private const byte FirstVector = 0x40;
        private const byte LastVector = 0xEF;
        private const long StraysLogged = 8;
        /// <summary>The vector <c>irq.stray-test</c> raises: the last, the one <see cref="Allocate"/> hands out last.</summary>
        public const byte StrayTestVector = LastVector;

        /// <summary>Null until the first <see cref="Allocate"/>; only <see cref="Dispatch"/>, installed by it, reads it in interrupt context.</summary>
        private static InterruptLine[] s_lines;
        private static long s_delivered;
        private static long s_stray;

        /// <summary>Device interrupts delivered so far, on every CPU.</summary>
        public static long Delivered => System.Threading.Interlocked.Read(ref s_delivered);

        /// <summary>Interrupts on vectors no line has owned: what a device signalled before a reload (Remote-Diagnostics-Plan.md A4).</summary>
        public static long Stray => System.Threading.Interlocked.Read(ref s_stray);

        /// <summary>
        /// Every device vector acknowledges and drops its interrupts until a line owns it: one the previous nucleus routed
        /// may still be pending in a local APIC when a reloaded nucleus first enables interrupts.
        /// </summary>
        public static void Initialize()
        {
            for (int vector = FirstVector; vector <= LastVector; vector++)
                Interrupts.SetHandler((byte)vector, &Unowned);
        }

        /// <remarks>The first few are logged, with the CPU: their source is not known (A9).</remarks>
        private static void Unowned(InterruptFrame* frame)
        {
            long stray = System.Threading.Interlocked.Increment(ref s_stray);
            LocalApic.EndOfInterrupt();
            if (stray > StraysLogged)
                return;
            char* line = stackalloc char[80];
            int length = 0;
            Append(line, ref length, "irq: stray interrupt on vector 0x");
            line[length++] = "0123456789abcdef"[(int)(frame->Vector >> 4) & 0xF];
            line[length++] = "0123456789abcdef"[(int)frame->Vector & 0xF];
            Append(line, ref length, ", cpu ");
            int cpu = PerCpu.This->Index;
            if (cpu >= 100)
                line[length++] = (char)('0' + cpu / 100 % 10);
            if (cpu >= 10)
                line[length++] = (char)('0' + cpu / 10 % 10);
            line[length++] = (char)('0' + cpu % 10);
            Append(line, ref length, ": no line owns it; dropped\n");
            Diagnostics.Log.Write(line, length);        // one block: the APs start together
        }

        private static void Append(char* line, ref int length, string text)
        {
            foreach (char c in text)
                line[length++] = c;
        }

        /// <summary>A line on a free vector; null when none are left.</summary>
        /// <param name="onInterrupt">Also run in interrupt context on each interrupt (nucleus drivers); it must not allocate or block.</param>
        public static InterruptLine Allocate(Action onInterrupt = null)
        {
            // Allocated before the guard, the line table too: no GC under the kernel lock.
            var line = new InterruptLine(onInterrupt);
            InterruptLine[] lines = s_lines;
            if (lines == null)
            {
                System.Threading.Interlocked.CompareExchange(ref s_lines, new InterruptLine[LastVector - FirstVector + 1], null);
                lines = s_lines;
            }
            InterruptGuard guard = InterruptGuard.Enter();
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i] != null)
                    continue;
                line.Vector = (byte)(FirstVector + i);
                lines[i] = line;
                Interrupts.SetHandler(line.Vector, &Dispatch);
                guard.Exit();
                return line;
            }
            guard.Exit();
            return null;
        }

        /// <summary>Gives the line's vector back; an interrupt still in flight on it is acknowledged and dropped.</summary>
        internal static void Free(InterruptLine line)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            if (s_lines[line.Vector - FirstVector] == line)
                s_lines[line.Vector - FirstVector] = null;
            guard.Exit();
        }

        /// <remarks>Reads the line table without a lock: a line freed meanwhile only counts one more interrupt.</remarks>
        private static void Dispatch(InterruptFrame* frame)
        {
            System.Threading.Interlocked.Increment(ref s_delivered);
            System.Threading.Volatile.Read(ref s_lines[frame->Vector - FirstVector])?.Deliver();
            LocalApic.EndOfInterrupt();
        }
    }

    /// <summary>
    /// One interrupt source as a wait (OS-Plan.md §3.5, D13): the interrupt only counts and signals; threads wait for it,
    /// blocking (<see cref="Wait"/>), or through a <see cref="InterruptGroup"/> that one thread waits on for many lines.
    /// </summary>
    internal sealed class InterruptLine
    {
        private readonly Action _onInterrupt;
        private readonly KernelEvent _signal = new KernelEvent(autoReset: false, kind: WaitKind.Io);
        private SpinLock _lock;
        private int _pending;
        private long _delivered;
        private bool _closed;
        private KernelEvent _group;

        public InterruptLine(Action onInterrupt) => _onInterrupt = onInterrupt;

        public byte Vector { get; internal set; }

        public long Delivered => System.Threading.Volatile.Read(ref _delivered);

        /// <summary>Interrupt context: count, then wake the waiters.</summary>
        internal unsafe void Deliver()
        {
            KernelEvent group;
            fixed (SpinLock* guard = &_lock)
            {
                guard->AcquireWithInterruptsOff();
                _delivered++;
                _pending++;
                group = _group;
                guard->ReleaseKeepingInterruptsOff();
            }
            _signal.Set();
            group?.Set();
            _onInterrupt?.Invoke();
        }

        /// <summary>Waits for interrupts that arrived since the last wait or take.</summary>
        /// <param name="timeoutMilliseconds">-1: no limit.</param>
        /// <returns>How many arrived (they are consumed); 0 on timeout; -1 once the line is closed.</returns>
        public int Wait(int timeoutMilliseconds)
        {
            ulong deadline = timeoutMilliseconds < 0 ? ulong.MaxValue
                : Time.Tsc.NanosecondsSinceBoot + (ulong)timeoutMilliseconds * 1_000_000;
            while (true)
            {
                int taken = Take();
                if (taken != 0)
                    return taken;
                if (deadline == ulong.MaxValue)
                {
                    _signal.Wait();
                    continue;
                }
                ulong now = Time.Tsc.NanosecondsSinceBoot;
                if (now >= deadline)
                    return 0;
                _signal.Wait((deadline - now) / 1_000_000 + 1);
            }
        }

        /// <summary>Consumes the interrupts that arrived since the last wait or take, without waiting.</summary>
        /// <returns>Their number (0 if none); -1 once the line is closed.</returns>
        public unsafe int Take()
        {
            fixed (SpinLock* guard = &_lock)
            {
                ulong flags = guard->Acquire();
                int result = _closed ? -1 : _pending;
                _pending = 0;
                if (!_closed)
                    _signal.Reset();
                guard->Release(flags);
                return result;
            }
        }

        /// <summary>From now on an interrupt on this line also sets <paramref name="group"/>.</summary>
        public unsafe void JoinGroup(KernelEvent group)
        {
            fixed (SpinLock* guard = &_lock)
            {
                ulong flags = guard->Acquire();
                _group = group;
                bool pending = _pending != 0;
                guard->Release(flags);
                if (pending)
                    group.Set();
            }
        }

        /// <summary>Frees the vector and wakes every waiter, which sees -1. The device must already be told to stop signalling.</summary>
        public unsafe void Close()
        {
            KernelEvent group;
            fixed (SpinLock* guard = &_lock)
            {
                ulong flags = guard->Acquire();
                bool wasClosed = _closed;
                _closed = true;
                group = _group;
                guard->Release(flags);
                if (wasClosed)
                    return;
            }
            _signal.Set();
            group?.Set();
            DeviceInterrupts.Free(this);
        }

        public bool IsClosed => _closed;
    }

    /// <summary>A set of lines one thread waits on: any line's interrupt (or <see cref="Wake"/>) ends the wait.</summary>
    internal sealed class InterruptGroup
    {
        public KernelEvent Event { get; } = new KernelEvent(autoReset: true, kind: WaitKind.Io);

        /// <returns>True when signalled, false on timeout.</returns>
        public bool Wait(int timeoutMilliseconds)
        {
            if (timeoutMilliseconds < 0)
            {
                Event.Wait();
                return true;
            }
            return Event.Wait((ulong)timeoutMilliseconds);
        }

        public void Wake() => Event.Set();
    }
}
