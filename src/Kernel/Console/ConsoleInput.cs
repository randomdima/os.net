using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Console
{
    /// <summary>
    /// Characters typed on any input device (PS/2 keyboard, serial), in arrival order. Interrupt handlers
    /// push; threads read and block while it is empty. Control characters: <c>\n</c> Enter, <c>\b</c> Backspace,
    /// <c>\x03</c> Ctrl+C. <c>\x1C</c> (Ctrl+\, the SIGQUIT key) is not input: it dumps every thread's stack to
    /// the log, for diagnosing a hang while the shell is blocked.
    /// </summary>
    internal static unsafe class ConsoleInput
    {
        private const int Capacity = 256;

        private static char* s_buffer;
        private static int s_head;
        private static int s_count;
        private static ulong s_dropped;
        private static KernelEvent s_available;
        private static KernelEvent s_dumpRequested;
        private const char DumpThreads = '\x1C';

        public static ulong Dropped => s_dropped;

        /// <summary>Must run before input interrupts are enabled: handlers use the buffer and event.</summary>
        public static void Initialize()
        {
            s_buffer = (char*)Memory.KernelAddressSpace.AllocateZeroed((ulong)(Capacity * sizeof(char)));
            s_available = new KernelEvent(autoReset: false);
            s_dumpRequested = new KernelEvent(autoReset: true);
            Scheduler.Create(&DumpOnRequest, null, joinable: false);
        }

        /// <summary>The dump runs on its own thread: interrupt handlers must not walk stacks or log at length.</summary>
        private static void DumpOnRequest(void* argument)
        {
            while (true)
            {
                s_dumpRequested.Wait();
                Diagnostics.ThreadDump.All();
            }
        }

        /// <summary>Called from interrupt handlers (interrupts disabled); drops input when full.</summary>
        public static void Push(char c)
        {
            if (s_buffer == null)
                return;
            if (c == DumpThreads)
            {
                s_dumpRequested.Set();
                return;
            }
            if (s_count == Capacity)
            {
                s_dropped++;
                return;
            }
            s_buffer[(s_head + s_count) % Capacity] = c;
            s_count++;
            s_available.Set();
        }

        public static char Read()
        {
            while (true)
            {
                InterruptGuard guard = InterruptGuard.Enter();
                if (s_count > 0)
                {
                    char c = s_buffer[s_head];
                    s_head = (s_head + 1) % Capacity;
                    s_count--;
                    if (s_count == 0)
                        s_available.Reset();
                    guard.Exit();
                    return c;
                }
                guard.Exit();
                s_available.Wait();
            }
        }
    }
}
