using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using OsNet.Devices;
using OsNet.Drivers.Amd;
using OsNet.Drivers.Amd.Display;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Hardware;
using OsNet.Runtime;
using OsNet.Vulkan;
using OsNet.Vulkan.Abi;
using OsNet.Vulkan.Amd;
using Xunit;

namespace OsNet.Kernel.HostTests
{
    /// <summary>
    /// GPU-Device-Plan.md R11's presentation port on the 780M's inherited display, over the driver's model with its display
    /// clock: flips at the vertical update one a frame, the refresh grid, the copy paths, the capture of what the pipe
    /// fetches, every way back to the console's framebuffer (a port's end, a suspended port's end, the driver's stop, a
    /// panic), nothing allocated per present, and a swapchain of the unchanged front end presenting through it.
    /// </summary>
    [Collection(nameof(VulkanFrontEndTests))]
    public unsafe class AmdPresentationTests
    {
        private const ulong Console = SimulatedGpu.CarveOutGpu;
        private const int Width = 2560, Height = 1440, Pitch = Width * 4;
        private static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(5);

        /// <summary>The model started to R5's level (the IH on) with its display clock at <paramref name="frame"/>, or still with none; checked clean after.</summary>
        private static void WithDisplay(Action<AmdGpuModel, AmdGpu> test, TimeSpan? frame = null, PresentPath path = PresentPath.Flip, byte[] monitorEdid = null)
        {
            var model = new AmdGpuModel();
            var log = new List<string>();
            try
            {
                using (AmdGpu gpu = AmdGpu.Start(model, log.Add, new AmdGpuOptions { SystemMemoryBytes = 16UL << 20, Present = path, MonitorEdid = monitorEdid }))
                {
                    model.Interrupted = () => gpu.Interrupts.Drain();
                    if (frame is { } period)
                        model.StartDisplay(period);
                    try
                    {
                        test(model, gpu);
                    }
                    finally
                    {
                        gpu.Display?.Dispose();
                        model.StopDisplay();
                        model.Interrupted = null;
                    }
                }
                Assert.Empty(model.Violations);
            }
            finally
            {
                model.Free();
            }
        }

        /// <summary>A surface of the mode in the carve-out, filled with <paramref name="pixel"/>(x, y).</summary>
        private static (GpuMemory Memory, ScanoutBuffer Buffer) Buffer(AmdGpu gpu, Func<int, int, uint> pixel, int width = Width, int height = Height)
        {
            GpuMemory memory = gpu.CarveOut.Allocate((ulong)Pitch * (ulong)height, 64 << 10, "a test frame");
            for (int y = 0; y < height; y++)
            {
                var row = new Span<uint>(memory.At((ulong)y * Pitch, (ulong)width * 4), width);
                for (int x = 0; x < width; x++)
                    row[x] = pixel(x, y);
            }
            return (memory, new ScanoutBuffer(memory.GpuAddress, width, height, Pitch, ScanoutFormat.B8G8R8X8));
        }

        private static uint At(AmdGpuModel model, ulong surface, int x, int y) => *(uint*)(model.CarveOut(surface) + (long)y * Pitch + x * 4L);

        private static HashSet<uint> DisplayWrites(AmdGpuModel model) => [.. model.Writes.Select(w => w.Address).Where(AmdGpuModel.AddressesOf(model.Regs.Dcn).Contains)];

        private static void Until(Func<bool> condition)
        {
            var clock = Stopwatch.StartNew();
            while (!condition())
            {
                Assert.True(clock.ElapsedMilliseconds < 5000, "timed out");
                Thread.Sleep(1);
            }
        }

        [Fact]
        public void TheDisplayIsThePipeTheFirmwareLitAndOpeningItWritesNothing()
        {
            WithDisplay((model, gpu) =>
            {
                AmdDisplay display = gpu.Display;
                Assert.NotNull(display);
                Assert.Equal((Width, Height, Pitch), (display.Width, display.Height, display.PitchBytes));
                Assert.Equal(Console, display.Scanout.FirmwareSurface);
                Assert.Equal(25, display.Scanout.VerticalUpdateLine);
                Assert.Empty(DisplayWrites(model));
                Assert.Null(display.Clock);
            });
        }

        [Fact]
        public void APortMeasuresTheRefreshAndPlacesItsGridOnTheVerticalUpdate()
        {
            TimeSpan frame = TimeSpan.FromMilliseconds(10);
            WithDisplay((model, gpu) =>
            {
                using AmdScanoutPort port = gpu.Display.OpenPort();
                Assert.InRange(port.RefreshMillihertz, 97_000, 103_000);
                long period = Stopwatch.Frequency / 100;
                long first = port.NextRefresh(Stopwatch.GetTimestamp());
                Assert.Equal(first, port.NextRefresh(first));
                Assert.InRange(port.NextRefresh(first + 1) - first, period * 97 / 100, period * 103 / 100);

                // Shown 1 ms before each refresh, a frame latches at that refresh: well under a frame after the show.
                var (_, buffer) = Buffer(gpu, (x, y) => 0x00102030);
                var (_, other) = Buffer(gpu, (x, y) => 0x00405060);
                double total = 0;
                for (int i = 0; i < 10; i++)
                {
                    long due = port.NextRefresh(Stopwatch.GetTimestamp() + period / 2);
                    while (Stopwatch.GetTimestamp() < due - Stopwatch.Frequency / 1000)
                        Thread.Yield();
                    long shown = Stopwatch.GetTimestamp();
                    port.Show(i % 2 == 0 ? buffer : other, 0, 0, Width, Height);
                    total += Stopwatch.GetElapsedTime(shown).TotalMilliseconds;
                }
                Assert.InRange(total / 10, 0, 5);
            }, frame);
        }

        [Fact]
        public void FlipsWriteTheAddressAloneAndLatchOneAFrameWokenByVstartup()
        {
            WithDisplay((model, gpu) =>
            {
                AmdDisplay display = gpu.Display;
                using AmdScanoutPort port = display.OpenPort();
                Assert.True(port.CanScanOut);
                Assert.True(display.Interrupt);
                DcnRegisters dcn = model.Regs.Dcn;
                Assert.NotEqual(0u, model.Get(dcn.OTG_OTG_GLOBAL_SYNC_STATUS(0)) & DcnRegisters.OTG_OTG_GLOBAL_SYNC_STATUS__VSTARTUP_INT_EN_MASK);
                var (_, a) = Buffer(gpu, (x, y) => 0x00AA0000);
                var (_, b) = Buffer(gpu, (x, y) => 0x0000BB00);

                int latched = model.Latched.Count;
                var clock = Stopwatch.StartNew();
                for (int i = 0; i < 20; i++)
                {
                    ScanoutBuffer next = i % 2 == 0 ? a : b;
                    port.Show(next, 0, 0, Width, Height);
                    Assert.Equal(next.Resource, model.ScanningSurface);
                }
                Assert.Equal(latched + 20, model.Latched.Count);
                Assert.True(clock.Elapsed >= Frame * 19 * 0.8, $"20 flips in {clock.Elapsed.TotalMilliseconds} ms: more than one a frame");
                Assert.Equal(20, port.Flips);
                Assert.True(model.VerticalStartups > 0);
                Assert.Equal(0, port.Errors);
                Assert.Equal(new[] { dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS_HIGH(0).Address, dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS(0).Address,
                                     dcn.OTG_OTG_GLOBAL_SYNC_STATUS(0).Address }.Order(), DisplayWrites(model).Order());
            }, Frame);
        }

        [Fact]
        public void ShowReturnsOnlyOnceTheFlipLatched()
        {
            WithDisplay((model, gpu) =>
            {
                AmdDisplay display = gpu.Display;
                model.StartDisplay(Frame);
                AmdScanoutPort port = display.OpenPort();
                model.StopDisplay();
                var (_, a) = Buffer(gpu, (x, y) => 1);
                var shown = new ManualResetEventSlim();
                var presenter = new Thread(() =>
                {
                    port.Show(a, 0, 0, Width, Height);
                    shown.Set();
                });
                presenter.Start();
                Until(() => model.RequestedSurface == a.Resource);
                Assert.False(shown.Wait(50));
                Assert.Equal(Console, model.ScanningSurface);
                model.NextFrame();
                Assert.True(shown.Wait(5000));
                Assert.Equal(a.Resource, model.ScanningSurface);
                presenter.Join();
                model.StartDisplay(Frame);
                port.Dispose();
            });
        }

        [Fact]
        public void TheCopyPathWritesTheSurfaceNotShownAndKeepsBothWhole()
        {
            WithDisplay((model, gpu) =>
            {
                using AmdScanoutPort port = gpu.Display.OpenPort();
                for (int y = 0; y < Height; y++)
                    port.Row(y).Fill(0x111111);
                port.Present(0, 0, Width, Height);
                ulong first = model.ScanningSurface;
                Assert.NotEqual(Console, first);
                Assert.Equal(0x111111u, At(model, first, 2559, 1439));

                for (int y = 100; y < 200; y++)
                    port.Row(y)[100..200].Fill(0x222222);
                port.Present(100, 100, 100, 100);
                ulong second = model.ScanningSurface;
                Assert.NotEqual(first, second);
                Assert.Equal((0x111111u, 0x222222u), (At(model, second, 0, 0), At(model, second, 150, 150)));

                for (int y = 1000; y < 1010; y++)
                    port.Row(y)[2000..2010].Fill(0x333333);
                port.Present(2000, 1000, 10, 10);
                Assert.Equal(first, model.ScanningSurface);
                Assert.Equal((0x111111u, 0x222222u, 0x333333u), (At(model, first, 0, 0), At(model, first, 150, 150), At(model, first, 2005, 1005)));
                Assert.Equal((3L, 3L, 0), (port.Copies, port.Flips, port.Errors));
            }, Frame);
        }

        [Fact]
        public void ABufferThePipeCannotTakeIsCopiedIntoTheLeasesSurface()
        {
            WithDisplay((model, gpu) =>
            {
                using AmdScanoutPort port = gpu.Display.OpenPort();
                var (_, small) = Buffer(gpu, (x, y) => 0xFF00FF00, 640, 400);
                Assert.False(gpu.Display.CanShowInPlace(small));
                port.Show(small, 0, 0, 640, 400);
                ulong shown = model.ScanningSurface;
                Assert.NotEqual(small.Resource, shown);
                Assert.Equal((0xFF00FF00u, 0u, 0u), (At(model, shown, 639, 399), At(model, shown, 640, 0), At(model, shown, 0, 400)));
                Assert.Equal((1L, 1L), (port.Copies, port.Flips));
                Assert.Throws<ArgumentException>(() => port.Show(new ScanoutBuffer(0x7fffe0000000, 640, 400, Pitch, ScanoutFormat.B8G8R8X8), 0, 0, 640, 400));
            }, Frame);
        }

        [Fact]
        public void CaptureReadsWhatThePipeFetches()
        {
            WithDisplay((model, gpu) =>
            {
                using AmdScanoutPort port = gpu.Display.OpenPort();
                for (int i = 0; i < Width; i++)
                    *(uint*)(model.CarveOut(Console) + i * 4L) = 0xFF123456;
                var pixels = new uint[Width * Height];
                ScreenCaptureResult console = port.Capture(pixels, "test").Value;
                Assert.Equal((ScreenCaptureStatus.Captured, Width, Height), (console.Status, console.Width, console.Height));
                Assert.Contains("console", console.Source);
                Assert.Equal(0x123456u, pixels[Width - 1]);

                var (_, frame) = Buffer(gpu, (x, y) => 0xFF000000 | (uint)(x * 7 + y * 13));
                port.Show(frame, 0, 0, Width, Height);
                ScreenCaptureResult shown = port.Capture(pixels, "test").Value;
                Assert.Equal(ScreenCaptureStatus.Captured, shown.Status);
                Assert.Contains($"0x{frame.Resource:x}", shown.Source);
                for (int y = 0; y < Height; y += 97)
                {
                    for (int x = 0; x < Width; x += 89)
                        Assert.Equal((uint)(x * 7 + y * 13) & 0xFFFFFF, pixels[y * Width + x]);
                }
                Assert.Equal(ScreenCaptureStatus.BufferTooSmall, port.Capture(new uint[10], "test").Value.Status);
                port.End();
                Assert.Null(port.Capture(pixels, "test"));
            }, Frame);
        }

        [Fact]
        public void EndingAPortShowsTheConsoleAndGivesItsSurfacesBack()
        {
            WithDisplay((model, gpu) =>
            {
                var (memory, frame) = Buffer(gpu, (x, y) => 5);
                ulong free = gpu.CarveOut.FreeBytes;
                AmdDisplay display = gpu.Display;
                AmdScanoutPort port = display.OpenPort();
                port.Row(0).Fill(9);
                port.Present(0, 0, Width, 1);
                port.Show(frame, 0, 0, Width, Height);
                Assert.True(free > gpu.CarveOut.FreeBytes);

                port.Dispose();
                Assert.Equal((Console, Console), (model.RequestedSurface, model.ScanningSurface));
                Assert.Equal(free, gpu.CarveOut.FreeBytes);
                Assert.Equal(0, display.Ports);
                Assert.False(display.Interrupt);
                Assert.Equal(0u, model.Get(model.Regs.Dcn.OTG_OTG_GLOBAL_SYNC_STATUS(0)) & DcnRegisters.OTG_OTG_GLOBAL_SYNC_STATUS__VSTARTUP_INT_EN_MASK);
                Assert.True(port.IsLost);
                Assert.Throws<ObjectDisposedException>(() => port.Show(frame, 0, 0, Width, Height));
                memory.Dispose();
            }, Frame);
        }

        [Fact]
        public void ASuspendedPortKeepsItsNewestFrameAndItsEndLeavesTheScreenAlone()
        {
            WithDisplay((model, gpu) =>
            {
                AmdDisplay display = gpu.Display;
                var (_, a) = Buffer(gpu, (x, y) => 1);
                var (_, b) = Buffer(gpu, (x, y) => 2);
                var (_, c) = Buffer(gpu, (x, y) => 3);
                AmdScanoutPort under = display.OpenPort();
                under.Show(a, 0, 0, Width, Height);
                under.Suspend();
                AmdScanoutPort app = display.OpenPort();
                app.Show(b, 0, 0, Width, Height);
                int latched = model.Latched.Count;
                under.Show(c, 0, 0, Width, Height);                 // kept, not shown
                Assert.Equal((b.Resource, latched), (model.ScanningSurface, model.Latched.Count));

                // The app's lease ends: the host shows the one under it, which shows its newest frame.
                app.End();
                under.Resume();
                Assert.Equal(c.Resource, model.ScanningSurface);
                app.Release();

                // The other way round: the suspended one ends while the app shows; the app's frame stays.
                under.Suspend();
                AmdScanoutPort second = display.OpenPort();
                second.Show(b, 0, 0, Width, Height);
                under.Dispose();
                Assert.Equal(b.Resource, model.RequestedSurface);
                second.Dispose();
                Assert.Equal(Console, model.ScanningSurface);
            }, Frame);
        }

        [Fact]
        public void TheDriversStopEndsEveryPortAndShowsTheConsole()
        {
            WithDisplay((model, gpu) =>
            {
                AmdDisplay display = gpu.Display;
                AmdScanoutPort port = display.OpenPort();
                var (_, frame) = Buffer(gpu, (x, y) => 7);
                port.Row(0).Fill(1);
                port.Present(0, 0, Width, 1);
                port.Show(frame, 0, 0, Width, Height);
                Assert.Equal(2, model.PanicWrites.Length);

                display.Dispose();
                Assert.Equal((Console, Console), (model.RequestedSurface, model.ScanningSurface));
                Assert.True(port.IsLost);
                Assert.Throws<ObjectDisposedException>(() => port.Show(frame, 0, 0, Width, Height));
                Assert.Empty(model.PanicWrites);
                Assert.False(display.Interrupt);
                Assert.Throws<ObjectDisposedException>(() => display.OpenPort());
                port.Dispose();                                     // the lease's own end afterwards changes nothing
                Assert.Equal(Console, model.RequestedSurface);
            }, Frame);
        }

        [Fact]
        public void APanicShowsTheConsolesFramebufferByTheWritesTheNucleusHolds()
        {
            WithDisplay((model, gpu) =>
            {
                AmdDisplay display = gpu.Display;
                AmdScanoutPort port = display.OpenPort();
                DcnRegisters dcn = model.Regs.Dcn;
                Assert.True(display.PanicArmed);
                Assert.Equal([new PanicWrite((uint)dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS_HIGH(0).ByteOffset, 0x80),
                              new PanicWrite((uint)dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS(0).ByteOffset, 0)], model.PanicWrites);
                var (_, frame) = Buffer(gpu, (x, y) => 7);
                port.Show(frame, 0, 0, Width, Height);

                model.Panic();
                Until(() => model.ScanningSurface == Console);
                Assert.Equal(Console, model.RequestedSurface);
                port.Dispose();
            }, Frame);
        }

        [Fact]
        public void ANucleusThatRefusesThePanicsWritesLeavesPresentingAsItWas()
        {
            WithDisplay((model, gpu) =>
            {
                model.AcceptPanicWrites = false;
                using AmdScanoutPort port = gpu.Display.OpenPort();
                Assert.False(gpu.Display.PanicArmed);
                var (_, frame) = Buffer(gpu, (x, y) => 7);
                port.Show(frame, 0, 0, Width, Height);
                Assert.Equal(frame.Resource, model.ScanningSurface);
            }, Frame);
        }

        [Fact]
        public void TheCopyFallbackWritesTheConsolesFramebufferAndNoDisplayRegister()
        {
            WithDisplay((model, gpu) =>
            {
                AmdDisplay display = gpu.Display;
                Assert.Equal(PresentPath.Copy, display.Path);
                using AmdScanoutPort port = display.OpenPort();
                Assert.False(port.CanScanOut);
                Assert.False(display.Interrupt);
                Assert.False(display.PanicArmed);
                for (int y = 0; y < Height; y++)
                    port.Row(y).Fill(0x445566);
                port.Present(0, 0, Width, Height);
                Assert.Equal(0x445566u, At(model, Console, 1000, 1000));
                var (_, small) = Buffer(gpu, (x, y) => 0x778899, 64, 64);
                port.Show(small, 0, 0, 64, 64);
                Assert.Equal((0x778899u, 0u), (At(model, Console, 63, 63), At(model, Console, 64, 0)));
                Assert.Empty(DisplayWrites(model));
                Assert.Equal(Console, model.ScanningSurface);
            }, Frame, PresentPath.Copy);
        }

        [Fact]
        public void PresentingAllocatesNothing()
        {
            WithDisplay((model, gpu) =>
            {
                using AmdScanoutPort port = gpu.Display.OpenPort();
                ScanoutBuffer[] frames = [Buffer(gpu, (x, y) => 1).Buffer, Buffer(gpu, (x, y) => 2).Buffer, Buffer(gpu, (x, y) => 3).Buffer];
                for (int i = 0; i < 9; i++)
                    port.Show(frames[i % 3], 0, 0, Width, Height);
                long allocated = long.MaxValue;
                for (int window = 0; window < 3 && allocated != 0; window++)
                {
                    long before = GC.GetAllocatedBytesForCurrentThread();
                    for (int i = 0; i < 60; i++)
                    {
                        port.NextRefresh(Stopwatch.GetTimestamp());
                        port.Show(frames[i % 3], 0, 0, Width, Height);
                    }
                    allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                }
                Assert.Equal(0, allocated);
                Assert.Equal(0, port.Errors);
            }, TimeSpan.FromMilliseconds(1));
        }

        // ---- the monitor and the hardware cursor (Tech-Debt S129) ----

        [Fact]
        public void TheMonitorsTimingIsThePipesSoItsExactRateIsTheDisplays()
        {
            WithDisplay((model, gpu) =>
            {
                AmdDisplay display = gpu.Display;
                Assert.Equal("Jane 27Q", display.Monitor.Name);
                Assert.Equal((2560, 1440, 2720, 1481), (display.MonitorTiming.Width, display.MonitorTiming.Height, display.MonitorTiming.HorizontalTotal, display.MonitorTiming.VerticalTotal));
                Assert.Null(display.Clock);
                Assert.Equal(59_951, display.RefreshMillihertz);                // before any port measured the frame counter
                Assert.Contains(display.Describe(), line => line.StartsWith("monitor: Jane 27Q", StringComparison.Ordinal) && line.Contains("59.951 Hz"));
            }, monitorEdid: DisplayTests.MonitorEdid());
        }

        [Fact]
        public void WithoutTheMonitorsTimingTheRateIsTheMeasuredOne()
        {
            WithDisplay((model, gpu) =>
            {
                Assert.Null(gpu.Display.Monitor);
                Assert.Equal(0, gpu.Display.RefreshMillihertz);
                using AmdScanoutPort port = gpu.Display.OpenPort();
                Assert.InRange(gpu.Display.RefreshMillihertz, 190_000, 210_000);   // the model's 5 ms frames
            }, Frame);
        }

        private static readonly PointerCursor Pointer = new PointerCursor(2, 2, 1, 0, [0xFF000000, 0x80FFFFFF, 0x00000000, 0xFFFF0000]);

        [Fact]
        public void TheCursorIsShownMovedAndHiddenUnderTheLockAndTheStopPutsItBack()
        {
            WithDisplay((model, gpu) =>
            {
                DcnRegisters dcn = model.Regs.Dcn;
                DcnCursor cursor = gpu.Display.Cursor;
                Assert.Equal((0, 0), (cursor.Pipe, cursor.Opp));
                uint Value(Register register) => model.Values.GetValueOrDefault(register.Address);
                Register[] cursorRegisters = [dcn.CURSOR0__CURSOR_CONTROL(0), dcn.CURSOR0__CURSOR_SURFACE_ADDRESS(0), dcn.CURSOR0__CURSOR_SURFACE_ADDRESS_HIGH(0),
                    dcn.CURSOR0__CURSOR_SIZE(0), dcn.CURSOR0__CURSOR_POSITION(0), dcn.CURSOR0__CURSOR_HOT_SPOT(0), dcn.CURSOR0__CURSOR_DST_OFFSET(0),
                    dcn.HUBPREQ_CURSOR_SETTINGS(0), dcn.CNVC_CUR_CURSOR0_CONTROL(0), dcn.CNVC_CUR_CURSOR0_FP_SCALE_BIAS(0)];
                Dictionary<uint, uint> found = cursorRegisters.ToDictionary(r => r.Address, Value);
                int before = model.Writes.Count;

                cursor.Show(Pointer.Pixels, Pointer.Width, Pointer.Height, Pointer.HotX, Pointer.HotY, 100, 200);

                List<(uint Address, uint Value)> writes = model.Writes.Skip(before).ToList();
                Assert.Equal((dcn.CUR_VUPDATE_LOCK_SET(0).Address, 1u), writes[0]);              // every write between the lock's set and release
                Assert.Equal((dcn.CUR_VUPDATE_LOCK_SET(0).Address, 0u), writes[^1]);
                Assert.All(writes.Skip(1).SkipLast(1), w => Assert.Contains(w.Address, found.Keys));
                ulong image = cursor.ImageAddress;
                Assert.Equal(image, (ulong)Value(dcn.CURSOR0__CURSOR_SURFACE_ADDRESS_HIGH(0)) << 32 | Value(dcn.CURSOR0__CURSOR_SURFACE_ADDRESS(0)));
                Assert.Equal(64u << 16 | 64, Value(dcn.CURSOR0__CURSOR_SIZE(0)));
                uint control = Value(dcn.CURSOR0__CURSOR_CONTROL(0));
                Assert.Equal((1u, 2u, 0u, 3u), (control & 1, control >> 8 & 7, control >> 16 & 3, control >> 24 & 0x1F));   // on, premultiplied, 64 px pitch, 8 lines a chunk
                Assert.Equal(100u << 16 | 200, Value(dcn.CURSOR0__CURSOR_POSITION(0)));
                Assert.Equal(1u << 16 | 0, Value(dcn.CURSOR0__CURSOR_HOT_SPOT(0)));
                Assert.Equal(0u, Value(dcn.CURSOR0__CURSOR_DST_OFFSET(0)));                // the firmware left no clock ratio, as on the device
                Assert.Equal(3u << 8, Value(dcn.HUBPREQ_CURSOR_SETTINGS(0)));
                Assert.Equal(1u | 2u << 4, Value(dcn.CNVC_CUR_CURSOR0_CONTROL(0)) & 0x7F);       // on, premultiplied, no degamma ROM
                Assert.Equal(0x3c00u, Value(dcn.CNVC_CUR_CURSOR0_FP_SCALE_BIAS(0)));
                uint* pixels = (uint*)model.CarveOut(image);
                Assert.Equal((0xFF000000u, 0x80808080u, 0u), (pixels[0], pixels[1], pixels[2]));   // premultiplied, the row's rest clear
                Assert.Equal((0u, 0xFFFF0000u), (pixels[64], pixels[65]));

                cursor.Move(300, 400);
                Assert.Equal(300u << 16 | 400, Value(dcn.CURSOR0__CURSOR_POSITION(0)));
                cursor.Hide();
                Assert.Equal(0u, Value(dcn.CURSOR0__CURSOR_CONTROL(0)) & 1);
                Assert.Equal(0u, Value(dcn.CNVC_CUR_CURSOR0_CONTROL(0)) & 1);
                cursor.Move(10, 10);                                            // hidden: nothing moves
                Assert.Equal(300u << 16 | 400, Value(dcn.CURSOR0__CURSOR_POSITION(0)));

                cursor.Show(Pointer.Pixels, Pointer.Width, Pointer.Height, 0, 0, 5, 6);
                Assert.Equal(image + DcnCursor.ImageBytes, cursor.ImageAddress);    // the other image: the one fetched is not rewritten
                Assert.Equal(1u, Value(dcn.CURSOR0__CURSOR_CONTROL(0)) & 1);

                gpu.Display.Dispose();
                Assert.All(found, pair => Assert.Equal(pair.Value, model.Values.GetValueOrDefault(pair.Key)));
                Assert.Equal(0u, Value(dcn.CUR_VUPDATE_LOCK_SET(0)));
                Assert.Throws<ObjectDisposedException>(() => cursor.Show(Pointer.Pixels, 2, 2, 0, 0, 1, 1));
            }, Frame);
        }

        /// <summary><c>REF_FREQ_TO_PIX_FREQ</c> for a 48 MHz reference over a 241.5 MHz pixel clock, 19 fraction bits.</summary>
        private const uint FortyEightOverPixel = 104_206;

        [Fact]
        public void TheCursorsOffsetIsInReferenceClocksAndZeroLeftOfTheScreen()
        {
            Assert.Equal(0u, DcnCursor.DestinationOffset(-5, FortyEightOverPixel));
            Assert.Equal(508u, DcnCursor.DestinationOffset(2560, FortyEightOverPixel));     // 2560 px at 48 MHz over 241.5 MHz
            Assert.Equal(0u, DcnCursor.DestinationOffset(2560, 0));
            Assert.Equal(0x7F7F7F7Fu, DcnCursor.Premultiply(0x7FFFFFFF));
            Assert.Equal(0xFF123456u, DcnCursor.Premultiply(0xFF123456));
        }

        // ---- the front end's swapchain through the port ----

        /// <summary>The screen as the host lends it, over the display's ports.</summary>
        private sealed class DisplayScreen(AmdDisplay display) : IScreen
        {
            public PortLease Lease;

            public IScreenLease TryAcquire() => Lease = new PortLease(display.OpenPort());

            public (int Width, int Height) Mode => (display.Width, display.Height);

            public int RefreshMillihertz => 60_000;

            public DisplayIdentity Display => null;
        }

        private sealed class PortLease(AmdScanoutPort port) : IScreenLease
        {
            public AmdScanoutPort Port => port;
            public int Width => port.Width;
            public int Height => port.Height;
            public uint Pack(uint rgb) => port.Pack(rgb);
            public Span<uint> Row(int y) => port.Row(y);
            public void Present(int x, int y, int width, int height) => port.Present(x, y, width, height);
            public event Action ModeRequested { add { } remove { } }
            public bool ApplyRequestedMode() => false;
            public bool CanScanOut => port.CanScanOut;
            public int RefreshMillihertz => port.RefreshMillihertz;
            public long NextRefresh(long timestamp) => port.NextRefresh(timestamp);
            public int RequestedWidth => port.RequestedWidth;
            public int RequestedHeight => port.RequestedHeight;
            public bool IsLost => port.IsLost;
            public int Errors => port.Errors;
            public void Show(ScanoutBuffer buffer, int x, int y, int width, int height) => port.Show(buffer, x, y, width, height);
            public void Dispose() => port.Dispose();
        }

        [Fact]
        public void ASwapchainOfTheFrontEndShowsItsImagesInPlace()
        {
            AmdVulkanTests.WithBackend((model, gpu, backend, driver) =>
            {
                model.StartDisplay(Frame);
                try
                {
                    var screen = new DisplayScreen(gpu.Display);
                    driver.Screen = screen;
                    Swapchain(screen, model);
                    Assert.Equal(Console, model.ScanningSurface);
                    Assert.Equal(0, gpu.Display.Ports);
                }
                finally
                {
                    model.StopDisplay();
                }
            });
        }

        private static void Swapchain(DisplayScreen screen, AmdGpuModel model)
        {
            var natives = new List<nint>();
            byte* Name(string name)
            {
                nint p = Marshal.StringToCoTaskMemUTF8(name);
                natives.Add(p);
                return (byte*)p;
            }
            try
            {
                byte** instanceExtensions = stackalloc byte*[] { Name("VK_KHR_surface"), Name("VK_KHR_display") };
                var instanceInfo = new VkInstanceCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO, enabledExtensionCount = 2, ppEnabledExtensionNames = instanceExtensions };
                nint instance;
                using (App.Enter(new AmdVulkanTests.TestApp(0)))
                    Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateInstance(&instanceInfo, null, &instance));
                uint count = 1;
                nint physical;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkEnumeratePhysicalDevices(instance, &count, &physical));
                float priority = 1;
                var queueInfo = new VkDeviceQueueCreateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO, queueFamilyIndex = AmdAdapter.GraphicsFamily, queueCount = 1, pQueuePriorities = &priority,
                };
                byte** deviceExtensions = stackalloc byte*[] { Name("VK_KHR_swapchain") };
                var deviceInfo = new VkDeviceCreateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO, queueCreateInfoCount = 1, pQueueCreateInfos = &queueInfo,
                    enabledExtensionCount = 1, ppEnabledExtensionNames = deviceExtensions,
                };
                nint device, queue;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateDevice(physical, &deviceInfo, null, &device));
                VulkanAbi.vkGetDeviceQueue(device, AmdAdapter.GraphicsFamily, 0, &queue);

                VkDisplayPropertiesKHR display;
                count = 1;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkGetPhysicalDeviceDisplayPropertiesKHR(physical, &count, &display));
                VkDisplayModePropertiesKHR mode;
                count = 1;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkGetDisplayModePropertiesKHR(physical, display.display, &count, &mode));
                Assert.Equal((uint)Width, mode.parameters.visibleRegion.width);
                var surfaceInfo = new VkDisplaySurfaceCreateInfoKHR
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_DISPLAY_SURFACE_CREATE_INFO_KHR, displayMode = mode.displayMode,
                    transform = VkSurfaceTransformFlagBitsKHR.VK_SURFACE_TRANSFORM_IDENTITY_BIT_KHR,
                    alphaMode = VkDisplayPlaneAlphaFlagBitsKHR.VK_DISPLAY_PLANE_ALPHA_OPAQUE_BIT_KHR, imageExtent = mode.parameters.visibleRegion,
                };
                ulong surface;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateDisplayPlaneSurfaceKHR(instance, &surfaceInfo, null, &surface));

                var swapchainInfo = new VkSwapchainCreateInfoKHR
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_SWAPCHAIN_CREATE_INFO_KHR, surface = surface, minImageCount = 3,
                    imageFormat = VkFormat.VK_FORMAT_B8G8R8A8_UNORM, imageColorSpace = VkColorSpaceKHR.VK_COLOR_SPACE_SRGB_NONLINEAR_KHR,
                    imageExtent = new VkExtent2D { width = Width, height = Height }, imageArrayLayers = 1,
                    imageUsage = (uint)(VkImageUsageFlagBits.VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VkImageUsageFlagBits.VK_IMAGE_USAGE_TRANSFER_DST_BIT),
                    preTransform = VkSurfaceTransformFlagBitsKHR.VK_SURFACE_TRANSFORM_IDENTITY_BIT_KHR,
                    compositeAlpha = VkCompositeAlphaFlagBitsKHR.VK_COMPOSITE_ALPHA_OPAQUE_BIT_KHR, presentMode = VkPresentModeKHR.VK_PRESENT_MODE_FIFO_KHR,
                };
                ulong swapchain;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateSwapchainKHR(device, &swapchainInfo, null, &swapchain));
                Assert.True(screen.Lease.CanScanOut);
                uint images = 0;
                VulkanAbi.vkGetSwapchainImagesKHR(device, swapchain, &images, null);
                ulong* image = stackalloc ulong[(int)images];
                VulkanAbi.vkGetSwapchainImagesKHR(device, swapchain, &images, image);

                var poolInfo = new VkCommandPoolCreateInfo
                {
                    sType = VkStructureType.VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO, queueFamilyIndex = AmdAdapter.GraphicsFamily,
                    flags = (uint)VkCommandPoolCreateFlagBits.VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT,
                };
                ulong pool, acquired, rendered, semaphore;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateCommandPool(device, &poolInfo, null, &pool));
                var allocate = new VkCommandBufferAllocateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, commandPool = pool, commandBufferCount = 1 };
                nint commands;
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAllocateCommandBuffers(device, &allocate, &commands));
                var fenceInfo = new VkFenceCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_FENCE_CREATE_INFO };
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateFence(device, &fenceInfo, null, &acquired));
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateFence(device, &fenceInfo, null, &rendered));
                var semaphoreInfo = new VkSemaphoreCreateInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO };
                Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkCreateSemaphore(device, &semaphoreInfo, null, &semaphore));

                var pixels = new uint[Width * Height];
                var shown = new HashSet<ulong>();
                (float R, float G, float B, uint Pixel)[] colours = [(1, 0, 0, 0xFF0000), (0, 0, 1, 0x0000FF), (0, 1, 0, 0x00FF00)];
                foreach ((float r, float g, float b, uint expected) in colours)
                {
                    uint index;
                    Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkAcquireNextImageKHR(device, swapchain, ulong.MaxValue, 0, acquired, &index));
                    Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkWaitForFences(device, 1, &acquired, 1, ulong.MaxValue));
                    Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkResetFences(device, 1, &acquired));

                    var begin = new VkCommandBufferBeginInfo { sType = VkStructureType.VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO };
                    Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkBeginCommandBuffer(commands, &begin));
                    var colour = new VkClearColorValue();
                    colour.float32[0] = r;
                    colour.float32[1] = g;
                    colour.float32[2] = b;
                    colour.float32[3] = 1;
                    var range = new VkImageSubresourceRange { aspectMask = (uint)VkImageAspectFlagBits.VK_IMAGE_ASPECT_COLOR_BIT, levelCount = 1, layerCount = 1 };
                    VulkanAbi.vkCmdClearColorImage(commands, image[index], VkImageLayout.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &colour, 1, &range);
                    Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkEndCommandBuffer(commands));
                    var submit = new VkSubmitInfo
                    {
                        sType = VkStructureType.VK_STRUCTURE_TYPE_SUBMIT_INFO, commandBufferCount = 1, pCommandBuffers = (ulong*)&commands,
                        signalSemaphoreCount = 1, pSignalSemaphores = &semaphore,
                    };
                    Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkQueueSubmit(queue, 1, &submit, rendered));
                    var present = new VkPresentInfoKHR
                    {
                        sType = VkStructureType.VK_STRUCTURE_TYPE_PRESENT_INFO_KHR, waitSemaphoreCount = 1, pWaitSemaphores = &semaphore,
                        swapchainCount = 1, pSwapchains = &swapchain, pImageIndices = &index,
                    };
                    Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkQueuePresentKHR(queue, &present));
                    Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkWaitForFences(device, 1, &rendered, 1, ulong.MaxValue));
                    Assert.Equal(VkResult.VK_SUCCESS, VulkanAbi.vkResetFences(device, 1, &rendered));

                    // Shown in place: the pipe fetches the image's own memory, and /screen reads the colour there.
                    Until(() => model.ScanningSurface != Console && screen.Lease.Port.Capture(pixels, "test") is { Status: ScreenCaptureStatus.Captured }
                                && pixels[0] == expected && pixels[^1] == expected);
                    shown.Add(model.ScanningSurface);
                    Assert.Equal(expected, pixels[Width * 700 + 1300]);
                }
                Assert.Equal(2, shown.Count);                       // FIFO: each acquire takes the first image neither queued nor shown
                Assert.Equal(0L, screen.Lease.Port.Copies);
                Assert.Equal(0, screen.Lease.Port.Errors);

                VulkanAbi.vkDestroySwapchainKHR(device, swapchain, null);
                Assert.Equal(Console, model.ScanningSurface);       // off the images before their memory went
                VulkanAbi.vkDestroySurfaceKHR(instance, surface, null);
                Assert.True(screen.Lease.IsLost);
                VulkanAbi.vkDestroySemaphore(device, semaphore, null);
                VulkanAbi.vkDestroyFence(device, acquired, null);
                VulkanAbi.vkDestroyFence(device, rendered, null);
                VulkanAbi.vkDestroyCommandPool(device, pool, null);
                VulkanAbi.vkDestroyDevice(device, null);
                VulkanAbi.vkDestroyInstance(instance, null);
            }
            finally
            {
                foreach (nint p in natives)
                    Marshal.FreeCoTaskMem(p);
            }
        }
    }
}
