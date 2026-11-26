using System;

namespace OsNet.Kernel.Arch.X64
{
    /// <summary>
    /// Vectors for message-signalled device interrupts, each bound to a handler. Handlers run in interrupt context
    /// (<see cref="Interrupts"/>): they may wake threads but must not allocate or block.
    /// </summary>
    internal static unsafe class DeviceInterrupts
    {
        private const byte FirstVector = 0x40;
        private const byte LastVector = 0xEF;

        private static readonly Action[] s_handlers = new Action[LastVector - FirstVector + 1];
        private static int s_nextVector = FirstVector;
        private static long s_delivered;

        /// <summary>Device interrupts delivered so far, on every CPU.</summary>
        public static long Delivered => System.Threading.Interlocked.Read(ref s_delivered);

        /// <summary>A fresh vector that runs <paramref name="handler"/>; 0 when none are left.</summary>
        public static byte Allocate(Action handler)
        {
            int vector = System.Threading.Interlocked.Increment(ref s_nextVector) - 1;
            if (vector > LastVector)
                return 0;
            s_handlers[vector - FirstVector] = handler;
            Interrupts.SetHandler((byte)vector, &Dispatch);
            return (byte)vector;
        }

        private static void Dispatch(InterruptFrame* frame)
        {
            System.Threading.Interlocked.Increment(ref s_delivered);
            s_handlers[frame->Vector - FirstVector]?.Invoke();
            LocalApic.EndOfInterrupt();
        }
    }
}
