namespace OsNet.Kernel.Runtime.Unwinding
{
    /// <summary>DWARF register numbers for x86_64 (System V psABI), as used in call frame information.</summary>
    internal static class DwarfRegister
    {
        public const int Rbx = 3;
        public const int Rbp = 6;
        public const int Rsp = 7;
        public const int R12 = 12;
        public const int R13 = 13;
        public const int R14 = 14;
        public const int R15 = 15;
        public const int ReturnAddress = 16;
        public const int Count = 17;
    }

    /// <summary>One row of the CFI table: how to find the caller's registers at a given code address.</summary>
    internal unsafe struct UnwindRow
    {
        public int CfaRegister;
        public long CfaOffset;
        /// <summary>Bit n set: register n was saved at <c>CFA + SavedOffsets[n]</c>.</summary>
        public uint SavedMask;
        public fixed long SavedOffsets[DwarfRegister.Count];

        public bool IsSaved(int register) => (SavedMask & (1u << register)) != 0;
    }

    /// <summary>
    /// A parsed FDE: the code range it covers, its LSDA, and where its CFI programs are. For JIT-compiled code
    /// the unwind program is the JIT's own CFI codes (<see cref="JitCfi"/>) instead of DWARF instructions.
    /// </summary>
    internal unsafe struct FrameDescription
    {
        public ulong PcBegin;
        public ulong PcEnd;
        /// <summary>Language-specific data (ILC's unwind block); 0 when the code has none (assembly stubs).</summary>
        public ulong Lsda;
        public byte* CieInstructions;
        public byte* CieInstructionsEnd;
        public byte* Instructions;
        public byte* InstructionsEnd;
        public ulong CodeAlignment;
        public long DataAlignment;
        public int ReturnAddressRegister;
        /// <summary>RyuJIT CFI_CODE records (cfi.h) when not null; then the DWARF fields are unused.</summary>
        public JitCfiCode* JitCfi;
        public int JitCfiCount;
        /// <summary>The JIT-compiled method's handle in Execution.JitFrames (1-based); 0 for ILC-compiled code.</summary>
        public int JitMethod;
        /// <summary>
        /// The JIT-compiled method's GC info (RyuJIT's gcinfoencoder format, shared by its funclets), for precise stack
        /// roots; null for ILC-compiled code.
        /// </summary>
        public byte* GcInfo;
    }

    /// <summary>RyuJIT's CFI_CODE (src/coreclr/inc/cfi.h): one unwind step at a code offset of its function or funclet.</summary>
    internal struct JitCfiCode
    {
        public const byte AdjustCfaOffset = 0;
        public const byte DefCfaRegister = 1;
        public const byte RelOffset = 2;
        public const byte DefCfa = 3;

        public byte CodeOffset;
        public byte Opcode;
        public short DwarfRegister;
        public int Offset;
    }

    /// <summary>
    /// Parser for <c>.eh_frame</c> (CIE/FDE records, pointer encodings) and interpreter for the CFI programs
    /// they contain.
    /// </summary>
    /// <remarks>
    /// Pure logic over memory, shared with the host unit tests. Covers what ILC and clang emit for x86_64:
    /// augmentations z/L/R/P/S, pointer encodings absptr/udata4/sdata4/sdata8 with pcrel, and the CFA,
    /// offset, remember/restore and advance opcodes. Anything else is reported as malformed rather than
    /// guessed.
    /// </remarks>
    internal static unsafe class CallFrameInfo
    {
        private const byte EncodingOmit = 0xFF;
        private const byte EncodingFormatMask = 0x0F;
        private const byte EncodingApplicationMask = 0x70;
        private const byte EncodingAbsPtr = 0x00;
        private const byte EncodingUData4 = 0x03;
        private const byte EncodingUData8 = 0x04;
        private const byte EncodingSData4 = 0x0B;
        private const byte EncodingSData8 = 0x0C;
        private const byte EncodingPcRel = 0x10;

        private const int MaxRememberedStates = 4;

        /// <summary>Visits every FDE in <c>[start, end)</c>; returns false on a malformed record.</summary>
        public static bool ForEachFde(byte* start, byte* end, delegate*<FrameDescription*, void*, void> visit, void* context)
        {
            byte* record = start;
            while (record + 4 <= end)
            {
                uint length = *(uint*)record;
                if (length == 0)
                    break;                              // terminator
                if (length == 0xFFFF_FFFF)
                    return false;                       // 64-bit DWARF: never emitted for x86_64 code here
                byte* body = record + 4;
                byte* next = body + length;
                if (next > end)
                    return false;

                uint cieOffset = *(uint*)body;
                if (cieOffset != 0)
                {
                    FrameDescription fde;
                    if (!ParseFde(body, next, &fde))
                        return false;
                    visit(&fde, context);
                }
                record = next;
            }
            return true;
        }

        /// <summary>Parses the FDE whose body (after the length field) starts at <paramref name="body"/>.</summary>
        public static bool ParseFde(byte* body, byte* end, FrameDescription* fde)
        {
            // The CIE pointer is the distance from its own field back to the CIE record (its length field).
            byte* cieRecord = body - *(uint*)body;
            byte* cieBody = cieRecord + 4;
            byte* cieEnd = cieBody + *(uint*)cieRecord;
            byte* p = cieBody + 4;                      // skip CIE id
            byte version = *p++;
            byte* augmentation = p;
            while (*p != 0)
                p++;
            p++;

            ulong codeAlignment = ReadUleb(ref p);
            long dataAlignment = ReadSleb(ref p);
            int returnRegister = version == 1 ? *p++ : (int)ReadUleb(ref p);

            byte fdeEncoding = EncodingAbsPtr;
            byte lsdaEncoding = EncodingOmit;
            if (*augmentation == (byte)'z')
            {
                ulong augmentationLength = ReadUleb(ref p);
                byte* augmentationEnd = p + augmentationLength;
                for (byte* a = augmentation + 1; *a != 0; a++)
                {
                    switch (*a)
                    {
                        case (byte)'L': lsdaEncoding = *p++; break;
                        case (byte)'R': fdeEncoding = *p++; break;
                        case (byte)'P':
                            byte personalityEncoding = *p++;
                            ReadEncoded(ref p, personalityEncoding);
                            break;
                        case (byte)'S': break;
                        default: return false;
                    }
                }
                p = augmentationEnd;
            }
            else if (*augmentation != 0)
            {
                return false;
            }

            fde->CieInstructions = p;
            fde->CieInstructionsEnd = cieEnd;
            fde->CodeAlignment = codeAlignment;
            fde->DataAlignment = dataAlignment;
            fde->ReturnAddressRegister = returnRegister;

            byte* q = body + 4;
            fde->PcBegin = ReadEncoded(ref q, fdeEncoding);
            fde->PcEnd = fde->PcBegin + ReadEncoded(ref q, (byte)(fdeEncoding & EncodingFormatMask));
            fde->Lsda = 0;
            if (*augmentation == (byte)'z')
            {
                ulong augmentationLength = ReadUleb(ref q);
                byte* augmentationEnd = q + augmentationLength;
                if (lsdaEncoding != EncodingOmit)
                    fde->Lsda = ReadEncoded(ref q, lsdaEncoding);
                q = augmentationEnd;
            }
            fde->Instructions = q;
            fde->InstructionsEnd = end;
            return true;
        }

        /// <summary>Runs the CIE and FDE programs up to (and including rows at) <paramref name="pc"/>.</summary>
        public static bool ComputeRow(FrameDescription* fde, ulong pc, UnwindRow* row)
        {
            *row = default;
            if (fde->JitCfi != null)
                return ComputeJitRow(fde, pc, row);
            row->CfaRegister = DwarfRegister.Rsp;
            UnwindRow initial;
            ulong location = fde->PcBegin;
            if (!Execute(fde, fde->CieInstructions, fde->CieInstructionsEnd, ulong.MaxValue, ref location, row, null))
                return false;
            initial = *row;
            location = fde->PcBegin;
            return Execute(fde, fde->Instructions, fde->InstructionsEnd, pc, ref location, row, &initial);
        }

        /// <summary>
        /// Interprets RyuJIT CFI codes as ILC's DwarfFde.CfiCodeToInstructions translates them: entry state CFA =
        /// RSP + 8 with the return address at CFA - 8; a code applies from its code offset on; CFI_REL_OFFSET
        /// offsets count from the CFA's base, so the slot is at CFA + (offset - CFA offset).
        /// </summary>
        private static bool ComputeJitRow(FrameDescription* fde, ulong pc, UnwindRow* row)
        {
            row->CfaRegister = DwarfRegister.Rsp;
            row->CfaOffset = 8;
            if (!Save(row, DwarfRegister.ReturnAddress, -8))
                return false;
            ulong offset = pc - fde->PcBegin;
            byte codeOffset = 0;
            for (int i = 0; i < fde->JitCfiCount; i++)
            {
                JitCfiCode* code = &fde->JitCfi[i];
                if (code->CodeOffset > codeOffset)
                    codeOffset = code->CodeOffset;
                if (codeOffset > offset)
                    break;
                switch (code->Opcode)
                {
                    case JitCfiCode.AdjustCfaOffset:
                        row->CfaOffset += code->Offset;
                        break;
                    case JitCfiCode.DefCfaRegister:
                        row->CfaRegister = code->DwarfRegister;
                        break;
                    case JitCfiCode.RelOffset:
                        if (!Save(row, code->DwarfRegister, code->Offset - row->CfaOffset))
                            return false;
                        break;
                    case JitCfiCode.DefCfa:
                        row->CfaRegister = code->DwarfRegister;
                        row->CfaOffset = code->Offset;
                        break;
                    default:
                        return false;
                }
            }
            return true;
        }

        private static bool Execute(FrameDescription* fde, byte* p, byte* end, ulong pc, ref ulong location, UnwindRow* row, UnwindRow* initial)
        {
            UnwindRow* remembered = stackalloc UnwindRow[MaxRememberedStates];
            int rememberedCount = 0;

            while (p < end)
            {
                byte op = *p++;
                int high = op >> 6;
                int low = op & 0x3F;
                if (high == 1)                                       // DW_CFA_advance_loc
                {
                    if (!Advance(ref location, (ulong)low * fde->CodeAlignment, pc))
                        return true;
                    continue;
                }
                if (high == 2)                                       // DW_CFA_offset
                {
                    if (!Save(row, low, (long)ReadUleb(ref p) * fde->DataAlignment))
                        return false;
                    continue;
                }
                if (high == 3)                                       // DW_CFA_restore
                {
                    if (!Restore(row, initial, low))
                        return false;
                    continue;
                }

                switch (op)
                {
                    case 0x00: break;                                // DW_CFA_nop
                    case 0x02:                                       // DW_CFA_advance_loc1
                        if (!Advance(ref location, *p++ * fde->CodeAlignment, pc)) return true;
                        break;
                    case 0x03:                                       // DW_CFA_advance_loc2
                        ulong delta2 = *(ushort*)p; p += 2;
                        if (!Advance(ref location, delta2 * fde->CodeAlignment, pc)) return true;
                        break;
                    case 0x04:                                       // DW_CFA_advance_loc4
                        ulong delta4 = *(uint*)p; p += 4;
                        if (!Advance(ref location, delta4 * fde->CodeAlignment, pc)) return true;
                        break;
                    case 0x05:                                       // DW_CFA_offset_extended
                        int register5 = (int)ReadUleb(ref p);
                        if (!Save(row, register5, (long)ReadUleb(ref p) * fde->DataAlignment)) return false;
                        break;
                    case 0x06:                                       // DW_CFA_restore_extended
                        if (!Restore(row, initial, (int)ReadUleb(ref p))) return false;
                        break;
                    case 0x07:                                       // DW_CFA_undefined
                    case 0x08:                                       // DW_CFA_same_value
                        int register8 = (int)ReadUleb(ref p);
                        if (register8 < DwarfRegister.Count)
                            row->SavedMask &= ~(1u << register8);
                        break;
                    case 0x0A:                                       // DW_CFA_remember_state
                        if (rememberedCount == MaxRememberedStates) return false;
                        remembered[rememberedCount++] = *row;
                        break;
                    case 0x0B:                                       // DW_CFA_restore_state
                        if (rememberedCount == 0) return false;
                        *row = remembered[--rememberedCount];        // whole row, CFA rule included (as LLVM libunwind)
                        break;
                    case 0x0C:                                       // DW_CFA_def_cfa
                        row->CfaRegister = (int)ReadUleb(ref p);
                        row->CfaOffset = (long)ReadUleb(ref p);
                        break;
                    case 0x0D:                                       // DW_CFA_def_cfa_register
                        row->CfaRegister = (int)ReadUleb(ref p);
                        break;
                    case 0x0E:                                       // DW_CFA_def_cfa_offset
                        row->CfaOffset = (long)ReadUleb(ref p);
                        break;
                    case 0x11:                                       // DW_CFA_offset_extended_sf
                        int register11 = (int)ReadUleb(ref p);
                        if (!Save(row, register11, ReadSleb(ref p) * fde->DataAlignment)) return false;
                        break;
                    case 0x12:                                       // DW_CFA_def_cfa_sf
                        row->CfaRegister = (int)ReadUleb(ref p);
                        row->CfaOffset = ReadSleb(ref p) * fde->DataAlignment;
                        break;
                    case 0x13:                                       // DW_CFA_def_cfa_offset_sf
                        row->CfaOffset = ReadSleb(ref p) * fde->DataAlignment;
                        break;
                    case 0x2E:                                       // DW_CFA_GNU_args_size
                        ReadUleb(ref p);
                        break;
                    default:
                        return false;                                // register rules, expressions: not emitted by ILC/clang here
                }
            }
            return true;
        }

        /// <returns>False once the next row starts beyond <paramref name="pc"/>: the current row applies.</returns>
        private static bool Advance(ref ulong location, ulong delta, ulong pc)
        {
            if (location + delta > pc)
                return false;
            location += delta;
            return true;
        }

        private static bool Save(UnwindRow* row, int register, long offset)
        {
            if (register >= DwarfRegister.Count)
                return true;                                         // vector registers: not needed to unwind
            row->SavedMask |= 1u << register;
            row->SavedOffsets[register] = offset;
            return true;
        }

        private static bool Restore(UnwindRow* row, UnwindRow* initial, int register)
        {
            if (register >= DwarfRegister.Count)
                return true;
            if (initial == null)
                return false;
            uint bit = 1u << register;
            row->SavedMask = (row->SavedMask & ~bit) | (initial->SavedMask & bit);
            row->SavedOffsets[register] = initial->SavedOffsets[register];
            return true;
        }

        private static ulong ReadEncoded(ref byte* p, byte encoding)
        {
            if (encoding == EncodingOmit)
                return 0;
            byte* field = p;
            ulong value;
            switch (encoding & EncodingFormatMask)
            {
                case EncodingAbsPtr:
                case EncodingUData8: value = *(ulong*)p; p += 8; break;
                case EncodingSData8: value = (ulong)*(long*)p; p += 8; break;
                case EncodingUData4: value = *(uint*)p; p += 4; break;
                case EncodingSData4: value = (ulong)(long)*(int*)p; p += 4; break;
                default: value = 0; break;                           // unsupported format; callers treat 0 as absent
            }
            if (value != 0 && (encoding & EncodingApplicationMask) == EncodingPcRel)
                value += (ulong)field;
            return value;
        }

        public static ulong ReadUleb(ref byte* p)
        {
            ulong result = 0;
            int shift = 0;
            byte b;
            do
            {
                b = *p++;
                result |= (ulong)(b & 0x7F) << shift;
                shift += 7;
            } while ((b & 0x80) != 0);
            return result;
        }

        public static long ReadSleb(ref byte* p)
        {
            long result = 0;
            int shift = 0;
            byte b;
            do
            {
                b = *p++;
                result |= (long)(b & 0x7F) << shift;
                shift += 7;
            } while ((b & 0x80) != 0);
            if (shift < 64 && (b & 0x40) != 0)
                result |= -1L << shift;
            return result;
        }
    }
}
