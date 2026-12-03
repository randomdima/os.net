using System;
using System.Collections.Generic;
using OsNet.Drivers.Amd.Gfx;
using OsNet.Drivers.Amd.Interrupts;
using OsNet.Drivers.Amd.Packets;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd
{
    /// <summary>
    /// One draw or graphics-ring dispatch as the model's graphics pipe met it: the packet and its arguments, and the
    /// context, SH and UCONFIG registers then, by dword address.
    /// </summary>
    public sealed record GraphicsWork(string Packet, uint Count, uint Initiator, uint Instances, uint IndexType, ulong IndexBase, uint IndexBufferSize,
        IReadOnlyDictionary<uint, uint> Context, IReadOnlyDictionary<uint, uint> Sh, IReadOnlyDictionary<uint, uint> Uconfig);

    /// <summary>
    /// The model's graphics pipe (GPU-Device-Plan.md R10): ring 0 of the ME, bound by <c>CP_RB0_*</c> and rung through
    /// <c>CP_RB_DOORBELL_CONTROL</c>'s doorbell, executing the PFP's and ME's packets into register files of its own.
    /// The clear state is what the ring's <c>PREAMBLE_CNTL</c> section set, and <c>CLEAR_STATE</c> resets the context
    /// registers to it. A draw or dispatch is recorded with the registers it met, never executed: the model has no
    /// rasteriser, and its shader core runs compute shaders of the compute queue only.
    /// </summary>
    public unsafe partial class SimulatedGpu
    {
        private readonly Dictionary<uint, uint> _gfxContext = [], _gfxSh = [], _gfxUconfig = [], _clearState = [];
        private bool _inClearStatePreamble, _clearStateLoaded;
        private uint _gfxRptr, _instances = 1, _indexBufferSize;
        private ulong _indexBase;

        /// <summary>Draws and graphics-ring dispatches, in order, while <see cref="Recording"/>.</summary>
        public List<GraphicsWork> GraphicsWork { get; } = [];

        /// <summary>The graphics pipe's context registers now, by dword address.</summary>
        public IReadOnlyDictionary<uint, uint> GraphicsContext => _gfxContext;

        /// <summary>Context registers the ring's clear-state section set.</summary>
        public int ClearStateRegisters => _clearState.Count;

        /// <summary>Whether a <c>CLEAR_STATE</c> found the clear state set first.</summary>
        public bool ClearStateLoaded => _clearStateLoaded;

        /// <summary>True when the doorbell belongs to graphics ring 0, which then runs to <paramref name="value"/>.</summary>
        private bool RingGraphics(uint dword, ulong value)
        {
            GcRegisters gc = Regs.Gc;
            uint control = Get(gc.CP_RB_DOORBELL_CONTROL);
            if ((control & GcRegisters.CP_RB_DOORBELL_CONTROL__DOORBELL_EN_MASK) == 0
                || Field.Get(control, GcRegisters.CP_RB_DOORBELL_CONTROL__DOORBELL_OFFSET_MASK, GcRegisters.CP_RB_DOORBELL_CONTROL__DOORBELL_OFFSET__SHIFT) != dword)
                return false;
            if (dword * 4 < Get(gc.CP_RB_DOORBELL_RANGE_LOWER) || dword * 4 > Get(gc.CP_RB_DOORBELL_RANGE_UPPER) || Get(gc.CP_RB_ACTIVE) != 1)
            {
                Violations.Add($"graphics doorbell {dword}: outside the ring's doorbell range, or CP_RB_ACTIVE off");
                return true;
            }
            if ((Get(gc.CP_ME_CNTL) & (GcRegisters.CP_ME_CNTL__ME_HALT_MASK | GcRegisters.CP_ME_CNTL__PFP_HALT_MASK)) != 0)
            {
                Violations.Add("graphics ring 0 rung with the ME or PFP halted");
                return true;
            }
            ulong polled = ReadGpu64((ulong)Get(gc.CP_RB_WPTR_POLL_ADDR_HI) << 32 | Get(gc.CP_RB_WPTR_POLL_ADDR_LO));
            if (polled != value)
                Violations.Add($"graphics doorbell 0x{value:x} with its polled write pointer at 0x{polled:x}");
            RunGraphics(value);
            return true;
        }

        private void RunGraphics(ulong writeDwords)
        {
            GcRegisters gc = Regs.Gc;
            ulong ring = ((ulong)Get(gc.CP_RB0_BASE_HI) << 32 | Get(gc.CP_RB0_BASE)) << 8;
            // gfx_v11_0_cp_gfx_resume(): RB_BUFSZ is order_base_2(ring bytes / 8).
            uint mask = (2u << (int)Field.Get(Get(gc.CP_RB0_CNTL), GcRegisters.CP_RB0_CNTL__RB_BUFSZ_MASK, GcRegisters.CP_RB0_CNTL__RB_BUFSZ__SHIFT)) - 1;
            ulong report = (ulong)(Get(gc.CP_RB0_RPTR_ADDR_HI) & GcRegisters.CP_RB0_RPTR_ADDR_HI__RB_RPTR_ADDR_HI_MASK) << 32 | Get(gc.CP_RB0_RPTR_ADDR);
            uint target = (uint)writeDwords & mask;
            var stream = new Pm4Stream(ring, mask, Ring: true);
            while (_gfxRptr != target)
            {
                int length = GraphicsPacket(stream, _gfxRptr, inIndirectBuffer: false);
                if (length <= 0)
                    return;
                _gfxRptr = (_gfxRptr + (uint)length) & mask;
                WriteGpu32(report, _gfxRptr);
            }
        }

        /// <summary>One packet of the graphics ring or an indirect buffer it calls: its length, or 0 when the pipe stops there.</summary>
        private int GraphicsPacket(in Pm4Stream s, uint at, bool inIndirectBuffer)
        {
            GcRegisters gc = Regs.Gc;
            Pm4Stream stream = s;
            uint D(int k) => ReadGpu32(stream.Address(at, k));
            uint header = D(0);
            if (header >> 30 != 3)
            {
                Violations.Add($"graphics {(inIndirectBuffer ? "indirect buffer" : "ring")} dword {at}: 0x{header:x8} is not a type-3 packet");
                return 0;
            }
            uint opcode = header >> 8 & 0xFF;
            int length = opcode == Pm4.Opcode.NOP && (header >> 16 & 0x3FFF) == 0x3FFF ? 1 : (int)(header >> 16 & 0x3FFF) + 2;
            string name = null;
            switch (opcode)
            {
                case Pm4.Opcode.NOP:
                    break;
                case Pm4.Opcode.PREAMBLE_CNTL:
                    uint command = (D(1) & Pm4.Pfp.PREAMBLE_CNTL.command_Mask) >> Pm4.Pfp.PREAMBLE_CNTL.command_Shift;
                    if (command == Pm4.Pfp.PREAMBLE_CNTL.command_Values.begin_of_clear_state_initialization)
                    {
                        _inClearStatePreamble = true;
                        _clearState.Clear();
                    }
                    else if (command == Pm4.Pfp.PREAMBLE_CNTL.command_Values.end_of_clear_state_initialization)
                        _inClearStatePreamble = false;
                    name = "PREAMBLE_CNTL";
                    break;
                case Pm4.Opcode.CONTEXT_CONTROL:
                    name = "CONTEXT_CONTROL";
                    break;
                case Pm4.Opcode.CLEAR_STATE:
                    if (_clearState.Count == 0)
                        Violations.Add("CLEAR_STATE before any clear state was set");
                    _gfxContext.Clear();
                    foreach ((uint r, uint v) in _clearState)
                        _gfxContext[r] = v;
                    _clearStateLoaded = true;
                    name = "CLEAR_STATE";
                    break;
                case Pm4.Opcode.FRAME_CONTROL:
                    name = "FRAME_CONTROL";
                    break;
                case Pm4.Opcode.SET_CONTEXT_REG:
                    uint context = Pm4.RegisterWindow.SET_CONTEXT_REG_START + (D(1) & 0xFFFF);
                    for (int k = 2; k < length; k++)
                    {
                        _gfxContext[context + (uint)k - 2] = D(k);
                        if (_inClearStatePreamble)
                            _clearState[context + (uint)k - 2] = D(k);
                    }
                    name = "SET_CONTEXT_REG";
                    break;
                case Pm4.Opcode.SET_SH_REG:
                    uint sh = Pm4.RegisterWindow.SET_SH_REG_START + (D(1) & 0xFFFF);
                    for (int k = 2; k < length; k++)
                        _gfxSh[sh + (uint)k - 2] = D(k);
                    name = "SET_SH_REG";
                    break;
                case Pm4.Opcode.SET_UCONFIG_REG:
                case Pm4.Opcode.SET_UCONFIG_REG_INDEX:
                    uint uconfig = Pm4.RegisterWindow.SET_UCONFIG_REG_START + (D(1) & 0xFFFF);
                    for (int k = 2; k < length; k++)
                        _gfxUconfig[uconfig + (uint)k - 2] = D(k);
                    name = "SET_UCONFIG_REG";
                    break;
                case Pm4.Opcode.ACQUIRE_MEM:
                    if (Recording)
                        Synchronisation.Add(("gfx ACQUIRE_MEM", D(7) & Pm4.Pfp.ACQUIRE_MEM.gcr_cntl_Mask));
                    name = "ACQUIRE_MEM";
                    break;
                case Pm4.Opcode.EVENT_WRITE:
                    if (Recording)
                        Synchronisation.Add(("gfx EVENT_WRITE", D(1)));
                    name = "EVENT_WRITE";
                    break;
                case Pm4.Opcode.RELEASE_MEM:
                    uint dataSel = D(2) >> Pm4.Me.RELEASE_MEM.data_sel_Shift & 7, intSel = (D(2) & Pm4.Me.RELEASE_MEM.int_sel_Mask) >> Pm4.Me.RELEASE_MEM.int_sel_Shift;
                    ulong fence = Address(D(3) & ~3u, D(4));
                    if (dataSel == Pm4.Me.RELEASE_MEM.data_sel_Values.send_32_bit_low)
                        WriteGpu32(fence, D(5));
                    else if (dataSel == Pm4.Me.RELEASE_MEM.data_sel_Values.send_64_bit_data)
                        WriteGpu64(fence, D(5) | (ulong)D(6) << 32);
                    else if (dataSel == Pm4.Me.RELEASE_MEM.data_sel_Values.send_gpu_clock_counter)
                        WriteGpu64(fence, GpuClock);
                    if (intSel != 0 && (Get(gc.CP_INT_CNTL_RING0) & GcRegisters.CP_INT_CNTL_RING0__TIME_STAMP_INT_ENABLE_MASK) != 0)
                        Raise(IhClient.GrbmCp, GfxSources.CP_EOP_INTERRUPT, 0, 0);
                    if (Recording)
                        Packets.Add($"gfx RELEASE_MEM {D(5)}");
                    break;
                case Pm4.Opcode.WRITE_DATA:
                    if ((D(1) & Pm4.Me.WRITE_DATA.dst_sel_Mask) >> Pm4.Me.WRITE_DATA.dst_sel_Shift != Pm4.Me.WRITE_DATA.dst_sel_Values.memory)
                        Violations.Add("graphics WRITE_DATA to other than memory is not modelled");
                    for (int k = 4; k < length; k++)
                        WriteGpu32(Address(D(2) & ~3u, D(3)) + (ulong)(k - 4) * 4, D(k));
                    name = "WRITE_DATA";
                    break;
                case Pm4.Opcode.DMA_DATA:
                    DmaData(D(1), Address(D(2), D(3)), Address(D(4), D(5)), D(6));
                    name = "DMA_DATA";
                    break;
                case Pm4.Opcode.COPY_DATA:
                    if ((D(1) & Pm4.Me.COPY_DATA.src_sel_Mask) >> Pm4.Me.COPY_DATA.src_sel_Shift != Pm4.Me.COPY_DATA.src_sel_Values.gpu_clock_count
                        || (D(1) & Pm4.Me.COPY_DATA.count_sel_Mask) == 0)
                        Violations.Add($"graphics COPY_DATA 0x{D(1):x8} other than the GPU's clock, 64 bits, is not modelled");
                    else
                        WriteGpu64(Address(D(4), D(5)), GpuClock);
                    name = "COPY_DATA";
                    break;
                case Pm4.Opcode.INDIRECT_BUFFER when !inIndirectBuffer:
                    uint control = D(3);
                    if ((control & Pm4.Pfp.INDIRECT_BUFFER.vmid_Mask) != 0)
                        Violations.Add($"graphics INDIRECT_BUFFER 0x{control:x8}: not VMID 0");
                    var ib = new Pm4Stream(Address(D(1) & Pm4.Pfp.INDIRECT_BUFFER.ib_base_lo_Mask, D(2)), 0, Ring: false);
                    uint size = control & Pm4.Pfp.INDIRECT_BUFFER.ib_size_Mask;
                    if (Recording)
                        Packets.Add($"gfx INDIRECT_BUFFER {size}");
                    for (uint ibAt = 0; ibAt < size;)
                    {
                        int ibLength = GraphicsPacket(ib, ibAt, inIndirectBuffer: true);
                        if (ibLength <= 0)
                            return 0;
                        ibAt += (uint)ibLength;
                    }
                    break;
                case Pm4.Opcode.PFP_SYNC_ME:
                    name = "PFP_SYNC_ME";
                    break;
                case Pm4.Opcode.WAIT_REG_MEM:
                    if ((D(1) & Pm4.Pfp.WAIT_REG_MEM.mem_space_Mask) >> Pm4.Pfp.WAIT_REG_MEM.mem_space_Shift != 1)
                        Violations.Add("graphics WAIT_REG_MEM on a register is not modelled");
                    if (!Compare(ReadGpu32(Address(D(2) & ~3u, D(3))) & D(5), D(4), D(1) & Pm4.Pfp.WAIT_REG_MEM.function_Mask))
                    {
                        if (Recording)
                            Packets.Add("gfx WAIT_REG_MEM: stalled");
                        return 0;
                    }
                    name = "WAIT_REG_MEM";
                    break;
                case Pm4.Opcode.INDEX_BASE:
                    _indexBase = Address(D(1) & Pm4.Pfp.INDEX_BASE.index_base_lo_Mask, D(2));
                    name = "INDEX_BASE";
                    break;
                case Pm4.Opcode.INDEX_BUFFER_SIZE:
                    _indexBufferSize = D(1);
                    name = "INDEX_BUFFER_SIZE";
                    break;
                case Pm4.Opcode.NUM_INSTANCES:
                    _instances = D(1);
                    name = "NUM_INSTANCES";
                    break;
                case Pm4.Opcode.DRAW_INDEX_AUTO:
                    Work("DRAW_INDEX_AUTO", D(1), D(2));
                    name = "DRAW_INDEX_AUTO";
                    break;
                case Pm4.Opcode.DRAW_INDEX_2:
                    if (Address(D(2), D(3)) != _indexBase || D(1) != _indexBufferSize)
                        Violations.Add("DRAW_INDEX_2's index base or size is not INDEX_BASE's and INDEX_BUFFER_SIZE's");
                    Work("DRAW_INDEX_2", D(4), D(5));
                    name = "DRAW_INDEX_2";
                    break;
                case Pm4.Opcode.DISPATCH_DIRECT:
                    Work("DISPATCH_DIRECT", D(1) * D(2) * D(3), D(4));
                    name = "DISPATCH_DIRECT";
                    break;
                default:
                    Violations.Add($"PM4 opcode 0x{opcode:x2} at graphics {(inIndirectBuffer ? "indirect buffer" : "ring")} dword {at} is not modelled");
                    return 0;
            }
            if (name != null && Recording)
                Packets.Add("gfx " + name);
            return length;
        }

        /// <summary>A draw or dispatch: recorded with its registers, and its shaders' code and colour target checked to translate.</summary>
        private void Work(string packet, uint count, uint initiator)
        {
            GcRegisters gc = Regs.Gc;
            if (packet != "DISPATCH_DIRECT")
            {
                foreach ((Register lo, Register hi, string stage) in (ReadOnlySpan<(Register, Register, string)>)
                         [(gc.SPI_SHADER_PGM_LO_ES, gc.SPI_SHADER_PGM_HI_ES, "the vertex shader"), (gc.SPI_SHADER_PGM_LO_PS, gc.SPI_SHADER_PGM_HI_PS, "the pixel shader")])
                {
                    ulong code = (GfxRegister(_gfxSh, hi) & 0xFF) << 40 | GfxRegister(_gfxSh, lo) << 8;
                    if (Translate(code) == null)
                        Violations.Add($"{packet}: {stage}'s code at 0x{code:x} does not translate");
                }
            }
            if (Recording)
                GraphicsWork.Add(new GraphicsWork(packet, count, initiator, _instances, (uint)GfxRegister(_gfxUconfig, gc.VGT_INDEX_TYPE), _indexBase, _indexBufferSize,
                    new Dictionary<uint, uint>(_gfxContext), new Dictionary<uint, uint>(_gfxSh), new Dictionary<uint, uint>(_gfxUconfig)));
        }

        private static ulong GfxRegister(Dictionary<uint, uint> file, Register register) => file.TryGetValue(register.Address, out uint v) ? v : 0;

        /// <summary>A mode-2 reset: the graphics pipe's state as at power-up.</summary>
        private void ResetGraphics()
        {
            _gfxContext.Clear();
            _gfxSh.Clear();
            _gfxUconfig.Clear();
            _clearState.Clear();
            _inClearStatePreamble = _clearStateLoaded = false;
            _gfxRptr = 0;
            _instances = 1;
        }
    }
}
