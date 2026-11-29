using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using OsNet.Drivers.Input;

namespace OsNet.Host
{
    /// <summary>
    /// The PS/2 keyboard's keys as input events (Input-Plan.md I3, option b): the nucleus keeps the driver and hands its
    /// key events to the host while the host runs; the thread here posts them to the input service. Stopping gives the
    /// events back, so the recovery shell types as before.
    /// </summary>
    internal sealed unsafe class Ps2KeyboardService(IInputSink sink, InputService input) : IHostedService
    {
        private const ushort Released = 0x8000, Overflow = 0xFFFF;

        private Thread _reader;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Nucleus.KeyEventsClaim(1);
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

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Nucleus.KeyEventsClaim(0);                      // the read returns -1
            _reader?.Join();
            return Task.CompletedTask;
        }
    }
}
