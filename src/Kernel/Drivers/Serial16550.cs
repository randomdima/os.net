using OsNet.Kernel.Arch.X64;

namespace OsNet.Kernel.Drivers
{
    /// <summary>Polled 16550 UART on COM1: the first log channel and the test transport.</summary>
    internal static class Serial16550
    {
        private const ushort Com1 = 0x3F8;

        private const ushort Data = Com1 + 0;
        private const ushort InterruptEnable = Com1 + 1;
        private const ushort FifoControl = Com1 + 2;
        private const ushort LineControl = Com1 + 3;
        private const ushort ModemControl = Com1 + 4;
        private const ushort LineStatus = Com1 + 5;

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

        public static void Write(byte value)
        {
            while ((Cpu.In8(LineStatus) & LineStatusTransmitEmpty) == 0)
                Cpu.Pause();
            Cpu.Out8(Data, value);
        }
    }
}
