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
    /// The interrupt frame is rewritten so that <c>iretq</c> resumes in <c>RhpThrowHwEx</c> (boot/entry.S) on
    /// the faulting thread's stack, with that thread's registers. Faults in interrupt handlers, in code without
    /// an ILC unwind block, or at non-null addresses stay kernel panics.
    /// </remarks>
    internal static unsafe class HardwareExceptions
    {
        /// <summary>Faults below this address are null dereferences (the lowest page is never mapped).</summary>
        private const ulong NullRegionBytes = 64 * 1024;

        // HwExceptionCode in Runtime.Base ExceptionHandling.cs.
        private const uint NullReference = 0x0000_0000;
        private const uint IntegerDivideByZero = 0xC000_0094;

        [RuntimeImport("RhpThrowHwEx"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void ThrowHardwareException();

        /// <param name="nestingBeforeFault">Interrupt nesting of the faulting context (0 = thread code).</param>
        public static bool TryRaise(InterruptFrame* frame, int nestingBeforeFault)
        {
            if (nestingBeforeFault != 0)
                return false;

            uint code;
            if (frame->Vector == ExceptionVector.PageFault && Cpu.ReadCr2() < NullRegionBytes)
                code = NullReference;
            else if (frame->Vector == ExceptionVector.DivideError)
                code = IntegerDivideByZero;
            else
                return false;

            FrameDescription* fde = FrameIterator.Find(frame->Rip);
            if (fde == null || fde->Lsda == 0)
                return false;

            frame->Rdi = code;
            frame->Rsi = frame->Rip;
            frame->Rip = (ulong)(delegate*<void>)&ThrowHardwareException;
            return true;
        }
    }
}
