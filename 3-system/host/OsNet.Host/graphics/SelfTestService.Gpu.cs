using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OsNet.Drivers.Display;
using OsNet.Drivers.Virtio;

namespace OsNet.Host
{
    /// <summary>The virtio-gpu driver's checks (GPU-Plan.md §7), run when the machine has one (<c>dotnet run --project common/tools/qemu -- --gpu=2d</c>).</summary>
    internal sealed partial class SelfTestService
    {
        private VirtioGpu Gpu => services.GetService<VirtioGpu>();

        /// <summary>
        /// Display information names an enabled scanout 0, EDID's preferred mode agrees with it, and the terminal's
        /// scanout has that size and has presented without errors.
        /// </summary>
        private Task<bool> GpuDisplay()
        {
            VirtioGpu gpu = Gpu;
            DisplayMode mode = gpu.Mode(0);
            bool edid = Edid.TryPreferredMode(gpu.GetEdid(0), out int width, out int height);
            VirtioGpuScanout scanout = gpu.Scanout;
            logger.LogInformation("gpu0: display {Width}x{Height} (enabled {Enabled}), EDID {EdidWidth}x{EdidHeight}, scanout {ScanoutWidth}x{ScanoutHeight}, " +
                "{Presents} presents, {Errors} errors, interrupts {Interrupts}",
                mode.Width, mode.Height, mode.Enabled, width, height, scanout?.Width, scanout?.Height, scanout?.Presents, scanout?.Errors, gpu.UsesInterrupts);
            return Task.FromResult(mode.Enabled && mode.Width > 0 && mode.Height > 0 && gpu.UsesInterrupts
                && edid && width == mode.Width && height == mode.Height
                && scanout != null && scanout.Width == mode.Width && scanout.Height == mode.Height && scanout.Presents > 0 && scanout.Errors == 0);
        }

        /// <summary>
        /// A resource of its own is transferred and flushed (whole, then a band), shown on the scanout instead of the
        /// console and the console again; every command's fence came back, and the scanout presents a damaged band.
        /// </summary>
        private Task<bool> GpuPresents()
        {
            VirtioGpu gpu = Gpu;
            VirtioGpuScanout scanout = gpu.Scanout;
            long errors = gpu.Errors;
            VirtioGpuResource image = gpu.CreateResource(320, 200);
            try
            {
                for (int y = 0; y < image.Height; y++)
                    image.Row(y).Fill((uint)(y * 0x010203));
                gpu.TransferAndFlush(image.Id, 0, 0, image.Width, image.Height, image.Stride);
                gpu.TransferAndFlush(image.Id, 10, 20, 100, 16, image.Stride);
                scanout.Show(image);
                scanout.Show(null);
            }
            finally
            {
                gpu.Destroy(image);
            }
            long presents = scanout.Presents;
            scanout.Present(0, 16, scanout.Width, 32);
            logger.LogInformation("gpu0: fences {Completed}/{Last}, errors {Errors}, presents {Presents}", gpu.CompletedFence, gpu.LastFence, gpu.Errors, scanout.Presents);
            return Task.FromResult(gpu.Errors == errors && scanout.Errors == 0 && scanout.Presents == presents + 1
                && gpu.CompletedFence == gpu.LastFence && gpu.LastFence > 0);
        }

        /// <summary>
        /// Error responses come back as exceptions naming the error, at once rather than by timeout: an unknown resource,
        /// a resource larger than the host allows, a scanout that does not exist. The device still works afterwards.
        /// </summary>
        private Task<bool> GpuErrorsReported()
        {
            VirtioGpu gpu = Gpu;
            long errors = gpu.Errors;
            var clock = Stopwatch.StartNew();
            bool unknownFlush = Fails(() => gpu.Flush(0x7FFF_FFF0, 0, 0, 16, 16), VirtioGpuException.InvalidResourceId);
            bool unknownTransfer = Fails(() => gpu.Transfer(0x7FFF_FFF0, 0, 0, 16, 16, 64), VirtioGpuException.InvalidResourceId);
            bool tooLarge = Fails(() => gpu.CreateResource(16384, 16384), VirtioGpuException.OutOfMemory);
            VirtioGpuResource image = gpu.CreateResource(64, 64);
            bool noScanout;
            try
            {
                noScanout = Fails(() => gpu.SetScanout(15, image.Id, 0, 0, 64, 64), VirtioGpuException.InvalidScanoutId);
                gpu.TransferAndFlush(image.Id, 0, 0, 64, 64, image.Stride);
            }
            finally
            {
                gpu.Destroy(image);
            }
            long elapsed = clock.ElapsedMilliseconds;
            logger.LogInformation("gpu0: errors reported in {Elapsed} ms: flush {Flush}, transfer {Transfer}, too large {Large}, scanout {Scanout}; counted {Errors}",
                elapsed, unknownFlush, unknownTransfer, tooLarge, noScanout, gpu.Errors - errors);
            return Task.FromResult(unknownFlush && unknownTransfer && tooLarge && noScanout && gpu.Errors == errors + 4
                && elapsed < VirtioGpu.CommandTimeoutMilliseconds);
        }

        private bool Fails(Action command, uint response)
        {
            try
            {
                command();
                logger.LogWarning("gpu0: a command that should fail with {Expected} succeeded", VirtioGpuException.ResponseName(response));
                return false;
            }
            catch (VirtioGpuException e)
            {
                if (e.Response != response)
                    logger.LogWarning("gpu0: expected {Expected}, got: {Message}", VirtioGpuException.ResponseName(response), e.Message);
                return e.Response == response;
            }
        }

        /// <summary>A cursor image is defined, moved and hidden; the device consumes every cursor command.</summary>
        private async Task<bool> GpuCursor()
        {
            VirtioGpu gpu = Gpu;
            VirtioGpuResource cursor = gpu.CreateResource(VirtioGpu.CursorSize, VirtioGpu.CursorSize, VirtioGpuFormat.B8G8R8A8);
            try
            {
                for (int y = 0; y < cursor.Height; y++)
                    cursor.Row(y).Fill(y < 8 ? 0xFFFFFFFF : 0);
                gpu.Transfer(cursor.Id, 0, 0, cursor.Width, cursor.Height, cursor.Stride);
                long before = gpu.CursorCommands;
                bool sent = gpu.UpdateCursor(0, cursor, 1, 1, 10, 10);
                for (int i = 0; i < 8; i++)
                    sent &= gpu.MoveCursor(0, 10 + i * 20, 10 + i * 10);
                sent &= gpu.UpdateCursor(0, null, 0, 0, 0, 0);
                for (int i = 0; i < 100 && gpu.CursorPending > 0; i++)
                    await Task.Delay(10);
                logger.LogInformation("gpu0: cursor commands {Commands}, pending {Pending}, dropped {Dropped}", gpu.CursorCommands - before, gpu.CursorPending, gpu.CursorDropped);
                return sent && gpu.CursorCommands - before == 10 && gpu.CursorPending == 0 && gpu.CursorDropped == 0;
            }
            finally
            {
                gpu.Destroy(cursor);
            }
        }
    }
}
