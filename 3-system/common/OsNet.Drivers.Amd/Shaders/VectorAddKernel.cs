using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd.Shaders
{
    /// <summary>
    /// R7's hand-assembled kernel (GPU-Device-Plan.md R7): <c>c[i] = a[i] + b[i]</c> over 32-bit integers, one wave64 of
    /// 64 threads per workgroup, written with the encoders generated from AMD's machine-readable ISA (<see cref="Rdna3"/>).
    /// Its ABI is its own, not RADV's (GPU-Pipeline-Format.md §6): user SGPRs 0-5 hold the three buffers' 64-bit
    /// addresses, the workgroup's X id follows them (<c>COMPUTE_PGM_RSRC2.TGID_X_EN</c>), and v0 holds the thread's id,
    /// packed X|Y|Z by 10 bits as GFX11 hands it.
    /// </summary>
    /// <remarks>
    /// <code>
    /// v_bfe_u32       v0, v0, 0, 10       ; the X id out of v0's packed ids
    /// s_lshl_b32      s7, s6, 6           ; the workgroup's first element: id × 64
    /// v_add_nc_u32    v1, s7, v0          ; i
    /// v_lshlrev_b32   v1, 2, v1           ; i × 4, the byte offset
    /// global_load_b32 v2, v1, s[0:1]      ; a[i]
    /// global_load_b32 v3, v1, s[2:3]      ; b[i]
    /// s_waitcnt       vmcnt(0)
    /// v_add_nc_u32    v2, v2, v3
    /// global_store_b32 v1, v2, s[4:5]     ; c[i]
    /// s_endpgm
    /// </code>
    /// Global accesses use the scalar base with a 32-bit vector offset (<c>SADDR</c> not NULL), so no 64-bit address is
    /// formed in VGPRs. The expected bytes are LLVM's (3-system/graphics/tests/unit/Rdna3Encodings.txt).
    /// </remarks>
    public static class VectorAddKernel
    {
        public const uint ThreadsPerGroup = 64;

        /// <summary>s[0:5], the buffers' addresses.</summary>
        public const uint UserSgprs = 6;

        /// <summary>v0-v3.</summary>
        public const uint Vgprs = 4;

        public static IsaWriter Assemble()
        {
            var code = new IsaWriter();
            const uint s6 = Rdna3.OPR_SRC.s0 + 6, s7 = Rdna3.OPR_SRC.s0 + 7, v0 = Rdna3.OPR_SRC.v0;
            Rdna3.V_BFE_U32(code, vdst: 0, src0: v0, src1: Rdna3.OPR_SRC._0, src2: Rdna3.OPR_SRC._10);
            Rdna3.S_LSHL_B32(code, sdst: 7, ssrc0: s6, ssrc1: Rdna3.OPR_SRC._6);
            Rdna3.V_ADD_NC_U32(code, vdst: 1, src0: s7, vsrc1: 0);
            Rdna3.V_LSHLREV_B32(code, vdst: 1, src0: Rdna3.OPR_SRC._2, vsrc1: 1);
            Rdna3.GLOBAL_LOAD_B32(code, vdst: 2, addr: 1, saddr: 0);
            Rdna3.GLOBAL_LOAD_B32(code, vdst: 3, addr: 1, saddr: 2);
            Rdna3.S_WAITCNT(code, simm16: WaitVmcnt0);
            Rdna3.V_ADD_NC_U32(code, vdst: 2, src0: v0 + 2, vsrc1: 3);
            Rdna3.GLOBAL_STORE_B32(code, addr: 1, data: 2, saddr: 4);
            Rdna3.S_ENDPGM(code);
            return code;
        }

        /// <summary><c>s_waitcnt vmcnt(0)</c>: VM 0, the other counters at their maxima, so not waited for.</summary>
        public const uint WaitVmcnt0 = Rdna3.OPR_WAITCNT.LGKM_Mask | Rdna3.OPR_WAITCNT.EXP_Mask;

        /// <summary>
        /// <c>COMPUTE_PGM_RSRC1</c>: VGPRs in wave64's granules of 4, less one (LLVM's AMDGPUUsage, GFX10-GFX11); SGPRs are
        /// not given on GFX10 and later; RADV's float mode (fp16/fp64 denormals kept) and in-order memory returns.
        /// </summary>
        public static uint Rsrc1 => Field.Set(0, GcRegisters.COMPUTE_PGM_RSRC1__VGPRS_MASK, GcRegisters.COMPUTE_PGM_RSRC1__VGPRS__SHIFT, (Vgprs + 3) / 4 - 1)
                                    | Field.Set(0, GcRegisters.COMPUTE_PGM_RSRC1__FLOAT_MODE_MASK, GcRegisters.COMPUTE_PGM_RSRC1__FLOAT_MODE__SHIFT, 0xC0)
                                    | GcRegisters.COMPUTE_PGM_RSRC1__MEM_ORDERED_MASK;

        /// <summary><c>COMPUTE_PGM_RSRC2</c>: six user SGPRs, then the workgroup's X id.</summary>
        public static uint Rsrc2 => Field.Set(0, GcRegisters.COMPUTE_PGM_RSRC2__USER_SGPR_MASK, GcRegisters.COMPUTE_PGM_RSRC2__USER_SGPR__SHIFT, UserSgprs)
                                    | GcRegisters.COMPUTE_PGM_RSRC2__TGID_X_EN_MASK;

        /// <summary>The dispatch: the compute shader on, started from workgroup 0 (wave64: no <c>CS_W32_EN</c>).</summary>
        public const uint DispatchInitiator = GcRegisters.COMPUTE_DISPATCH_INITIATOR__COMPUTE_SHADER_EN_MASK
                                              | GcRegisters.COMPUTE_DISPATCH_INITIATOR__FORCE_START_AT_000_MASK;
    }
}
