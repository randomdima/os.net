using OsNet.Kernel.Arch.X64;

namespace OsNet.Kernel.Time
{
    /// <summary>Legacy 8254 PIT, used only as a fixed-frequency reference to calibrate the TSC.</summary>
    internal static class Pit
    {
        private const ulong InputHz = 1_193_182;
        private const ulong MeasureHz = 100;   // 10 ms window

        private const ushort Channel2Data = 0x42;
        private const ushort Command = 0x43;
        private const ushort Port61 = 0x61;

        private const byte Port61Gate2 = 0x01;
        private const byte Port61Speaker = 0x02;
        private const byte Port61Out2 = 0x20;
        private const byte Channel2OneShotBinary = 0xB0;   // channel 2, lobyte/hibyte, mode 0

        /// <summary>Counts TSC ticks across one PIT channel 2 countdown; returns ticks per second.</summary>
        public static ulong MeasureTimestampFrequency()
        {
            byte port61 = (byte)((Cpu.In8(Port61) & ~Port61Speaker) & ~Port61Gate2);
            Cpu.Out8(Port61, port61);

            ulong count = InputHz / MeasureHz;
            Cpu.Out8(Command, Channel2OneShotBinary);
            Cpu.Out8(Channel2Data, (byte)(count & 0xFF));
            Cpu.Out8(Channel2Data, (byte)(count >> 8));

            Cpu.Out8(Port61, (byte)(port61 | Port61Gate2));
            ulong start = Cpu.ReadTimestampCounter();
            while ((Cpu.In8(Port61) & Port61Out2) == 0)
                Cpu.Pause();
            ulong end = Cpu.ReadTimestampCounter();

            Cpu.Out8(Port61, port61);
            return (end - start) * MeasureHz;
        }
    }
}
