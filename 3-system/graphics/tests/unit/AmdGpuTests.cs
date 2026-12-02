using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using OsNet.Drivers.Amd;
using OsNet.Drivers.Amd.Display;
using OsNet.Drivers.Amd.Interrupts;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Hardware;

namespace OsNet.Kernel.HostTests
{
    /// <summary>
    /// The AMD driver's bring-up (GPU-Device-Plan.md R5) over a model of the 780M (<see cref="AmdGpuModel"/>): what it
    /// writes, in amdgpu's order and values, what it never touches, and that stopping leaves every register as found.
    /// </summary>
    public unsafe class AmdGpuTests
    {
        private const ulong RingGpu = AmdGpu.GartStart;
        private const ulong WritePointerGpu = AmdGpu.GartStart + IhV6_0.RingBytes;

        /// <summary>The tests' system-memory block: room for the IH, the PSP's private buffer and the firmware images.</summary>
        internal const ulong SystemMemoryBytes = 16UL << 20;

        private static readonly AmdGpuOptions Small = new() { SystemMemoryBytes = SystemMemoryBytes };

        [Fact]
        public void TheGartEndsAtTheHoleAndTheWindowFollows()
        {
            Assert.Equal(0x7FFF_E000_0000UL, AmdGpu.GartStart);
            Assert.Equal(0x7FFF_FFFF_FFFFUL, AmdGpu.GartStart + AmdGpu.GartSize - 1);
            Assert.Equal(0x8000_0000_0000UL, AmdGpu.Address32Window);
            Assert.Equal(AmdGpu.GartSize, SystemMemoryHeap.DefaultBytes);
            Assert.Equal(0xFFFF_8000_0000_1000UL, SystemMemoryHeap.Canonical(AmdGpu.Address32Window + 0x1000));
            Assert.Equal(AmdGpu.GartStart, SystemMemoryHeap.Canonical(AmdGpu.GartStart));
            Assert.Equal(SystemMemoryHeap.Address32High, (uint)(SystemMemoryHeap.Canonical(AmdGpu.Address32Window) >> 32));
        }

        /// <summary>
        /// The pinned block (OS-Plan.md D72): its runs, out of order in the model, written into the GART once and in order;
        /// allocations aligned, zeroed, sliced from the array; the order of leaving enforced: nothing given back while an
        /// allocation is live or before the registers are put back.
        /// </summary>
        [Fact]
        public void TheSystemMemoryBlockIsMappedOnceAndSubAllocated()
        {
            var model = new AmdGpuModel();
            void* tableMemory = NativeMemory.AllocZeroed(4096);
            try
            {
                var carveOut = new CarveOut(new DeviceMemory((byte*)tableMemory, 4096, MemoryCaching.WriteCombining), 0x8000000000, 0x640000000);
                int flushes = 0;
                SystemMemoryHeap heap = SystemMemoryHeap.Create(1UL << 20, model);
                Assert.Equal(16, heap.Runs);
                var gart = new Gart(carveOut.Allocate(4096, 4096, "table"), AmdGpu.GartStart, 512 * 4096, heap.DummyPhysical, () => flushes++);
                gart.Clear();
                Assert.Throws<InvalidOperationException>(() => heap.Allocate(4096, "too early"));
                heap.Map(gart);
                Assert.Equal(1, flushes);
                Assert.Equal(AmdGpu.GartStart, heap.GpuBase);
                Assert.Equal(1UL << 20, gart.MappedBytes);
                for (ulong offset = 0; offset < heap.Size; offset += 4096)
                    Assert.Equal(heap.PhysicalAt(offset), PageTableEntry.AddressOf(gart.Entry(heap.GpuBase + offset)));
                // The model's runs run backwards: the block's last 64 KiB has the lowest frame.
                Assert.True(heap.PhysicalAt(0) > heap.PhysicalAt(heap.Size - 4096));
                Assert.Equal(heap.PhysicalAt(heap.Size - 4096), heap.DummyPhysical);

                GpuMemory first = heap.Allocate(4096, "first");
                GpuMemory aligned = heap.Allocate(100, "aligned", 256 << 10);
                Assert.Equal(heap.GpuBase, first.GpuAddress);
                Assert.Equal(0UL, aligned.GpuAddress % (256 << 10));
                Assert.Equal(4096UL, aligned.Length);
                Assert.Equal(GpuMemoryKind.System, aligned.Kind);
                aligned.Memory.Span[5] = 0x5A;
                Assert.Equal(0x5A, *aligned.At(5, 1));
                Assert.Equal(0x5A, *model.Pointer(aligned.Physical + 5));
                Assert.Equal(1, flushes);
                Assert.Throws<OutOfMemoryException>(() => heap.Allocate(1UL << 20, "too much"));
                Assert.Equal(2, heap.Live);
                aligned.Dispose();
                GpuMemory again = heap.Allocate(4096, "again", 256 << 10);
                Assert.Equal(0, again.Memory.Span[5]);

                Assert.False(heap.Unmap());
                again.Dispose();
                first.Dispose();
                Assert.True(heap.Unmap());
                Assert.Equal(2, flushes);
                Assert.Equal(0UL, gart.MappedBytes);
                Assert.Equal(heap.DummyPhysical, gart.Entry(heap.GpuBase));
                Assert.True(heap.Release(registersPutBack: true));
                Assert.Equal(0, model.KeptBlocks);

                SystemMemoryHeap unclean = SystemMemoryHeap.Create(1UL << 20, model);
                unclean.Map(gart);
                Assert.True(unclean.Unmap());
                Assert.False(unclean.Release(registersPutBack: false));
                Assert.True(unclean.Kept);
                Assert.Equal(1, model.KeptBlocks);
            }
            finally
            {
                NativeMemory.Free(tableMemory);
                model.Free();
            }
        }

        [Fact]
        public void BringsTheModelUpLeavingTheGraphicsCoreAndTheDisplayAlone()
        {
            var model = new AmdGpuModel();
            var log = new List<string>();
            try
            {
                using (AmdGpu gpu = AmdGpu.Start(model, log.Add, Small))
                {
                    HashSet<uint> written = model.Writes.Select(w => w.Address).ToHashSet();
                    MmhubRegisters mm = model.Regs.Mmhub;
                    Assert.DoesNotContain(mm.MMMC_VM_FB_LOCATION_BASE.Address, written);
                    Assert.DoesNotContain(mm.MMMC_VM_FB_LOCATION_TOP.Address, written);
                    Assert.DoesNotContain(mm.MMMC_VM_FB_OFFSET.Address, written);
                    Dictionary<uint, string> gc = AmdGpuModel.NamesOf(model.Regs.Gc);
                    Dictionary<uint, string> others = new object[] { model.Regs.Mmhub, model.Regs.Nbio, model.Regs.Osssys, model.Regs.Dcn }
                        .SelectMany(AmdGpuModel.NamesOf).GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.First().Value);
                    Assert.Empty(model.Touched.Where(gc.ContainsKey).Select(a => $"0x{a:x}: GC's {gc[a]}, touched as {others.GetValueOrDefault(a, "?")}"));
                    // The PSP's only register read is step 1's C2PMSG_33; nothing of it is written.
                    Assert.Equal([FixedRegisters.MP0_SMN_C2PMSG_33], AmdGpuModel.AddressesOf(model.Regs.Mp0).Intersect(model.Touched));
                    Assert.Empty(AmdGpuModel.AddressesOf(model.Regs.Mp0).Intersect(written));
                    Assert.Empty(AmdGpuModel.AddressesOf(model.Regs.Mp1).Intersect(model.Touched));
                    Assert.Empty(AmdGpuModel.AddressesOf(model.Regs.Dcn).Intersect(written));

                    Assert.Equal(AmdGpuModel.CarveOutGpu, gpu.FrameBuffer.Base);
                    Assert.Equal(AmdGpuModel.CarveOutPhysical, gpu.FrameBuffer.Physical);
                    Assert.Equal(15UL << 20, gpu.FirmwareFramebuffer);    // 1440 rows of 10,240 bytes, to 1 MiB

                    // mmhub_v3_0_1_init_gart_aperture_regs()
                    Gart gart = gpu.SystemMemory.Gart;
                    ulong tableBase = (ulong)model.Get(mm.MMVM_CONTEXT_PAGE_TABLE_BASE_ADDR_HI32(0)) << 32 | model.Get(mm.MMVM_CONTEXT_PAGE_TABLE_BASE_ADDR_LO32(0));
                    Assert.Equal(gart.TablePhysical | 1, tableBase);
                    ulong tableOffset = gart.TablePhysical - AmdGpuModel.CarveOutPhysical;
                    Assert.True(tableOffset >= 15UL << 20 && tableOffset + (1UL << 20) <= AmdGpuModel.CarveOutBytes - (2UL << 20), $"table at 0x{tableOffset:x}");
                    Assert.Equal(unchecked((uint)(AmdGpu.GartStart >> 12)), model.Get(mm.MMVM_CONTEXT_PAGE_TABLE_START_ADDR_LO32(0)));
                    Assert.Equal((uint)(AmdGpu.GartStart >> 44), model.Get(mm.MMVM_CONTEXT_PAGE_TABLE_START_ADDR_HI32(0)));
                    Assert.Equal((uint)(gart.End >> 12), model.Get(mm.MMVM_CONTEXT_PAGE_TABLE_END_ADDR_LO32(0)));
                    // mmhub_v3_0_1_init_system_aperture_regs(), AGP off
                    Assert.Equal(0x200000u, model.Get(mm.MMMC_VM_SYSTEM_APERTURE_LOW_ADDR));
                    Assert.Equal(0x2007FFu, model.Get(mm.MMMC_VM_SYSTEM_APERTURE_HIGH_ADDR));
                    Assert.Equal(0xFFFFFFu, model.Get(mm.MMMC_VM_AGP_BOT));
                    Assert.Equal(0u, model.Get(mm.MMMC_VM_AGP_TOP));
                    // init_tlb_regs(): L1 TLB, system access mode 3, advanced driver model, MTYPE UC
                    uint tlb = model.Get(mm.MMMC_VM_MX_L1_TLB_CNTL);
                    Assert.Equal(1u, Field.Get(tlb, MmhubRegisters.MMMC_VM_MX_L1_TLB_CNTL__ENABLE_L1_TLB_MASK, MmhubRegisters.MMMC_VM_MX_L1_TLB_CNTL__ENABLE_L1_TLB__SHIFT));
                    Assert.Equal(3u, Field.Get(tlb, MmhubRegisters.MMMC_VM_MX_L1_TLB_CNTL__SYSTEM_ACCESS_MODE_MASK, MmhubRegisters.MMMC_VM_MX_L1_TLB_CNTL__SYSTEM_ACCESS_MODE__SHIFT));
                    Assert.Equal(3u, Field.Get(tlb, MmhubRegisters.MMMC_VM_MX_L1_TLB_CNTL__MTYPE_MASK, MmhubRegisters.MMMC_VM_MX_L1_TLB_CNTL__MTYPE__SHIFT));
                    // the L2's defaults from mmhub_v3_0_1.c with translate_further's other values
                    Assert.Equal(9u, Field.Get(model.Get(mm.MMVM_L2_CNTL3), MmhubRegisters.MMVM_L2_CNTL3__BANK_SELECT_MASK, MmhubRegisters.MMVM_L2_CNTL3__BANK_SELECT__SHIFT));
                    // VMID 0 on, flat, with its fault interrupts
                    uint context = model.Get(mm.MMVM_CONTEXT_CNTL(0));
                    Assert.Equal(1u, Field.Get(context, MmhubRegisters.MMVM_CONTEXT_CNTL__ENABLE_CONTEXT_MASK, MmhubRegisters.MMVM_CONTEXT_CNTL__ENABLE_CONTEXT__SHIFT));
                    Assert.Equal(0u, Field.Get(context, MmhubRegisters.MMVM_CONTEXT_CNTL__PAGE_TABLE_DEPTH_MASK, MmhubRegisters.MMVM_CONTEXT_CNTL__PAGE_TABLE_DEPTH__SHIFT));
                    Assert.NotEqual(0u, context & MmhubRegisters.MMVM_CONTEXT_CNTL__VALID_PROTECTION_FAULT_ENABLE_INTERRUPT_MASK);
                    // contexts 1-15 left alone
                    for (int vmid = 1; vmid < 16; vmid++)
                        Assert.DoesNotContain(mm.MMVM_CONTEXT_CNTL(vmid).Address, written);

                    // The order: the table's range, the aperture, the TLB, the L2, VMID 0, the engines, then the flush.
                    int First(Register r) => model.Writes.FindIndex(w => w.Address == r.Address);
                    int[] order = [First(mm.MMVM_CONTEXT_PAGE_TABLE_BASE_ADDR_LO32(0)), First(mm.MMMC_VM_SYSTEM_APERTURE_LOW_ADDR), First(mm.MMMC_VM_MX_L1_TLB_CNTL),
                        First(mm.MMVM_L2_CNTL), First(mm.MMVM_CONTEXT_CNTL(0)), First(mm.MMVM_INVALIDATE_ENG_ADDR_RANGE_LO32(0)), First(mm.MMVM_INVALIDATE_ENG_REQ(17))];
                    Assert.Equal(order.Order(), order);
                    Assert.True(order[0] >= 0);

                    // The IH: its ring and write pointer in the GART, system and snooped; MC_SPACE 4.
                    OsssysRegisters oss = model.Regs.Osssys;
                    Assert.Equal(unchecked((uint)(RingGpu >> 8)), model.Get(oss.IH_RB_BASE));
                    Assert.Equal((uint)(RingGpu >> 40) & 0xFF, model.Get(oss.IH_RB_BASE_HI));
                    Assert.Equal(unchecked((uint)WritePointerGpu), model.Get(oss.IH_RB_WPTR_ADDR_LO));
                    uint control = model.Get(oss.IH_RB_CNTL);
                    Assert.Equal(4u, Field.Get(control, OsssysRegisters.IH_RB_CNTL__MC_SPACE_MASK, OsssysRegisters.IH_RB_CNTL__MC_SPACE__SHIFT));
                    Assert.Equal(16u, Field.Get(control, OsssysRegisters.IH_RB_CNTL__RB_SIZE_MASK, OsssysRegisters.IH_RB_CNTL__RB_SIZE__SHIFT));
                    uint on = OsssysRegisters.IH_RB_CNTL__RB_ENABLE_MASK | OsssysRegisters.IH_RB_CNTL__ENABLE_INTR_MASK | OsssysRegisters.IH_RB_CNTL__MC_SNOOP_MASK
                        | OsssysRegisters.IH_RB_CNTL__WPTR_WRITEBACK_ENABLE_MASK | OsssysRegisters.IH_RB_CNTL__RPTR_REARM_MASK;
                    Assert.Equal(on, control & on);
                    ulong entry = gart.Entry(RingGpu);
                    Assert.Equal(SystemMemoryHeap.Flags, PageTableEntry.FlagsOf(entry));
                    Assert.Equal(MemoryType.Uncached, PageTableEntry.TypeOf(entry));
                    // The block mapped whole, twice (the engines' range and the 32-bit window, Tech-Debt S113): the IH's ring
                    // and write pointer are its first allocations, the rest free.
                    Assert.Equal(2 * SystemMemoryBytes, gart.MappedBytes);
                    Assert.Equal(AmdGpu.GartStart, gart.Start);
                    Assert.Equal(AmdGpu.Address32Window + AmdGpu.GartSize - 1, gart.End);
                    Assert.Equal(PageTableEntry.AddressOf(entry), PageTableEntry.AddressOf(gart.Entry(AmdGpu.Address32Window)));
                    Assert.Equal(SystemMemoryHeap.Canonical(AmdGpu.Address32Window), gpu.SystemMemory.WindowBase);
                    Assert.Equal(SystemMemoryBytes - IhV6_0.RingBytes - 2 * 4096UL, gpu.SystemMemory.FreeBytes);
                    Assert.Equal(gpu.SystemMemory.DummyPhysical, PageTableEntry.AddressOf(gart.Entry(gart.End)));

                    Assert.Contains(log, l => l.Contains("MMVM_INVALIDATE_ENG17_ACK: 0x00000001 after", StringComparison.Ordinal));
                    Assert.Contains(log, l => l.StartsWith("amdgpu: running:", StringComparison.Ordinal));
                    Assert.Contains(gpu.Describe(), l => l.StartsWith("gfx: GFXOFF never allowed", StringComparison.Ordinal));
                }
                // On the 780M's bases these NBIO registers lie beyond the 512 KiB BAR, so they go through PCIE_INDEX2/DATA2,
                // as amdgpu's WREG32_SOC15 sends them (amdgpu_device_wreg()).
                Dictionary<uint, string> names = AmdGpuModel.NamesOf(model.Regs.Nbio);
                Assert.Equal(["BIF0_PCIE_MST_CTRL_3", "BIF_BX1_INTERRUPT_CNTL", "BIF_BX1_INTERRUPT_CNTL2", "GDC0_BIF_IH_DOORBELL_RANGE"],
                    model.Indirect.Select(a => names.GetValueOrDefault(a, $"0x{a:x}")).Order(StringComparer.Ordinal));
                Assert.True(model.Disposed);
                Assert.Equal(0, model.KeptBlocks);
                AssertPutBack(model);
            }
            finally
            {
                model.Free();
            }
        }

        [Fact]
        public void StopsAtAnUnansweredFlushAndPutsBackWhatItWrote()
        {
            var model = new AmdGpuModel { Acknowledge = false };
            var log = new List<string>();
            try
            {
                BringUpStoppedException stopped = Assert.Throws<BringUpStoppedException>(() => AmdGpu.Start(model, log.Add, Small));
                Assert.Contains("MMVM_INVALIDATE_ENG17_ACK", stopped.Message);
                Assert.DoesNotContain(model.Writes, w => w.Address == model.Regs.Osssys.IH_RB_BASE.Address);
                Assert.True(model.Disposed);
                Assert.Equal(0, model.KeptBlocks);
                AssertPutBack(model);
            }
            finally
            {
                model.Free();
            }
        }

        [Fact]
        public void TakesTheRingsEntriesAndGivesTheReadPointerBack()
        {
            var model = new AmdGpuModel();
            try
            {
                using AmdGpu gpu = AmdGpu.Start(model, _ => { }, Small);
                Gart gart = gpu.SystemMemory.Gart;
                uint* ring = (uint*)model.Pointer(PageTableEntry.AddressOf(gart.Entry(RingGpu)));
                uint* writeBack = (uint*)model.Pointer(PageTableEntry.AddressOf(gart.Entry(WritePointerGpu)));
                var seen = new List<IvEntry>();
                using (gpu.Interrupts.Register(IhClient.Dcn, 0x1E, (in IvEntry e) => seen.Add(e)))
                {
                    Iv(ring, 0, IhClient.Dcn, 0x1E, 7);
                    Iv(ring, 1, IhClient.Bif, 0x33, 8);
                    Volatile.Write(ref *writeBack, 2 * IvEntry.Bytes);
                    gpu.Interrupts.Drain();
                }
                Assert.Equal(7u, Assert.Single(seen).Data0);
                Assert.Equal(1, gpu.Interrupts.Unhandled);
                Assert.Equal(IhClient.Bif, gpu.Interrupts.LastUnhandled.Value.ClientId);
                Assert.Equal(64u, model.Get(model.Regs.Osssys.IH_RB_RPTR));

                // An overflow: the writeback says so and the register confirms; the oldest entry (the write pointer's own slot)
                // was overwritten, so the rest of the ring is taken, from the one after it, and the overflow is cleared.
                long entries = gpu.Interrupts.Entries;
                model.Values[model.Regs.Osssys.IH_RB_WPTR.Address] = 2 * IvEntry.Bytes | OsssysRegisters.IH_RB_WPTR__RB_OVERFLOW_MASK;
                Volatile.Write(ref *writeBack, 2 * IvEntry.Bytes | OsssysRegisters.IH_RB_WPTR__RB_OVERFLOW_MASK);
                int controlWrites = model.Writes.Count(w => w.Address == model.Regs.Osssys.IH_RB_CNTL.Address);
                gpu.Interrupts.Drain();
                Assert.Equal(1, gpu.Interrupts.Overflows);
                Assert.Equal(controlWrites + 2, model.Writes.Count(w => w.Address == model.Regs.Osssys.IH_RB_CNTL.Address));
                Assert.Equal(entries + IhV6_0.RingBytes / IvEntry.Bytes - 1, gpu.Interrupts.Entries);
                Assert.Equal(64u, model.Get(model.Regs.Osssys.IH_RB_RPTR));
            }
            finally
            {
                model.Free();
            }
        }

        [Fact]
        public void RaisesTheLineInterruptAndPutsItsRegistersBack()
        {
            var model = new AmdGpuModel();
            try
            {
                using AmdGpu gpu = AmdGpu.Start(model, _ => { }, Small);
                Gart gart = gpu.SystemMemory.Gart;
                uint* ring = (uint*)model.Pointer(PageTableEntry.AddressOf(gart.Entry(RingGpu)));
                uint* writeBack = (uint*)model.Pointer(PageTableEntry.AddressOf(gart.Entry(WritePointerGpu)));
                DcnRegisters dcn = model.Regs.Dcn;
                var injector = new Thread(() =>
                {
                    for (int i = 0; i < 3; i++)
                    {
                        Thread.Sleep(50);
                        Iv(ring, i, IhClient.Dcn, DisplayLineInterrupt.Sources[0], 0);
                        Volatile.Write(ref *writeBack, (uint)(i + 1) * IvEntry.Bytes);
                    }
                });
                injector.Start();
                LineInterruptResult result = DisplayLineInterrupt.Run(gpu.Exchanges, dcn, gpu.Interrupts, 0, TimeSpan.FromMilliseconds(700));
                injector.Join();

                Assert.Equal(3, result.Interrupts);
                Assert.Equal(1478, result.Line);
                Assert.Equal(1478u | 1479u << 16, model.Writes.First(w => w.Address == dcn.OTG_OTG_VERTICAL_INTERRUPT0_POSITION(0).Address).Value);
                Assert.Contains(model.Writes, w => w.Address == dcn.OTG_OTG_VERTICAL_INTERRUPT0_CONTROL(0).Address
                    && (w.Value & DcnRegisters.OTG_OTG_VERTICAL_INTERRUPT0_CONTROL__OTG_VERTICAL_INTERRUPT0_INT_ENABLE_MASK) != 0);
                Assert.Equal(0u, model.Get(dcn.OTG_OTG_VERTICAL_INTERRUPT0_CONTROL(0)));
                Assert.Equal(0u, model.Get(dcn.OTG_OTG_VERTICAL_INTERRUPT0_POSITION(0)));
                // Nothing of the display but the line interrupt's two registers.
                HashSet<uint> display = AmdGpuModel.AddressesOf(dcn);
                Assert.Equal(new[] { dcn.OTG_OTG_VERTICAL_INTERRUPT0_CONTROL(0).Address, dcn.OTG_OTG_VERTICAL_INTERRUPT0_POSITION(0).Address }.Order(),
                    model.Writes.Select(w => w.Address).Where(display.Contains).Distinct().Order());
            }
            finally
            {
                model.Free();
            }
        }

        [Fact]
        public void TheCarveOutHandsOutFromTheTopAroundItsReservations()
        {
            void* memory = NativeMemory.AllocZeroed(64 << 20);
            try
            {
                var carveOut = new CarveOut(new DeviceMemory((byte*)memory, 64 << 20, MemoryCaching.WriteCombining), 0x8000000000, 0x640000000);
                carveOut.Reserve(0, 15 << 20, "framebuffer");
                carveOut.Reserve((64 << 20) - (2 << 20), 2 << 20, "firmware");
                GpuMemory table = carveOut.Allocate(1 << 20, 4096, "table");
                Assert.Equal(0x8000000000UL + (61UL << 20), table.GpuAddress);
                Assert.Equal(0x640000000UL + (61UL << 20), table.Physical);
                GpuMemory aligned = carveOut.Allocate(4096, 1 << 20, "aligned");
                Assert.Equal(0UL, (aligned.GpuAddress - 0x8000000000) % (1 << 20));
                Assert.True(aligned.GpuAddress < table.GpuAddress);
                Assert.Throws<ArgumentException>(() => carveOut.Reserve(10 << 20, 4096, "overlap"));
                Assert.Throws<OutOfMemoryException>(() => carveOut.Allocate(48UL << 20, 4096, "too much"));
                ulong free = carveOut.FreeBytes;
                table.Memory.Span[(1 << 20) - 1] = 7;
                Assert.Equal(7, *table.At((1 << 20) - 1, 1));
                Assert.Equal(1 << 20, table.Memory.Length);
                table.Dispose();
                table.Dispose();
                Assert.Equal(free + (1UL << 20), carveOut.FreeBytes);
                Assert.Throws<ObjectDisposedException>(() => table.At(0, 4));
                Assert.Throws<ObjectDisposedException>(() => table.Memory);
            }
            finally
            {
                NativeMemory.Free(memory);
            }
        }

        [Fact]
        public void TheGartMapsUnmapsAndFlushesEachTime()
        {
            void* tableMemory = NativeMemory.AllocZeroed(4096);
            try
            {
                var carveOut = new CarveOut(new DeviceMemory((byte*)tableMemory, 4096, MemoryCaching.WriteCombining), 0x8000000000, 0x640000000);
                GpuMemory table = carveOut.Allocate(4096, 4096, "table");
                int flushes = 0;
                var gart = new Gart(table, 0x7FFF00000000, 512 * 4096, 0x1000, () => flushes++);
                gart.Clear();
                Assert.Equal(0x1000UL, gart.Entry(gart.Start));
                ulong at = gart.Map(0x123000, 3 * 4096, PteFlags.Valid | PteFlags.System, MemoryType.Uncached);
                Assert.Equal(gart.Start, at);
                Assert.Equal(1, flushes);
                Assert.Equal(0x124000UL | 3 | 3UL << 48, gart.Entry(at + 4096));
                Assert.Equal(0x1000UL, gart.Entry(at + 3 * 4096));
                gart.Unmap(at, 3 * 4096);
                Assert.Equal(2, flushes);
                Assert.Equal(0x1000UL, gart.Entry(at + 4096));
                Assert.Equal(0UL, gart.MappedBytes);
                Assert.Throws<ArgumentException>(() => gart.Map(0x123004, 4096, PteFlags.Valid, MemoryType.Uncached));
            }
            finally
            {
                NativeMemory.Free(tableMemory);
            }
        }

        [Fact]
        public void PageTableEntriesAreEncodedAsAmdgpuDoes()
        {
            ulong entry = PageTableEntry.Encode(0x1_2345_6000, SystemMemoryHeap.Flags, MemoryType.Uncached);
            // VALID | SYSTEM | SNOOPED | EXECUTABLE | READABLE | WRITEABLE, MTYPE_UC at bit 48 (amdgpu_vm.h)
            Assert.Equal(0x1_2345_6000UL | 0x77 | 3UL << 48, entry);
            Assert.Throws<ArgumentException>(() => PageTableEntry.Encode(0x1_0000_0000_0000, PteFlags.Valid, MemoryType.Uncached));
            Assert.Throws<ArgumentException>(() => PageTableEntry.Encode(0x1001, PteFlags.Valid, MemoryType.Uncached));
        }

        [Fact]
        public void RangesAreReservedAndAllocatedAlignedFromEitherEnd()
        {
            var ranges = new RangeAllocator(1 << 20, 4096);
            ranges.Reserve(0, 5000);
            Assert.Equal((1UL << 20) - 8192, ranges.FreeBytes);
            Assert.Equal(8192UL, ranges.Allocate(4096));
            Assert.Equal(65536UL, ranges.Allocate(4096, 65536, fromTop: false));
            Assert.Equal((1UL << 20) - 65536, ranges.Allocate(4096, 65536, fromTop: true));
            Assert.Equal((1UL << 20) - 4096, ranges.Allocate(4096, 4096, fromTop: true));
            Assert.Equal(RangeAllocator.None, ranges.Allocate(4096, 2048, fromTop: true));
            Assert.Throws<ArgumentException>(() => ranges.Reserve(8192, 4096));
            ranges.Free(65536, 4096);
            ranges.Reserve(65536, 4096);
        }

        /// <summary>Every register the driver wrote holds what the model started with, the operations it started excepted.</summary>
        private static void AssertPutBack(AmdGpuModel model)
        {
            MmhubRegisters mm = model.Regs.Mmhub;
            HashSet<uint> requests = [mm.MMVM_INVALIDATE_ENG_REQ(17).Address, mm.MMVM_INVALIDATE_ENG_SEM(17).Address, mm.MMVM_L2_CNTL2.Address];
            foreach (uint address in model.Writes.Select(w => w.Address).Distinct())
            {
                if (!requests.Contains(address))
                    Assert.True(model.Values[address] == model.Initial(address), $"0x{address:x} holds 0x{model.Values[address]:x}, found 0x{model.Initial(address):x}");
            }
        }

        private static void Iv(uint* ring, int slot, uint client, uint source, uint data)
        {
            uint* entry = ring + slot * IvEntry.Bytes / 4;
            entry[0] = client | source << 8;
            entry[1] = 1000u + (uint)slot;
            entry[4] = data;
        }
    }
}
