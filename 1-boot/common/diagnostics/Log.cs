using System.Runtime;
using System.Runtime.CompilerServices;
using System.Threading;
using OsNet.Kernel.Drivers;

namespace OsNet.Kernel.Diagnostics
{
    /// <summary>
    /// Allocation-free kernel log over serial, and on the framebuffer while the host's terminal does not hold it; safe in
    /// any context, including panic. A machine without a UART (<see cref="Serial16550.IsPresent"/>) has the screen alone.
    /// Everything logged is also kept in a history of its newest few MiB, whatever the outputs (<see cref="ReadHistory"/>).
    /// </summary>
    /// <remarks>
    /// <para>Each call's output stays together across CPUs: a recursive spinlock owned by a CPU, held with interrupts off
    /// for the call. The spin is bounded, so a panic still prints when the holder is wedged.</para>
    /// <para>Once boot is done (<see cref="StartBuffering"/>), serial output goes through a ring: a call made with
    /// interrupts on then writes it to the UART itself, a FIFO's worth under the lock at a time, waiting for the FIFO with
    /// interrupts on. Writing a line straight to the port held interrupts off for it, two VM exits a character under KVM
    /// and 87 µs a character on a real 115200-baud port, and a collection's stop waited for that (Tech-Debt R39). One
    /// caller drains at a time; output made with interrupts off waits for the next caller that drains. A thread of its own
    /// did the writing at first, and competing for the CPUs it made other threads' locks contended (T21). Panics, the
    /// thread dumps and the machine's exits write straight to the port again, after what the ring holds
    /// (<see cref="BeginDirect"/>, <see cref="Flush"/>). A full ring is drained by its producer, so nothing is lost.</para>
    /// </remarks>
    internal static unsafe class Log
    {
        private const int MaxSpins = 50_000_000;
        private const ulong RingBytes = 64 * 1024;
        /// <summary>A 16550's transmit FIFO: written without polling once the UART reports it empty.</summary>
        private const int FifoBytes = 16;
        private const ulong InterruptFlag = 0x200;

        /// <summary>What the history keeps until <see cref="StartBuffering"/> moves it to the native heap: the boot that far, under 30 KB with QEMU's 220 module lines.</summary>
        private const int EarlyHistoryBytes = 64 * 1024;

        /// <summary>
        /// What it keeps from then on (Remote-Diagnostics-Plan.md A2): a whole boot and a kernel-suites run, 100 to 280 KB,
        /// many times over, for the admin service's log; a quarter of that on a machine with less than 1 GiB.
        /// </summary>
        private const ulong HistoryBytes = 4 * 1024 * 1024;
        private const ulong SmallMachineBytes = 1024 * 1024 * 1024;

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct EarlyHistoryText { public fixed byte Bytes[EarlyHistoryBytes]; }

#pragma warning disable CS0169, CS0649 // accessed through `fixed`
        private static EarlyHistoryText s_earlyHistory;
#pragma warning restore CS0169, CS0649
        /// <summary>The history on the native heap, <see cref="s_historyBytes"/> long; null while it is the early one.</summary>
        private static byte* s_history;
        private static ulong s_historyBytes;
        /// <summary>Bytes ever written to the history, under the lock: the next byte's position.</summary>
        private static ulong s_historyEnd;
        /// <summary>The history's newest bytes again, in the boot record's memory (<see cref="KeepTailIn"/>); null without one.</summary>
        private static byte* s_kept;
        private static ulong s_keptBytes;
        private static ulong* s_keptEnd;

        private static byte* s_ring;
        private static ulong s_head, s_tail;        // the writer's and the producers' positions, under the lock
        /// <summary>Above zero, output goes straight to the UART: before the writer runs, and in emergencies.</summary>
        private static int s_direct = 1;
        /// <summary>1 while a caller writes the ring to the UART.</summary>
        private static int s_draining;

        [RuntimeImport("osnet_save_flags_and_disable_interrupts"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern ulong SaveFlagsAndDisable();

        [RuntimeImport("osnet_restore_flags"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void RestoreFlags(ulong flags);

        private static int s_owner;         // owning CPU's index + 1
        private static int s_depth;

        private readonly struct Section
        {
            private readonly ulong _flags;

            private Section(ulong flags) => _flags = flags;

            public static Section Enter()
            {
                var section = new Section(SaveFlagsAndDisable());
                int me = Arch.X64.PerCpu.This->Index + 1;
                if (Volatile.Read(ref s_owner) == me)
                {
                    s_depth++;
                    return section;
                }
                for (int spins = 0; Interlocked.CompareExchange(ref s_owner, me, 0) != 0; spins++)
                {
                    if (spins == MaxSpins)
                    {
                        Volatile.Write(ref s_owner, me);        // the holder is not coming back
                        break;
                    }
                    Arch.X64.Cpu.Pause();
                }
                s_depth = 1;
                return section;
            }

            public void Exit()
            {
                bool outermost = --s_depth == 0;
                if (outermost)
                    Volatile.Write(ref s_owner, 0);
                RestoreFlags(_flags);
                if (outermost && (_flags & InterruptFlag) != 0 && s_direct == 0 && Volatile.Read(ref s_head) != Volatile.Read(ref s_tail))
                    Drain();
            }
        }

        /// <summary>From now on serial output is buffered, and written by callers with interrupts on; the history grows to its full size.</summary>
        public static void StartBuffering()
        {
            s_ring = (byte*)Memory.NativeHeap.AllocateZeroed(RingBytes);
            ulong historyBytes = Memory.PhysicalMemory.ManagedBytes < SmallMachineBytes ? HistoryBytes / 4 : HistoryBytes;
            byte* history = (byte*)Memory.NativeHeap.Allocate(historyBytes);
            Section section = Section.Enter();
            s_direct--;
            if (history != null)
            {
                fixed (byte* early = s_earlyHistory.Bytes)
                {
                    for (ulong position = s_historyEnd > EarlyHistoryBytes ? s_historyEnd - EarlyHistoryBytes : 0; position < s_historyEnd; position++)
                        history[position % historyBytes] = early[position % EarlyHistoryBytes];
                }
                s_historyBytes = historyBytes;
                s_history = history;
            }
            section.Exit();
        }

        /// <summary>Writes what the ring holds, then everything straight to the UART until <see cref="EndDirect"/>: for panics and dumps, which other threads may never let the writer finish.</summary>
        public static void BeginDirect()
        {
            Section section = Section.Enter();
            s_direct++;
            WriteOldest(s_tail - s_head);
            section.Exit();
        }

        public static void EndDirect()
        {
            Section section = Section.Enter();
            s_direct--;
            section.Exit();
        }

        /// <summary>Writes what the ring holds now, before the machine stops or resets.</summary>
        public static void Flush()
        {
            Section section = Section.Enter();
            WriteOldest(s_tail - s_head);
            section.Exit();
        }

        /// <summary>
        /// With interrupts on: writes the ring to the UART, a FIFO's worth under the lock at a time, waiting for the FIFO
        /// with interrupts on. Returns at once if another caller drains; that one looks again before it stops.
        /// </summary>
        private static void Drain()
        {
            while (Interlocked.CompareExchange(ref s_draining, 1, 0) == 0)
            {
                while (Volatile.Read(ref s_head) != Volatile.Read(ref s_tail))
                {
                    Serial16550.WaitTransmitEmpty();
                    Section section = Section.Enter();
                    if (s_direct == 0 && Serial16550.TransmitEmpty)
                    {
                        for (int i = 0; i < FifoBytes && s_head != s_tail; i++, s_head++)
                            Serial16550.WriteWithoutWaiting(s_ring[s_head % RingBytes]);
                    }
                    section.Exit();                         // its own drain finds the flag taken
                }
                Volatile.Write(ref s_draining, 0);
                if (Volatile.Read(ref s_head) == Volatile.Read(ref s_tail))
                    return;
            }
        }

        /// <summary>Under the lock: writes the <paramref name="count"/> oldest buffered bytes to the UART, waiting for it.</summary>
        private static void WriteOldest(ulong count)
        {
            for (; count != 0; count--, s_head++)
                Serial16550.Write(s_ring[s_head % RingBytes]);
        }

        /// <summary>Under the lock: one byte for the UART, buffered unless output is direct; dropped without a UART.</summary>
        private static void Emit(byte value)
        {
            if (!Serial16550.IsPresent)
                return;
            if (s_direct != 0)
            {
                WriteOldest(s_tail - s_head);
                Serial16550.Write(value);
                return;
            }
            if (s_tail - s_head == RingBytes)
                WriteOldest(RingBytes / 2);                    // the writer fell behind: the producer pays, nothing is lost
            s_ring[s_tail % RingBytes] = value;
            s_tail++;
        }

        public static void Write(string text)
        {
            Section section = Section.Enter();
            char* chars = Runtime.StringData.Chars(text);
            for (int i = 0; i < text.Length; i++)
                Put(chars[i]);
            section.Exit();
        }

        /// <summary>Writes <paramref name="length"/> characters as one block: no other CPU's output lands inside it.</summary>
        public static void Write(char* text, int length)
        {
            Section section = Section.Enter();
            for (int i = 0; i < length; i++)
                Put(text[i]);
            section.Exit();
        }

        public static void WriteLine(string text)
        {
            Section section = Section.Enter();
            Write(text);
            Put('\n');
            section.Exit();
        }

        /// <summary>Writes a NUL-terminated byte string (as handed over by the bootloader).</summary>
        public static void WriteAscii(byte* text)
        {
            if (text == null)
            {
                Write("(null)");
                return;
            }
            Section section = Section.Enter();
            for (; *text != 0; text++)
                Put((char)*text);
            section.Exit();
        }

        public static void WriteHex(ulong value)
        {
            Section section = Section.Enter();
            Write("0x");
            for (int shift = 60; shift >= 0; shift -= 4)
            {
                int nibble = (int)(value >> shift) & 0xF;
                Put((char)(nibble < 10 ? '0' + nibble : 'a' + nibble - 10));
            }
            section.Exit();
        }

        /// <summary>Hexadecimal without leading zeros (<c>0xcf9</c>), for port numbers and register values.</summary>
        public static void WriteHexShort(ulong value)
        {
            Section section = Section.Enter();
            Write("0x");
            int shift = 60;
            while (shift > 0 && (value >> shift & 0xF) == 0)
                shift -= 4;
            for (; shift >= 0; shift -= 4)
            {
                int nibble = (int)(value >> shift) & 0xF;
                Put((char)(nibble < 10 ? '0' + nibble : 'a' + nibble - 10));
            }
            section.Exit();
        }

        public static void WriteDecimal(ulong value)
        {
            char* digits = stackalloc char[20];
            int count = 0;
            do
            {
                digits[count++] = (char)('0' + (int)(value % 10));
                value /= 10;
            } while (value != 0);
            Section section = Section.Enter();
            while (count > 0)
                Put(digits[--count]);
            section.Exit();
        }

        /// <summary>
        /// Hands the framebuffer to the host's terminal; the log stays on serial until <see cref="ReleaseScreen"/>, and
        /// without serial the terminal shows it from the history (<see cref="ReadHistory"/>).
        /// </summary>
        public static bool ClaimScreen(Console.FramebufferInfo* info)
        {
            Section section = Section.Enter();
            bool claimed = Console.FramebufferConsole.Claim(info);
            section.Exit();
            return claimed;
        }

        public static void ReleaseScreen()
        {
            Section section = Section.Enter();
            Console.FramebufferConsole.Release();
            section.Exit();
        }

        public static void ClearScreen()
        {
            Section section = Section.Enter();
            Console.FramebufferConsole.Clear();
            section.Exit();
        }

        public static void WriteChar(char c)
        {
            Section section = Section.Enter();
            Put(c);
            section.Exit();
        }

        /// <summary>
        /// Copies the history from <paramref name="position"/> on, or from its oldest byte if that one is gone, and moves
        /// <paramref name="position"/> past what was copied: for the host's terminal on a machine whose screen is the log's
        /// only output (<see cref="ScreenOnly"/>).
        /// </summary>
        /// <returns>Bytes copied, at most <paramref name="count"/>; 0 when there is nothing newer.</returns>
        public static int ReadHistory(byte* buffer, int count, ulong* position)
        {
            Section section = Section.Enter();
            ulong capacity = s_history != null ? s_historyBytes : EarlyHistoryBytes;
            ulong oldest = s_historyEnd > capacity ? s_historyEnd - capacity : 0;
            ulong from = System.Math.Min(System.Math.Max(*position, oldest), s_historyEnd);
            int copied = (int)System.Math.Min((ulong)System.Math.Max(count, 0), s_historyEnd - from);
            fixed (byte* early = s_earlyHistory.Bytes)
            {
                byte* history = s_history != null ? s_history : early;
                for (int i = 0; i < copied; i++)
                    buffer[i] = history[(from + (ulong)i) % capacity];
            }
            *position = from + (ulong)copied;
            section.Exit();
            return copied;
        }

        /// <summary>Whether the screen is the log's only output: no UART answered.</summary>
        public static bool ScreenOnly => !Serial16550.IsPresent;

        /// <remarks>Non-ASCII is replaced by '?': the serial console is ASCII until M3 adds a text encoder.</remarks>
        private static void Put(char c)
        {
            byte ascii = c < 0x80 ? (byte)c : (byte)'?';
            if (c == '\n')
                Emit((byte)'\r');
            Emit(ascii);
            if (s_history != null)
                s_history[s_historyEnd % s_historyBytes] = ascii;
            else
                s_earlyHistory.Bytes[s_historyEnd % EarlyHistoryBytes] = ascii;
            s_historyEnd++;
            if (s_kept != null)
                s_kept[(*s_keptEnd)++ % s_keptBytes] = ascii;
            Console.FramebufferConsole.Write(c);
        }

        /// <summary>The history's end: the position the next logged byte gets.</summary>
        public static ulong HistoryEnd
        {
            get
            {
                Section section = Section.Enter();
                ulong end = s_historyEnd;
                section.Exit();
                return end;
            }
        }

        /// <summary>
        /// From now on the history's newest <paramref name="bytes"/> are also kept in <paramref name="text"/> (a ring, at
        /// the same positions) and its end in <paramref name="end"/>: memory a reset may leave alone (<see cref="BootRecord"/>).
        /// What the history holds of that tail is copied there first.
        /// </summary>
        public static void KeepTailIn(byte* text, ulong bytes, ulong* end)
        {
            Section section = Section.Enter();
            ulong capacity = s_history != null ? s_historyBytes : EarlyHistoryBytes;
            ulong oldest = s_historyEnd > System.Math.Min(capacity, bytes) ? s_historyEnd - System.Math.Min(capacity, bytes) : 0;
            fixed (byte* early = s_earlyHistory.Bytes)
            {
                byte* history = s_history != null ? s_history : early;
                for (ulong position = oldest; position < s_historyEnd; position++)
                    text[position % bytes] = history[position % capacity];
            }
            *end = s_historyEnd;
            s_keptBytes = bytes;
            s_keptEnd = end;
            s_kept = text;
            section.Exit();
        }
    }
}
