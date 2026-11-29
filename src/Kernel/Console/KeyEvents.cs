using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Console
{
    /// <summary>
    /// Raw key events from the PS/2 keyboard for the host's input service (Input-Plan.md I3): USB HID usages, with
    /// <see cref="Released"/> set on a release. While the host has claimed them, the keyboard types nothing into
    /// <see cref="ConsoleInput"/>; at boot and in the recovery shell nobody has, and it types as before.
    /// </summary>
    /// <remarks>
    /// Full, the ring drops the event and marks an overflow, which the host reads as "release every key": a lost release
    /// must not leave a key down.
    /// </remarks>
    internal static unsafe class KeyEvents
    {
        public const ushort Released = 0x8000, Overflow = 0xFFFF;
        private const int Capacity = 256;

        private static ushort* s_buffer;
        private static int s_head, s_count;
        private static bool s_overflowed;
        private static volatile bool s_claimed;
        private static KernelEvent s_available;
#pragma warning disable CS0649 // accessed through `fixed`
        private static SpinLock s_lock;
#pragma warning restore CS0649

        public static bool Claimed => s_claimed;

        public static void Initialize()
        {
            s_buffer = (ushort*)Memory.KernelAddressSpace.AllocateZeroed(Capacity * sizeof(ushort));
            s_available = new KernelEvent(autoReset: false, kind: WaitKind.Io);
        }

        /// <summary>The host takes the events (or gives them back: the keyboard types into the console again, and a blocked read ends).</summary>
        public static void Claim(bool claim)
        {
            fixed (SpinLock* guard = &s_lock)
            {
                ulong flags = guard->Acquire();
                s_claimed = claim;
                s_head = s_count = 0;
                s_overflowed = false;
                guard->Release(flags);
            }
            s_available.Set();
        }

        /// <summary>From the keyboard's interrupt handler.</summary>
        public static void Push(ushort usage, bool released)
        {
            if (s_buffer == null)
                return;
            fixed (SpinLock* guard = &s_lock)
            {
                ulong flags = guard->Acquire();
                if (s_count < Capacity)
                {
                    s_buffer[(s_head + s_count) % Capacity] = (ushort)(usage | (released ? Released : 0));
                    s_count++;
                }
                else
                    s_overflowed = true;
                guard->Release(flags);
            }
            s_available.Set();
        }

        /// <summary>Waits for events and copies up to <paramref name="capacity"/>; -1 once the events are not claimed.</summary>
        public static int Read(ushort* buffer, int capacity)
        {
            while (true)
            {
                fixed (SpinLock* guard = &s_lock)
                {
                    ulong flags = guard->Acquire();
                    if (!s_claimed)
                    {
                        guard->Release(flags);
                        return -1;
                    }
                    int n = 0;
                    if (s_overflowed && capacity > 0)
                    {
                        buffer[n++] = Overflow;
                        s_overflowed = false;
                    }
                    while (n < capacity && s_count > 0)
                    {
                        buffer[n++] = s_buffer[s_head];
                        s_head = (s_head + 1) % Capacity;
                        s_count--;
                    }
                    if (n > 0)
                    {
                        guard->Release(flags);
                        return n;
                    }
                    s_available.Reset();
                    guard->Release(flags);
                }
                s_available.Wait();
            }
        }
    }
}
