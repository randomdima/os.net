using System.Threading;
using OsNet.Kernel.Arch.X64;

namespace OsNet.Kernel.Memory
{
    /// <summary>
    /// Drops unmapped kernel pages from every CPU's TLB before their frames are reused (Tech-Debt R7): the unmapping CPU
    /// flushes its own, sends one IPI to the others and waits until each has flushed.
    /// </summary>
    /// <remarks>
    /// The sender has interrupts off and may hold the kernel lock, so a CPU spinning for that lock, or for this one, serves
    /// the request from its spin loop instead of waiting for the IPI. Kernel mappings that are ever unmapped (stacks, heaps,
    /// MMIO) are not global, so reloading CR3 flushes them all.
    /// </remarks>
    internal static unsafe class TlbShootdown
    {
        public const byte Vector = 0xF3;

        /// <summary>Beyond this many pages one CR3 reload is cheaper than flushing each.</summary>
        private const ulong MaxPagesFlushedSingly = 32;

        private static int s_sending;
        private static ulong s_start;
        private static ulong s_end;
        private static long s_generation;
        private static int s_pending;

        public static void Initialize() => Interrupts.SetHandler(Vector, &OnInterrupt);

        /// <summary>The latest request: a CPU coming online has nothing older to flush.</summary>
        public static long Generation => Volatile.Read(ref s_generation);

        /// <summary>Flushes [<paramref name="start"/>, <paramref name="end"/>), already unmapped, on every CPU.</summary>
        public static void Flush(ulong start, ulong end)
        {
            FlushHere(start, end);
            if (Smp.OnlineCount <= 1)
                return;
            while (Interlocked.CompareExchange(ref s_sending, 1, 0) != 0)
            {
                Serve();
                Cpu.Pause();
            }
            s_start = start;
            s_end = end;
            Volatile.Write(ref s_pending, Smp.OnlineCount - 1);
            PerCpu.This->TlbGeneration = Interlocked.Increment(ref s_generation);
            LocalApic.SendToOthers(Vector);
            while (Volatile.Read(ref s_pending) > 0)
                Cpu.Pause();
            Volatile.Write(ref s_sending, 0);
        }

        /// <summary>Flushes the range of a request this CPU has not served yet. Interrupts are off.</summary>
        public static void Serve()
        {
            long generation = Volatile.Read(ref s_generation);
            PerCpu* cpu = PerCpu.This;
            if (cpu->TlbGeneration == generation)
                return;
            cpu->TlbGeneration = generation;
            FlushHere(s_start, s_end);
            Interlocked.Decrement(ref s_pending);
        }

        private static void OnInterrupt(InterruptFrame* frame)
        {
            Serve();
            LocalApic.EndOfInterrupt();
        }

        private static void FlushHere(ulong start, ulong end)
        {
            if ((end - start) / PageTables.Size4K > MaxPagesFlushedSingly)
            {
                Cpu.WriteCr3(Cpu.ReadCr3());
                return;
            }
            for (ulong page = start; page < end; page += PageTables.Size4K)
                Cpu.InvalidatePage(page);
        }
    }
}
