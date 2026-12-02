using System;
using System.Collections.Generic;
using System.Numerics;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Amd.Shaders;

namespace OsNet.Drivers.Amd
{
    /// <summary>
    /// The model's shader core (GPU-Device-Plan.md R7, R9): a dispatch runs its workgroups one at a time, each workgroup's
    /// waves in turn up to each <c>s_barrier</c>, through an interpreter of the RDNA 3 instructions R7's hand kernel and
    /// RADV's code for vkcompute's pipelines use, decoded by the same generated encodings the assembler writes with
    /// (<see cref="Rdna3"/>). A wave starts as GFX11 hands it over, from the SH registers the queue set: user SGPRs from
    /// <c>COMPUTE_USER_DATA_*</c>, then the workgroup's X, Y and Z ids as <c>TGID_*_EN</c> ask, the thread ids packed
    /// X|Y|Z by 10 bits in v0, EXEC with its live lanes, a workgroup's LDS of <c>LDS_SIZE</c> 512-byte granules. It checks
    /// the dispatch's setup and computes its results, not the hardware's timing: an instruction, operand or modifier it does
    /// not know is a violation, not a guess.
    /// </summary>
    /// <remarks>
    /// Nothing is allocated per dispatch once its waves and LDS have been made the first time (the backend's tests count
    /// allocations per submission with dispatches in them). Floating point is the CPU's IEEE single precision, which equals
    /// the GPU's for the additions the census's compute code does on normal numbers; denormal modes (RSRC1's FLOAT_MODE) are
    /// not modelled.
    /// </remarks>
    public unsafe partial class SimulatedGpu
    {
        private const int MaxInstructions = 4_000_000;

        /// <summary>A wave's registers: SGPRs (VCC at 106-107, M0 at 125, EXEC at 126-127), SCC, VGPRs lane-major.</summary>
        private sealed class Wave
        {
            public readonly uint[] S = new uint[128];
            public uint[] V = [];
            public int Lanes;
            public bool Scc;
            public ulong Pc;
            public bool Done;
            public bool AtBarrier;
            public int Executed;

            public ulong Exec
            {
                get => S[126] | (ulong)S[127] << 32;
                set
                {
                    S[126] = (uint)value;
                    S[127] = (uint)(value >> 32);
                }
            }

            public ulong Vcc
            {
                get => S[106] | (ulong)S[107] << 32;
                set
                {
                    S[106] = (uint)value;
                    S[107] = (uint)(value >> 32);
                }
            }

            public ref uint Vgpr(uint register, int lane) => ref V[register * (uint)Lanes + (uint)lane];
        }

        private enum Op : byte
        {
            None,
            SEndpgm, SNoOp, SBranch, SCbranchExecz, SCbranchScc0, SCbranchScc1, SBarrier,
            SMovkI32, SMovB32, SMovB64, SAndSaveexecB64, SNotB64,
            SLshlB32, SLshrB32, SAddU32, SAndB64, SAndNot1B64, SOrB64, SNorB64, SCmpGeU32,
            SLoadB64, SLoadB128, SLoadB256,
            VMovB32,
            VAddNcU32, VSubNcU32, VSubrevNcU32, VLshlrevB32, VLshrrevB32, VAndB32, VMaxI32, VCndmaskB32, VAddF32,
            VBfeU32, VMulLoU32, VMulHiI32, VLshlAddU32, VAddLshlU32, VLshlOrB32, VAdd3U32, VMax3I32,
            VCmpLeU32, VCmpLtI32, VCmpGtU32, VCmpLtU32, VCmpxGtU32, VCmpxLeU32, VCmpxEqI32,
            BufferLoadB32, BufferStoreB32, GlobalLoadB32, GlobalStoreB32,
            DsStoreB32, DsLoadB32, DsLoad2AddrB32, DsLoad2AddrStride64B32,
        }

        private enum Form : byte
        {
            Sopp, Sopk, Sop1, Sop2, Sopc, Smem, Vop1, Vop2, Vop3, Vopc, Vop3c, Mubuf, Global, Ds,
        }

        /// <summary>The decoder: per identifier mask, the instructions by their identifier bits.</summary>
        private static readonly (ulong Mask, Form Form, Dictionary<ulong, Op> Ops)[] s_decoder = Decoder();

        private static (ulong, Form, Dictionary<ulong, Op>)[] Decoder()
        {
            var forms = new List<(ulong Mask, Form Form, Dictionary<ulong, Op> Ops)>();
            void Add(ulong mask, Form form, ulong bits, Op op)
            {
                int i = forms.FindIndex(f => f.Mask == mask && f.Form == form);
                if (i < 0)
                {
                    forms.Add((mask, form, []));
                    i = forms.Count - 1;
                }
                forms[i].Ops.Add(bits, op);
            }
            ulong sopp = Rdna3.ENC_SOPP.IdentifierMask;
            Add(sopp, Form.Sopp, Rdna3.S_ENDPGM_Bits, Op.SEndpgm);
            foreach (ulong bits in (ReadOnlySpan<ulong>)[Rdna3.S_NOP_Bits, Rdna3.S_WAITCNT_Bits, Rdna3.S_WAITCNT_DEPCTR_Bits, Rdna3.S_DELAY_ALU_Bits,
                         Rdna3.S_CLAUSE_Bits, Rdna3.S_SET_INST_PREFETCH_DISTANCE_Bits])
                Add(sopp, Form.Sopp, bits, Op.SNoOp);
            Add(sopp, Form.Sopp, Rdna3.S_BRANCH_Bits, Op.SBranch);
            Add(sopp, Form.Sopp, Rdna3.S_CBRANCH_EXECZ_Bits, Op.SCbranchExecz);
            Add(sopp, Form.Sopp, Rdna3.S_CBRANCH_SCC0_Bits, Op.SCbranchScc0);
            Add(sopp, Form.Sopp, Rdna3.S_CBRANCH_SCC1_Bits, Op.SCbranchScc1);
            Add(sopp, Form.Sopp, Rdna3.S_BARRIER_Bits, Op.SBarrier);
            Add(Rdna3.ENC_SOPK.IdentifierMask, Form.Sopk, Rdna3.S_MOVK_I32_Bits, Op.SMovkI32);
            ulong sop1 = Rdna3.ENC_SOP1.IdentifierMask;
            Add(sop1, Form.Sop1, Rdna3.S_MOV_B32_Bits, Op.SMovB32);
            Add(sop1, Form.Sop1, Rdna3.S_MOV_B64_Bits, Op.SMovB64);
            Add(sop1, Form.Sop1, Rdna3.S_AND_SAVEEXEC_B64_Bits, Op.SAndSaveexecB64);
            Add(sop1, Form.Sop1, Rdna3.S_NOT_B64_Bits, Op.SNotB64);
            ulong sop2 = Rdna3.ENC_SOP2.IdentifierMask;
            Add(sop2, Form.Sop2, Rdna3.S_LSHL_B32_Bits, Op.SLshlB32);
            Add(sop2, Form.Sop2, Rdna3.S_LSHR_B32_Bits, Op.SLshrB32);
            Add(sop2, Form.Sop2, Rdna3.S_ADD_U32_Bits, Op.SAddU32);
            Add(sop2, Form.Sop2, Rdna3.S_AND_B64_Bits, Op.SAndB64);
            Add(sop2, Form.Sop2, Rdna3.S_AND_NOT1_B64_Bits, Op.SAndNot1B64);
            Add(sop2, Form.Sop2, Rdna3.S_OR_B64_Bits, Op.SOrB64);
            Add(sop2, Form.Sop2, Rdna3.S_NOR_B64_Bits, Op.SNorB64);
            Add(Rdna3.ENC_SOPC.IdentifierMask, Form.Sopc, Rdna3.S_CMP_GE_U32_Bits, Op.SCmpGeU32);
            ulong smem = Rdna3.ENC_SMEM.IdentifierMask;
            Add(smem, Form.Smem, Rdna3.S_LOAD_B64_Bits, Op.SLoadB64);
            Add(smem, Form.Smem, Rdna3.S_LOAD_B128_Bits, Op.SLoadB128);
            Add(smem, Form.Smem, Rdna3.S_LOAD_B256_Bits, Op.SLoadB256);
            Add(Rdna3.ENC_VOP1.IdentifierMask, Form.Vop1, Rdna3.V_MOV_B32_Bits, Op.VMovB32);
            ulong vop2 = Rdna3.ENC_VOP2.IdentifierMask;
            Add(vop2, Form.Vop2, Rdna3.V_ADD_NC_U32_Bits, Op.VAddNcU32);
            Add(vop2, Form.Vop2, Rdna3.V_SUB_NC_U32_Bits, Op.VSubNcU32);
            Add(vop2, Form.Vop2, Rdna3.V_SUBREV_NC_U32_Bits, Op.VSubrevNcU32);
            Add(vop2, Form.Vop2, Rdna3.V_LSHLREV_B32_Bits, Op.VLshlrevB32);
            Add(vop2, Form.Vop2, Rdna3.V_LSHRREV_B32_Bits, Op.VLshrrevB32);
            Add(vop2, Form.Vop2, Rdna3.V_AND_B32_Bits, Op.VAndB32);
            Add(vop2, Form.Vop2, Rdna3.V_MAX_I32_Bits, Op.VMaxI32);
            Add(vop2, Form.Vop2, Rdna3.V_CNDMASK_B32_Bits, Op.VCndmaskB32);
            Add(vop2, Form.Vop2, Rdna3.V_ADD_F32_Bits, Op.VAddF32);
            ulong vop3 = Rdna3.ENC_VOP3.IdentifierMask;
            Add(vop3, Form.Vop3, Rdna3.V_BFE_U32_Bits, Op.VBfeU32);
            Add(vop3, Form.Vop3, Rdna3.V_MUL_LO_U32_Bits, Op.VMulLoU32);
            Add(vop3, Form.Vop3, Rdna3.V_MUL_HI_I32_Bits, Op.VMulHiI32);
            Add(vop3, Form.Vop3, Rdna3.V_LSHL_ADD_U32_Bits, Op.VLshlAddU32);
            Add(vop3, Form.Vop3, Rdna3.V_ADD_LSHL_U32_Bits, Op.VAddLshlU32);
            Add(vop3, Form.Vop3, Rdna3.V_LSHL_OR_B32_Bits, Op.VLshlOrB32);
            Add(vop3, Form.Vop3, Rdna3.V_ADD3_U32_Bits, Op.VAdd3U32);
            Add(vop3, Form.Vop3, Rdna3.V_MAX3_I32_Bits, Op.VMax3I32);
            Add(vop3, Form.Vop3c, Rdna3.V_CMP_LE_U32_ENC_VOP3_Bits, Op.VCmpLeU32);
            Add(vop3, Form.Vop3c, Rdna3.V_CMP_LT_I32_ENC_VOP3_Bits, Op.VCmpLtI32);
            Add(vop3, Form.Vop3c, Rdna3.V_CMP_GT_U32_ENC_VOP3_Bits, Op.VCmpGtU32);
            Add(vop3, Form.Vop3c, Rdna3.V_CMP_LT_U32_ENC_VOP3_Bits, Op.VCmpLtU32);
            ulong vopc = Rdna3.ENC_VOPC.IdentifierMask;
            Add(vopc, Form.Vopc, Rdna3.V_CMP_LE_U32_Bits, Op.VCmpLeU32);
            Add(vopc, Form.Vopc, Rdna3.V_CMP_LT_I32_Bits, Op.VCmpLtI32);
            Add(vopc, Form.Vopc, Rdna3.V_CMP_GT_U32_Bits, Op.VCmpGtU32);
            Add(vopc, Form.Vopc, Rdna3.V_CMP_LT_U32_Bits, Op.VCmpLtU32);
            Add(vopc, Form.Vopc, Rdna3.V_CMPX_GT_U32_Bits, Op.VCmpxGtU32);
            Add(vopc, Form.Vopc, Rdna3.V_CMPX_LE_U32_Bits, Op.VCmpxLeU32);
            Add(vopc, Form.Vopc, Rdna3.V_CMPX_EQ_I32_Bits, Op.VCmpxEqI32);
            ulong mubuf = Rdna3.ENC_MUBUF.IdentifierMask;
            Add(mubuf, Form.Mubuf, Rdna3.BUFFER_LOAD_B32_Bits, Op.BufferLoadB32);
            Add(mubuf, Form.Mubuf, Rdna3.BUFFER_STORE_B32_Bits, Op.BufferStoreB32);
            ulong global = Rdna3.ENC_FLAT_GLOBAL.IdentifierMask;
            Add(global, Form.Global, Rdna3.GLOBAL_LOAD_B32_Bits, Op.GlobalLoadB32);
            Add(global, Form.Global, Rdna3.GLOBAL_STORE_B32_Bits, Op.GlobalStoreB32);
            ulong ds = Rdna3.ENC_DS.IdentifierMask;
            Add(ds, Form.Ds, Rdna3.DS_STORE_B32_Bits, Op.DsStoreB32);
            Add(ds, Form.Ds, Rdna3.DS_LOAD_B32_Bits, Op.DsLoadB32);
            Add(ds, Form.Ds, Rdna3.DS_LOAD_2ADDR_B32_Bits, Op.DsLoad2AddrB32);
            Add(ds, Form.Ds, Rdna3.DS_LOAD_2ADDR_STRIDE64_B32_Bits, Op.DsLoad2AddrStride64B32);
            return forms.ToArray();
        }

        private readonly List<Wave> _waves = [];
        private byte[] _lds = GC.AllocateArray<byte>(4, pinned: true);
        private int _ldsBytes;
        private bool _fault;

        private void Dispatch(uint groupsX, uint groupsY, uint groupsZ, uint initiator)
        {
            GcRegisters gc = Regs.Gc;
            Dispatches++;
            if ((initiator & GcRegisters.COMPUTE_DISPATCH_INITIATOR__COMPUTE_SHADER_EN_MASK) == 0)
            {
                Violations.Add("DISPATCH_DIRECT without COMPUTE_SHADER_EN");
                return;
            }
            ulong code = ((ulong)Sh(gc.COMPUTE_PGM_HI) << 32 | Sh(gc.COMPUTE_PGM_LO)) << 8;
            uint rsrc1 = Sh(gc.COMPUTE_PGM_RSRC1), rsrc2 = Sh(gc.COMPUTE_PGM_RSRC2);
            int lanes = (initiator & GcRegisters.COMPUTE_DISPATCH_INITIATOR__CS_W32_EN_MASK) != 0 ? 32 : 64;
            int vgprs = ((int)Field.Get(rsrc1, GcRegisters.COMPUTE_PGM_RSRC1__VGPRS_MASK, GcRegisters.COMPUTE_PGM_RSRC1__VGPRS__SHIFT) + 1) * (lanes == 64 ? 4 : 8);
            int userSgprs = (int)Field.Get(rsrc2, GcRegisters.COMPUTE_PGM_RSRC2__USER_SGPR_MASK, GcRegisters.COMPUTE_PGM_RSRC2__USER_SGPR__SHIFT);
            bool groupX = (rsrc2 & GcRegisters.COMPUTE_PGM_RSRC2__TGID_X_EN_MASK) != 0, groupY = (rsrc2 & GcRegisters.COMPUTE_PGM_RSRC2__TGID_Y_EN_MASK) != 0,
                groupZ = (rsrc2 & GcRegisters.COMPUTE_PGM_RSRC2__TGID_Z_EN_MASK) != 0;
            // LDS_SIZE counts 512-byte granules on GFX7 and later (RADV: the shader config's lds_size over lds_encode_granularity).
            _ldsBytes = (int)Field.Get(rsrc2, GcRegisters.COMPUTE_PGM_RSRC2__LDS_SIZE_MASK, GcRegisters.COMPUTE_PGM_RSRC2__LDS_SIZE__SHIFT) * 512;
            if ((rsrc2 & (GcRegisters.COMPUTE_PGM_RSRC2__SCRATCH_EN_MASK | GcRegisters.COMPUTE_PGM_RSRC2__TG_SIZE_EN_MASK)) != 0)
            {
                Violations.Add($"COMPUTE_PGM_RSRC2 0x{rsrc2:x8}: scratch or the workgroup-size SGPR is not modelled");
                return;
            }
            uint tx = Sh(gc.COMPUTE_NUM_THREAD_X) & GcRegisters.COMPUTE_NUM_THREAD_X__NUM_THREAD_FULL_MASK;
            uint ty = Math.Max(Sh(gc.COMPUTE_NUM_THREAD_Y) & 0xFFFF, 1), tz = Math.Max(Sh(gc.COMPUTE_NUM_THREAD_Z) & 0xFFFF, 1);
            uint threads = tx * ty * tz;
            if (threads == 0 || threads > 1024)
            {
                Violations.Add($"a workgroup of {tx}×{ty}×{tz} threads");
                return;
            }
            int waveCount = (int)((threads + (uint)lanes - 1) / (uint)lanes);
            while (_waves.Count < waveCount)
                _waves.Add(new Wave());
            if (_lds.Length < Math.Max(_ldsBytes, 4))
                _lds = GC.AllocateArray<byte>(Math.Max(_ldsBytes, 4), pinned: true);
            _fault = false;
            for (uint gz = 0; gz < groupsZ; gz++)
            {
                for (uint gy = 0; gy < groupsY; gy++)
                {
                    for (uint gx = 0; gx < groupsX; gx++)
                    {
                        for (int i = 0; i < waveCount; i++)
                        {
                            Wave w = _waves[i];
                            w.Lanes = lanes;
                            if (w.V.Length < vgprs * lanes)
                                w.V = new uint[vgprs * lanes];
                            Array.Clear(w.S);
                            Array.Clear(w.V);
                            w.Scc = false;
                            w.Done = w.AtBarrier = false;
                            w.Executed = 0;
                            w.Pc = code;
                            for (int s = 0; s < userSgprs; s++)
                                w.S[s] = Sh(gc.COMPUTE_USER_DATA_(s));
                            int next = userSgprs;
                            if (groupX)
                                w.S[next++] = gx;
                            if (groupY)
                                w.S[next++] = gy;
                            if (groupZ)
                                w.S[next] = gz;
                            ulong exec = 0;
                            for (int lane = 0; lane < lanes; lane++)
                            {
                                uint t = (uint)(i * lanes + lane);
                                if (t >= threads)
                                    continue;
                                exec |= 1UL << lane;
                                w.Vgpr(0, lane) = t % tx | (t / tx % ty) << 10 | t / (tx * ty) << 20;
                            }
                            w.Exec = exec;
                        }
                        Array.Clear(_lds, 0, _ldsBytes);
                        if (!RunWorkgroup(waveCount))
                            return;
                    }
                }
            }
        }

        /// <summary>Runs a workgroup's waves in turn, each up to its next <c>s_barrier</c>, until all end; false after a violation.</summary>
        private bool RunWorkgroup(int waveCount)
        {
            while (true)
            {
                int running = 0;
                for (int i = 0; i < waveCount; i++)
                {
                    Wave w = _waves[i];
                    if (w.Done)
                        continue;
                    w.AtBarrier = false;
                    Run(w);
                    if (_fault)
                        return false;
                    running += w.Done ? 0 : 1;
                }
                if (running == 0)
                    return true;
            }
        }

        /// <summary>Runs <paramref name="w"/> until it ends, reaches a barrier, or does something the model does not know.</summary>
        private void Run(Wave w)
        {
            while (!w.Done && !w.AtBarrier && !_fault)
            {
                if (++w.Executed > MaxInstructions)
                {
                    Fault($"a wave ran {MaxInstructions} instructions without s_endpgm");
                    return;
                }
                ulong pc = w.Pc;
                ulong word = ReadGpu32(pc) | (ulong)ReadGpu32(pc + 4) << 32;
                Execute(w, word, pc);
            }
        }

        private void Fault(string violation)
        {
            Violations.Add(violation);
            _fault = true;
        }

        private static bool Decode(ulong word, out Form form, out Op op)
        {
            foreach ((ulong mask, Form f, Dictionary<ulong, Op> ops) in s_decoder)
            {
                // A 32-bit encoding's identifier lies in the low dword: the next instruction's bits must not count.
                if (ops.TryGetValue(word & mask, out op))
                {
                    form = f;
                    return true;
                }
            }
            form = default;
            op = Op.None;
            return false;
        }

        /// <summary>One instruction; moves the wave's program counter past it, or to its branch target.</summary>
        private void Execute(Wave w, ulong word, ulong pc)
        {
            if (!Decode(word, out Form form, out Op op))
            {
                Fault($"instruction 0x{word:x16} at 0x{pc:x} is not modelled");
                return;
            }
            switch (form)
            {
                case Form.Sopp:
                    Sopp(w, op, (short)F(word, Rdna3.ENC_SOPP.SIMM16_Mask, Rdna3.ENC_SOPP.SIMM16_Shift), pc);
                    return;
                case Form.Sopk:
                    SetScalar(w, F(word, Rdna3.ENC_SOPK.SDST_Mask, Rdna3.ENC_SOPK.SDST_Shift), (uint)(short)F(word, Rdna3.ENC_SOPK.SIMM16_Mask, Rdna3.ENC_SOPK.SIMM16_Shift));
                    w.Pc = pc + 4;
                    return;
                case Form.Sop1:
                case Form.Sop2:
                case Form.Sopc:
                    Salu(w, op, form, word, pc);
                    return;
                case Form.Smem:
                    Smem(w, op, word);
                    w.Pc = pc + 8;
                    return;
                case Form.Vop1:
                case Form.Vop2:
                case Form.Vopc:
                    Valu32(w, op, form, word, pc);
                    return;
                case Form.Vop3:
                case Form.Vop3c:
                    Vop3(w, op, form, word, pc);
                    return;
                case Form.Mubuf:
                    Mubuf(w, op, word);
                    w.Pc = pc + 8;
                    return;
                case Form.Global:
                    Global(w, op, word);
                    w.Pc = pc + 8;
                    return;
                case Form.Ds:
                    Ds(w, op, word);
                    w.Pc = pc + 8;
                    return;
            }
        }

        private void Sopp(Wave w, Op op, short simm16, ulong pc)
        {
            ulong next = pc + 4, target = (ulong)((long)next + simm16 * 4L);
            switch (op)
            {
                case Op.SEndpgm:
                    w.Done = true;
                    return;
                case Op.SBarrier:
                    w.AtBarrier = true;
                    w.Pc = next;
                    return;
                case Op.SBranch:
                    w.Pc = target;
                    return;
                case Op.SCbranchExecz:
                    w.Pc = w.Exec == 0 ? target : next;
                    return;
                case Op.SCbranchScc0:
                    w.Pc = !w.Scc ? target : next;
                    return;
                case Op.SCbranchScc1:
                    w.Pc = w.Scc ? target : next;
                    return;
                default:
                    w.Pc = next;
                    return;
            }
        }

        private void Salu(Wave w, Op op, Form form, ulong word, ulong pc)
        {
            uint s0, s1 = 0, dst = 0;
            if (form == Form.Sopc)
            {
                s0 = F(word, Rdna3.ENC_SOPC.SSRC0_Mask, Rdna3.ENC_SOPC.SSRC0_Shift);
                s1 = F(word, Rdna3.ENC_SOPC.SSRC1_Mask, Rdna3.ENC_SOPC.SSRC1_Shift);
            }
            else if (form == Form.Sop2)
            {
                s0 = F(word, Rdna3.ENC_SOP2.SSRC0_Mask, Rdna3.ENC_SOP2.SSRC0_Shift);
                s1 = F(word, Rdna3.ENC_SOP2.SSRC1_Mask, Rdna3.ENC_SOP2.SSRC1_Shift);
                dst = F(word, Rdna3.ENC_SOP2.SDST_Mask, Rdna3.ENC_SOP2.SDST_Shift);
            }
            else
            {
                s0 = F(word, Rdna3.ENC_SOP1.SSRC0_Mask, Rdna3.ENC_SOP1.SSRC0_Shift);
                dst = F(word, Rdna3.ENC_SOP1.SDST_Mask, Rdna3.ENC_SOP1.SDST_Shift);
            }
            bool literal = s0 == Rdna3.OPR_SRC.SRC_LITERAL || (form != Form.Sop1 && s1 == Rdna3.OPR_SRC.SRC_LITERAL);
            uint value = (uint)(word >> 32);
            w.Pc = pc + (literal ? 8UL : 4UL);
            switch (op)
            {
                case Op.SMovB32:
                    SetScalar(w, dst, Scalar(w, s0, value));
                    return;
                case Op.SMovB64:
                    SetScalar64(w, dst, Scalar64(w, s0, value));
                    return;
                case Op.SNotB64:
                {
                    ulong d = ~Scalar64(w, s0, value);
                    SetScalar64(w, dst, d);
                    w.Scc = d != 0;
                    return;
                }
                case Op.SAndSaveexecB64:
                {
                    ulong exec = w.Exec, d = Scalar64(w, s0, value) & exec;
                    SetScalar64(w, dst, exec);
                    w.Exec = d;
                    w.Scc = d != 0;
                    return;
                }
                case Op.SLshlB32:
                case Op.SLshrB32:
                {
                    uint a = Scalar(w, s0, value), shift = Scalar(w, s1, value) & 31, d = op == Op.SLshlB32 ? a << (int)shift : a >> (int)shift;
                    SetScalar(w, dst, d);
                    w.Scc = d != 0;
                    return;
                }
                case Op.SAddU32:
                {
                    ulong sum = (ulong)Scalar(w, s0, value) + Scalar(w, s1, value);
                    SetScalar(w, dst, (uint)sum);
                    w.Scc = sum >> 32 != 0;
                    return;
                }
                case Op.SAndB64:
                case Op.SAndNot1B64:
                case Op.SOrB64:
                case Op.SNorB64:
                {
                    ulong a = Scalar64(w, s0, value), b = Scalar64(w, s1, value);
                    ulong d = op switch
                    {
                        Op.SAndB64 => a & b,
                        Op.SAndNot1B64 => a & ~b,
                        Op.SOrB64 => a | b,
                        _ => ~(a | b),
                    };
                    SetScalar64(w, dst, d);
                    w.Scc = d != 0;
                    return;
                }
                case Op.SCmpGeU32:
                    w.Scc = Scalar(w, s0, value) >= Scalar(w, s1, value);
                    return;
                default:
                    Fault($"scalar instruction {op} is not modelled");
                    return;
            }
        }

        /// <summary>A scalar load of 2, 4 or 8 dwords from the 64-bit address in SGPRs SBASE·2, plus the signed 21-bit offset and SOFFSET.</summary>
        private void Smem(Wave w, Op op, ulong word)
        {
            uint sbase = F(word, Rdna3.ENC_SMEM.SBASE_Mask, Rdna3.ENC_SMEM.SBASE_Shift) * 2, sdata = F(word, Rdna3.ENC_SMEM.SDATA_Mask, Rdna3.ENC_SMEM.SDATA_Shift);
            long offset = (long)F(word, Rdna3.ENC_SMEM.OFFSET_Mask, Rdna3.ENC_SMEM.OFFSET_Shift) << 43 >> 43;
            uint soffset = F(word, Rdna3.ENC_SMEM.SOFFSET_Mask, Rdna3.ENC_SMEM.SOFFSET_Shift);
            int dwords = op switch { Op.SLoadB64 => 2, Op.SLoadB128 => 4, _ => 8 };
            ulong address = (ulong)((long)(w.S[sbase] | (ulong)w.S[sbase + 1] << 32) + offset) + Scalar(w, soffset, 0);
            address &= ~3UL;
            for (int k = 0; k < dwords; k++)
                w.S[sdata + k] = ReadGpu32(address + (ulong)k * 4);
        }

        private void Valu32(Wave w, Op op, Form form, ulong word, ulong pc)
        {
            uint src0, v1 = 0, vdst = 0;
            if (form == Form.Vop1)
            {
                src0 = F(word, Rdna3.ENC_VOP1.SRC0_Mask, Rdna3.ENC_VOP1.SRC0_Shift);
                vdst = F(word, Rdna3.ENC_VOP1.VDST_Mask, Rdna3.ENC_VOP1.VDST_Shift);
            }
            else if (form == Form.Vop2)
            {
                src0 = F(word, Rdna3.ENC_VOP2.SRC0_Mask, Rdna3.ENC_VOP2.SRC0_Shift);
                v1 = F(word, Rdna3.ENC_VOP2.VSRC1_Mask, Rdna3.ENC_VOP2.VSRC1_Shift);
                vdst = F(word, Rdna3.ENC_VOP2.VDST_Mask, Rdna3.ENC_VOP2.VDST_Shift);
            }
            else
            {
                src0 = F(word, Rdna3.ENC_VOPC.SRC0_Mask, Rdna3.ENC_VOPC.SRC0_Shift);
                v1 = F(word, Rdna3.ENC_VOPC.VSRC1_Mask, Rdna3.ENC_VOPC.VSRC1_Shift);
            }
            uint literal = (uint)(word >> 32);
            w.Pc = pc + (src0 == Rdna3.OPR_SRC.SRC_LITERAL ? 8UL : 4UL);
            ulong exec = w.Exec;
            if (form == Form.Vopc)
            {
                ulong result = 0;
                for (int lane = 0; lane < w.Lanes; lane++)
                {
                    if ((exec >> lane & 1) != 0 && Compare(op, Source(w, src0, lane, literal), w.Vgpr(v1, lane)))
                        result |= 1UL << lane;
                }
                if (op is Op.VCmpxGtU32 or Op.VCmpxLeU32 or Op.VCmpxEqI32)
                    w.Exec = result;
                else
                    w.Vcc = result;
                return;
            }
            ulong vcc = w.Vcc;
            for (int lane = 0; lane < w.Lanes; lane++)
            {
                if ((exec >> lane & 1) == 0)
                    continue;
                uint a = Source(w, src0, lane, literal), b = form == Form.Vop2 ? w.Vgpr(v1, lane) : 0;
                uint d;
                switch (op)
                {
                    case Op.VMovB32: d = a; break;
                    case Op.VAddNcU32: d = a + b; break;
                    case Op.VSubNcU32: d = a - b; break;
                    case Op.VSubrevNcU32: d = b - a; break;
                    case Op.VLshlrevB32: d = b << (int)(a & 31); break;
                    case Op.VLshrrevB32: d = b >> (int)(a & 31); break;
                    case Op.VAndB32: d = a & b; break;
                    case Op.VMaxI32: d = (uint)Math.Max((int)a, (int)b); break;
                    case Op.VCndmaskB32: d = (vcc >> lane & 1) != 0 ? b : a; break;
                    case Op.VAddF32: d = BitConverter.SingleToUInt32Bits(BitConverter.UInt32BitsToSingle(a) + BitConverter.UInt32BitsToSingle(b)); break;
                    default:
                        Fault($"vector instruction {op} is not modelled in its 32-bit form");
                        return;
                }
                w.Vgpr(vdst, lane) = d;
            }
        }

        private void Vop3(Wave w, Op op, Form form, ulong word, ulong pc)
        {
            if ((word & (Rdna3.ENC_VOP3.ABS_Mask | Rdna3.ENC_VOP3.NEG_Mask | Rdna3.ENC_VOP3.OMOD_Mask | Rdna3.ENC_VOP3.CLAMP_Mask | Rdna3.ENC_VOP3.OP_SEL_Mask)) != 0)
            {
                Fault($"VOP3 modifiers in 0x{word:x16} at 0x{pc:x} are not modelled");
                return;
            }
            uint vdst = F(word, Rdna3.ENC_VOP3.VDST_Mask, Rdna3.ENC_VOP3.VDST_Shift), s0 = F(word, Rdna3.ENC_VOP3.SRC0_Mask, Rdna3.ENC_VOP3.SRC0_Shift),
                s1 = F(word, Rdna3.ENC_VOP3.SRC1_Mask, Rdna3.ENC_VOP3.SRC1_Shift), s2 = F(word, Rdna3.ENC_VOP3.SRC2_Mask, Rdna3.ENC_VOP3.SRC2_Shift);
            bool hasLiteral = s0 == Rdna3.OPR_SRC.SRC_LITERAL || s1 == Rdna3.OPR_SRC.SRC_LITERAL || s2 == Rdna3.OPR_SRC.SRC_LITERAL;
            uint literal = hasLiteral ? ReadGpu32(pc + 8) : 0;
            w.Pc = pc + (hasLiteral ? 12UL : 8UL);
            ulong exec = w.Exec;
            if (form == Form.Vop3c)
            {
                ulong result = 0;
                for (int lane = 0; lane < w.Lanes; lane++)
                {
                    if ((exec >> lane & 1) != 0 && Compare(op, Source(w, s0, lane, literal), Source(w, s1, lane, literal)))
                        result |= 1UL << lane;
                }
                // A VOPC compare in VOP3 names its SGPR pair in VDST.
                SetScalar64(w, vdst, result);
                return;
            }
            for (int lane = 0; lane < w.Lanes; lane++)
            {
                if ((exec >> lane & 1) == 0)
                    continue;
                uint a = Source(w, s0, lane, literal), b = Source(w, s1, lane, literal), c = Source(w, s2, lane, literal);
                uint d;
                switch (op)
                {
                    case Op.VBfeU32:
                    {
                        int width = (int)(c & 31);
                        d = (a >> (int)(b & 31)) & (width == 0 ? 0 : uint.MaxValue >> (32 - width));
                        break;
                    }
                    case Op.VMulLoU32: d = a * b; break;
                    case Op.VMulHiI32: d = (uint)((long)(int)a * (int)b >> 32); break;
                    case Op.VLshlAddU32: d = (a << (int)(b & 31)) + c; break;
                    case Op.VAddLshlU32: d = (a + b) << (int)(c & 31); break;
                    case Op.VLshlOrB32: d = (a << (int)(b & 31)) | c; break;
                    case Op.VAdd3U32: d = a + b + c; break;
                    case Op.VMax3I32: d = (uint)Math.Max(Math.Max((int)a, (int)b), (int)c); break;
                    default:
                        Fault($"vector instruction {op} is not modelled in VOP3");
                        return;
                }
                w.Vgpr(vdst, lane) = d;
            }
        }

        private static bool Compare(Op op, uint a, uint b) => op switch
        {
            Op.VCmpLeU32 or Op.VCmpxLeU32 => a <= b,
            Op.VCmpLtU32 => a < b,
            Op.VCmpGtU32 or Op.VCmpxGtU32 => a > b,
            Op.VCmpLtI32 => (int)a < (int)b,
            Op.VCmpxEqI32 => a == b,
            _ => false,
        };

        /// <summary>
        /// A buffer access through a V# (<see cref="BufferDescriptor"/>) in SGPRs SRSRC·4: raw only (stride 0, no index), the
        /// offset VGPR's value when OFFEN, plus SOFFSET and the instruction's offset, out of bounds by OOB_SELECT 3 (a load
        /// reads 0, a store is dropped).
        /// </summary>
        private void Mubuf(Wave w, Op op, ulong word)
        {
            uint srsrc = F(word, Rdna3.ENC_MUBUF.SRSRC_Mask, Rdna3.ENC_MUBUF.SRSRC_Shift) * 4, vaddr = F(word, Rdna3.ENC_MUBUF.VADDR_Mask, Rdna3.ENC_MUBUF.VADDR_Shift),
                vdata = F(word, Rdna3.ENC_MUBUF.VDATA_Mask, Rdna3.ENC_MUBUF.VDATA_Shift), soffset = F(word, Rdna3.ENC_MUBUF.SOFFSET_Mask, Rdna3.ENC_MUBUF.SOFFSET_Shift),
                offset = F(word, Rdna3.ENC_MUBUF.OFFSET_Mask, Rdna3.ENC_MUBUF.OFFSET_Shift);
            bool offen = (word & Rdna3.ENC_MUBUF.OFFEN_Mask) != 0;
            if ((word & (Rdna3.ENC_MUBUF.IDXEN_Mask | Rdna3.ENC_MUBUF.TFE_Mask)) != 0)
            {
                Fault($"buffer access 0x{word:x16} with an index or TFE is not modelled");
                return;
            }
            ReadOnlySpan<uint> resource = w.S.AsSpan((int)srsrc, BufferDescriptor.Dwords);
            if (BufferDescriptor.Stride(resource) != 0 || BufferDescriptor.OobSelect(resource) != BufferDescriptor.OobSelectRaw)
            {
                Fault($"buffer resource {resource[0]:x8} {resource[1]:x8} {resource[2]:x8} {resource[3]:x8}: only raw buffers are modelled");
                return;
            }
            ulong baseAddress = BufferDescriptor.Base(resource);
            uint records = resource[2], scalarOffset = Scalar(w, soffset, 0);
            ulong exec = w.Exec;
            for (int lane = 0; lane < w.Lanes; lane++)
            {
                if ((exec >> lane & 1) == 0)
                    continue;
                ulong at = (offen ? w.Vgpr(vaddr, lane) : 0UL) + scalarOffset + offset;
                bool inside = at + 4 <= records;
                if (op == Op.BufferLoadB32)
                    w.Vgpr(vdata, lane) = inside ? ReadGpu32(baseAddress + at) : 0;
                else if (inside)
                    WriteGpu32(baseAddress + at, w.Vgpr(vdata, lane));
            }
        }

        private void Global(Wave w, Op op, ulong word)
        {
            uint addr = F(word, Rdna3.ENC_FLAT_GLOBAL.ADDR_Mask, Rdna3.ENC_FLAT_GLOBAL.ADDR_Shift), saddr = F(word, Rdna3.ENC_FLAT_GLOBAL.SADDR_Mask, Rdna3.ENC_FLAT_GLOBAL.SADDR_Shift),
                vdst = F(word, Rdna3.ENC_FLAT_GLOBAL.VDST_Mask, Rdna3.ENC_FLAT_GLOBAL.VDST_Shift), data = F(word, Rdna3.ENC_FLAT_GLOBAL.DATA_Mask, Rdna3.ENC_FLAT_GLOBAL.DATA_Shift);
            long offset = (long)F(word, Rdna3.ENC_FLAT_GLOBAL.OFFSET_Mask, Rdna3.ENC_FLAT_GLOBAL.OFFSET_Shift) << 51 >> 51;
            ulong exec = w.Exec;
            for (int lane = 0; lane < w.Lanes; lane++)
            {
                if ((exec >> lane & 1) == 0)
                    continue;
                ulong address = saddr == Rdna3.OPR_SRC.NULL
                    ? w.Vgpr(addr, lane) | (ulong)w.Vgpr(addr + 1, lane) << 32
                    : (w.S[saddr] | (ulong)w.S[saddr + 1] << 32) + w.Vgpr(addr, lane);
                address = (ulong)((long)address + offset);
                if (op == Op.GlobalLoadB32)
                    w.Vgpr(vdst, lane) = ReadGpu32(address);
                else
                    WriteGpu32(address, w.Vgpr(data, lane));
            }
        }

        /// <summary>LDS: one dword at ADDR + OFFSET1:OFFSET0, or two at ADDR + OFFSETn·4 (·256 for the stride-64 form).</summary>
        private void Ds(Wave w, Op op, ulong word)
        {
            if ((word & Rdna3.ENC_DS.GDS_Mask) != 0)
            {
                Fault("a GDS access is not modelled");
                return;
            }
            uint addr = F(word, Rdna3.ENC_DS.ADDR_Mask, Rdna3.ENC_DS.ADDR_Shift), data0 = F(word, Rdna3.ENC_DS.DATA0_Mask, Rdna3.ENC_DS.DATA0_Shift),
                vdst = F(word, Rdna3.ENC_DS.VDST_Mask, Rdna3.ENC_DS.VDST_Shift), offset0 = F(word, Rdna3.ENC_DS.OFFSET0_Mask, Rdna3.ENC_DS.OFFSET0_Shift),
                offset1 = F(word, Rdna3.ENC_DS.OFFSET1_Mask, Rdna3.ENC_DS.OFFSET1_Shift);
            ulong exec = w.Exec;
            for (int lane = 0; lane < w.Lanes; lane++)
            {
                if ((exec >> lane & 1) == 0)
                    continue;
                uint at = w.Vgpr(addr, lane);
                switch (op)
                {
                    case Op.DsStoreB32:
                        uint* store = Lds(at + (offset1 << 8 | offset0));
                        if (store != null)
                            *store = w.Vgpr(data0, lane);
                        break;
                    case Op.DsLoadB32:
                        uint* load = Lds(at + (offset1 << 8 | offset0));
                        w.Vgpr(vdst, lane) = load != null ? *load : 0;
                        break;
                    default:
                        uint scale = op == Op.DsLoad2AddrStride64B32 ? 256u : 4u;
                        uint* first = Lds(at + offset0 * scale), second = Lds(at + offset1 * scale);
                        w.Vgpr(vdst, lane) = first != null ? *first : 0;
                        w.Vgpr(vdst + 1, lane) = second != null ? *second : 0;
                        break;
                }
                if (_fault)
                    return;
            }
        }

        private uint* Lds(uint address)
        {
            if (address % 4 != 0 || address + 4 > (uint)_ldsBytes)
            {
                Fault($"LDS access at {address} outside the workgroup's {_ldsBytes} bytes");
                return null;
            }
            // Pinned when made (Dispatch), so the pointer stays valid.
            return (uint*)((byte*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref _lds[0]) + address);
        }

        private static uint F(ulong word, ulong mask, int shift) => (uint)((word & mask) >> shift);

        /// <summary>A 32-bit scalar operand: an SGPR or special register, an inline integer or float, SCC, or the literal.</summary>
        private uint Scalar(Wave w, uint operand, uint literal)
        {
            switch (operand)
            {
                case < Rdna3.OPR_SRC.NULL:
                    return w.S[operand];
                case Rdna3.OPR_SRC.NULL:
                    return 0;
                case Rdna3.OPR_SRC.M0:
                case Rdna3.OPR_SRC.EXEC_LO:
                case Rdna3.OPR_SRC.EXEC_HI:
                    return w.S[operand];
                case >= Rdna3.OPR_SRC._0 and <= Rdna3.OPR_SRC._64:
                    return operand - Rdna3.OPR_SRC._0;
                case >= Rdna3.OPR_SRC.Neg1 and <= Rdna3.OPR_SRC.Neg1 + 15:
                    return (uint)-(int)(operand - Rdna3.OPR_SRC.Neg1 + 1);
                case Rdna3.OPR_SRC._0_5: return BitConverter.SingleToUInt32Bits(0.5f);
                case Rdna3.OPR_SRC.Neg0_5: return BitConverter.SingleToUInt32Bits(-0.5f);
                case Rdna3.OPR_SRC._1_0: return BitConverter.SingleToUInt32Bits(1.0f);
                case Rdna3.OPR_SRC.Neg1_0: return BitConverter.SingleToUInt32Bits(-1.0f);
                case Rdna3.OPR_SRC._2_0: return BitConverter.SingleToUInt32Bits(2.0f);
                case Rdna3.OPR_SRC.Neg2_0: return BitConverter.SingleToUInt32Bits(-2.0f);
                case Rdna3.OPR_SRC._4_0: return BitConverter.SingleToUInt32Bits(4.0f);
                case Rdna3.OPR_SRC.Neg4_0: return BitConverter.SingleToUInt32Bits(-4.0f);
                case Rdna3.OPR_SRC._0_15915494: return BitConverter.SingleToUInt32Bits(0.15915494f);
                case Rdna3.OPR_SRC.SRC_SCC:
                    return w.Scc ? 1u : 0;
                case Rdna3.OPR_SRC.SRC_LITERAL:
                    return literal;
                default:
                    Fault($"scalar operand {operand} is not modelled");
                    return 0;
            }
        }

        /// <summary>A 64-bit scalar operand: an SGPR pair (VCC, EXEC), or an inline integer sign-extended.</summary>
        private ulong Scalar64(Wave w, uint operand, uint literal)
        {
            if (operand < Rdna3.OPR_SRC.NULL || operand == Rdna3.OPR_SRC.EXEC_LO)
                return w.S[operand] | (ulong)w.S[operand + 1] << 32;
            if (operand is >= Rdna3.OPR_SRC._0 and <= Rdna3.OPR_SRC.Neg1 + 15)
                return (ulong)(long)(int)Scalar(w, operand, literal);
            if (operand == Rdna3.OPR_SRC.NULL)
                return 0;
            Fault($"64-bit scalar operand {operand} is not modelled");
            return 0;
        }

        private void SetScalar(Wave w, uint destination, uint value)
        {
            if (destination == Rdna3.OPR_SRC.NULL)
                return;
            if (destination > Rdna3.OPR_SRC.EXEC_HI)
            {
                Fault($"scalar destination {destination} is not modelled");
                return;
            }
            w.S[destination] = value;
        }

        private void SetScalar64(Wave w, uint destination, ulong value)
        {
            SetScalar(w, destination, (uint)value);
            if (destination != Rdna3.OPR_SRC.NULL)
                SetScalar(w, destination + 1, (uint)(value >> 32));
        }

        /// <summary>A vector source: a scalar operand, or from <see cref="Rdna3.OPR_SRC.v0"/> up a VGPR of the lane.</summary>
        private uint Source(Wave w, uint operand, int lane, uint literal)
            => operand >= Rdna3.OPR_SRC.v0 ? w.Vgpr(operand - Rdna3.OPR_SRC.v0, lane) : Scalar(w, operand, literal);
    }
}
