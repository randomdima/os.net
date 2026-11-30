using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Runtime.Unwinding
{
    /// <summary>
    /// The native half of the managed exception dispatcher (Runtime.Base <c>ExceptionHandling.cs</c>): the
    /// stack-frame iterator (<c>RhpSfiInit</c>/<c>RhpSfiNext</c>) and EH clause enumeration
    /// (<c>RhpEHEnumInitFromStackFrameIterator</c>/<c>RhpEHEnumNext</c>).
    /// </summary>
    /// <remarks>
    /// <para>Frames are unwound with the DWARF CFI that ILC emits into <c>.eh_frame</c>. A frame is managed
    /// when its FDE carries an LSDA: ILC's unwind block. Assembly stubs with CFI but no LSDA are unwound
    /// through without being reported. Code without CFI ends the walk.</para>
    /// <para>Exceptions thrown inside a catch or finally funclet reach the funclet-call stubs
    /// (<c>RhpCallCatchFunclet</c>/<c>RhpCallFinallyFunclet</c> in 1-boot/machine/boot/entry.S). There the walk continues
    /// from the frame the earlier dispatch was handling (a "collided unwind", as upstream's
    /// StackFrameIterator.cpp), reporting that dispatch's current clause so the search resumes after it.</para>
    /// <para>Semantics follow dotnet/runtime v11.0.0 nativeaot/Runtime (StackFrameIterator.cpp,
    /// unix/UnixNativeCodeManager.cpp) for x64: ControlPC is the return address minus one, except for the
    /// faulting frame of a hardware exception.</para>
    /// </remarks>
    internal static unsafe class FrameIterator
    {
        // ILC unwind block flags (first byte of the LSDA).
        private const byte KindMask = 0x03;
        private const byte KindRoot = 0x00;
        private const byte HasEhInfo = 0x04;
        private const byte HasAssociatedData = 0x10;

        // Offsets in ExInfo (src/CoreLib/Generated/AsmOffsets.cs).
        private const int ExInfoPrevious = 0x0;
        private const int ExInfoCurrentClause = 0x1C;
        private const int ExInfoFrameIterator = 0x20;

        private const int IteratorSize = 0x168;

        /// <summary>Memory layout of upstream's StackFrameIterator; public fields are the ones managed code reads.</summary>
        [StructLayout(LayoutKind.Explicit, Size = IteratorSize)]
        private struct Iterator
        {
            [FieldOffset(0x00)] public ulong Flags;
            [FieldOffset(0x08)] public ulong MethodStart;
            [FieldOffset(0x10)] public ulong FramePointer;
            [FieldOffset(0x18)] public ulong ControlPC;
            [FieldOffset(0x20)] public RegDisplay Registers;
            [FieldOffset(0xA8)] public ulong MainLsda;
            [FieldOffset(0x158)] public ulong OriginalControlPC;
            [FieldOffset(0x160)] public ulong PreviousTransitionFrame;
        }

        /// <summary>Upstream REGDISPLAY (Unix amd64): pointers to where each callee-saved register's value lives.</summary>
        [StructLayout(LayoutKind.Explicit, Size = 0x88)]
        private struct RegDisplay
        {
            [FieldOffset(0x00)] public ulong* Rax;
            [FieldOffset(0x10)] public ulong* Rdx;
            [FieldOffset(0x18)] public ulong* Rbx;
            [FieldOffset(0x20)] public ulong* Rbp;
            [FieldOffset(0x58)] public ulong* R12;
            [FieldOffset(0x60)] public ulong* R13;
            [FieldOffset(0x68)] public ulong* R14;
            [FieldOffset(0x70)] public ulong* R15;
            [FieldOffset(0x78)] public ulong SP;
            [FieldOffset(0x80)] public ulong IP;
        }

        /// <summary>Upstream PAL_LIMITED_CONTEXT (Unix amd64), as built by the throw stubs.</summary>
        [StructLayout(LayoutKind.Explicit, Size = 0x50)]
        private struct LimitedContext
        {
            [FieldOffset(0x00)] public ulong IP;
            [FieldOffset(0x08)] public ulong Rsp;
            [FieldOffset(0x10)] public ulong Rbp;
            [FieldOffset(0x18)] public ulong Rax;
            [FieldOffset(0x20)] public ulong Rbx;
            [FieldOffset(0x28)] public ulong Rdx;
            [FieldOffset(0x30)] public ulong R12;
            [FieldOffset(0x38)] public ulong R13;
            [FieldOffset(0x40)] public ulong R14;
            [FieldOffset(0x48)] public ulong R15;
        }

        /// <summary>Upstream EHEnum (opaque to managed code, 0x20 bytes).</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct EhEnumState
        {
            public ulong MethodStart;
            public byte* Cursor;
            public uint Clause;
            public uint ClauseCount;
        }

        /// <summary>Managed RhEHClause (ExceptionHandling.cs, NATIVEAOT layout).</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct EhClause
        {
            public int Kind;
            public uint TryStartOffset;
            public uint TryEndOffset;
            public ulong FilterAddress;
            public ulong HandlerAddress;
            public ulong TargetType;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MethodRegionInfo
        {
            public ulong HotStart;
            public ulong HotSize;
            public ulong ColdStart;
            public ulong ColdSize;
        }

        private const ulong FlagFaultingFrame = 1;

        [RuntimeImport("osnet_eh_frame_bounds"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void EhFrameBounds(byte** start, byte** end);
        [RuntimeImport("osnet_managed_code_bounds"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void ManagedCodeBounds(byte** start, byte** end);
        [RuntimeImport("RhpCallCatchFunclet2"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void CatchFuncletReturn();
        [RuntimeImport("RhpCallFinallyFunclet2"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void FinallyFuncletReturn();
        [RuntimeImport("osnet_capture_context"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void CaptureContext(LimitedContext* context);

        /// <summary>Where <c>RhpCallCatchFunclet</c> and <c>RhpCallFinallyFunclet</c> keep their REGDISPLAY*, from their SP at the funclet's call.</summary>
        private const int CatchFuncletRegisters = 0x20, FinallyFuncletRegisters = 0x10;

        private static FrameDescription* s_table;
        private static int s_count;

        /// <summary>
        /// Frames of JIT-compiled code, sorted by address; grown by <see cref="RegisterDynamic"/> and read under the
        /// kernel lock. The descriptions themselves never move, and are freed only with an unloaded app's code, so a found one
        /// stays valid after it while its code may run.
        /// </summary>
        private static FrameDescription** s_dynamic;
        private static int s_dynamicCount;
        private static int s_dynamicCapacity;
        private static ulong s_managedCodeStart;
        private static ulong s_managedCodeEnd;

        /// <summary>Set by the <c>eh-trace</c> command-line flag: log every frame and clause the dispatcher examines.</summary>
        public static bool Trace;

        public static int FdeCount => s_count;

        /// <summary>Indexes every FDE by code address. Requires the physical memory allocator.</summary>
        public static void Initialize()
        {
            byte* start;
            byte* end;
            ManagedCodeBounds(&start, &end);
            s_managedCodeStart = (ulong)start;
            s_managedCodeEnd = (ulong)end;
            EhFrameBounds(&start, &end);

            int count = 0;
            if (!CallFrameInfo.ForEachFde(start, end, &CountFde, &count))
                Panic.Halt(".eh_frame is malformed");

            ulong bytes = (ulong)count * (ulong)sizeof(FrameDescription);
            ulong frames = (bytes + PhysicalMemory.FrameSize - 1) / PhysicalMemory.FrameSize;
            s_table = (FrameDescription*)PhysicalMemory.ToVirtual(PhysicalMemory.AllocateContiguous(frames == 0 ? 1 : frames, PhysicalMemory.FrameSize));
            s_count = 0;
            CallFrameInfo.ForEachFde(start, end, &AppendFde, null);

            // Insertion sort: the linker already emits FDEs almost in address order.
            for (int i = 1; i < s_count; i++)
            {
                FrameDescription item = s_table[i];
                int j = i - 1;
                while (j >= 0 && s_table[j].PcBegin > item.PcBegin)
                {
                    s_table[j + 1] = s_table[j];
                    j--;
                }
                s_table[j + 1] = item;
            }
        }

        private static void CountFde(FrameDescription* fde, void* context) => (*(int*)context)++;
        private static void AppendFde(FrameDescription* fde, void* context) => s_table[s_count++] = *fde;

        /// <summary>
        /// Adds the frame description of a JIT-compiled function or funclet. Its LSDA, when present, is in ILC's
        /// format, so the frame is treated like ILC-compiled code.
        /// </summary>
        public static void RegisterDynamic(FrameDescription* description)
        {
            var stable = (FrameDescription*)NativeHeap.Allocate((ulong)sizeof(FrameDescription));
            *stable = *description;
            InterruptGuard guard = InterruptGuard.Enter();
            if (s_dynamicCount == s_dynamicCapacity)
            {
                int capacity = s_dynamicCapacity == 0 ? 256 : s_dynamicCapacity * 2;
                var grown = (FrameDescription**)NativeHeap.Allocate((ulong)capacity * (ulong)sizeof(FrameDescription*));
                for (int i = 0; i < s_dynamicCount; i++)
                    grown[i] = s_dynamic[i];
                FrameDescription** old = s_dynamic;
                s_dynamic = grown;
                s_dynamicCapacity = capacity;
                if (old != null)
                    NativeHeap.Free(old);
            }
            int index = s_dynamicCount;
            while (index > 0 && s_dynamic[index - 1]->PcBegin > stable->PcBegin)
            {
                s_dynamic[index] = s_dynamic[index - 1];
                index--;
            }
            s_dynamic[index] = stable;
            s_dynamicCount++;
            guard.Exit();
        }

        /// <summary>
        /// Drops the frame descriptions of code in the sorted (start, end) <paramref name="ranges"/>: an unloaded app's,
        /// which no stack holds any more.
        /// </summary>
        public static void UnregisterDynamic(nint* ranges, int count)
        {
            if (count == 0)
                return;
            InterruptGuard guard = InterruptGuard.Enter();
            int kept = 0;
            for (int i = 0; i < s_dynamicCount; i++)
            {
                FrameDescription* fde = s_dynamic[i];
                if (InRanges(ranges, count, (nint)fde->PcBegin))
                    NativeHeap.Free(fde);
                else
                    s_dynamic[kept++] = fde;
            }
            s_dynamicCount = kept;
            guard.Exit();
        }

        private static bool InRanges(nint* ranges, int count, nint address)
        {
            int low = 0, high = count - 1;
            while (low <= high)
            {
                int mid = (low + high) / 2;
                if (address < ranges[2 * mid])
                    high = mid - 1;
                else if (address >= ranges[2 * mid + 1])
                    low = mid + 1;
                else
                    return true;
            }
            return false;
        }

        /// <summary>The FDE covering <paramref name="pc"/>, or null.</summary>
        public static FrameDescription* Find(ulong pc)
        {
            FrameDescription* found = Search(s_table, s_count, pc);
            return found != null ? found : FindDynamic(pc);
        }

        private static FrameDescription* Search(FrameDescription* table, int count, ulong pc)
        {
            int low = 0, high = count - 1;
            while (low <= high)
            {
                int mid = (low + high) / 2;
                FrameDescription* fde = &table[mid];
                if (pc < fde->PcBegin)
                    high = mid - 1;
                else if (pc >= fde->PcEnd)
                    low = mid + 1;
                else
                    return fde;
            }
            return null;
        }

        private static FrameDescription* FindDynamic(ulong pc)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            FrameDescription* found = null;
            int low = 0, high = s_dynamicCount - 1;
            while (low <= high)
            {
                int mid = (low + high) / 2;
                FrameDescription* fde = s_dynamic[mid];
                if (pc < fde->PcBegin)
                {
                    high = mid - 1;
                }
                else if (pc >= fde->PcEnd)
                {
                    low = mid + 1;
                }
                else
                {
                    found = fde;
                    break;
                }
            }
            guard.Exit();
            return found;
        }

        /// <summary>
        /// The return addresses of the calling thread's live frames, innermost first, from the caller of the method that
        /// calls this; unwound by their CFI, so unlike a scan of stack words a stale address left by a finished call is
        /// not among them. Ends at code without CFI (a thread's start), or when <paramref name="capacity"/> is reached.
        /// </summary>
        /// <remarks>
        /// Never halts: a frame the unwinder cannot read ends the walk. Above a catch or finally funclet the walk
        /// continues in the frame the funclet runs for, as the dispatcher's own iterator does.
        /// </remarks>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int CallerReturnAddresses(ulong* returnAddresses, int capacity)
        {
            LimitedContext context;
            CaptureContext(&context);
            Iterator it = default;
            it.Registers.Rax = &context.Rax;
            it.Registers.Rdx = &context.Rdx;
            it.Registers.Rbx = &context.Rbx;
            it.Registers.Rbp = &context.Rbp;
            it.Registers.R12 = &context.R12;
            it.Registers.R13 = &context.R13;
            it.Registers.R14 = &context.R14;
            it.Registers.R15 = &context.R15;
            it.Registers.SP = context.Rsp;
            it.Registers.IP = context.IP;
            int count = 0;
            while (count < capacity && UnwindOneFrame(&it, haltOnUnsupported: false))
            {
                ulong ip = it.Registers.IP;
                int registersAt = ip == (ulong)(delegate*<void>)&CatchFuncletReturn ? CatchFuncletRegisters
                    : ip == (ulong)(delegate*<void>)&FinallyFuncletReturn ? FinallyFuncletRegisters : -1;
                if (registersAt >= 0)
                    it.Registers = **(RegDisplay**)(it.Registers.SP + (ulong)registersAt);
                returnAddresses[count++] = it.Registers.IP;
            }
            return count;
        }

        // ---- stack-frame iterator ----

        [RuntimeExport("RhpSfiInit")]
        private static bool SfiInit(Iterator* it, LimitedContext* context, bool instructionFault, bool* isExceptionIntercepted)
        {
            if (isExceptionIntercepted != null)
                *isExceptionIntercepted = false;

            *it = default;
            it->Registers.Rax = &context->Rax;
            it->Registers.Rdx = &context->Rdx;
            it->Registers.Rbx = &context->Rbx;
            it->Registers.Rbp = &context->Rbp;
            it->Registers.R12 = &context->R12;
            it->Registers.R13 = &context->R13;
            it->Registers.R14 = &context->R14;
            it->Registers.R15 = &context->R15;
            it->Registers.SP = context->Rsp;
            it->Registers.IP = context->IP;
            it->Flags = instructionFault ? FlagFaultingFrame : 0;
            return SettleOnManagedFrame(it, null);
        }

        [RuntimeExport("RhpSfiNext")]
        private static bool SfiNext(Iterator* it, uint* collidedClauseIndex, bool* unwoundReversePInvoke, bool* isExceptionIntercepted)
        {
            if (collidedClauseIndex != null)
                *collidedClauseIndex = 0xFFFF_FFFF;
            if (unwoundReversePInvoke != null)
                *unwoundReversePInvoke = false;
            if (isExceptionIntercepted != null)
                *isExceptionIntercepted = false;

            if (!UnwindOneFrame(it))
                return false;
            it->Flags = 0;
            return SettleOnManagedFrame(it, collidedClauseIndex);
        }

        /// <summary>Advances from the current register state to the nearest managed frame and describes it.</summary>
        private static bool SettleOnManagedFrame(Iterator* it, uint* collidedClauseIndex)
        {
            while (true)
            {
                ulong ip = it->Registers.IP;
                if (ip == (ulong)(delegate*<void>)&CatchFuncletReturn || ip == (ulong)(delegate*<void>)&FinallyFuncletReturn)
                    return CollideWithEarlierDispatch(it, collidedClauseIndex);

                FrameDescription* fde = Find(LookupPc(it));
                if (fde == null)
                {
                    if (Trace)
                    {
                        Log.Write("[eh] end of managed frames at ip=");
                        Log.WriteHex(ip);
                        Log.WriteChar('\n');
                    }
                    return false;                                   // left managed code: end of the walk
                }
                if (fde->Lsda == 0 || !IsManagedCode(fde->PcBegin))
                {
                    if (!UnwindOneFrame(it))                        // assembly stub or C++ (the JIT) with CFI: walk through it
                        return false;
                    it->Flags = 0;
                    continue;
                }

                DescribeFrame(it, fde);
                if (Trace)
                {
                    Log.Write("[eh] frame ip=");
                    Log.WriteHex(it->Registers.IP);
                    Log.Write(" sp=");
                    Log.WriteHex(it->Registers.SP);
                    Log.Write(" method=");
                    Log.WriteHex(it->MethodStart);
                    Log.Write(" lsda-flags=");
                    Log.WriteHex(*(byte*)fde->Lsda);
                    Log.WriteChar('\n');
                }
                return true;
            }
        }

        /// <summary>
        /// Whether <paramref name="pc"/> is in code ILC compiled or the JIT produced; only those LSDAs are in ILC's
        /// format (C++ frames carry the C++ runtime's).
        /// </summary>
        private static bool IsManagedCode(ulong pc)
            => (pc >= s_managedCodeStart && pc < s_managedCodeEnd) || FindDynamic(pc) != null;

        private static ulong LookupPc(Iterator* it) =>
            (it->Flags & FlagFaultingFrame) != 0 ? it->Registers.IP : it->Registers.IP - 1;

        private static void DescribeFrame(Iterator* it, FrameDescription* fde)
        {
            byte* lsda = (byte*)fde->Lsda;
            byte flags = *lsda;
            if ((flags & KindMask) != KindRoot)
            {
                // Funclet: relative pointer to the main method's unwind block, then the funclet's offset in it.
                byte* p = lsda + 1;
                it->MainLsda = (ulong)(p + *(int*)p);
                p += sizeof(int);
                it->MethodStart = fde->PcBegin - (ulong)*(int*)p;
            }
            else
            {
                it->MainLsda = (ulong)lsda;
                it->MethodStart = fde->PcBegin;
            }

            it->OriginalControlPC = it->Registers.IP;
            it->ControlPC = (it->Flags & FlagFaultingFrame) != 0 ? it->Registers.IP : it->Registers.IP - 1;
            bool reportsFramePointer = (flags & HasEhInfo) != 0 || (flags & KindMask) != KindRoot;
            it->FramePointer = reportsFramePointer ? *it->Registers.Rbp : 0;
        }

        /// <summary>Applies the CFI of the current frame: registers and SP/IP become the caller's.</summary>
        private static bool UnwindOneFrame(Iterator* it, bool haltOnUnsupported = true)
        {
            ulong lookupPc = LookupPc(it);
            FrameDescription* fde = Find(lookupPc);
            if (fde == null)
                return false;
            UnwindRow row;
            if (!CallFrameInfo.ComputeRow(fde, lookupPc, &row))
            {
                if (!haltOnUnsupported)
                    return false;
                Panic.Halt("unsupported CFI instruction while unwinding");
            }

            ulong cfa;
            if (row.CfaRegister == DwarfRegister.Rsp)
                cfa = it->Registers.SP;
            else
            {
                ulong* basePointer = RegisterSlot(it, row.CfaRegister);
                if (basePointer == null)
                {
                    if (!haltOnUnsupported)
                        return false;
                    Panic.Halt("CFA based on an untracked register");
                }
                cfa = *basePointer;
            }
            cfa = (ulong)((long)cfa + row.CfaOffset);

            for (int reg = 0; reg < DwarfRegister.ReturnAddress; reg++)
            {
                if (!row.IsSaved(reg))
                    continue;
                ulong* saved = (ulong*)(long)((long)cfa + row.SavedOffsets[reg]);
                SetRegisterSlot(it, reg, saved);
            }

            if (!row.IsSaved(DwarfRegister.ReturnAddress))
                return false;
            it->Registers.IP = *(ulong*)(long)((long)cfa + row.SavedOffsets[DwarfRegister.ReturnAddress]);
            it->Registers.SP = cfa;
            return it->Registers.IP != 0;
        }

        /// <summary>
        /// The frame just unwound was a catch or finally funclet called by the dispatcher of an earlier exception.
        /// The walk continues where that dispatch stood: its iterator is positioned on the frame owning the
        /// funclet, and its current clause tells the managed search where to resume.
        /// </summary>
        private static bool CollideWithEarlierDispatch(Iterator* it, uint* collidedClauseIndex)
        {
            byte* currentExInfo = (byte*)it - ExInfoFrameIterator;
            byte* earlierExInfo = *(byte**)(currentExInfo + ExInfoPrevious);
            if (earlierExInfo == null)
                Panic.Halt("funclet frame without an earlier exception dispatch");

            *it = *(Iterator*)(earlierExInfo + ExInfoFrameIterator);
            if (collidedClauseIndex != null)
                *collidedClauseIndex = *(uint*)(earlierExInfo + ExInfoCurrentClause);
            return true;
        }

        private static ulong* RegisterSlot(Iterator* it, int dwarfRegister)
        {
            switch (dwarfRegister)
            {
                case DwarfRegister.Rbx: return it->Registers.Rbx;
                case DwarfRegister.Rbp: return it->Registers.Rbp;
                case DwarfRegister.R12: return it->Registers.R12;
                case DwarfRegister.R13: return it->Registers.R13;
                case DwarfRegister.R14: return it->Registers.R14;
                case DwarfRegister.R15: return it->Registers.R15;
                default: return null;
            }
        }

        private static void SetRegisterSlot(Iterator* it, int dwarfRegister, ulong* slot)
        {
            switch (dwarfRegister)
            {
                case DwarfRegister.Rbx: it->Registers.Rbx = slot; break;
                case DwarfRegister.Rbp: it->Registers.Rbp = slot; break;
                case DwarfRegister.R12: it->Registers.R12 = slot; break;
                case DwarfRegister.R13: it->Registers.R13 = slot; break;
                case DwarfRegister.R14: it->Registers.R14 = slot; break;
                case DwarfRegister.R15: it->Registers.R15 = slot; break;
                default: break;                                     // caller-saved: not preserved across frames
            }
        }

        // ---- EH clause enumeration ----

        [RuntimeExport("RhpEHEnumInitFromStackFrameIterator")]
        private static bool EhEnumInit(Iterator* it, MethodRegionInfo* region, EhEnumState* state)
        {
            byte* p = (byte*)it->MainLsda;
            byte flags = *p++;
            if ((flags & HasAssociatedData) != 0)
                p += sizeof(int);
            if ((flags & HasEhInfo) == 0)
                return false;

            region->HotStart = it->MethodStart;
            region->HotSize = ulong.MaxValue / 2;               // no hot/cold splitting in kernel images
            region->ColdStart = 0;
            region->ColdSize = 0;

            state->MethodStart = it->MethodStart;
            state->Cursor = p + *(int*)p;
            state->Clause = 0;
            state->ClauseCount = ReadUnsigned(ref state->Cursor);
            return true;
        }

        [RuntimeExport("RhpEHEnumNext")]
        private static bool EhEnumNext(EhEnumState* state, EhClause* clause)
        {
            if (state->Clause >= state->ClauseCount)
                return false;
            state->Clause++;

            clause->TryStartOffset = ReadUnsigned(ref state->Cursor);
            uint endDeltaAndKind = ReadUnsigned(ref state->Cursor);
            clause->Kind = (int)(endDeltaAndKind & 0x3);
            clause->TryEndOffset = clause->TryStartOffset + (endDeltaAndKind >> 2);
            if (Trace)
            {
                Log.Write("[eh]   clause kind=");
                Log.WriteDecimal((ulong)clause->Kind);
                Log.Write(" try=[");
                Log.WriteHex(clause->TryStartOffset);
                Log.Write(", ");
                Log.WriteHex(clause->TryEndOffset);
                Log.WriteLine(")");
            }
            clause->FilterAddress = 0;
            clause->TargetType = 0;
            switch (clause->Kind)
            {
                case 0:                                             // typed catch: handler offset, then relative pointer to the type
                    clause->HandlerAddress = state->MethodStart + ReadUnsigned(ref state->Cursor);
                    byte* typeField = state->Cursor;
                    clause->TargetType = (ulong)(typeField + *(int*)typeField);
                    state->Cursor += sizeof(int);
                    break;
                case 1:                                             // fault/finally
                    clause->HandlerAddress = state->MethodStart + ReadUnsigned(ref state->Cursor);
                    break;
                case 2:                                             // filter: handler, then filter funclet
                    clause->HandlerAddress = state->MethodStart + ReadUnsigned(ref state->Cursor);
                    clause->FilterAddress = state->MethodStart + ReadUnsigned(ref state->Cursor);
                    break;
                default:
                    Panic.Halt("unknown EH clause kind");
                    break;
            }
            return true;
        }

        /// <summary>NativeFormat variable-length unsigned integer (NativePrimitiveDecoder::ReadUnsigned).</summary>
        private static uint ReadUnsigned(ref byte* p)
        {
            uint value = p[0];
            if ((value & 1) == 0)
            {
                p += 1;
                return value >> 1;
            }
            if ((value & 2) == 0)
            {
                value = (value >> 2) | ((uint)p[1] << 6);
                p += 2;
                return value;
            }
            if ((value & 4) == 0)
            {
                value = (value >> 3) | ((uint)p[1] << 5) | ((uint)p[2] << 13);
                p += 3;
                return value;
            }
            if ((value & 8) == 0)
            {
                value = (value >> 4) | ((uint)p[1] << 4) | ((uint)p[2] << 12) | ((uint)p[3] << 20);
                p += 4;
                return value;
            }
            value = *(uint*)(p + 1);
            p += 5;
            return value;
        }
    }
}
