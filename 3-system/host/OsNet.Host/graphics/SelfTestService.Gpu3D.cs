using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OsNet.Drivers.Hardware;
using OsNet.Drivers.Virtio;

namespace OsNet.Host
{
    /// <summary>The virtio-gpu 3D checks (GPU-Plan.md V2), run when the device offers 3D (<c>dotnet run --project common/tools/qemu -- --gpu=venus</c>, <c>dotnet build -t:VenusTest</c>).</summary>
    internal sealed partial class SelfTestService
    {
        private static readonly uint VulkanVersion11 = 1u << 22 | 1u << 12;

        /// <summary>
        /// The device offers context-init and blobs, a Venus capset whose data parses, and a host-visible region in a
        /// 64-bit prefetchable BAR at least as large as the region; every capset's data reads back at its size.
        /// </summary>
        private Task<bool> GpuCapsets()
        {
            VirtioGpu gpu = Gpu;
            bool sizes = true;
            foreach (VirtioGpuCapset capset in gpu.Capsets)
            {
                byte[] data = gpu.GetCapset(capset.Id, capset.MaxVersion);
                logger.LogInformation("gpu0: capset {Name} ({Id}) version {Version}, {Size} bytes (read {Read})", capset.Name, capset.Id, capset.MaxVersion, capset.MaxSize, data.Length);
                sizes &= data.Length == capset.MaxSize;
            }
            bool parsed = VenusCapset.TryParse(gpu.GetCapset(VirtioGpuCapset.Venus), out VenusCapset venus);
            PciBar? bar = gpu.HostVisibleBar;
            logger.LogInformation("gpu0: venus wire format {Wire}, vk.xml {Xml}, protocol {Protocol}, blob id 0 {Blob0}, timelines {Timelines}; " +
                "host-visible {Region} MiB in BAR {Bar} ({BarSize} MiB at 0x{Address:x}, 64-bit {Wide}, prefetchable {Prefetchable})",
                venus.WireFormatVersion, VenusCapset.VulkanVersion(venus.VkXmlVersion), venus.VenusProtocolSpecVersion, venus.SupportsBlobId0,
                venus.SupportsMultipleTimelines, gpu.HostVisibleBytes >> 20, bar?.Index, bar?.Size >> 20, bar?.Address, bar?.Is64Bit, bar?.Prefetchable);
            return Task.FromResult(gpu.HasContextInit && gpu.HasBlobs && sizes && parsed && venus.WireFormatVersion > 0 && venus.SupportsBlobId0
                && gpu.HostVisibleBytes > 0 && bar is { Is64Bit: true, Prefetchable: true } && bar.Value.Size >= gpu.HostVisibleBytes);
        }

        /// <summary>
        /// Two Venus contexts take fenced submissions on ring 0, blocking, awaited, and from DMA memory; each fence
        /// completes, and disposing them leaves no context behind.
        /// </summary>
        private async Task<bool> GpuContexts()
        {
            VirtioGpu gpu = Gpu;
            int before = gpu.LiveContexts;
            byte[] command = new byte[VenusCommands.EnumerateInstanceVersionBytes];
            VenusCommands.WriteEnumerateInstanceVersion(command, reply: false);
            bool fenced;
            uint first, second;
            using (VirtioGpuContext a = gpu.CreateContext(VirtioGpuCapset.Venus, "self-test a"))
            using (VirtioGpuContext b = gpu.CreateContext(VirtioGpuCapset.Venus, "self-test b"))
            {
                (first, second) = (a.Id, b.Id);
                a.SubmitAndWait(command);
                b.SubmitAndWait(command);
                await a.SubmitAsync(command);
                await b.SubmitAsync(command);
                using (DmaBuffer buffer = DmaBuffer.Allocate(4096))          // a command buffer outside the slot
                {
                    command.CopyTo(buffer.Span);
                    a.Ring(0).Wait(a.Submit(buffer, 0, command.Length));
                }
                fenced = a.Ring(0).Completions == 3 && b.Ring(0).Completions == 2
                         && a.Ring(0).CompletedFence == a.Ring(0).LastSubmitted && b.Ring(0).CompletedFence == b.Ring(0).LastSubmitted
                         && gpu.LiveContexts == before + 2;
            }
            logger.LogInformation("gpu0: contexts {First} and {Second}: fenced {Fenced}; live after dispose {Live} (before {Before})",
                first, second, fenced, gpu.LiveContexts, before);
            return fenced && first != second && gpu.LiveContexts == before;
        }

        /// <summary>
        /// vkEnumerateInstanceVersion answered through the reply stream in a mapped host blob, sent in the submission and
        /// again written into the blob through the mapping and run from there: the same Vulkan 1.1+ version both ways.
        /// </summary>
        private Task<bool> GpuVenusRoundTrip()
        {
            using var probe = new VenusProbe(Gpu);
            uint direct = probe.EnumerateDirect();
            uint indirect = probe.EnumerateThroughBlob();
            logger.LogInformation("gpu0: venus vkEnumerateInstanceVersion {Direct} (direct), {Indirect} (from the blob); reply blob {Blob} at 0x{Offset:x}, map info {Info} ({Caching})",
                VenusCapset.VulkanVersion(direct), VenusCapset.VulkanVersion(indirect), probe.Blob.Id, probe.Blob.Offset, probe.Blob.MapInfo, probe.Blob.Caching);
            return Task.FromResult(direct == indirect && direct >= VulkanVersion11);
        }

        /// <summary>
        /// A host blob is mapped, written and read back through the mapping, unmapped, and mapped again elsewhere in the
        /// region with its contents intact (they live in the host's memory, not the region); a guest blob is made,
        /// attached and detached. Destroying them, and the context with the blob left in it, frees the region and
        /// every blob.
        /// </summary>
        private Task<bool> GpuBlobs()
        {
            VirtioGpu gpu = Gpu;
            int blobsBefore = gpu.LiveBlobs;
            long errors = gpu.Errors;
            bool written, kept;
            ulong firstOffset, secondOffset;
            using (VirtioGpuContext context = gpu.CreateContext(VirtioGpuCapset.Venus, "self-test blobs"))
            {
                VirtioGpuBlob host = gpu.CreateBlob(context, VirtioGpuBlobMemory.Host3D, VirtioGpuBlobFlags.Mappable, 1 << 20);
                host.Map();
                firstOffset = host.Offset;
                Span<uint> words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(host.Span(0, 1 << 20));
                for (int i = 0; i < words.Length; i++)
                    words[i] = (uint)i * 2654435761u;
                written = Matches(host);
                host.Unmap();
                VirtioGpuBlob other = gpu.CreateBlob(context, VirtioGpuBlobMemory.Host3D, VirtioGpuBlobFlags.Mappable, 64 << 10);
                other.Map();                    // takes the room the first blob had, so it maps elsewhere
                host.Map();
                secondOffset = host.Offset;
                kept = Matches(host);
                host.Dispose();

                VirtioGpuBlob guest = gpu.CreateBlob(null, VirtioGpuBlobMemory.Guest, VirtioGpuBlobFlags.Mappable, 256 << 10);
                context.Attach(guest);
                context.Detach(guest);
                guest.Dispose();
            }
            bool released = gpu.LiveBlobs == blobsBefore && gpu.HostVisibleFree == gpu.HostVisibleBytes;
            logger.LogInformation("gpu0: blob written {Written} at 0x{First:x}, kept {Kept} remapped at 0x{Second:x}; released {Released} ({Free} MiB free), errors {Errors}",
                written, firstOffset, kept, secondOffset, released, gpu.HostVisibleFree >> 20, gpu.Errors - errors);
            return Task.FromResult(written && kept && firstOffset != secondOffset && released && gpu.Errors == errors);

            static bool Matches(VirtioGpuBlob blob)
            {
                ReadOnlySpan<uint> words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(blob.Span(0, 1 << 20));
                for (int i = 0; i < words.Length; i++)
                {
                    if (words[i] != (uint)i * 2654435761u)
                        return false;
                }
                return true;
            }
        }

        /// <summary>
        /// Four threads submit on one ring at once, among commands on the device's own timeline; the ring's fences
        /// complete in increasing order, every awaited one completes, and the last completed is the last submitted.
        /// </summary>
        private async Task<bool> GpuFenceOrder()
        {
            VirtioGpu gpu = Gpu;
            const int Threads = 4, PerThread = 16;
            byte[] command = new byte[VenusCommands.EnumerateInstanceVersionBytes];
            VenusCommands.WriteEnumerateInstanceVersion(command, reply: false);
            using VirtioGpuContext context = gpu.CreateContext(VirtioGpuCapset.Venus, "self-test fences");
            VirtioGpuFenceTimeline ring = context.Ring(0);
            long[] fences = new long[Threads * PerThread];
            await Task.WhenAll(Enumerable.Range(0, Threads).Select(t => Task.Run(() =>
            {
                for (int i = 0; i < PerThread; i++)
                {
                    fences[t * PerThread + i] = context.Submit(command);
                    if (i % 4 == 0)
                        gpu.RefreshDisplayInfo();
                }
            })));
            for (int i = fences.Length - 1; i >= 0; i--)
                await ring.WaitAsync(fences[i]);
            logger.LogInformation("gpu0: fences {Count} on ring 0, completions {Completions}, out of order {OutOfOrder}, completed {Completed} of {Last}",
                fences.Length, ring.Completions, ring.OutOfOrder, ring.CompletedFence, ring.LastSubmitted);
            return ring.Completions == fences.Length && ring.OutOfOrder == 0 && ring.CompletedFence == ring.LastSubmitted
                   && ring.LastSubmitted == fences.Max() && ring.Failure == null;
        }

        /// <summary>
        /// 3D mistakes come back as errors, not hangs: a blob in a context the host could not create (an unknown capset),
        /// mapping an unknown resource, mapping past the end of the region, a command buffer too large for a slot, and a
        /// fence the device never answers (on a context the render server ended), failed by the driver's timeout. The
        /// device works afterwards.
        /// </summary>
        private Task<bool> Gpu3DErrorsReported()
        {
            VirtioGpu gpu = Gpu;
            long errors = gpu.Errors;
            var clock = Stopwatch.StartNew();
            bool invalidContext;
            using (VirtioGpuContext bogus = gpu.CreateContext(0x7F, "self-test bogus"))
                invalidContext = Fails(() => gpu.CreateBlob(bogus, VirtioGpuBlobMemory.Host3D, VirtioGpuBlobFlags.Mappable, 4096), VirtioGpuException.Unspecified);
            bool invalidResource = Fails(() => gpu.MapBlobAt(0x7FFF_FFF0, 0), VirtioGpuException.InvalidResourceId);
            bool beyondRegion, tooLarge, lostContext;
            long quick, ringTimeout;
            byte[] command = new byte[VenusCommands.EnumerateInstanceVersionBytes];
            VenusCommands.WriteEnumerateInstanceVersion(command, reply: false);
            using (VirtioGpuContext context = gpu.CreateContext(VirtioGpuCapset.Venus, "self-test errors"))
            {
                VirtioGpuBlob blob = gpu.CreateBlob(context, VirtioGpuBlobMemory.Host3D, VirtioGpuBlobFlags.Mappable, 1 << 20);
                beyondRegion = Fails(() => gpu.MapBlobAt(blob.Id, gpu.HostVisibleBytes - 4096), VirtioGpuException.InvalidParameter);
                try
                {
                    context.Submit(new byte[VirtioGpu.MaxInlineSubmitBytes + 4]);
                    tooLarge = false;
                }
                catch (ArgumentOutOfRangeException)
                {
                    tooLarge = true;
                }
                quick = clock.ElapsedMilliseconds;
                // Venus has no queue on ring 1 yet: the render server ends the context (seen with virglrenderer 1.3:
                // that fence retires at once, later ones never do), so the next fence is reported by the driver's timeout.
                context.Ring(1).Wait(context.Submit(command, ring: 1));
                try
                {
                    context.SubmitAndWait(command);
                    logger.LogWarning("gpu0: a lost context completed a fence");
                    lostContext = false;
                }
                catch (Exception e) when (e is VirtioGpuException or TimeoutException)
                {
                    logger.LogInformation("gpu0: lost context: {Type}: {Message}", e.GetType().Name, e.Message);
                    lostContext = e is VirtioGpuException;
                }
                ringTimeout = clock.ElapsedMilliseconds - quick;
            }
            uint version;
            using (var probe = new VenusProbe(gpu))
                version = probe.EnumerateDirect();
            logger.LogInformation("gpu0: 3D errors in {Quick} ms: context {Context}, resource {Resource}, beyond region {Beyond}, too large {Large}; " +
                "lost context reported {Lost} after {RingTimeout} ms; counted {Errors}; venus afterwards {Version}",
                quick, invalidContext, invalidResource, beyondRegion, tooLarge, lostContext, ringTimeout, gpu.Errors - errors, VenusCapset.VulkanVersion(version));
            return Task.FromResult(invalidContext && invalidResource && beyondRegion && tooLarge && lostContext
                && quick < 1000 && ringTimeout < VirtioGpu.CommandTimeoutMilliseconds + 1500 && gpu.Errors == errors + 4 && version >= VulkanVersion11);
        }
    }
}
