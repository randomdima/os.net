using System.Runtime;
using System.Runtime.CompilerServices;

namespace OsNet.Kernel.Arch.X64
{
    /// <summary>
    /// Memory accesses that report a fault instead of panicking: the faulting instruction is one of the
    /// known probe sites in <c>1-boot/machine/boot/entry.S</c>, and the dispatcher resumes at its fixup with rax = 1.
    /// </summary>
    internal static unsafe class FaultProbe
    {
        [RuntimeImport("osnet_probe_read8"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern ulong ProbeRead8(byte* address);

        [RuntimeImport("osnet_probe_write8"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern ulong ProbeWrite8(byte* address, byte value);

        [RuntimeImport("osnet_probe_execute"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern ulong ProbeExecute(void* address);

        [RuntimeImport("osnet_probe_read8_access"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void Read8Access();
        [RuntimeImport("osnet_probe_read8_fixup"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void Read8Fixup();
        [RuntimeImport("osnet_probe_write8_access"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void Write8Access();
        [RuntimeImport("osnet_probe_write8_fixup"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void Write8Fixup();
        [RuntimeImport("osnet_probe_execute_fixup"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void ExecuteFixup();

        public static bool CanRead(void* address) => ProbeRead8((byte*)address) == 0;

        public static bool CanWrite(void* address, byte value) => ProbeWrite8((byte*)address, value) == 0;

        /// <summary>True if <paramref name="address"/> is executable; it must hold a <c>ret</c> instruction.</summary>
        public static bool CanExecute(void* address) => ProbeExecute(address) == 0;

        /// <summary>Redirects a fault raised by a probe site to its fixup; false for any other fault.</summary>
        public static bool TryRecover(InterruptFrame* frame)
        {
            if (frame->Vector != ExceptionVector.PageFault && frame->Vector != ExceptionVector.GeneralProtection)
                return false;

            ulong rip = frame->Rip;
            if (rip == Address(&Read8Access))
                return Resume(frame, Address(&Read8Fixup));
            if (rip == Address(&Write8Access))
                return Resume(frame, Address(&Write8Fixup));

            // A failed instruction fetch faults at the target itself; the probe's return address is on top of the stack.
            if (frame->Vector == ExceptionVector.PageFault
                && (frame->ErrorCode & PageFaultError.InstructionFetch) != 0
                && *(ulong*)frame->Rsp == Address(&ExecuteFixup))
            {
                frame->Rsp += 8;
                return Resume(frame, Address(&ExecuteFixup));
            }
            return false;
        }

        private static bool Resume(InterruptFrame* frame, ulong fixup)
        {
            frame->Rip = fixup;
            frame->Rax = 1;
            return true;
        }

        private static ulong Address(delegate*<void> symbol) => (ulong)symbol;
    }
}
