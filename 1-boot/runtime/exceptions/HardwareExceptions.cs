using System.Runtime;
using System.Runtime.CompilerServices;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Runtime.Unwinding;

namespace OsNet.Kernel.Runtime
{
    /// <summary>
    /// Turns CPU faults raised by managed code into managed exceptions: a null dereference (#PF in the null
    /// page) becomes NullReferenceException and #DE becomes DivideByZeroException, as NativeAOT does with
    /// SIGSEGV/SIGFPE on Unix.
    /// </summary>
    /// <remarks>
    /// The interrupt frame is rewritten so that <c>iretq</c> resumes in <c>RhpThrowHwEx</c> (1-boot/machine/boot/entry.S) on
    /// the faulting thread's stack, with that thread's registers. Faults in interrupt handlers, with interrupts
    /// disabled, in code without an ILC unwind block, or at non-null addresses stay kernel panics. A null `this` in an
    /// interface dispatch stub is the calling code's fault.
    /// </remarks>
    internal static unsafe class HardwareExceptions
    {
        /// <summary>Faults below this address are null dereferences (the lowest page is never mapped).</summary>
        private const ulong NullRegionBytes = 64 * 1024;

        // HwExceptionCode in Runtime.Base ExceptionHandling.cs.
        private const uint NullReference = 0x0000_0000;
        private const uint IntegerDivideByZero = 0xC000_0094;

        private const ulong RflagsInterruptEnable = 1 << 9;

        [RuntimeImport("RhpThrowHwEx"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void ThrowHardwareException();

        // Dispatch stubs whose first instruction loads `this`'s MethodTable (1-boot/machine/boot/entry.S).
        [RuntimeImport("RhpInterfaceDispatch"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void InterfaceDispatch();
        [RuntimeImport("RhpDispatchResolve"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void DispatchResolve();

        /// <param name="nestingBeforeFault">Interrupt nesting of the faulting context (0 = thread code).</param>
        public static bool TryRaise(InterruptFrame* frame, int nestingBeforeFault)
        {
            // With interrupts off the context may hold the kernel lock (every InterruptGuard does): unwinding past
            // the guard's Exit would leave it held, and the machine deadlocked.
            if (nestingBeforeFault != 0 || (frame->Rflags & RflagsInterruptEnable) == 0)
                return false;

            uint code;
            if (frame->Vector == ExceptionVector.PageFault && Cpu.ReadCr2() < NullRegionBytes)
                code = NullReference;
            else if (frame->Vector == ExceptionVector.DivideError)
                code = IntegerDivideByZero;
            else
                return false;

            ulong faultAt = frame->Rip;
            ulong stack = frame->Rsp;
            // A null `this` faults on a dispatch stub's first instruction, before it touched the stack: the fault is the
            // caller's, at its call (NativeAOT's AV locations). Before, it was a kernel panic.
            if (code == NullReference && (faultAt == (ulong)(delegate*<void>)&InterfaceDispatch || faultAt == (ulong)(delegate*<void>)&DispatchResolve))
            {
                faultAt = *(ulong*)stack - 1;
                stack += 8;
            }

            FrameDescription* fde = FrameIterator.Find(faultAt);
            if (fde == null || fde->Lsda == 0)
                return false;

            frame->Rsp = stack;
            frame->Rdi = code;
            frame->Rsi = faultAt;
            frame->Rip = (ulong)(delegate*<void>)&ThrowHardwareException;
            return true;
        }
    }
}
