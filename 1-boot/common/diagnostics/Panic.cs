using System.Diagnostics.CodeAnalysis;
using System.Runtime;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Platform;

namespace OsNet.Kernel.Diagnostics
{
    /// <summary>Fatal kernel errors: report over serial, signal failure to the host, halt this CPU.</summary>
    /// <remarks>
    /// Stack traces print raw addresses; <c>common/tools/qemu</c> (Symbolizer) resolves them against the kernel ELF on
    /// the host. <c>in 0x...</c> is an exact instruction address, <c>at 0x...</c> a return address.
    /// </remarks>
    internal static unsafe class Panic
    {
        /// <summary>
        /// <c>unload-check</c>: the name of the JIT-compiled method at an address and whether its code was freed; the
        /// engine sets it when the check is on, null otherwise.
        /// </summary>
        internal static delegate*<ulong, out bool, string> CheckedCodeName;

        private const int MaxFrames = 32;
        /// <summary>Frame pointers outside this window above the first frame are treated as the end of the chain.</summary>
        private const ulong MaxStackSpan = 256 * 1024;
        private const ulong HigherHalfStart = 0xFFFF_8000_0000_0000;

        private static int s_owner;        // reporting CPU's index + 1
        /// <summary>Where the report starts in the log, for the boot record.</summary>
        private static ulong s_reportPosition;

        /// <summary>Whether a CPU has begun reporting a panic: an NMI then means "halt", not a hang dump.</summary>
        public static bool InProgress => System.Threading.Volatile.Read(ref s_owner) != 0;

        /// <summary>Whether this CPU reports the panic in progress.</summary>
        public static bool ReportingHere => System.Threading.Volatile.Read(ref s_owner) == PerCpu.This->Index + 1;

        /// <summary>
        /// Whether the report is done and the other CPUs are being halted: an NMI of the watchdog's counter then halts its
        /// CPU too, since it may have carried the panic's NMI (two pending NMIs become one).
        /// </summary>
        public static bool HaltingOthers => System.Threading.Volatile.Read(ref s_haltingOthers) != 0;

        private static int s_haltingOthers;

        [DoesNotReturn]
        public static void Halt(string message)
        {
            Cpu.DisableInterrupts();
            if (Enter())
            {
                Log.Write("os.net: PANIC: ");
                Log.WriteLine(message);
                WriteStackTrace(Cpu.ReadFramePointer());
            }
            Stop();
        }

        [DoesNotReturn]
        public static void Interrupt(InterruptFrame* frame)
        {
            if (Enter())
            {
                Log.Write("os.net: PANIC: unhandled ");
                Log.Write(ExceptionVector.Name(frame->Vector));
                Log.Write(" (vector ");
                Log.WriteDecimal(frame->Vector);
                Log.Write(", error ");
                Log.WriteHex(frame->ErrorCode);
                Log.WriteLine(")");
                if (frame->Vector == ExceptionVector.PageFault)
                {
                    Log.Write("  faulting address ");
                    Log.WriteHex(Cpu.ReadCr2());
                    Log.WriteChar('\n');
                }
                WriteRegisters(frame);
                WriteInterruptedStackTrace(frame);
            }
            Stop();
        }

        /// <summary>
        /// Runtime fail-fast (upstream <c>RhpFallbackFailFast</c>) and the stand-ins in <c>1-boot/machine/boot/entry.S</c> for
        /// runtime paths not implemented yet; <paramref name="reason"/> is one of the <c>FAIL_FAST_*</c> codes there.
        /// </summary>
        [RuntimeExport("osnet_fail_fast")]
        private static void FailFast(uint reason)
        {
            Cpu.DisableInterrupts();
            if (Enter())
            {
                Log.Write("os.net: PANIC: runtime fail-fast: ");
                Log.WriteLine(reason == 1 ? "runtime path not implemented yet" : "RhpFallbackFailFast (unhandled exception or runtime invariant)");
                WriteStackTrace(Cpu.ReadFramePointer());
            }
            Stop();
        }

        /// <summary>The first panic on any CPU reports; a panic on another CPU meanwhile halts it silently.</summary>
        /// <returns>False on a nested panic on the reporting CPU: it only stops, so a broken reporter cannot recurse.</returns>
        private static bool Enter()
        {
            int me = PerCpu.This->Index + 1;
            int owner = System.Threading.Interlocked.CompareExchange(ref s_owner, me, 0);
            if (owner == 0)
            {
                s_reportPosition = Log.HistoryEnd;
                Log.BeginDirect();
                Platform.PanicWrites.Run();                         // a display showing an app's buffer shows the framebuffer again
                Console.FramebufferConsole.TakeBackForPanic();
                return true;
            }
            if (owner != me)
                Cpu.HaltForever();
            return false;
        }

        /// <summary>Stops the other CPUs, seals the boot record, then resets (<see cref="Reload.TrialBoot.ResetAfterPanic"/>) or signals failure to the host and halts.</summary>
        /// <remarks>
        /// The NMI reaches them even with interrupts off; their NMI handler sees the panic and panics too, which halts
        /// them in <see cref="Enter"/>. It is sent only after the report, which may need the kernel lock one of them
        /// holds (naming JIT-compiled frames).
        /// </remarks>
        [DoesNotReturn]
        private static void Stop()
        {
            System.Threading.Volatile.Write(ref s_haltingOthers, 1);
            if (Smp.OnlineCount > 1)
                LocalApic.SendNmiToOthers();
            Platform.PanicWrites.Run();
            BootRecord.Fail(BootCause.Panic, s_reportPosition);
            Reload.TrialBoot.ResetAfterPanic();
            QemuDebugExit.Exit(QemuDebugExit.Failure);
            Cpu.HaltForever();
        }

        private static void WriteRegisters(InterruptFrame* f)
        {
            WriteRegister("rip", f->Rip); WriteRegister(" rsp", f->Rsp); WriteRegister(" rbp", f->Rbp); Log.WriteChar('\n');
            WriteRegister("rax", f->Rax); WriteRegister(" rbx", f->Rbx); WriteRegister(" rcx", f->Rcx); Log.WriteChar('\n');
            WriteRegister("rdx", f->Rdx); WriteRegister(" rsi", f->Rsi); WriteRegister(" rdi", f->Rdi); Log.WriteChar('\n');
            WriteRegister("r8 ", f->R8); WriteRegister(" r9 ", f->R9); WriteRegister(" r10", f->R10); Log.WriteChar('\n');
            WriteRegister("r11", f->R11); WriteRegister(" r12", f->R12); WriteRegister(" r13", f->R13); Log.WriteChar('\n');
            WriteRegister("r14", f->R14); WriteRegister(" r15", f->R15); WriteRegister(" rfl", f->Rflags); Log.WriteChar('\n');
            WriteRegister("cr3", Cpu.ReadCr3()); WriteRegister(" cs ", f->Cs); WriteRegister(" ss ", f->Ss); Log.WriteChar('\n');
        }

        private static void WriteRegister(string name, ulong value)
        {
            Log.Write("  ");
            Log.Write(name);
            Log.Write("=");
            Log.WriteHex(value);
        }

        private static void WriteInterruptedStackTrace(InterruptFrame* frame)
        {
            Log.WriteLine("  stack:");
            Log.Write("    in ");
            Log.WriteHex(frame->Rip);
            WriteCheckedName(frame->Rip);
            Log.WriteChar('\n');
            if (CheckedCodeName != null)
            {
                Log.Write("    rax ");
                Log.WriteHex(frame->Rax);
                WriteCheckedName(frame->Rax);
                Log.WriteChar('\n');
            }

            // A frameless leaf (no push rbp) keeps its return address at [rsp], invisible to the RBP walk.
            ulong top = *(ulong*)frame->Rsp;
            if (KernelImage.Current.IsText(top))
            {
                WriteFrame(top);
                Log.WriteLine("      (from [rsp]: correct if the faulting method has no frame)");
            }
            WalkFramePointers(frame->Rbp);
        }

        private static void WriteStackTrace(ulong framePointer)
        {
            Log.WriteLine("  stack:");
            WalkFramePointers(framePointer);
        }

        /// <summary>The frame chain from <paramref name="framePointer"/>; the stack's bounds are unknown here (any stack, an IST one included), so at most <see cref="MaxStackSpan"/> above it.</summary>
        private static void WalkFramePointers(ulong framePointer)
        {
            if (framePointer < HigherHalfStart)
                return;
            ulong* frames = stackalloc ulong[MaxFrames];
            int count = FrameChain.Walk(framePointer, framePointer, framePointer + MaxStackSpan + 16, frames, MaxFrames);
            for (int i = 0; i < count; i++)
                WriteFrame(frames[i]);
        }

        /// <summary><c>unload-check</c>: the method compiled at <paramref name="ip"/>, and whether its code was freed.</summary>
        private static void WriteCheckedName(ulong ip)
        {
            if (CheckedCodeName == null)
                return;
            string name = CheckedCodeName(ip, out bool freed);
            if (name == null)
                return;
            Log.Write(freed ? "  FREED " : "  ");
            Log.Write(name);
        }

        private static void WriteFrame(ulong ip)
        {
            Log.Write("    at ");
            Log.WriteHex(ip);
            WriteCheckedName(ip - 1);
            // JIT-compiled frames are named here (the host symbolises only kernel ones). Naming allocates, so not
            // from an interrupt handler, where the panic may be the allocator's own.
            if (!KernelImage.Current.IsText(ip) && !Interrupts.InHandler && FrameChain.DescribeCode != null)
            {
                string name = FrameChain.DescribeCode(ip);
                if (name != null)
                {
                    Log.Write("  ");
                    Log.Write(name);
                }
            }
            Log.WriteChar('\n');
        }
    }
}
