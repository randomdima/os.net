using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OsNet.Drivers.Amd.Display;
using OsNet.Drivers.Amd.Discovery;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Hardware;

namespace OsNet.Kernel.HostTests
{
    /// <summary>
    /// The inherited display pipe (GPU-Device-Plan.md R4) over a model of DCN 3.1.4's registers at the 780M's own
    /// addresses: the pipe found as the firmware left it, flips written in amdgpu's order and nowhere else, and the waits.
    /// </summary>
    public class AmdDcnScanoutTests
    {
        private const ulong Console = 0x80_0000_0000, Second = 0x80_0100_0000;

        private static DcnRegisters Dcn()
        {
            using Stream stream = typeof(AmdDcnScanoutTests).Assembly.GetManifestResourceStream("780m-ip-discovery.bin");
            var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            return AmdRegisters.From(IpDiscoveryTable.Parse(bytes.ToArray())).Dcn;
        }

        /// <summary>
        /// The registers as R1 read them: pipe 0 powered and showing <see cref="Console"/> on OTG0, pipes 1-3 powered
        /// but blanked. A write of the address's low half sets the flip pending; <see cref="Latch"/> is the vertical
        /// update that takes it; <see cref="NextFrame"/> moves the frame counter.
        /// </summary>
        private sealed class DisplayModel : IRegisterSpace
        {
            private readonly DcnRegisters _dcn;
            private readonly Dictionary<uint, uint> _values = [];
            public readonly List<(uint Offset, uint Value)> Writes = [];

            public DisplayModel(DcnRegisters dcn, uint flipControl = 0)
            {
                _dcn = dcn;
                for (int pipe = 0; pipe < 4; pipe++)
                {
                    Set(dcn.DOMAIN_PG_STATUS(pipe), 0);
                    Set(dcn.HUBP_DCHUBP_CNTL(pipe), pipe == 0 ? 0u : 1u);           // HUBP_BLANK_EN, VTG 0
                    Set(dcn.OTG_OTG_CONTROL(pipe), pipe == 0 ? 0x00010201u : 0u);   // R1's OTG_CONTROL, OTG_MASTER_EN
                }
                Set(dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS_HIGH(0), (uint)(Console >> 32));
                Set(dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS(0), unchecked((uint)Console));
                Set(dcn.HUBPREQ_DCSURF_SURFACE_EARLIEST_INUSE_HIGH(0), (uint)(Console >> 32));
                Set(dcn.HUBPREQ_DCSURF_SURFACE_EARLIEST_INUSE(0), unchecked((uint)Console));
                Set(dcn.HUBPREQ_DCSURF_FLIP_CONTROL(0), flipControl);
                Set(dcn.HUBP_DCSURF_PRI_VIEWPORT_DIMENSION(0), 1440u << 16 | 2560);
                Set(dcn.HUBPREQ_DCSURF_SURFACE_PITCH(0), 2559);
                Set(dcn.HUBP_DCSURF_SURFACE_CONFIG(0), 8);
                Set(dcn.OTG_OTG_V_TOTAL(0), 1480);
                Set(dcn.OTG_OTG_V_BLANK_START_END(0), 38u << 16 | 1478);
                Set(dcn.OTG_OTG_STATUS_FRAME_COUNT(0), 40627);
            }

            public uint this[Register register] => _values.GetValueOrDefault((uint)register.ByteOffset);

            private void Set(Register register, uint value) => _values[(uint)register.ByteOffset] = value;

            public void Latch()
            {
                lock (Writes)
                {
                    Set(_dcn.HUBPREQ_DCSURF_SURFACE_EARLIEST_INUSE_HIGH(0), this[_dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS_HIGH(0)]);
                    Set(_dcn.HUBPREQ_DCSURF_SURFACE_EARLIEST_INUSE(0), this[_dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS(0)]);
                    Set(_dcn.HUBPREQ_DCSURF_FLIP_CONTROL(0), this[_dcn.HUBPREQ_DCSURF_FLIP_CONTROL(0)] & ~DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_FLIP_PENDING_MASK);
                }
            }

            public void NextFrame()
            {
                lock (Writes)
                    Set(_dcn.OTG_OTG_STATUS_FRAME_COUNT(0), (this[_dcn.OTG_OTG_STATUS_FRAME_COUNT(0)] + 1) & DcnRegisters.OTG_OTG_STATUS_FRAME_COUNT__OTG_FRAME_COUNT_MASK);
            }

            public uint Read32(uint offset)
            {
                lock (Writes)
                    return _values.GetValueOrDefault(offset);
            }

            public void Write32(uint offset, uint value)
            {
                lock (Writes)
                {
                    Writes.Add((offset, value));
                    _values[offset] = value;
                    if (offset == (uint)_dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS(0).ByteOffset)
                        _values[(uint)_dcn.HUBPREQ_DCSURF_FLIP_CONTROL(0).ByteOffset] |= DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_FLIP_PENDING_MASK;
                }
            }

            public byte Read8(uint offset) => throw new InvalidOperationException();
            public ushort Read16(uint offset) => throw new InvalidOperationException();
            public void Write8(uint offset, byte value) => throw new InvalidOperationException();
            public void Write16(uint offset, ushort value) => throw new InvalidOperationException();
        }

        [Fact]
        public void InheritsThePipeTheFirmwareLit()
        {
            DcnRegisters dcn = Dcn();
            DcnScanout scanout = DcnScanout.Inherit(new DisplayModel(dcn), dcn, out string why);

            Assert.Null(why);
            Assert.Equal((0, 0), (scanout.Pipe, scanout.TimingGenerator));
            Assert.Equal(Console, scanout.FirmwareSurface);
            Assert.Equal((2560, 1440, 2560), (scanout.Width, scanout.Height, scanout.PitchPixels));
            Assert.Equal(DcnScanout.PixelFormatArgb8888, scanout.PixelFormat);
            Assert.Equal((1481, 1478, 38), (scanout.VerticalTotal, scanout.VerticalBlankStart, scanout.VerticalBlankEnd));
            Assert.Equal(2560UL * 1440 * 4, scanout.SurfaceBytes);
            Assert.False(scanout.FirmwareFlipImmediate);
            Assert.False(scanout.IsFlipPending);
            Assert.Equal(40627u, scanout.FrameCount);
        }

        [Fact]
        public void NoPipeWhenTheTimingGeneratorIsOff()
        {
            DcnRegisters dcn = Dcn();
            var model = new DisplayModel(dcn);
            model.Write32((uint)dcn.OTG_OTG_CONTROL(0).ByteOffset, 0);

            Assert.Null(DcnScanout.Inherit(model, dcn, out string why));
            Assert.NotNull(why);
        }

        [Fact]
        public void AFlipWritesTheHighHalfThenTheLowAndNothingElse()
        {
            DcnRegisters dcn = Dcn();
            var model = new DisplayModel(dcn);
            DcnScanout scanout = DcnScanout.Inherit(model, dcn, out _);

            scanout.Show(Second);

            Assert.Equal([((uint)dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS_HIGH(0).ByteOffset, 0x80u), ((uint)dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS(0).ByteOffset, 0x01000000u)],
                         model.Writes);
            Assert.Equal(Second, scanout.RequestedSurface);
            Assert.True(scanout.IsFlipPending);
            Assert.Equal(Console, scanout.ScanningSurface);
            model.Latch();
            Assert.False(scanout.IsFlipPending);
            Assert.Equal(Second, scanout.ScanningSurface);
        }

        [Fact]
        public void AnImmediateFlipSetsTheFlipTypeAndTheFirmwaresComesBack()
        {
            DcnRegisters dcn = Dcn();
            var model = new DisplayModel(dcn, flipControl: 0x00000010);         // a VUPDATE skip count the flip must keep
            DcnScanout scanout = DcnScanout.Inherit(model, dcn, out _);
            Register flipControl = dcn.HUBPREQ_DCSURF_FLIP_CONTROL(0);

            scanout.Show(Second, immediate: true);
            Assert.Equal(0x10u | DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_FLIP_TYPE_MASK, model.Writes[0].Value);
            Assert.Equal((uint)flipControl.ByteOffset, model.Writes[0].Offset);
            model.Latch();

            using var latch = new Timer(_ => model.Latch(), null, 20, Timeout.Infinite);
            Assert.True(scanout.ShowFirmwareSurface(TimeSpan.FromSeconds(5)));

            Assert.Equal(Console, scanout.RequestedSurface);
            Assert.Equal(Console, scanout.ScanningSurface);
            Assert.Equal(0x10u, model[flipControl]);
            HashSet<uint> allowed = [(uint)flipControl.ByteOffset, (uint)dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS(0).ByteOffset, (uint)dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS_HIGH(0).ByteOffset];
            Assert.All(model.Writes, w => Assert.Contains(w.Offset, allowed));
        }

        [Fact]
        public void RestoringWhatIsShownWritesNoAddress()
        {
            DcnRegisters dcn = Dcn();
            var model = new DisplayModel(dcn);
            DcnScanout scanout = DcnScanout.Inherit(model, dcn, out _);

            Assert.True(scanout.ShowFirmwareSurface(TimeSpan.FromSeconds(1)));
            Assert.Empty(model.Writes);
        }

        [Fact]
        public void WaitForFlipTimesOutWhileNothingLatches()
        {
            DcnRegisters dcn = Dcn();
            var model = new DisplayModel(dcn);
            DcnScanout scanout = DcnScanout.Inherit(model, dcn, out _);

            scanout.Show(Second);
            Assert.False(scanout.WaitForFlip(TimeSpan.FromMilliseconds(30)));
            Task.Delay(20).ContinueWith(_ => model.Latch());
            Assert.True(scanout.WaitForFlip(TimeSpan.FromSeconds(5)));
        }

        [Fact]
        public void WaitForVerticalBlankReturnsTheNextFrameOrThrowsWhenTheCounterStops()
        {
            DcnRegisters dcn = Dcn();
            var model = new DisplayModel(dcn);
            DcnScanout scanout = DcnScanout.Inherit(model, dcn, out _);
            uint frame = scanout.FrameCount;

            Assert.Throws<TimeoutException>(() => scanout.WaitForVerticalBlank(frame, TimeSpan.FromMilliseconds(30)));
            Task.Delay(20).ContinueWith(_ => model.NextFrame());
            Assert.Equal(frame + 1, scanout.WaitForVerticalBlank(frame, TimeSpan.FromSeconds(5)));
        }

        [Theory]
        [InlineData(0UL)]
        [InlineData(0x80_0000_0080UL)]
        [InlineData(0x1_0000_0000_0000UL)]
        public void RefusesAnAddressThePipeCannotTake(ulong surface)
        {
            DcnRegisters dcn = Dcn();
            var model = new DisplayModel(dcn);
            DcnScanout scanout = DcnScanout.Inherit(model, dcn, out _);

            Assert.Throws<ArgumentException>(() => scanout.Show(surface));
            Assert.Empty(model.Writes);
        }
    }
}
