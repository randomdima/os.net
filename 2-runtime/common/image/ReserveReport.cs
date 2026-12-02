using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Execution;
using OsNet.Kernel.Runtime;
using OsNet.Kernel.Runtime.Jit;

namespace OsNet.Kernel.Memory
{
    /// <summary>
    /// What holds the reserve beside the GC heap (<see cref="GcHeap"/>): one log line, allocation-free, safe in a panic.
    /// "other" is the rest: page tables, DMA buffers, the frame bitmap, per-CPU structures.
    /// </summary>
    internal static class ReserveReport
    {
        public static void Write(string label)
        {
            ulong reserve = PhysicalMemory.ManagedBytes - GcHeap.Bytes;
            ulong free = PhysicalMemory.FreeBytes;
            ulong native = NativeHeap.MappedBytes, code = CodeHeap.MappedBytes, types = TypeHeap.CommittedBytes;
            ulong stacks = KernelAddressSpace.StackBytesCommitted, bookkeeping = GcEnvironment.BookkeepingBytes;
            ulong held = native + code + types + stacks + bookkeeping;
            ulong used = reserve > free ? reserve - free : 0;
            Log.Write("memory: ");
            Log.Write(label);
            Log.Write(": reserve ");
            Log.WriteDecimal(free / 1024);
            Log.Write(" KiB free of ");
            Log.WriteDecimal(reserve / 1024);
            Log.Write(" (fewest ");
            Log.WriteDecimal(PhysicalMemory.LowestFreeBytes / 1024);
            Log.Write("); native heap ");
            Log.WriteDecimal(native / 1024);
            Log.Write(" mapped, ");
            Log.WriteDecimal(NativeHeap.UsedBytes / 1024);
            Log.Write(" used; code ");
            Log.WriteDecimal(code / 1024);
            Log.Write(" mapped, ");
            Log.WriteDecimal(CodeHeap.InUseBytes / 1024);
            Log.Write(" in use; types ");
            Log.WriteDecimal(types / 1024);
            Log.Write("; stacks ");
            Log.WriteDecimal(stacks / 1024);
            Log.Write("; GC bookkeeping ");
            Log.WriteDecimal(bookkeeping / 1024);
            Log.Write("; other ");
            Log.WriteDecimal(used > held ? (used - held) / 1024 : 0);
            Log.WriteLine(" KiB");
        }
    }
}
