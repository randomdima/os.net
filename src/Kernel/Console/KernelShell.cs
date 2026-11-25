using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Platform;
using OsNet.Kernel.Runtime;
using OsNet.Kernel.Threading;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Console
{
    /// <summary>
    /// Built-in recovery shell: inspects and controls the kernel. Applications and the real shell arrive as IL
    /// assemblies with the execution engine (OS-Plan.md M4/M5).
    /// </summary>
    internal static unsafe class KernelShell
    {
        private const string Prompt = "os.net> ";

        public static void Run()
        {
            Log.WriteLine("os.net kernel shell. Type 'help' for commands.");
            while (true)
            {
                Log.Write(Prompt);
                string line = LineEditor.ReadLine();
                if (line == null || line.Length == 0)
                    continue;
                Execute(line);
            }
        }

        private static void Execute(string line)
        {
            char* chars = StringData.Chars(line);
            int nameLength = 0;
            while (nameLength < line.Length && chars[nameLength] != ' ')
                nameLength++;
            int argumentStart = nameLength;
            while (argumentStart < line.Length && chars[argumentStart] == ' ')
                argumentStart++;

            if (Is(chars, nameLength, "help"))
                Help();
            else if (Is(chars, nameLength, "echo"))
                WriteChars(chars + argumentStart, line.Length - argumentStart, newLine: true);
            else if (Is(chars, nameLength, "clear"))
                FramebufferConsole.Clear();
            else if (Is(chars, nameLength, "mem"))
                Memory();
            else if (Is(chars, nameLength, "gc"))
                Collect();
            else if (Is(chars, nameLength, "threads"))
                Threads();
            else if (Is(chars, nameLength, "uptime"))
                Uptime();
            else if (Is(chars, nameLength, "crash"))
                CrashDiagnostics.PageFaultInNestedCalls();
            else if (Is(chars, nameLength, "jit"))
                JitDemo();
            else if (Is(chars, nameLength, "poweroff"))
                PowerOff();
            else
            {
                Log.Write("unknown command: ");
                WriteChars(chars, nameLength, newLine: true);
            }
        }

        private static void Help()
        {
            Log.WriteLine("  help       this list");
            Log.WriteLine("  echo TEXT  print TEXT");
            Log.WriteLine("  clear      clear the screen");
            Log.WriteLine("  mem        physical memory and managed heap");
            Log.WriteLine("  gc         run a garbage collection");
            Log.WriteLine("  threads    scheduler statistics");
            Log.WriteLine("  uptime     time since boot");
            Log.WriteLine("  jit        JIT-compile a method from IL in the kernel and run it");
            Log.WriteLine("  crash      fault on purpose (shows the panic path)");
            Log.WriteLine("  poweroff   stop the machine (exits QEMU)");
        }

        private static void Memory()
        {
            Log.Write("  physical: ");
            Log.WriteDecimal(PhysicalMemory.FreeBytes / 1024);
            Log.Write(" KiB free of ");
            Log.WriteDecimal(PhysicalMemory.ManagedBytes / 1024);
            Log.WriteLine(" KiB");
            Log.Write("  heap: ");
            Log.WriteDecimal(GcHeap.UsedBytes / 1024);
            Log.Write(" KiB used, ");
            Log.WriteDecimal(GcHeap.CommittedBytes / 1024);
            Log.Write(" KiB committed, ");
            Log.WriteDecimal(GcHeap.ObjectCount);
            Log.Write(" objects, ");
            Log.WriteDecimal(GarbageCollector.Collections);
            Log.WriteLine(" collections");
        }

        private static void Collect()
        {
            ulong start = Tsc.Now;
            GarbageCollector.Collect();
            Log.Write("  freed ");
            Log.WriteDecimal(GarbageCollector.LastFreedBytes / 1024);
            Log.Write(" KiB, live ");
            Log.WriteDecimal(GarbageCollector.LastLiveBytes / 1024);
            Log.Write(" KiB, in ");
            Log.WriteDecimal(Tsc.TicksToNanoseconds(Tsc.Now - start) / 1000);
            Log.WriteLine(" us");
        }

        private static int s_threadCount;

        private static void CountThread(ThreadControlBlock* thread) => s_threadCount++;

        private static void Threads()
        {
            s_threadCount = 0;
            Scheduler.ForEachThread(&CountThread);
            Log.Write("  ");
            Log.WriteDecimal((ulong)s_threadCount);
            Log.Write(" threads, ");
            Log.WriteDecimal(Scheduler.ContextSwitches);
            Log.WriteLine(" context switches");
        }

        private static void Uptime()
        {
            ulong milliseconds = Tsc.NanosecondsSinceBoot / 1_000_000;
            Log.Write("  up ");
            Log.WriteDecimal(milliseconds / 1000);
            Log.Write(".");
            ulong fraction = milliseconds % 1000;
            if (fraction < 100) Log.WriteChar('0');
            if (fraction < 10) Log.WriteChar('0');
            Log.WriteDecimal(fraction);
            Log.WriteLine(" s");
        }

        /// <summary>JIT-compiles <c>static int Add(int a, int b) => a + b;</c> from raw IL in the kernel and calls it.</summary>
        private static void JitDemo()
        {
            byte* il = stackalloc byte[] { 0x02, 0x03, 0x58, 0x2A };   // ldarg.0, ldarg.1, add, ret
            var parameters = stackalloc Runtime.Jit.CorInfoType[] { Runtime.Jit.CorInfoType.Int, Runtime.Jit.CorInfoType.Int };
            Runtime.Jit.JitInterface.StaticMethod method = default;
            method.IL = il;
            method.ILSize = 4;
            method.MaxStack = 2;
            method.ReturnType = Runtime.Jit.CorInfoType.Int;
            method.ParameterTypes = parameters;
            method.ParameterCount = 2;

            ulong start = Tsc.Now;
            void* code = Runtime.Jit.JitInterface.CompileStatic(&method, out uint size);
            ulong microseconds = Tsc.TicksToNanoseconds(Tsc.Now - start) / 1000;
            if (code == null)
                return;
            int result = ((delegate*<int, int, int>)code)(40, 2);
            Log.Write("  JIT-compiled Add(int, int) from IL: ");
            Log.WriteDecimal(size);
            Log.Write(" bytes of x64 at ");
            Log.WriteHex((ulong)code);
            Log.Write(" in ");
            Log.WriteDecimal(microseconds);
            Log.WriteLine(" us");
            Log.Write("  Add(40, 2) = ");
            Log.WriteDecimal((ulong)result);
            Log.WriteChar('\n');
        }

        private static void PowerOff()
        {
            Log.WriteLine("os.net: powering off");
            QemuDebugExit.Exit(QemuDebugExit.Success);
            Cpu.HaltForever();     // real hardware: ACPI S5 needs AML (uACPI, M8)
        }

        private static bool Is(char* text, int length, string word)
        {
            if (length != word.Length)
                return false;
            char* w = StringData.Chars(word);
            for (int i = 0; i < length; i++)
            {
                if (text[i] != w[i])
                    return false;
            }
            return true;
        }

        private static void WriteChars(char* text, int length, bool newLine)
        {
            for (int i = 0; i < length; i++)
                Log.WriteChar(text[i]);
            if (newLine)
                Log.WriteChar('\n');
        }
    }
}
