using System.Threading;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Boot;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Drivers.Pci;
using OsNet.Kernel.Threading;
using static OsNet.Kernel.Platform.I6300EsbBits;

namespace OsNet.Kernel.Platform
{
    /// <summary>
    /// Intel's 6300ESB watchdog (PCI 8086:25AB), which QEMU emulates (<c>-device i6300esb</c>): QEMU's stand-in for the
    /// device's FCH watchdog (Remote-Diagnostics-Plan.md A7), so the tiers run the hardware watchdog's paths, the reset's
    /// backstop among them, through <see cref="HardwareWatchdog"/> as the device runs <see cref="AmdFch"/>'s.
    /// </summary>
    /// <remarks>
    /// Reset on the second stage, no interrupt on the first, never locked (a lock would outlive a stop until the next
    /// reset). Every write to the preloads or the reload register follows the two-write unlock, so the sequences are kept
    /// whole under a lock. QEMU stops it on a system reset and keeps only the timed-out flag, which the boot reports.
    /// </remarks>
    internal static unsafe class I6300Esb
    {
        private const ushort Intel = 0x8086, Esb6300Watchdog = 0x25AB;
        private const int PciCommand = 0x04;
        private const ushort PciCommandMemory = 1 << 1;

        private static PciDevice s_device;
        private static byte* s_registers;
        private static int s_lock;

        public static bool Present => s_registers != null;

        /// <summary>At boot: finds it, and logs whether it runs and whether it reset the machine last.</summary>
        public static void Report()
        {
            PciDevice device = PciBus.Find(Intel, Esb6300Watchdog);
            if (device == null)
                return;
            device.WriteWord(PciCommand, (ushort)(device.ReadWord(PciCommand) | PciCommandMemory));
            byte* registers = device.MapBar(0, 0, 0x10);
            if (registers == null)
            {
                Log.WriteLine("  i6300esb: watchdog found, but its BAR 0 is not assigned");
                return;
            }
            s_device = device;
            s_registers = registers;
            byte lockByte = device.ReadByte(LockRegister);
            ushort reload = Volatile.Read(ref *(ushort*)(registers + ReloadRegister));
            Log.Write("  i6300esb: watchdog");
            Log.Write((lockByte & LockEnable) != 0 ? ", running" : ", stopped");
            Log.WriteLine((reload & TimedOut) != 0 ? "; it reset the machine last" : "");
            if ((reload & TimedOut) == 0)
                return;
            UnlockRegisters();
            Volatile.Write(ref *(ushort*)(registers + ReloadRegister), TimedOut);    // the next boot reports only its own reset
        }

        /// <summary>Arms it: <paramref name="seconds"/> without a <see cref="Feed"/> resets the machine; restarts the count if it runs.</summary>
        /// <remarks>
        /// As the FCH's stand-in it obeys <c>fch.watchdog=off</c> as <see cref="AmdFch"/> does: never armed, and stopped if
        /// the nucleus before a reload handed it over, so a tier can show what resets the machine without a hardware watchdog
        /// (the NMI check, A10), as on the device, whose FCH watchdog resets nothing (Tech-Debt S98). A number there does
        /// not change its timeouts.
        /// </remarks>
        public static bool Start(ulong seconds, string what)
        {
            if (s_registers == null)
                return false;
            if (CommandLine.HasOption("fch.watchdog") && !CommandLine.TryNumber("fch.watchdog", out _))
            {
                StopIfRunning("fch.watchdog=off");
                return false;
            }
            InterruptGuard guard = InterruptGuard.Enter();
            bool locked = TryLock();
            s_device.WriteWord(ConfigRegister, ConfigResetNoInterrupt);
            uint preload = Preload(seconds);
            UnlockRegisters();
            Volatile.Write(ref *(uint*)(s_registers + Timer1), preload);
            UnlockRegisters();
            Volatile.Write(ref *(uint*)(s_registers + Timer2), preload);
            UnlockRegisters();
            Volatile.Write(ref *(ushort*)(s_registers + ReloadRegister), (ushort)(ReloadCount | TimedOut));
            s_device.WriteByte(LockRegister, LockEnable);
            if (locked)
                ReleaseLock();
            guard.Exit();
            Log.Write("  i6300esb: hardware watchdog ");
            Log.Write(what);
            Log.Write(": ");
            Log.WriteDecimal((ulong)preload >> 9);
            Log.WriteLine(" s without a feed resets the machine");
            return true;
        }

        /// <summary>Restarts the count; from the software watchdog's passing check, interrupts off. Skipped while another CPU writes it.</summary>
        public static void Feed()
        {
            if (s_registers == null || Interlocked.CompareExchange(ref s_lock, 1, 0) != 0)
                return;
            if ((s_device.ReadByte(LockRegister) & LockEnable) != 0)
            {
                UnlockRegisters();
                Volatile.Write(ref *(ushort*)(s_registers + ReloadRegister), ReloadCount);
            }
            ReleaseLock();
        }

        /// <summary>Running or stopped (its count cannot be read); null without one.</summary>
        public static string State()
            => s_registers == null ? null : (s_device.ReadByte(LockRegister) & LockEnable) != 0 ? "i6300esb: running" : "i6300esb: stopped";

        public static void StopIfRunning(string why)
        {
            if (s_registers == null)
                return;
            InterruptGuard guard = InterruptGuard.Enter();
            bool locked = TryLock();
            bool wasRunning = (s_device.ReadByte(LockRegister) & LockEnable) != 0;
            if (wasRunning)
                s_device.WriteByte(LockRegister, 0);
            if (locked)
                ReleaseLock();
            guard.Exit();
            if (!wasRunning)
                return;
            Log.Write("  i6300esb: hardware watchdog stopped: ");
            Log.WriteLine(why);
        }

        /// <summary>The 6300ESB's two-write unlock before one write to BAR 0.</summary>
        private static void UnlockRegisters()
        {
            Volatile.Write(ref *(ushort*)(s_registers + ReloadRegister), Unlock1);
            Volatile.Write(ref *(ushort*)(s_registers + ReloadRegister), Unlock2);
        }

        /// <summary>
        /// The lock, given up after about a millisecond: a reset's arming runs with interrupts off and must not wait forever
        /// on a CPU that stopped while holding it. Without it, the writes may interleave with that CPU's.
        /// </summary>
        private static bool TryLock()
        {
            for (int spins = 0; spins < 100_000; spins++)
            {
                if (Interlocked.CompareExchange(ref s_lock, 1, 0) == 0)
                    return true;
                Cpu.Pause();
            }
            return false;
        }

        private static void ReleaseLock() => Volatile.Write(ref s_lock, 0);
    }
}
