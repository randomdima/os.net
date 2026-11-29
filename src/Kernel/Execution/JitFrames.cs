using System;
using System.Collections.Generic;
using Internal.JitInterface;
using Internal.TypeSystem;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Runtime.Unwinding;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// Makes JIT-compiled code walkable by the kernel's exception dispatch: each function and funclet gets a frame
    /// description with the JIT's CFI unwind codes, and an LSDA in the format ILC emits (ILCompiler's
    /// MethodExceptionHandlingInfoNode and unwind-block flags), so the dispatcher treats it like ILC code.
    /// </summary>
    /// <remarks>
    /// <para>LSDA: one flags byte. A root function with clauses sets HasEhInfo and follows it with a relative
    /// pointer to the clause table; a funclet's kind is HANDLER or FILTER and it is followed by a relative pointer
    /// to the root's LSDA and its own offset from the root's start.</para>
    /// <para>Clause table (ILCompiler.RyuJit EncodeEHInfo): NativeFormat count, then per clause: try start, try length &lt;&lt; 2 | kind, handler
    /// offset, and a relative pointer to the caught type's MethodTable (typed catch) or the filter offset
    /// (filter). Relative pointers stay in range because LSDAs and MethodTables share the native heap.</para>
    /// </remarks>
    internal static unsafe class JitFrames
    {
        private const byte KindRoot = 0;
        private const byte KindHandler = 1;
        private const byte KindFilter = 2;
        private const byte HasEhInfo = 0x04;

        private const uint ClauseTyped = 0;
        private const uint ClauseFault = 1;
        private const uint ClauseFilter = 2;

        /// <summary>One function or funclet, as reported by allocUnwindInfo.</summary>
        public struct Region
        {
            public uint StartOffset;
            public uint EndOffset;
            public CorJitFuncKind Kind;
            public JitCfiCode* Cfi;
            public int CfiCount;
        }

        /// <summary>Compiled methods; a frame description's <see cref="FrameDescription.JitMethod"/> is an index here plus 1.</summary>
        private static readonly List<MethodDesc> s_methods = new List<MethodDesc>();
        /// <summary>Indexes of collected contexts' methods, whose frames were unregistered: reused.</summary>
        private static readonly Stack<int> s_freeIndexes = new Stack<int>();

        // ---- unload-check (Tech-Debt C34): every compiled method's code and name, kept past its freeing, for the panic report ----

        private struct NamedCode
        {
            public ulong Start, End;
            public string Name;
            public bool Freed;
        }

        private static NamedCode[] s_named = new NamedCode[0];
        private static int s_namedCount;

        private static void NoteCompiled(MethodDesc compiled, byte* code, Region[] regions, LoadContext owner)
        {
            uint end = 0;
            foreach (Region region in regions)
                end = Math.Max(end, region.EndOffset);
            string name = owner.Name + ": " + compiled.ToString();
            lock (s_methods)
            {
                if (s_namedCount == s_named.Length)
                {
                    var grown = new NamedCode[Math.Max(4096, 2 * s_named.Length)];
                    Array.Copy(s_named, grown, s_namedCount);
                    s_named = grown;
                }
                s_named[s_namedCount++] = new NamedCode { Start = (ulong)code, End = (ulong)code + end, Name = name };
            }
        }

        /// <summary><c>unload-check</c>: the code in <paramref name="count"/> sorted (start, end) pairs is about to be freed.</summary>
        public static void NoteFreed(nint* ranges, int count)
        {
            if (!ContextCollector.Checking)
                return;
            lock (s_methods)
            {
                for (int i = 0; i < s_namedCount; i++)
                {
                    for (int r = 0; r < count; r++)
                    {
                        if (s_named[i].Start >= (ulong)ranges[2 * r] && s_named[i].Start < (ulong)ranges[2 * r + 1])
                            s_named[i].Freed = true;
                    }
                }
            }
        }

        /// <summary><c>unload-check</c>, for a panic: the latest method compiled at <paramref name="address"/>, marked if freed; no lock, no allocation.</summary>
        public static string NameAtForPanic(ulong address, out bool freed)
        {
            freed = false;
            NamedCode[] named = s_named;
            for (int i = Math.Min(s_namedCount, named.Length) - 1; i >= 0; i--)
            {
                if (address >= named[i].Start && address < named[i].End)
                {
                    freed = named[i].Freed;
                    return named[i].Name;
                }
            }
            return null;
        }

        /// <summary>The JIT-compiled method a return address belongs to (it may point just past the method), for diagnostics; null if none.</summary>
        public static string Describe(ulong address) => MethodAt(address - 1)?.ToString();

        /// <summary>The JIT-compiled method whose code (body or funclet) contains <paramref name="address"/>; null if none.</summary>
        public static MethodDesc MethodAt(ulong address)
        {
            FrameDescription* fde = FrameIterator.Find(address);
            if (fde == null || fde->JitMethod == 0)
                return null;
            lock (s_methods)
                return s_methods[fde->JitMethod - 1];
        }

        /// <summary>Forgets an unloaded context's compiled methods (1-based indexes); their frames are unregistered.</summary>
        public static void Forget(int[] indexes)
        {
            lock (s_methods)
            {
                foreach (int index in indexes)
                {
                    s_methods[index - 1] = null;
                    s_freeIndexes.Push(index);
                }
            }
        }

        /// <param name="caughtTypes">Per clause, the type a typed catch catches.</param>
        /// <param name="lsdas">The LSDAs built, in native memory <paramref name="owner"/> owns.</param>
        /// <returns>The method's frame index (<see cref="Forget"/>).</returns>
        public static int Register(MethodDesc compiled, byte* code, Region[] regions, CORINFO_EH_CLAUSE[] clauses, TypeDesc[] caughtTypes, byte* gcInfo,
            LoadContext owner, out nint[] lsdas)
        {
            int method;
            lock (s_methods)
            {
                if (s_freeIndexes.TryPop(out method))
                {
                    s_methods[method - 1] = compiled;
                }
                else
                {
                    s_methods.Add(compiled);
                    method = s_methods.Count;
                }
            }
            owner.RecordFrameMethod(method);
            if (ContextCollector.Checking)
                NoteCompiled(compiled, code, regions, owner);

            byte* rootLsda = BuildRootLsda(clauses, caughtTypes, owner);
            lsdas = new nint[1 + regions.Length];
            lsdas[0] = (nint)rootLsda;
            int funclets = 0;
            foreach (Region region in regions)
            {
                FrameDescription description = default;
                description.PcBegin = (ulong)(code + region.StartOffset);
                description.PcEnd = (ulong)(code + region.EndOffset);
                description.Lsda = region.Kind == CorJitFuncKind.CORJIT_FUNC_ROOT
                    ? (ulong)rootLsda
                    : (ulong)(lsdas[++funclets] = (nint)BuildFuncletLsda(rootLsda, region, owner));
                description.JitCfi = region.Cfi;
                description.JitCfiCount = region.CfiCount;
                description.JitMethod = method;
                description.GcInfo = gcInfo;
                if (FrameIterator.Trace)
                {
                    Diagnostics.Log.Write("[jit] region ");
                    Diagnostics.Log.WriteHex(description.PcBegin);
                    Diagnostics.Log.Write("..");
                    Diagnostics.Log.WriteHex(description.PcEnd);
                    Diagnostics.Log.Write(" ");
                    Diagnostics.Log.Write(compiled.ToString());
                    for (int i = 0; i < region.CfiCount; i++)
                    {
                        Diagnostics.Log.Write(" [");
                        Diagnostics.Log.WriteDecimal(region.Cfi[i].CodeOffset);
                        Diagnostics.Log.Write(" op");
                        Diagnostics.Log.WriteDecimal(region.Cfi[i].Opcode);
                        Diagnostics.Log.Write(" r");
                        Diagnostics.Log.WriteDecimal((ulong)(long)region.Cfi[i].DwarfRegister);
                        Diagnostics.Log.Write(" ");
                        Diagnostics.Log.WriteDecimal((ulong)(long)region.Cfi[i].Offset);
                        Diagnostics.Log.Write("]");
                    }
                    Diagnostics.Log.WriteChar('\n');
                }
                FrameIterator.RegisterDynamic(&description);
            }
            Array.Resize(ref lsdas, 1 + funclets);
            return method;
        }

        private static byte* BuildRootLsda(CORINFO_EH_CLAUSE[] clauses, TypeDesc[] caughtTypes, LoadContext owner)
        {
            if (clauses == null || clauses.Length == 0)
            {
                var plain = (byte*)owner.AllocateNative(1);
                *plain = KindRoot;
                return plain;
            }

            // As ILC's CorInfoImpl.RyuJit EncodeEHInfo: a clause with the same range as the previous one but a
            // different try block (no SAMETRY) is preceded by an empty fault clause, so the runtime can tell them apart.
            int markers = 0;
            for (int i = 1; i < clauses.Length; i++)
            {
                if (NeedsDistinctTryMarker(clauses[i - 1], clauses[i]))
                    markers++;
            }

            var table = new List<byte>();
            var typeFixups = new List<(int Offset, nint MethodTable)>();
            WriteUnsigned(table, (uint)(clauses.Length + markers));
            for (int i = 0; i < clauses.Length; i++)
            {
                CORINFO_EH_CLAUSE clause = clauses[i];
                if (i > 0 && NeedsDistinctTryMarker(clauses[i - 1], clause))
                {
                    WriteUnsigned(table, 0);
                    WriteUnsigned(table, ClauseFault);
                    WriteUnsigned(table, 0);
                }

                uint kind = (clause.Flags & (CORINFO_EH_CLAUSE_FLAGS.CORINFO_EH_CLAUSE_FAULT | CORINFO_EH_CLAUSE_FLAGS.CORINFO_EH_CLAUSE_FINALLY)) != 0
                    ? ClauseFault
                    : (clause.Flags & CORINFO_EH_CLAUSE_FLAGS.CORINFO_EH_CLAUSE_FILTER) != 0 ? ClauseFilter : ClauseTyped;
                WriteUnsigned(table, clause.TryOffset);
                // The JIT reports the try's end offset in TryLength (dotnet/runtime#5282).
                WriteUnsigned(table, ((clause.TryLength - clause.TryOffset) << 2) | kind);
                WriteUnsigned(table, clause.HandlerOffset);
                if (kind == ClauseTyped)
                {
                    typeFixups.Add((table.Count, (nint)RuntimeTypes.Get(caughtTypes[i])));
                    for (int b = 0; b < sizeof(int); b++)
                        table.Add(0);
                }
                else if (kind == ClauseFilter)
                {
                    WriteUnsigned(table, clause.ClassTokenOrOffset);
                }
            }

            // flags, relative pointer to the table, then the table itself.
            var lsda = (byte*)owner.AllocateNative((ulong)(1 + sizeof(int) + table.Count));
            byte* tableStart = lsda + 1 + sizeof(int);
            lsda[0] = KindRoot | HasEhInfo;
            *(int*)(lsda + 1) = Relative(tableStart, lsda + 1);
            for (int i = 0; i < table.Count; i++)
                tableStart[i] = table[i];
            foreach ((int offset, nint methodTable) in typeFixups)
            {
                byte* field = tableStart + offset;
                *(int*)field = Relative((byte*)methodTable, field);
            }
            return lsda;
        }

        /// <summary>A 32-bit relative pointer from <paramref name="field"/> to <paramref name="target"/>.</summary>
        private static int Relative(byte* target, byte* field)
        {
            long delta = target - field;
            if (delta != (int)delta)
            {
                Diagnostics.Log.Write("jit: relative pointer out of range: field ");
                Diagnostics.Log.WriteHex((ulong)field);
                Diagnostics.Log.Write(" target ");
                Diagnostics.Log.WriteHex((ulong)target);
                Diagnostics.Log.WriteChar('\n');
                Diagnostics.Panic.Halt("LSDA relative pointer out of range");
            }
            return (int)delta;
        }

        private static bool NeedsDistinctTryMarker(CORINFO_EH_CLAUSE previous, CORINFO_EH_CLAUSE clause)
            => previous.TryOffset == clause.TryOffset && previous.TryLength == clause.TryLength
                && (clause.Flags & CORINFO_EH_CLAUSE_FLAGS.CORINFO_EH_CLAUSE_SAMETRY) == 0;

        private static byte* BuildFuncletLsda(byte* rootLsda, Region region, LoadContext owner)
        {
            var lsda = (byte*)owner.AllocateNative(1 + 2 * sizeof(int));
            lsda[0] = region.Kind == CorJitFuncKind.CORJIT_FUNC_FILTER ? KindFilter : KindHandler;
            *(int*)(lsda + 1) = Relative(rootLsda, lsda + 1);
            *(int*)(lsda + 1 + sizeof(int)) = (int)region.StartOffset;
            return lsda;
        }

        /// <summary>NativeFormat variable-length unsigned integer (NativePrimitiveEncoder.WriteUnsigned).</summary>
        private static void WriteUnsigned(List<byte> output, uint value)
        {
            if (value < 128)
            {
                output.Add((byte)(value << 1));
            }
            else if (value < 128 * 128)
            {
                output.Add((byte)((value << 2) | 1));
                output.Add((byte)(value >> 6));
            }
            else if (value < 128 * 128 * 128)
            {
                output.Add((byte)((value << 3) | 3));
                output.Add((byte)(value >> 5));
                output.Add((byte)(value >> 13));
            }
            else if (value < 128 * 128 * 128 * 128)
            {
                output.Add((byte)((value << 4) | 7));
                output.Add((byte)(value >> 4));
                output.Add((byte)(value >> 12));
                output.Add((byte)(value >> 20));
            }
            else
            {
                output.Add(15);
                output.Add((byte)value);
                output.Add((byte)(value >> 8));
                output.Add((byte)(value >> 16));
                output.Add((byte)(value >> 24));
            }
        }
    }
}
