using System;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Amd.Shaders;

namespace OsNet.Drivers.Amd
{
    /// <summary>
    /// The model's shader core (GPU-Device-Plan.md R7): a dispatch runs its waves one at a time through an interpreter of
    /// the few RDNA 3 instructions R7's hand kernel and its encoding table use, decoded by the same generated encodings
    /// the assembler writes with (<see cref="Rdna3"/>). What a wave starts with comes from the SH registers the queue
    /// set, as GFX11 hands it over: user SGPRs from <c>COMPUTE_USER_DATA_*</c>, then the workgroup's X id when
    /// <c>TGID_X_EN</c>, and the thread ids packed X|Y|Z by 10 bits in v0. It checks the dispatch's setup, not the
    /// hardware's timing: an instruction it does not know is a violation, not a guess.
    /// </summary>
    public unsafe partial class SimulatedGpu
    {
        private const int MaxInstructions = 100_000;

        private sealed class Wave
        {
            public readonly uint[] S = new uint[128];
            public readonly uint[,] V;
            public readonly int Lanes;
            public ulong Exec;

            public Wave(int lanes, int vgprs)
            {
                Lanes = lanes;
                V = new uint[vgprs, lanes];
            }
        }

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
            uint userSgprs = Field.Get(rsrc2, GcRegisters.COMPUTE_PGM_RSRC2__USER_SGPR_MASK, GcRegisters.COMPUTE_PGM_RSRC2__USER_SGPR__SHIFT);
            bool groupX = (rsrc2 & GcRegisters.COMPUTE_PGM_RSRC2__TGID_X_EN_MASK) != 0;
            uint threads = Sh(gc.COMPUTE_NUM_THREAD_X) & GcRegisters.COMPUTE_NUM_THREAD_X__NUM_THREAD_FULL_MASK;
            if (threads == 0 || (Sh(gc.COMPUTE_NUM_THREAD_Y) & 0xFFFF) > 1 || (Sh(gc.COMPUTE_NUM_THREAD_Z) & 0xFFFF) > 1 || groupsY != 1 || groupsZ != 1)
            {
                Violations.Add($"dispatch {groupsX}×{groupsY}×{groupsZ} of {threads} threads: only one-dimensional work is modelled");
                return;
            }
            for (uint group = 0; group < groupsX; group++)
            {
                for (uint first = 0; first < threads; first += (uint)lanes)
                {
                    var wave = new Wave(lanes, Math.Max(vgprs, 1));
                    for (int i = 0; i < userSgprs; i++)
                        wave.S[i] = Sh(gc.COMPUTE_USER_DATA_(i));
                    if (groupX)
                        wave.S[userSgprs] = group;
                    for (int lane = 0; lane < lanes; lane++)
                    {
                        if (first + lane < threads)
                        {
                            wave.Exec |= 1UL << lane;
                            wave.V[0, lane] = first + (uint)lane;
                        }
                    }
                    Run(wave, code);
                }
            }
        }

        private void Run(Wave wave, ulong pc)
        {
            for (int executed = 0; executed < MaxInstructions; executed++)
            {
                ulong word = ReadGpu32(pc) | (ulong)ReadGpu32(pc + 4) << 32;
                int dwords = Execute(wave, word, pc);
                if (dwords <= 0)
                    return;
                pc += (ulong)dwords * 4;
            }
            Violations.Add($"a wave ran {MaxInstructions} instructions without s_endpgm");
        }

        /// <summary>One instruction; the dwords it took, 0 at <c>s_endpgm</c>, -1 at one the model does not know.</summary>
        private int Execute(Wave w, ulong word, ulong pc)
        {
            if (Is(word, Rdna3.S_ENDPGM_Bits, Rdna3.ENC_SOPP.IdentifierMask))
                return 0;
            if (Is(word, Rdna3.S_WAITCNT_Bits, Rdna3.ENC_SOPP.IdentifierMask) || Is(word, Rdna3.S_NOP_Bits, Rdna3.ENC_SOPP.IdentifierMask))
                return Rdna3.ENC_SOPP.Dwords;
            if (Is(word, Rdna3.S_LSHL_B32_Bits, Rdna3.ENC_SOP2.IdentifierMask))
            {
                w.S[F(word, Rdna3.ENC_SOP2.SDST_Mask, Rdna3.ENC_SOP2.SDST_Shift)] =
                    Scalar(w, F(word, Rdna3.ENC_SOP2.SSRC0_Mask, Rdna3.ENC_SOP2.SSRC0_Shift)) << (int)(Scalar(w, F(word, Rdna3.ENC_SOP2.SSRC1_Mask, Rdna3.ENC_SOP2.SSRC1_Shift)) & 31);
                return Rdna3.ENC_SOP2.Dwords;
            }
            if (Is(word, Rdna3.S_MOV_B32_Bits, Rdna3.ENC_SOP1.IdentifierMask))
            {
                w.S[F(word, Rdna3.ENC_SOP1.SDST_Mask, Rdna3.ENC_SOP1.SDST_Shift)] = Scalar(w, F(word, Rdna3.ENC_SOP1.SSRC0_Mask, Rdna3.ENC_SOP1.SSRC0_Shift));
                return Rdna3.ENC_SOP1.Dwords;
            }
            if (Is(word, Rdna3.V_MOV_B32_Bits, Rdna3.ENC_VOP1.IdentifierMask))
            {
                uint d = F(word, Rdna3.ENC_VOP1.VDST_Mask, Rdna3.ENC_VOP1.VDST_Shift), s0 = F(word, Rdna3.ENC_VOP1.SRC0_Mask, Rdna3.ENC_VOP1.SRC0_Shift);
                Lanes(w, lane => w.V[d, lane] = Source(w, s0, lane));
                return Rdna3.ENC_VOP1.Dwords;
            }
            if (Is(word, Rdna3.V_ADD_NC_U32_Bits, Rdna3.ENC_VOP2.IdentifierMask) || Is(word, Rdna3.V_LSHLREV_B32_Bits, Rdna3.ENC_VOP2.IdentifierMask))
            {
                bool add = Is(word, Rdna3.V_ADD_NC_U32_Bits, Rdna3.ENC_VOP2.IdentifierMask);
                uint d = F(word, Rdna3.ENC_VOP2.VDST_Mask, Rdna3.ENC_VOP2.VDST_Shift), s0 = F(word, Rdna3.ENC_VOP2.SRC0_Mask, Rdna3.ENC_VOP2.SRC0_Shift),
                    v1 = F(word, Rdna3.ENC_VOP2.VSRC1_Mask, Rdna3.ENC_VOP2.VSRC1_Shift);
                Lanes(w, lane => w.V[d, lane] = add ? Source(w, s0, lane) + w.V[v1, lane] : w.V[v1, lane] << (int)(Source(w, s0, lane) & 31));
                return Rdna3.ENC_VOP2.Dwords;
            }
            if (Is(word, Rdna3.V_BFE_U32_Bits, Rdna3.ENC_VOP3.IdentifierMask) || Is(word, Rdna3.V_MUL_LO_U32_Bits, Rdna3.ENC_VOP3.IdentifierMask))
            {
                if ((word & (Rdna3.ENC_VOP3.ABS_Mask | Rdna3.ENC_VOP3.NEG_Mask | Rdna3.ENC_VOP3.OMOD_Mask | Rdna3.ENC_VOP3.CLAMP_Mask | Rdna3.ENC_VOP3.OP_SEL_Mask)) != 0)
                {
                    Violations.Add($"VOP3 modifiers in 0x{word:x16} at 0x{pc:x} are not modelled");
                    return -1;
                }
                bool bfe = Is(word, Rdna3.V_BFE_U32_Bits, Rdna3.ENC_VOP3.IdentifierMask);
                uint d = F(word, Rdna3.ENC_VOP3.VDST_Mask, Rdna3.ENC_VOP3.VDST_Shift), s0 = F(word, Rdna3.ENC_VOP3.SRC0_Mask, Rdna3.ENC_VOP3.SRC0_Shift),
                    s1 = F(word, Rdna3.ENC_VOP3.SRC1_Mask, Rdna3.ENC_VOP3.SRC1_Shift), s2 = F(word, Rdna3.ENC_VOP3.SRC2_Mask, Rdna3.ENC_VOP3.SRC2_Shift);
                Lanes(w, lane =>
                {
                    uint a = Source(w, s0, lane), b = Source(w, s1, lane);
                    if (!bfe)
                    {
                        w.V[d, lane] = a * b;
                        return;
                    }
                    int width = (int)(Source(w, s2, lane) & 31);
                    w.V[d, lane] = (a >> (int)(b & 31)) & (width == 0 ? 0 : uint.MaxValue >> (32 - width));
                });
                return Rdna3.ENC_VOP3.Dwords;
            }
            if (Is(word, Rdna3.GLOBAL_LOAD_B32_Bits, Rdna3.ENC_FLAT_GLOBAL.IdentifierMask) || Is(word, Rdna3.GLOBAL_STORE_B32_Bits, Rdna3.ENC_FLAT_GLOBAL.IdentifierMask))
            {
                bool load = Is(word, Rdna3.GLOBAL_LOAD_B32_Bits, Rdna3.ENC_FLAT_GLOBAL.IdentifierMask);
                uint addr = F(word, Rdna3.ENC_FLAT_GLOBAL.ADDR_Mask, Rdna3.ENC_FLAT_GLOBAL.ADDR_Shift), saddr = F(word, Rdna3.ENC_FLAT_GLOBAL.SADDR_Mask, Rdna3.ENC_FLAT_GLOBAL.SADDR_Shift),
                    vdst = F(word, Rdna3.ENC_FLAT_GLOBAL.VDST_Mask, Rdna3.ENC_FLAT_GLOBAL.VDST_Shift), data = F(word, Rdna3.ENC_FLAT_GLOBAL.DATA_Mask, Rdna3.ENC_FLAT_GLOBAL.DATA_Shift);
                long offset = (long)F(word, Rdna3.ENC_FLAT_GLOBAL.OFFSET_Mask, Rdna3.ENC_FLAT_GLOBAL.OFFSET_Shift) << 51 >> 51;
                Lanes(w, lane =>
                {
                    ulong address = saddr == Rdna3.OPR_SRC.NULL
                        ? w.V[addr, lane] | (ulong)w.V[addr + 1, lane] << 32
                        : (w.S[saddr] | (ulong)w.S[saddr + 1] << 32) + w.V[addr, lane];
                    address = (ulong)((long)address + offset);
                    if (load)
                        w.V[vdst, lane] = ReadGpu32(address);
                    else
                        WriteGpu32(address, w.V[data, lane]);
                });
                return Rdna3.ENC_FLAT_GLOBAL.Dwords;
            }
            Violations.Add($"instruction 0x{word:x16} at 0x{pc:x} is not modelled");
            return -1;
        }

        private static bool Is(ulong word, ulong bits, ulong identifierMask) => (word & identifierMask) == bits;

        private static uint F(ulong word, ulong mask, int shift) => (uint)((word & mask) >> shift);

        private static void Lanes(Wave w, Action<int> each)
        {
            for (int lane = 0; lane < w.Lanes; lane++)
            {
                if ((w.Exec >> lane & 1) != 0)
                    each(lane);
            }
        }

        /// <summary>An SSRC operand: an SGPR, an inline integer; no literal, no special register beyond those.</summary>
        private uint Scalar(Wave w, uint operand) => operand switch
        {
            < 106 => w.S[operand],
            Rdna3.OPR_SRC.NULL => 0,
            >= Rdna3.OPR_SRC._0 and <= Rdna3.OPR_SRC._64 => operand - Rdna3.OPR_SRC._0,
            >= Rdna3.OPR_SRC.Neg1 and <= Rdna3.OPR_SRC.Neg1 + 15 => (uint)-(int)(operand - Rdna3.OPR_SRC.Neg1 + 1),
            _ => Unmodelled(operand),
        };

        /// <summary>A VOP source: a scalar operand, or from <see cref="Rdna3.OPR_SRC.v0"/> up a VGPR of the lane.</summary>
        private uint Source(Wave w, uint operand, int lane) => operand >= Rdna3.OPR_SRC.v0 ? w.V[operand - Rdna3.OPR_SRC.v0, lane] : Scalar(w, operand);

        private uint Unmodelled(uint operand)
        {
            Violations.Add($"operand {operand} is not modelled");
            return 0;
        }
    }
}
