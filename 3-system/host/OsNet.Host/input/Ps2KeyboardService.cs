using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using OsNet.Devices;
using OsNet.Drivers.Input;

namespace OsNet.Host
{
    /// <summary>
    /// The PS/2 keyboard's keys as input events (Input-Plan.md I3, option b): the nucleus keeps the driver and hands its
    /// key events to the host while the host runs; the thread here posts them to the input service. Stopping gives the
    /// events back, so the recovery shell types as before. The lock state shows on its LEDs.
    /// </summary>
    internal sealed unsafe class Ps2KeyboardService(IInputSink sink, InputService input) : IHostedService
    {
        private const ushort Released = 0x8000, Overflow = 0xFFFF;

        private Thread _reader;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Nucleus.KeyEventsClaim(1);
            input.LocksChanged += ShowLocks;
            _reader = new Thread(Read) { IsBackground = true, Name = "ps2 keyboard" };
            _reader.Start();
            return Task.CompletedTask;
        }

        private void Read()
        {
            ushort* events = stackalloc ushort[64];
            while (true)
            {
                int count = Nucleus.KeyEventsRead(events, 64);
                if (count < 0)
                    return;
                for (int i = 0; i < count; i++)
                {
                    if (events[i] == Overflow)
                        input.ReleaseAllKeys();             // releases were lost: none may stay down
                    else
                        sink.Key((ushort)(events[i] & ~Released), (events[i] & Released) == 0);
                }
            }
        }

        private static void ShowLocks(KeyModifiers modifiers)
            => Nucleus.KeyboardLeds(((modifiers & KeyModifiers.NumLock) != 0 ? 2 : 0) | ((modifiers & KeyModifiers.CapsLock) != 0 ? 4 : 0));

        public Task StopAsync(CancellationToken cancellationToken)
        {
            input.LocksChanged -= ShowLocks;
            Nucleus.KeyEventsClaim(0);                      // the read returns -1
            _reader?.Join();
            return Task.CompletedTask;
        }
    }
}
