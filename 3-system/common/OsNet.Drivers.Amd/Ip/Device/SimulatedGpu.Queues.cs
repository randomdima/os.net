using System;
using System.Collections.Generic;
using OsNet.Drivers.Amd.Gfx;
using OsNet.Drivers.Amd.Interrupts;
using OsNet.Drivers.Amd.Packets;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd
{
    /// <summary>
    /// The model's queues (GPU-Device-Plan.md R7): the doorbell aperture, SDMA0's queue 0 and the MEC's HQDs executing their
    /// rings when their doorbells ring, end-of-work interrupts written into the IH's ring, and the resets a hung queue
    /// gets. Each runs on the doorbell's own thread, at once, so a test sees a submission's effects when its commit
    /// returns; a wait that cannot be met stalls the queue there until a reset.
    /// </summary>
    /// <remarks>
    /// What is checked is what amdgpu's code sets up, not the hardware's behaviour: a doorbell must reach a queue that is
    /// enabled with that doorbell, through an open aperture and a doorbell range that covers it, with the write pointer
    /// already in its polled copy; every address must translate. A violation is recorded, never guessed around.
    /// </remarks>
    public unsafe partial class SimulatedGpu : IDoorbells
    {
        /// <summary>True: <c>SDMA0_QUEUE_RESET_REQ</c> never clears, so the driver falls back to the soft reset.</summary>
        public bool SdmaQueueResetFails { get; set; }

        /// <summary>True: a dequeue never takes a stalled compute queue off its slot, so the driver resets the pipe.</summary>
        public bool DequeueNeverCompletes { get; set; }

        /// <summary>True: a reset pipe stays dead, so the queue's ring test fails and the driver resets the graphics core.</summary>
        public bool PipeResetFails { get; set; }

        /// <summary>
        /// False: <see cref="SimulatedGpu.Writes"/>, <see cref="DoorbellsRung"/> and <see cref="Packets"/> stop growing, so
        /// the model allocates nothing per submission and a test can count the driver's own allocations.
        /// </summary>
        public bool Recording { get; set; } = true;

        /// <summary>Every doorbell rung: its dword index and value.</summary>
        public List<(uint Dword, ulong Value)> DoorbellsRung { get; } = [];

        /// <summary>Every packet executed, by engine and name, in order.</summary>
        public List<string> Packets { get; } = [];

        public int InterruptsRaised { get; private set; }

        /// <summary>
        /// What an MSI-X delivery would wake, called after each entry the model writes into the IH's ring: the driver's
        /// <see cref="Interrupts.InterruptDispatcher.Drain"/>, once it exists. Without it the dispatcher finds the entries
        /// on its own poll (<see cref="Interrupts.InterruptDispatcher.PollInterval"/>), as with a lost interrupt.
        /// </summary>
        public Action Interrupted { get; set; }
        public int SdmaQueueResets { get; private set; }
        public int SdmaSoftResets { get; private set; }
        public int ComputeQueueResets { get; private set; }
        public int PipeResets { get; private set; }
        public int Dispatches { get; private set; }
        public bool SdmaStalled => _sdmaStalled;

        private ulong _sdmaRptr;
        private bool _sdmaStalled, _pipeDead;
        private uint _rsmuIndex;
        private readonly Dictionary<int, Dictionary<uint, uint>> _banks = [];
        private readonly Dictionary<int, (uint Rptr, bool Stalled)> _hqds = [];
        private readonly Dictionary<uint, uint> _sh = [];
        private HashSet<uint> _banked;

        public IDoorbells MapDoorbells() => this;

        /// <summary>The SH registers the CP holds, by dword address, as SET_SH_REG left them.</summary>
        public uint Sh(Register register) => _sh.TryGetValue(register.Address, out uint value) ? value : 0;

        /// <summary>A slot's banked HQD register, as <c>GRBM_GFX_CNTL</c> selecting it would read it.</summary>
        public uint Hqd(QueueSlot slot, Register register)
            => _banks.TryGetValue(Key(slot.Me, slot.Pipe, slot.Queue), out var bank) && bank.TryGetValue(register.Address, out uint value) ? value : 0;

        public bool ComputeStalled(QueueSlot slot) => _hqds.TryGetValue(Key(slot.Me, slot.Pipe, slot.Queue), out var q) && q.Stalled;

        public void Ring64(uint dword, ulong value)
        {
            if (Recording)
                DoorbellsRung.Add((dword, value));
            GcRegisters gc = Regs.Gc;
            if ((Get(Regs.Nbio.RCC_DEV0_EPF0_0_RCC_DOORBELL_APER_EN) & NbioRegisters.RCC_DEV0_EPF0_0_RCC_DOORBELL_APER_EN__BIF_DOORBELL_APER_EN_MASK) == 0)
            {
                Violations.Add($"doorbell {dword} rung with the aperture off");
                return;
            }
            if ((Get(gc.SDMA_QUEUE0_DOORBELL(0)) & GcRegisters.SDMA_QUEUE0_DOORBELL__ENABLE_MASK) != 0
                && Field.Get(Get(gc.SDMA_QUEUE0_DOORBELL_OFFSET(0)), GcRegisters.SDMA_QUEUE0_DOORBELL_OFFSET__OFFSET_MASK, GcRegisters.SDMA_QUEUE0_DOORBELL_OFFSET__OFFSET__SHIFT) == dword)
            {
                uint range = Values.TryGetValue(Regs.Nbio.GDC0_BIF_CSDMA_DOORBELL_RANGE.Address, out uint r) ? r : 0;
                if (Field.Get(range, NbioRegisters.GDC0_BIF_CSDMA_DOORBELL_RANGE__OFFSET_MASK, NbioRegisters.GDC0_BIF_CSDMA_DOORBELL_RANGE__OFFSET__SHIFT) != dword
                    || Field.Get(range, NbioRegisters.GDC0_BIF_CSDMA_DOORBELL_RANGE__SIZE_MASK, NbioRegisters.GDC0_BIF_CSDMA_DOORBELL_RANGE__SIZE__SHIFT) == 0)
                {
                    Violations.Add($"doorbell {dword}: NBIO's SDMA doorbell range (0x{range:x8}) does not start there");
                    return;
                }
                ulong polled = ReadGpu64((ulong)Get(gc.SDMA_QUEUE0_RB_WPTR_POLL_ADDR_HI(0)) << 32 | Get(gc.SDMA_QUEUE0_RB_WPTR_POLL_ADDR_LO(0)));
                if (polled != value)
                    Violations.Add($"SDMA0 doorbell 0x{value:x} with its polled write pointer at 0x{polled:x}");
                RunSdma(value);
                return;
            }
            foreach ((int key, Dictionary<uint, uint> bank) in _banks)
            {
                uint control = Bank(bank, gc.CP_HQD_PQ_DOORBELL_CONTROL);
                if ((Bank(bank, gc.CP_HQD_ACTIVE) & GcRegisters.CP_HQD_ACTIVE__ACTIVE_MASK) == 0
                    || (control & GcRegisters.CP_HQD_PQ_DOORBELL_CONTROL__DOORBELL_EN_MASK) == 0
                    || Field.Get(control, GcRegisters.CP_HQD_PQ_DOORBELL_CONTROL__DOORBELL_OFFSET_MASK, GcRegisters.CP_HQD_PQ_DOORBELL_CONTROL__DOORBELL_OFFSET__SHIFT) != dword)
                    continue;
                if (dword * 4 < Get(gc.CP_MEC_DOORBELL_RANGE_LOWER) || dword * 4 > Get(gc.CP_MEC_DOORBELL_RANGE_UPPER)
                    || (Get(gc.CP_PQ_STATUS) & GcRegisters.CP_PQ_STATUS__DOORBELL_ENABLE_MASK) == 0)
                {
                    Violations.Add($"doorbell {dword}: outside the MEC's doorbell range, or CP_PQ_STATUS's doorbells off");
                    return;
                }
                ulong polled = ReadGpu64((ulong)(Bank(bank, gc.CP_HQD_PQ_WPTR_POLL_ADDR_HI) & 0xFFFF) << 32 | Bank(bank, gc.CP_HQD_PQ_WPTR_POLL_ADDR));
                if (polled != value)
                    Violations.Add($"compute doorbell 0x{value:x} with its polled write pointer at 0x{polled:x}");
                RunCompute(key, bank, value);
                return;
            }
            Violations.Add($"doorbell {dword} (0x{value:x}) reaches no enabled queue");
        }

        /// <summary>SDMA0 queue 0 runs from its read pointer to <paramref name="writeBytes"/>, or until a poll it cannot satisfy.</summary>
        private void RunSdma(ulong writeBytes)
        {
            GcRegisters gc = Regs.Gc;
            if ((Get(gc.SDMA_F32_CNTL(0)) & GcRegisters.SDMA_F32_CNTL__HALT_MASK) != 0 || (Get(gc.SDMA_QUEUE0_RB_CNTL(0)) & GcRegisters.SDMA_QUEUE0_RB_CNTL__RB_ENABLE_MASK) == 0)
            {
                Violations.Add("SDMA0 rung while halted or with its ring off");
                return;
            }
            ulong ring = ((ulong)Get(gc.SDMA_QUEUE0_RB_BASE_HI(0)) << 32 | Get(gc.SDMA_QUEUE0_RB_BASE(0))) << 8;
            uint mask = (1u << (int)Field.Get(Get(gc.SDMA_QUEUE0_RB_CNTL(0)), GcRegisters.SDMA_QUEUE0_RB_CNTL__RB_SIZE_MASK, GcRegisters.SDMA_QUEUE0_RB_CNTL__RB_SIZE__SHIFT)) - 1;
            ulong rptrAddress = (ulong)Get(gc.SDMA_QUEUE0_RB_RPTR_ADDR_HI(0)) << 32 | Get(gc.SDMA_QUEUE0_RB_RPTR_ADDR_LO(0));
            Set(gc.SDMA_STATUS_REG(0).Address, 0);
            while (_sdmaRptr < writeBytes)
            {
                uint at = (uint)(_sdmaRptr / 4);
                uint D(int k) => ReadGpu32(ring + ((at + (uint)k) & mask) * 4UL);
                uint header = D(0), op = header & 0xFF, sub = header >> 8 & 0xFF;
                uint length;
                switch (op)
                {
                    case Sdma.Op.NOP:
                        length = 1 + (header >> 16 & 0x3FFF);
                        break;
                    case Sdma.Op.WRITE when sub == Sdma.SubOp.WRITE_LINEAR:
                        uint count = (D(3) & Sdma.WRITE_UNTILED.DW_3_count_Mask) + 1;
                        for (int k = 0; k < count; k++)
                            WriteGpu32(Address(D(1), D(2)) + (ulong)k * 4, D(4 + k));
                        length = 4 + count;
                        if (Recording)
                            Packets.Add("sdma WRITE");
                        break;
                    case Sdma.Op.COPY when sub == Sdma.SubOp.COPY_LINEAR:
                        CopyGpu(Address(D(3), D(4)), Address(D(5), D(6)), (D(1) & Sdma.COPY_LINEAR.COUNT_count_Mask) + 1UL);
                        length = 7;
                        if (Recording)
                            Packets.Add("sdma COPY_LINEAR");
                        break;
                    case Sdma.Op.CONST_FILL:
                        ulong fill = Address(D(1), D(2)), bytes = (D(4) & Sdma.CONSTANT_FILL.COUNT_count_Mask) + 1UL;
                        for (ulong k = 0; k < bytes; k += 4)
                            WriteGpu32(fill + k, D(3));
                        length = 5;
                        if (Recording)
                            Packets.Add("sdma CONSTANT_FILL");
                        break;
                    case Sdma.Op.FENCE:
                        WriteGpu32(Address(D(1), D(2)), D(3));
                        length = 4;
                        if (Recording)
                            Packets.Add($"sdma FENCE {D(3)}");
                        break;
                    case Sdma.Op.TRAP:
                        if ((Get(gc.SDMA_CNTL(0)) & GcRegisters.SDMA_CNTL__TRAP_ENABLE_MASK) != 0)
                            Raise(IhClient.Gfx, GfxSources.SDMA_TRAP, ringId: 0, D(1) & Sdma.TRAP.INT_CONTEXT_int_context_Mask);
                        length = 2;
                        if (Recording)
                            Packets.Add("sdma TRAP");
                        break;
                    case Sdma.Op.POLL_REGMEM when (header & Sdma.POLL_REGMEM.HEADER_mem_poll_Mask) != 0:
                        if (!Compare(ReadGpu32(Address(D(1), D(2))) & D(4), D(3), header >> Sdma.POLL_REGMEM.HEADER_func_Shift & 7))
                        {
                            _sdmaStalled = true;
                            if (Recording)
                                Packets.Add("sdma POLL_REGMEM: stalled");
                            return;
                        }
                        length = 6;
                        if (Recording)
                            Packets.Add("sdma POLL_REGMEM");
                        break;
                    default:
                        Violations.Add($"SDMA packet 0x{header:x8} at ring dword {at & mask} is not modelled");
                        _sdmaStalled = true;
                        return;
                }
                _sdmaRptr += length * 4UL;
                WriteGpu64(rptrAddress, _sdmaRptr);
            }
            _sdmaStalled = false;
            Set(gc.SDMA_STATUS_REG(0).Address, GcRegisters.SDMA_STATUS_REG__IDLE_MASK);
        }

        /// <summary>One HQD runs PM4 from its read pointer to <paramref name="writeDwords"/>, or until a wait it cannot satisfy.</summary>
        private void RunCompute(int key, Dictionary<uint, uint> bank, ulong writeDwords)
        {
            GcRegisters gc = Regs.Gc;
            int me = key >> 8, pipe = key >> 4 & 0xF, queue = key & 0xF;
            if ((Get(gc.CP_MEC_CNTL) & GcRegisters.CP_MEC_CNTL__MEC_ME1_HALT_MASK) != 0 || _pipeDead)
                return;
            ulong ring = ((ulong)Bank(bank, gc.CP_HQD_PQ_BASE_HI) << 32 | Bank(bank, gc.CP_HQD_PQ_BASE)) << 8;
            uint mask = (2u << (int)Field.Get(Bank(bank, gc.CP_HQD_PQ_CONTROL), GcRegisters.CP_HQD_PQ_CONTROL__QUEUE_SIZE_MASK, GcRegisters.CP_HQD_PQ_CONTROL__QUEUE_SIZE__SHIFT)) - 1;
            ulong report = (ulong)(Bank(bank, gc.CP_HQD_PQ_RPTR_REPORT_ADDR_HI) & 0xFFFF) << 32 | Bank(bank, gc.CP_HQD_PQ_RPTR_REPORT_ADDR);
            (uint rptr, bool _) = _hqds.TryGetValue(key, out var q) ? q : (0u, false);
            uint target = (uint)writeDwords & mask;
            while (rptr != target)
            {
                uint at = rptr;
                uint D(int k) => ReadGpu32(ring + ((at + (uint)k) & mask) * 4UL);
                uint header = D(0);
                if (header >> 30 != 3)
                {
                    Violations.Add($"compute ring dword {at}: 0x{header:x8} is not a type-3 packet");
                    _hqds[key] = (rptr, true);
                    return;
                }
                uint opcode = header >> 8 & 0xFF, length = (header >> 16 & 0x3FFF) + 2;
                switch (opcode)
                {
                    case Pm4.Opcode.NOP:
                        break;
                    case Pm4.Opcode.WRITE_DATA:
                        if ((D(1) & Pm4.Mec.WRITE_DATA.dst_sel_Mask) >> Pm4.Mec.WRITE_DATA.dst_sel_Shift != Pm4.Mec.WRITE_DATA.dst_sel_Values.memory)
                            Violations.Add("WRITE_DATA to other than memory is not modelled");
                        for (int k = 4; k < length; k++)
                            WriteGpu32(Address(D(2) & ~3u, D(3)) + (ulong)(k - 4) * 4, D(k));
                        if (Recording)
                            Packets.Add("pm4 WRITE_DATA");
                        break;
                    case Pm4.Opcode.RELEASE_MEM:
                        uint dataSel = D(2) >> Pm4.Mec.RELEASE_MEM.data_sel_Shift & 7, intSel = (D(2) & Pm4.Mec.RELEASE_MEM.int_sel_Mask) >> Pm4.Mec.RELEASE_MEM.int_sel_Shift;
                        if ((D(1) & Pm4.Mec.RELEASE_MEM.event_index_Mask) >> Pm4.Mec.RELEASE_MEM.event_index_Shift != Pm4.Mec.RELEASE_MEM.event_index_Values.end_of_pipe)
                            Violations.Add("RELEASE_MEM other than at end of pipe");
                        ulong fence = Address(D(3) & ~3u, D(4));
                        if (dataSel == Pm4.Mec.RELEASE_MEM.data_sel_Values.send_32_bit_low)
                            WriteGpu32(fence, D(5));
                        else if (dataSel == Pm4.Mec.RELEASE_MEM.data_sel_Values.send_64_bit_data)
                            WriteGpu64(fence, D(5) | (ulong)D(6) << 32);
                        if (intSel != 0 && (Get(gc.CP_ME1_PIPE_INT_CNTL(pipe)) & GcRegisters.CP_ME1_PIPE_INT_CNTL__TIME_STAMP_INT_ENABLE_MASK) != 0)
                            Raise(IhClient.GrbmCp, GfxSources.CP_EOP_INTERRUPT, (uint)(queue << 4 | me << 2 | pipe), 0);
                        if (Recording)
                            Packets.Add($"pm4 RELEASE_MEM {D(5)}");
                        break;
                    case Pm4.Opcode.ACQUIRE_MEM:
                        if (Recording)
                            Packets.Add("pm4 ACQUIRE_MEM");
                        break;
                    case Pm4.Opcode.WAIT_REG_MEM:
                        if ((D(1) & Pm4.Mec.WAIT_REG_MEM.mem_space_Mask) >> Pm4.Mec.WAIT_REG_MEM.mem_space_Shift != 1)
                            Violations.Add("WAIT_REG_MEM on a register is not modelled");
                        if (!Compare(ReadGpu32(Address(D(2) & ~3u, D(3))) & D(5), D(4), D(1) & Pm4.Mec.WAIT_REG_MEM.function_Mask))
                        {
                            _hqds[key] = (rptr, true);
                            if (Recording)
                                Packets.Add("pm4 WAIT_REG_MEM: stalled");
                            return;
                        }
                        if (Recording)
                            Packets.Add("pm4 WAIT_REG_MEM");
                        break;
                    case Pm4.Opcode.SET_SH_REG:
                        uint offset = D(1) & Pm4.Mec.SET_SH_REG.reg_offset_Mask;
                        for (int k = 2; k < length; k++)
                            _sh[Pm4.RegisterWindow.SET_SH_REG_START + offset + (uint)k - 2] = D(k);
                        if (Recording)
                            Packets.Add("pm4 SET_SH_REG");
                        break;
                    case Pm4.Opcode.DISPATCH_DIRECT:
                        Dispatch(D(1), D(2), D(3), D(4));
                        if (Recording)
                            Packets.Add("pm4 DISPATCH_DIRECT");
                        break;
                    default:
                        Violations.Add($"PM4 opcode 0x{opcode:x2} at compute ring dword {at} is not modelled");
                        _hqds[key] = (rptr, true);
                        return;
                }
                rptr = (rptr + length) & mask;
                WriteGpu32(report, rptr);
                _hqds[key] = (rptr, false);
            }
        }

        /// <summary>The queue-related registers' side effects; called for every register write.</summary>
        private void QueueWritten(uint address, uint value)
        {
            GcRegisters gc = Regs.Gc;
            if (address == gc.SDMA_QUEUE_RESET_REQ(0).Address && (value & GcRegisters.SDMA_QUEUE_RESET_REQ__QUEUE0_RESET_MASK) != 0)
            {
                if (SdmaQueueResetFails)
                    return;
                SdmaQueueResets++;
                _sdmaStalled = false;
                Set(address, value & ~GcRegisters.SDMA_QUEUE_RESET_REQ__QUEUE0_RESET_MASK);
            }
            else if (address == gc.GRBM_SOFT_RESET.Address && (value & GcRegisters.GRBM_SOFT_RESET__SOFT_RESET_SDMA0_MASK) != 0)
            {
                SdmaSoftResets++;
                _sdmaStalled = false;
            }
            else if (address == gc.SDMA_QUEUE0_RB_RPTR(0).Address)
                _sdmaRptr = _sdmaRptr & ~0xFFFF_FFFFUL | value;
            else if (address == gc.SDMA_QUEUE0_RB_RPTR_HI(0).Address)
                _sdmaRptr = (uint)_sdmaRptr | (ulong)value << 32;
            else if (address == gc.RLC_SAFE_MODE.Address)
                Set(address, value & ~GcRegisters.RLC_SAFE_MODE__CMD_MASK);
            else if (address == gc.SPI_COMPUTE_QUEUE_RESET.Address)
                Set(address, 0);
            else if (address == gc.CP_MEC_CNTL.Address && (value & GcRegisters.CP_MEC_CNTL__MEC_ME1_PIPE0_RESET_MASK) != 0)
            {
                // MEC 1's pipe 0, the one os.net's queue is on.
                PipeResets++;
                _pipeDead = PipeResetFails;
                foreach (int key in new List<int>(_hqds.Keys))
                {
                    if (key >> 4 == Key(1, 0, 0) >> 4)
                        _hqds[key] = (0, false);
                }
            }
        }

        /// <summary>A write to a banked HQD register of the selected slot; a dequeue request acts at once unless a fault says otherwise.</summary>
        private void BankWritten(int key, uint address, uint value)
        {
            GcRegisters gc = Regs.Gc;
            Dictionary<uint, uint> bank = BankOf(key);
            if (address == gc.CP_HQD_DEQUEUE_REQUEST.Address && value != 0)
            {
                bool stalled = _hqds.TryGetValue(key, out var q) && q.Stalled;
                if (stalled && DequeueNeverCompletes)
                    return;
                bank[gc.CP_HQD_ACTIVE.Address] = 0;
                _hqds[key] = (q.Rptr, false);
                if (value == DequeueType.ResetWaves)
                    ComputeQueueResets++;
            }
            else if (address == gc.CP_HQD_PQ_RPTR.Address || address == gc.CP_HQD_PQ_BASE.Address)
                _hqds[key] = (0, false);
        }

        /// <summary>A mode-2 reset: every queue gone, every engine's queue state as at power-up.</summary>
        private void ResetQueues()
        {
            _banks.Clear();
            _hqds.Clear();
            _sh.Clear();
            _sdmaRptr = 0;
            _sdmaStalled = false;
            _pipeDead = false;
        }

        private bool IsBanked(uint address)
        {
            if (_banked == null)
            {
                GcRegisters gc = Regs.Gc;
                _banked = [];
                foreach (Register r in (ReadOnlySpan<Register>)
                         [gc.CP_MQD_BASE_ADDR, gc.CP_MQD_BASE_ADDR_HI, gc.CP_MQD_CONTROL, gc.CP_HQD_ACTIVE, gc.CP_HQD_VMID, gc.CP_HQD_PERSISTENT_STATE,
                          gc.CP_HQD_QUANTUM, gc.CP_HQD_PIPE_PRIORITY, gc.CP_HQD_QUEUE_PRIORITY, gc.CP_HQD_PQ_BASE, gc.CP_HQD_PQ_BASE_HI, gc.CP_HQD_PQ_RPTR,
                          gc.CP_HQD_PQ_RPTR_REPORT_ADDR, gc.CP_HQD_PQ_RPTR_REPORT_ADDR_HI, gc.CP_HQD_PQ_WPTR_POLL_ADDR, gc.CP_HQD_PQ_WPTR_POLL_ADDR_HI,
                          gc.CP_HQD_PQ_WPTR_LO, gc.CP_HQD_PQ_WPTR_HI, gc.CP_HQD_PQ_DOORBELL_CONTROL, gc.CP_HQD_PQ_CONTROL, gc.CP_HQD_IB_CONTROL,
                          gc.CP_HQD_EOP_BASE_ADDR, gc.CP_HQD_EOP_BASE_ADDR_HI, gc.CP_HQD_EOP_CONTROL, gc.CP_HQD_DEQUEUE_REQUEST])
                    _banked.Add(r.Address);
            }
            return _banked.Contains(address);
        }

        /// <summary>The slot <c>GRBM_GFX_CNTL</c> selects now.</summary>
        private int SelectedKey()
        {
            uint select = Values.TryGetValue(Regs.Gc.GRBM_GFX_CNTL.Address, out uint v) ? v : 0;
            return Key((int)Field.Get(select, GcRegisters.GRBM_GFX_CNTL__MEID_MASK, GcRegisters.GRBM_GFX_CNTL__MEID__SHIFT),
                (int)Field.Get(select, GcRegisters.GRBM_GFX_CNTL__PIPEID_MASK, GcRegisters.GRBM_GFX_CNTL__PIPEID__SHIFT),
                (int)Field.Get(select, GcRegisters.GRBM_GFX_CNTL__QUEUEID_MASK, GcRegisters.GRBM_GFX_CNTL__QUEUEID__SHIFT));
        }

        private Dictionary<uint, uint> BankOf(int key)
        {
            if (!_banks.TryGetValue(key, out Dictionary<uint, uint> bank))
                _banks[key] = bank = [];
            return bank;
        }

        private static uint Bank(Dictionary<uint, uint> bank, Register register) => bank.TryGetValue(register.Address, out uint value) ? value : 0;

        private static int Key(int me, int pipe, int queue) => me << 8 | pipe << 4 | queue;

        /// <summary>An IV entry in the IH's ring at the write pointer its writeback holds, and the writeback moved on (the IH's own job).</summary>
        private void Raise(uint client, uint source, uint ringId, uint data0)
        {
            OsssysRegisters oss = Regs.Osssys;
            uint control = Get(oss.IH_RB_CNTL);
            if ((control & OsssysRegisters.IH_RB_CNTL__RB_ENABLE_MASK) == 0)
            {
                Violations.Add($"interrupt (client 0x{client:x}, source 0x{source:x}) with the IH's ring off");
                return;
            }
            ulong ring = ((ulong)Get(oss.IH_RB_BASE_HI) << 32 | Get(oss.IH_RB_BASE)) << 8;
            uint bytes = 4u << (int)Field.Get(control, OsssysRegisters.IH_RB_CNTL__RB_SIZE_MASK, OsssysRegisters.IH_RB_CNTL__RB_SIZE__SHIFT);
            ulong writeBack = (ulong)(Get(oss.IH_RB_WPTR_ADDR_HI) & 0xFFFF) << 32 | Get(oss.IH_RB_WPTR_ADDR_LO);
            uint wptr = ReadGpu32(writeBack) & (bytes - 1);
            ReadOnlySpan<uint> entry = [client | source << 8 | ringId << 16, (uint)InterruptsRaised, 0, 0, data0, 0, 0, 0];
            for (int k = 0; k < entry.Length; k++)
                WriteGpu32(ring + wptr + (ulong)k * 4, entry[k]);
            wptr = (wptr + IvEntry.Bytes) & (bytes - 1);
            WriteGpu32(writeBack, wptr);
            Set(oss.IH_RB_WPTR.Address, wptr);
            InterruptsRaised++;
            Interrupted?.Invoke();
        }

        private static bool Compare(uint value, uint reference, uint function) => function switch
        {
            0 => true,
            1 => value < reference,
            2 => value <= reference,
            3 => value == reference,
            4 => value != reference,
            5 => value >= reference,
            6 => value > reference,
            _ => false,
        };

        private static ulong Address(uint low, uint high) => (ulong)high << 32 | low;

        private uint ReadGpu32(ulong gpu)
        {
            byte* p = Translate(gpu);
            if (p == null)
            {
                Violations.Add($"a read at GPU 0x{gpu:x} does not translate");
                return 0;
            }
            return *(uint*)p;
        }

        private void WriteGpu32(ulong gpu, uint value)
        {
            byte* p = Translate(gpu);
            if (p == null)
                Violations.Add($"a write at GPU 0x{gpu:x} does not translate");
            else
                *(uint*)p = value;
        }

        private ulong ReadGpu64(ulong gpu) => ReadGpu32(gpu) | (ulong)ReadGpu32(gpu + 4) << 32;

        private void WriteGpu64(ulong gpu, ulong value)
        {
            WriteGpu32(gpu, (uint)value);
            WriteGpu32(gpu + 4, (uint)(value >> 32));
        }

        private void CopyGpu(ulong source, ulong destination, ulong bytes)
        {
            for (ulong k = 0; k < bytes; k += 4)
                WriteGpu32(destination + k, ReadGpu32(source + k));
        }
    }
}
