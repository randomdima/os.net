using System.Runtime;
using System.Runtime.InteropServices;
using OsNet.Kernel.Diagnostics;

namespace OsNet.Kernel.Arch.X64
{
    /// <summary>IDT setup and the managed side of interrupt dispatch.</summary>
    /// <remarks>
    /// Handlers run with interrupts disabled, on the interrupted thread's stack (an IST stack only for #DF, NMI and
    /// #MC), and must not allocate or block. They take only IRQ-safe locks (<see cref="Threading.SpinLock"/>), or the
    /// kernel lock in device handlers, which interrupt only code that holds neither (OS-Plan.md §5.1).
    /// </remarks>
    internal static unsafe class Interrupts
    {
        public const int VectorCount = 256;
        public const byte SpuriousVector = 0xFF;

        private const int StubStride = 16;
        private const byte InterruptGatePresent = 0x8E;

        [StructLayout(LayoutKind.Sequential)]
        private struct IdtTable { public fixed ulong Raw[VectorCount * 2]; }

        [StructLayout(LayoutKind.Sequential)]
        private struct HandlerTable { public fixed ulong Entries[VectorCount]; }

#pragma warning disable CS0169 // only accessed through `fixed`, which Roslyn does not count as a use
        private static IdtTable s_idt;
        private static HandlerTable s_handlers;
#pragma warning restore CS0169

        /// <summary>True while an interrupt or exception handler runs; code that must not run there (allocation) checks it.</summary>
        public static bool InHandler => PerCpu.ReadInterruptNesting() != 0;

        /// <summary>Handler nesting depth of the running thread on this CPU; the scheduler saves and restores it across switches.</summary>
        public static int Nesting
        {
            get => PerCpu.This->InterruptNesting;
            set => PerCpu.This->InterruptNesting = value;
        }

        public static void Initialize()
        {
            ulong stubs = (ulong)(delegate*<void>)&Cpu.IsrStubs;
            fixed (ulong* idt = s_idt.Raw)
            {
                for (int vector = 0; vector < VectorCount; vector++)
                {
                    ulong handler = stubs + (ulong)(vector * StubStride);
                    idt[vector * 2] = (handler & 0xFFFF)
                        | ((ulong)Gdt.KernelCode << 16)
                        | ((ulong)IstFor(vector) << 32)
                        | ((ulong)InterruptGatePresent << 40)
                        | (((handler >> 16) & 0xFFFF) << 48);
                    idt[vector * 2 + 1] = handler >> 32;
                }

                LoadOnThisCpu();
            }
            DeviceInterrupts.Initialize();
        }

        /// <summary>Loads the shared IDT on the calling CPU (application processors; allocation-free).</summary>
        public static void LoadOnThisCpu()
        {
            fixed (ulong* idt = s_idt.Raw)
            {
                DescriptorTablePointer idtr;
                idtr.Limit = (ushort)(VectorCount * 16 - 1);
                idtr.Base = (ulong)idt;
                Cpu.LoadIdt(&idtr);
            }
        }

        /// <summary>
        /// Only vectors that can arrive with an unusable stack get an IST stack. Everything else runs on the
        /// interrupted thread's own stack, so the scheduler can switch threads inside a handler. That is safe
        /// because nothing in the kernel uses the red zone (ILC output checked; asm and C built -mno-red-zone).
        /// </summary>
        private static byte IstFor(int vector)
        {
            switch (vector)
            {
                case ExceptionVector.DoubleFault: return Gdt.IstDoubleFault;    // includes stack overflow into a guard page
                case ExceptionVector.Nmi: return Gdt.IstNmi;
                case ExceptionVector.MachineCheck: return Gdt.IstMachineCheck;
                // Stack growth faults: the faulting stack has no room for the frame. The handler never switches threads.
                case ExceptionVector.PageFault: return Gdt.IstPageFault;
                default: return 0;
            }
        }

        /// <summary>Installs <paramref name="handler"/> for <paramref name="vector"/>, returning the previous one (null if none).</summary>
        public static delegate*<InterruptFrame*, void> SetHandler(byte vector, delegate*<InterruptFrame*, void> handler)
        {
            fixed (ulong* entries = s_handlers.Entries)
            {
                var previous = (delegate*<InterruptFrame*, void>)entries[vector];
                entries[vector] = (ulong)handler;
                return previous;
            }
        }

        /// <summary>
        /// Runs the vector's handler, interrupts off and no lock held (Tech-Debt R13): a handler takes the locks it needs.
        /// Back at thread level, a thread a handler woke here runs at once.
        /// </summary>
        [RuntimeExport("osnet_interrupt_dispatch")]
        private static void Dispatch(InterruptFrame* frame)
        {
            PerCpu* cpu = PerCpu.This;
            cpu->InterruptNesting++;
            int vector = (int)frame->Vector;
            if (vector < ExceptionVector.Count || vector == SpuriousVector)
            {
                DispatchCore(frame);
            }
            else
            {
                int outer = cpu->HandlingVector;
                cpu->HandlingVector = vector;
                cpu->LastEntered = vector;
                cpu->LastEnteredAt = Time.Tsc.Now;
                cpu->ExternalEntries++;
                DispatchCore(frame);
                PerCpu.This->HandlingVector = outer;        // another CPU's if the handler switched threads: the vector moves with the thread
            }
            if (--PerCpu.This->InterruptNesting == 0 && !RunsOnIstStack(frame->Vector))
                Threading.Scheduler.RescheduleIfNeeded();
        }

        private static bool RunsOnIstStack(ulong vector) => IstFor((int)vector) != 0;

        private static void DispatchCore(InterruptFrame* frame)
        {
            ulong vector = frame->Vector;

            delegate*<InterruptFrame*, void> handler;
            fixed (ulong* entries = s_handlers.Entries)
                handler = (delegate*<InterruptFrame*, void>)entries[vector & 0xFF];

            if (handler != null)
            {
                handler(frame);
                return;
            }

            if (vector == ExceptionVector.PageFault && (frame->ErrorCode & PageFaultError.Present) == 0
                && Memory.KernelAddressSpace.TryCommitStackPage(Cpu.ReadCr2()))
                return;

            if (vector < ExceptionVector.Count && FaultProbe.TryRecover(frame))
                return;

            if (vector < ExceptionVector.Count && Runtime.HardwareExceptions.TryRaise(frame, PerCpu.This->InterruptNesting - 1))
                return;

            if (vector == SpuriousVector)
                return;

            if (vector == ExceptionVector.PageFault && Memory.KernelAddressSpace.IsStackGuard(Cpu.ReadCr2()))
                Log.WriteLine("os.net: stack overflow");

            Panic.Interrupt(frame);
        }
    }
}
