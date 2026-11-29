using System;
using System.Collections.Generic;
using System.Threading;
using OsNet.Kernel.Memory;

namespace OsNet.Kernel.Diagnostics
{
    /// <summary>
    /// Sampling profiler: every CPU's timer tick records the interrupted instruction address and two return
    /// addresses from the frame-pointer chain. The report names JIT-compiled code itself and lists kernel addresses
    /// for common/tools/profile-report.py to resolve against the ELF.
    /// </summary>
    /// <remarks>
    /// <para>Enabled by the <c>profile</c> command-line flag; the test run starts a new window at its beginning and
    /// reports at its end. The host's <c>profile start|report</c> shell command opens and reports a window too
    /// (OsNetHost_Profile), with or without the flag.</para>
    /// <para>Each CPU's timer fires at every multiple of 2 ms while it samples, and in between when the scheduler arms it
    /// sooner, so samples are close to, not exactly, uniform in time.</para>
    /// <para>A tick that arrives while interrupts are disabled is taken where they are re-enabled
    /// (<c>osnet_restore_flags</c>); such samples are charged to its caller, which is what held them off.</para>
    /// </remarks>
    internal static unsafe class Profiler
    {
        private const int Capacity = 1 << 18;
        private const int Depth = 3;
        private const int ReportedStacks = 30000;

        private static ulong* s_samples;
        private static int s_count;
        private static volatile bool s_enabled;

        public static bool IsEnabled => s_enabled;

        /// <summary>Names JIT-compiled code; set by the execution engine.</summary>
        public static delegate*<ulong, string> DescribeCode;

        /// <summary>Starts a new window: earlier samples are dropped.</summary>
        public static void Start()
        {
            s_enabled = false;
            if (s_samples == null)
                s_samples = (ulong*)NativeHeap.Allocate(Capacity * Depth * sizeof(ulong));
            s_count = 0;
            s_enabled = true;
        }

        /// <summary>From the timer interrupt: must not allocate or block.</summary>
        public static void Sample(Arch.X64.InterruptFrame* frame)
        {
            if (!s_enabled)
                return;
            int index = Interlocked.Increment(ref s_count) - 1;
            if (index >= Capacity)
                return;
            ulong* sample = s_samples + index * Depth;
            Threading.ThreadControlBlock* thread = Threading.Scheduler.Current;
            ulong bottom = thread->StackBottom, top = thread->StackTop;
            bool atRestore = IsAtRestoreFlagsReturn(frame->Rip) && frame->Rsp >= bottom && frame->Rsp + 8 <= top;
            sample[0] = atRestore ? *(ulong*)frame->Rsp : frame->Rip;
            ulong rbp = frame->Rbp;
            for (int level = 1; level < Depth; level++)
            {
                bool valid = rbp >= bottom && rbp + 16 <= top;
                sample[level] = valid ? ((ulong*)rbp)[1] : 0;
                rbp = valid ? *(ulong*)rbp : 0;
            }
        }

        /// <summary>
        /// Whether <paramref name="rip"/> is the <c>ret</c> of <c>osnet_restore_flags</c> (<c>push rdi; popfq; ret</c>),
        /// where a tick held off by disabled interrupts lands; the return address is then at rsp.
        /// </summary>
        private static bool IsAtRestoreFlagsReturn(ulong rip)
        {
            if (rip < 0xFFFF_FFFF_8000_0002)
                return false;                       // only kernel text, which is always mapped
            byte* code = (byte*)rip;
            return code[0] == 0xC3 && code[-1] == 0x9D && code[-2] == 0x57;
        }

        /// <summary>
        /// Prints each distinct sampled stack with its count: "profile-stack: COUNT | FRAME | FRAME | FRAME", a frame
        /// being a kernel address (hex) or "jit:" and a method name.
        /// </summary>
        public static void Report()
        {
            if (!s_enabled)
                return;
            s_enabled = false;
            int count = Math.Min(s_count, Capacity);
            var stacks = new (ulong A, ulong B, ulong C)[count];
            for (int i = 0; i < count; i++)
                stacks[i] = (s_samples[i * Depth], s_samples[i * Depth + 1], s_samples[i * Depth + 2]);
            Array.Sort(stacks);

            var distinct = new List<((ulong A, ulong B, ulong C) Stack, int Count)>();
            for (int i = 0; i < count; )
            {
                int run = 1;
                while (i + run < count && stacks[i + run] == stacks[i])
                    run++;
                distinct.Add((stacks[i], run));
                i += run;
            }
            distinct.Sort((a, b) => b.Count.CompareTo(a.Count));

            Log.Write("profile: ");
            Log.WriteDecimal((ulong)count);
            Log.WriteLine(" samples");
            for (int i = 0; i < distinct.Count && i < ReportedStacks; i++)
            {
                (ulong a, ulong b, ulong c) = distinct[i].Stack;
                // The first frame is an exact address; Describe expects return addresses, as the others are.
                Log.WriteLine("profile-stack: " + distinct[i].Count.ToString() + " | " + Frame(a + 1, a) + " | " + Frame(b, b) + " | " + Frame(c, c));
            }
        }

        private static string Frame(ulong lookup, ulong address)
        {
            if (address == 0)
                return "-";
            string method = DescribeCode != null ? DescribeCode(lookup) : null;
            return method != null ? "jit:" + method : "0x" + address.ToString("x");
        }
    }
}
