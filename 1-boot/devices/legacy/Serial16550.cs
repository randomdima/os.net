using OsNet.Kernel.Arch.X64;

namespace OsNet.Kernel.Drivers
{
    /// <summary>16550 UART on COM1: the first log channel and the test transport. Output is polled; input raises an interrupt.</summary>
    internal static class Serial16550
    {
        private const ushort Com1 = 0x3F8;

        private const ushort Data = Com1 + 0;
        private const ushort InterruptEnable = Com1 + 1;
        private const ushort FifoControl = Com1 + 2;
        private const ushort LineControl = Com1 + 3;
        private const ushort ModemControl = Com1 + 4;
        private const ushort LineStatus = Com1 + 5;

        public const byte Vector = 0x24;
        private const int IsaIrq = 4;
        private const byte InterruptOnReceive = 0x01;
        private const byte LineStatusDataReady = 0x01;
        private const byte ModemControlInterruptsEnabled = 0x08;   // OUT2 gates the UART's IRQ line

        private const byte LineStatusTransmitEmpty = 0x20;
        private const byte LineControlDivisorLatch = 0x80;
        private const byte LineControl8N1 = 0x03;

        /// <summary>115200 baud, 8N1, FIFOs on, interrupts off.</summary>
        public static void Initialize()
        {
            Cpu.Out8(InterruptEnable, 0x00);
            Cpu.Out8(LineControl, LineControlDivisorLatch);
            Cpu.Out8(Data, 1);              // divisor low: 115200 / 1
            Cpu.Out8(InterruptEnable, 0);   // divisor high
            Cpu.Out8(LineControl, LineControl8N1);
            Cpu.Out8(FifoControl, 0xC7);    // enable + clear FIFOs, 14-byte threshold
            Cpu.Out8(ModemControl, 0x03);   // DTR + RTS
        }

        /// <summary>Delivers received bytes to <see cref="Console.ConsoleInput"/> via IRQ 4.</summary>
        public static unsafe void EnableInput()
        {
            Interrupts.SetHandler(Vector, &OnInterrupt);
            IoApic.RouteIsaIrq(IsaIrq, Vector);
            Cpu.Out8(ModemControl, 0x03 | ModemControlInterruptsEnabled);
            Cpu.Out8(InterruptEnable, InterruptOnReceive);
        }

        private static unsafe void OnInterrupt(InterruptFrame* frame)
        {
            while ((Cpu.In8(LineStatus) & LineStatusDataReady) != 0)
            {
                byte b = Cpu.In8(Data);
                char c = b == '\r' ? '\n' : b == 0x7F ? '\b' : (char)b;
                Console.ConsoleInput.Push(c);
            }
            LocalApic.EndOfInterrupt();
        }

        public static void Write(byte value)
        {
            WaitTransmitEmpty();
            Cpu.Out8(Data, value);
        }

        /// <summary>The transmit FIFO is empty: <see cref="WriteWithoutWaiting"/> may write 16 bytes.</summary>
        public static bool TransmitEmpty => (Cpu.In8(LineStatus) & LineStatusTransmitEmpty) != 0;

        public static void WaitTransmitEmpty()
        {
            while (!TransmitEmpty)
                Cpu.Pause();
        }

        /// <summary>A byte into the transmit FIFO, which the caller knows has room.</summary>
        public static void WriteWithoutWaiting(byte value) => Cpu.Out8(Data, value);
    }
}
