using System;
using System.Collections.Generic;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Boot;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Drivers.Pci;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Security;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Reload
{
    /// <summary>
    /// Starts a new nucleus in place of this one, as Limine would have started it (Remote-Diagnostics-Plan.md §3.3, A4):
    /// the host stages the image's files (<c>OsNetHost_Reload*</c>), the nucleus checks them and builds the handover while
    /// everything still runs, and only once the host has stopped quiets the devices, sends every CPU to the handover's
    /// page tables and jumps.
    /// </summary>
    /// <remarks>
    /// <para>Everything the new nucleus gets lies in frames this nucleus allocates now from its free memory, so building the
    /// handover overwrites nothing in use, and a refused image is simply freed (§3.6, layer 1). The new memory map gives back
    /// everything this nucleus used (<see cref="HandoverMemoryMap"/>).</para>
    /// <para>Carried over (§3.5): the RAM disks, in place, unless the image brings its own; this boot's log, as the module
    /// <c>/system/previous-boot.log</c>.</para>
    /// </remarks>
    internal static unsafe class Reloader
    {
        public const string PreviousLogPath = "boot():/system/previous-boot.log";

        private const ulong PageBytes = 4096;
        private const ulong ImageAlignment = 2UL << 20;
        /// <summary>Page tables, responses and strings; stacks are added per CPU.</summary>
        private const ulong ArenaBaseBytes = 4UL << 20;
        private const ulong PreviousLogBytes = 68 * 1024;
        private const ulong ParkTimeoutMicroseconds = 1_000_000;

        [RuntimeImport("osnet_reload_blob_bounds"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void BlobBounds(ulong* start, ulong* ap, ulong* end);

        /// <summary>What the trampoline reads (entry.S, <c>HO_*</c>).</summary>
        [StructLayout(LayoutKind.Explicit, Size = 128)]
        private struct Block
        {
            [FieldOffset(0)] public ulong Cr3;
            [FieldOffset(8)] public ulong StackTop;
            [FieldOffset(16)] public ulong Entry;
            /// <summary>EFER.NXE (0x800) where the CPU has NX, else 0.</summary>
            [FieldOffset(24)] public ulong Efer;
            /// <summary>The GDTR as lgdt reads it: the limit, then the base unaligned.</summary>
            [FieldOffset(32)] public ushort GdtLimit;
            [FieldOffset(34)] public ulong GdtBase;
            /// <summary>APs that reached the parking loop.</summary>
            [FieldOffset(48)] public ulong Parked;
            /// <summary>An empty IDTR (limit and base 0) at 56, left zero.</summary>
            [FieldOffset(56)] public ulong IdtLimitAndBase;
            [FieldOffset(72)] public fixed ulong Gdt[7];
        }

        /// <summary>What a staged file is: a module, the nucleus, or a file only checked (the image's configuration).</summary>
        private const int ModuleFile = 0, KernelFile = 1, CheckedFile = 2;

        private sealed class StagedFile
        {
            public int Kind;
            public ulong Physical;
            public ulong Frames;
            public ulong Size;
            public byte* Path;
            public byte* Text;
            public byte[] Sha256;
        }

        private static readonly List<StagedFile> s_files = new List<StagedFile>();
        /// <summary>Frames this nucleus gave the handover: freed if the reload is refused or cancelled.</summary>
        private static readonly List<(ulong Physical, ulong Frames)> s_owned = new List<(ulong, ulong)>();
        private static bool s_prepared;
        /// <summary>The new boot's software watchdog timeout (<see cref="WatchdogPolicy.SoftwareSeconds"/>), 0 for none.</summary>
        private static ulong s_nextWatchdogSeconds;
        private static ulong s_trampoline;
        private static ulong s_apEntryOffset;
        private static ulong s_block;
        private static uint s_bspLapicId;
        private static MpInfo** s_cpus;
        private static ulong s_cpuCount;
        private static byte* s_previousLog;
        /// <summary>The log module's record in the handover, whose size is known only at the jump.</summary>
        private static LimineFile* s_previousLogFile;

        /// <summary>OsNetHost_ReloadBegin: forgets anything staged before.</summary>
        public static void Begin() => Cancel();

        /// <summary>
        /// OsNetHost_ReloadFile: room for one file of the image, which the host fills: a module (<paramref name="kind"/> 0),
        /// the nucleus ELF (1) or a file only checked (2), with its Limine path and <c>module_string</c> and the SHA-256 the
        /// image's manifest gives for it.
        /// </summary>
        /// <returns>Where to write its <paramref name="size"/> bytes; null when memory is short.</returns>
        public static byte* AddFile(int kind, char* path, int pathLength, char* text, int textLength, ulong size, byte* sha256)
        {
            ulong frames = (size + PageBytes - 1) / PageBytes;
            ulong physical = PhysicalMemory.TryAllocateContiguous(frames == 0 ? 1 : frames, PageBytes);
            if (physical == 0)
                return null;
            var file = new StagedFile
            {
                Kind = kind,
                Physical = physical,
                Frames = frames == 0 ? 1 : frames,
                Size = size,
                Path = Ascii(path, pathLength),
                Text = textLength > 0 ? Ascii(text, textLength) : null,
                Sha256 = new ReadOnlySpan<byte>(sha256, 32).ToArray(),
            };
            s_owned.Add((physical, file.Frames));
            s_files.Add(file);
            return (byte*)PhysicalMemory.ToVirtual(physical);
        }

        /// <summary>
        /// OsNetHost_ReloadPrepare: checks the staged files and builds the handover for <paramref name="commandLine"/>; nothing
        /// stops yet. Refused, everything staged is freed.
        /// </summary>
        /// <returns>0 when ready; otherwise the refusal's length, written to <paramref name="message"/>.</returns>
        public static int Prepare(char* commandLine, int length, char* message, int capacity)
        {
            string refusal;
            try
            {
                string line = new string(commandLine, 0, length);
                refusal = Build(line);
                s_nextWatchdogSeconds = WatchdogPolicy.SoftwareSeconds(line);
            }
            catch (Exception e)
            {
                refusal = "the handover could not be built: " + e.Message;
            }
            if (refusal == null)
            {
                s_prepared = true;
                return 0;
            }
            Cancel();
            Log.WriteLine("reload: refused: " + refusal);
            int n = Math.Min(refusal.Length, capacity);
            for (int i = 0; i < n; i++)
                message[i] = refusal[i];
            return refusal.Length;
        }

        /// <summary>OsNetHost_ReloadCancel: frees what was staged and built.</summary>
        public static void Cancel()
        {
            s_prepared = false;
            foreach ((ulong physical, ulong frames) in s_owned)
            {
                for (ulong f = 0; f < frames; f++)
                    PhysicalMemory.FreeFrame(physical + f * PageBytes);
            }
            s_owned.Clear();
            foreach (StagedFile file in s_files)
            {
                NativeHeap.Free(file.Path);
                if (file.Text != null)
                    NativeHeap.Free(file.Text);
            }
            s_files.Clear();
            s_previousLog = null;
            s_previousLogFile = null;
            // A trampoline page mapped before stays mapped; its frame went back with the arena and is never executed.
            s_trampoline = 0;
        }

        /// <summary>
        /// OsNetHost_Reload, once the host has stopped: quiets the devices and starts the prepared nucleus; returns only if
        /// nothing is prepared.
        /// </summary>
        public static void Execute()
        {
            if (!s_prepared)
                return;
            Log.WriteLine("os.net: reloading: devices quiet, every CPU to the new nucleus");
            Log.BeginDirect();
            BootRecord.End(BootCause.Reload);
            WritePreviousLog();
            QuiesceDevices();
            Platform.HardwareWatchdog.HandOver(s_nextWatchdogSeconds);
            Cpu.DisableInterrupts();
            Smp.HandOver(&Leave);
        }

        private static string Build(string commandLine)
        {
            if (s_files.Count == 0)
                return "nothing staged";
            if (Smp.OnlineCount != Smp.CpuCount)
                return "not every CPU is online: one still in the bootloader's parking loop could not be moved";
            StagedFile kernel = null;
            foreach (StagedFile file in s_files)
            {
                string mismatch = Verify(file);
                if (mismatch != null)
                    return mismatch;
                if (file.Kind == KernelFile)
                {
                    if (kernel != null)
                        return "two nucleus files";
                    kernel = file;
                }
            }
            if (kernel == null)
                return "no nucleus file";

            ElfLayout layout;
            var kernelFile = (byte*)PhysicalMemory.ToVirtual(kernel.Physical);
            string refusal = ElfImage.Parse(kernelFile, kernel.Size, &layout);
            if (refusal != null)
                return "the nucleus: " + refusal;
            ulong imageFrames = layout.ImageBytes / PageBytes;
            ulong imagePhysical = PhysicalMemory.TryAllocateContiguous(imageFrames, ImageAlignment);
            if (imagePhysical == 0)
                return "no contiguous memory for the nucleus's image";
            s_owned.Add((imagePhysical, imageFrames));
            var image = (byte*)PhysicalMemory.ToVirtual(imagePhysical);
            ElfImage.Load(kernelFile, &layout, image);

            RequestLayout requests;
            refusal = LimineRequests.Find(image, layout.ImageBytes, &requests);
            if (refusal != null)
                return "the nucleus: " + refusal;

            BootRequests* boot = Limine.Requests();
            OriginalBoot original = Original(boot);
            s_bspLapicId = original.Mp != null ? original.Mp->BspLapicId : LocalApic.Id;

            var modules = new List<HandoverModule>();
            bool bringsDisk = false;
            LimineFile* template = BootModules.Count > 0 ? BootModules.Get(0) : null;
            foreach (StagedFile file in s_files)
            {
                if (file.Kind != ModuleFile)
                    continue;
                modules.Add(new HandoverModule { Physical = file.Physical, Size = file.Size, Path = file.Path, String = file.Text, Template = template });
                bringsDisk |= IsDiskPath(file.Path);
            }
            if (!bringsDisk)
            {
                for (int i = 0; i < BootModules.Count; i++)
                {
                    LimineFile* module = BootModules.Get(i);
                    if (BootModules.IsDisk(module))
                        modules.Add(new HandoverModule { Physical = PhysicalMemory.FromVirtual((ulong)module->Address), Size = module->Size, Path = module->Path, String = module->String, Template = module });
                }
            }
            ulong logPhysical = PhysicalMemory.TryAllocateContiguous(PreviousLogBytes / PageBytes, PageBytes);
            if (logPhysical == 0)
                return "no memory for the previous boot's log";
            s_owned.Add((logPhysical, PreviousLogBytes / PageBytes));
            s_previousLog = (byte*)PhysicalMemory.ToVirtual(logPhysical);
            byte* logPath = Ascii(PreviousLogPath);
            modules.Add(new HandoverModule { Physical = logPhysical, Size = 0, Path = logPath, Template = template });
            if (modules.Count > HandoverResponses.MaxModules)
                return "too many modules";

            ulong arenaBytes = ArenaBaseBytes + HandoverResponses.StackBytes * (ulong)(Smp.CpuCount + 1);
            ulong arenaPhysical = PhysicalMemory.TryAllocateContiguous(arenaBytes / PageBytes, PageBytes);
            if (arenaPhysical == 0)
                return "no contiguous memory for the handover";
            s_owned.Add((arenaPhysical, arenaBytes / PageBytes));
            var arena = new HandoverArena((byte*)PhysicalMemory.ToVirtual(arenaPhysical), arenaPhysical, arenaBytes);

            var claims = new MemoryClaim[modules.Count + 2];
            claims[0] = new MemoryClaim { Base = imagePhysical, Length = layout.ImageBytes, Type = MemmapType.ExecutableAndModules };
            claims[1] = new MemoryClaim { Base = arenaPhysical, Length = arenaBytes, Type = MemmapType.BootloaderReclaimable };
            for (int i = 0; i < modules.Count; i++)
            {
                ulong bytes = modules[i].Size == 0 ? PreviousLogBytes : modules[i].Size;
                claims[i + 2] = new MemoryClaim { Base = modules[i].Physical, Length = bytes, Type = MemmapType.ExecutableAndModules };
            }
            var oldMap = new MemmapEntry[(int)original.Memmap->EntryCount];
            for (int i = 0; i < oldMap.Length; i++)
                oldMap[i] = *original.Memmap->Entries[i];
            var map = new MemmapEntry[HandoverResponses.MaxMemmapEntries];
            int count = HandoverMemoryMap.Build(oldMap, claims, map, out refusal);
            if (count < 0)
                return refusal;

            var tables = new HandoverPageTables(&arena, CpuFeatures.HugePages1G, CpuFeatures.NoExecute);
            if (tables.Root == 0)
                return "the handover's memory is too small for its page tables";
            ulong hhdm = PhysicalMemory.HhdmOffset;
            for (int i = 0; i < count; i++)
            {
                HandoverAccess access = HhdmAccess(map[i].Type);
                if (access != HandoverAccess.Read && !tables.Map(hhdm + map[i].Base, map[i].Base, map[i].Length, access))
                    return "the handover's memory is too small for its page tables";
            }
            for (int s = 0; s < layout.SegmentCount; s++)
            {
                HandoverAccess access = HandoverAccess.Read;
                if ((layout.Flags[s] & ElfImage.Writable) != 0)
                    access |= HandoverAccess.Write;
                if ((layout.Flags[s] & ElfImage.Executable) != 0)
                    access |= HandoverAccess.Execute;
                ulong at = layout.Virtual[s];
                if (!tables.Map(at, imagePhysical + (at - layout.VirtualBase), layout.MemoryBytes[s], access))
                    return "the handover's memory is too small for its page tables";
            }

            ulong blobStart, blobAp, blobEnd;
            BlobBounds(&blobStart, &blobAp, &blobEnd);
            ulong blobBytes = blobEnd - blobStart;
            s_apEntryOffset = blobAp - blobStart;
            ulong trampolinePhysical = arena.Allocate(PageBytes, PageBytes);
            ulong blockPhysical = arena.Allocate((ulong)sizeof(Block), 64);
            if (trampolinePhysical == 0 || blockPhysical == 0 || blobBytes > PageBytes)
                return "the handover's memory is too small for its trampoline";
            new ReadOnlySpan<byte>((byte*)blobStart, (int)blobBytes).CopyTo(new Span<byte>(arena.At(trampolinePhysical), (int)blobBytes));
            ulong trampoline = KernelAddressSpace.MapExecutablePage(trampolinePhysical);
            if (!tables.Map(trampoline, trampolinePhysical, PageBytes, HandoverAccess.Execute))
                return "the handover's memory is too small for its page tables";

            byte* line = Ascii(commandLine);
            var handoverModules = (HandoverModule*)NativeHeap.AllocateZeroed((ulong)(modules.Count * sizeof(HandoverModule)));
            for (int i = 0; i < modules.Count; i++)
                handoverModules[i] = modules[i];
            HandoverResult result;
            refusal = HandoverResponses.Write(&arena, hhdm, image, &layout, imagePhysical, &requests, &original, line, handoverModules,
                                              modules.Count, new ReadOnlySpan<MemmapEntry>(map, 0, count), &result);
            NativeHeap.Free(handoverModules);
            NativeHeap.Free(line);
            NativeHeap.Free(logPath);
            if (refusal != null)
                return refusal;

            var block = (Block*)arena.At(blockPhysical);
            block->Cr3 = tables.Root;
            block->StackTop = result.StackTop;
            block->Entry = layout.Entry;
            block->Efer = CpuFeatures.NoExecute ? 0x800UL : 0;
            block->Gdt[1] = 0x00009A000000FFFF;     // Limine's GDT: 16-bit code and data, 32-bit code and data,
            block->Gdt[2] = 0x000092000000FFFF;     // 64-bit code (0x28) and data (0x30)
            block->Gdt[3] = 0x00CF9A000000FFFF;
            block->Gdt[4] = 0x00CF92000000FFFF;
            block->Gdt[5] = 0x00209A0000000000;
            block->Gdt[6] = 0x0000920000000000;
            block->GdtLimit = 7 * 8 - 1;
            block->GdtBase = hhdm + blockPhysical + (ulong)((byte*)&block->Gdt[0] - (byte*)block);
            s_block = hhdm + blockPhysical;
            s_trampoline = trampoline;
            s_cpus = result.Cpus;
            s_cpuCount = result.CpuCount;
            s_previousLogFile = result.LastModule;

            Log.Write("reload: ready: nucleus ");
            Log.WriteDecimal(layout.ImageBytes / 1024);
            Log.Write(" KiB at ");
            Log.WriteHex(imagePhysical);
            Log.Write(", ");
            Log.WriteDecimal((ulong)modules.Count);
            Log.Write(" modules, memory map of ");
            Log.WriteDecimal((ulong)count);
            Log.Write(" entries, handover ");
            Log.WriteDecimal(arena.Used / 1024);
            Log.WriteLine(" KiB");
            return null;
        }

        /// <summary>How the handover's HHDM maps an entry: Limine's base revision 4+ set, rwx, the framebuffer write-combining; others not at all.</summary>
        private static HandoverAccess HhdmAccess(MemmapType type) => type switch
        {
            MemmapType.Usable or MemmapType.BootloaderReclaimable or MemmapType.ExecutableAndModules or MemmapType.AcpiReclaimable
                or MemmapType.AcpiNvs or MemmapType.ReservedMapped => HandoverAccess.Write | HandoverAccess.Execute,
            MemmapType.Framebuffer => HandoverAccess.Write | HandoverAccess.Execute | HandoverAccess.WriteCombining,
            _ => HandoverAccess.Read,
        };

        private static OriginalBoot Original(BootRequests* boot) => new OriginalBoot
        {
            BootloaderInfo = (BootloaderInfoResponse*)boot->BootloaderInfo.Response,
            Hhdm = (HhdmResponse*)boot->Hhdm.Response,
            Memmap = (MemmapResponse*)boot->Memmap.Response,
            ExecutableAddress = (ExecutableAddressResponse*)boot->ExecutableAddress.Response,
            CommandLine = (ExecutableCommandLineResponse*)boot->ExecutableCommandLine.Response,
            TscFrequency = (TscFrequencyResponse*)boot->TscFrequency.Response,
            Framebuffer = (FramebufferResponse*)boot->Framebuffer.Response,
            Rsdp = (RsdpResponse*)boot->Rsdp.Response,
            Modules = (ModuleResponse*)boot->Modules.Response,
            Mp = (MpResponse*)boot->Mp.Response,
        };

        private static string Verify(StagedFile file)
        {
            Digest digest = Digest.Create(DigestAlgorithm.Sha256);
            var bytes = (byte*)PhysicalMemory.ToVirtual(file.Physical);
            for (ulong done = 0; done < file.Size;)
            {
                int chunk = (int)Math.Min(file.Size - done, 1UL << 20);
                digest.Update(new ReadOnlySpan<byte>(bytes + done, chunk));
                done += (ulong)chunk;
            }
            Span<byte> actual = stackalloc byte[32];
            digest.Finish(actual);
            if (actual.SequenceEqual(file.Sha256))
                return null;
            return "checksum mismatch: " + new string((sbyte*)file.Path);
        }

        private static bool IsDiskPath(byte* path)
        {
            int length = 0, start = 0;
            for (; path[length] != 0; length++)
            {
                if (path[length] == '/')
                    start = length + 1;
            }
            const string Disks = "/disks/";
            int at = start - Disks.Length;
            if (at < 0)
                return false;
            for (int i = 0; i < Disks.Length; i++)
            {
                if (path[at + i] != Disks[i])
                    return false;
            }
            return true;
        }

        /// <summary>The previous boot's log for the new nucleus: a header, then the newest of the history this boot kept, as much as fits.</summary>
        private static void WritePreviousLog()
        {
            if (s_previousLog == null || s_previousLogFile == null)
                return;
            const string Header = "os.net: the previous boot's log, as it was when it reloaded\n";
            int at = 0;
            foreach (char c in Header)
                s_previousLog[at++] = (byte)c;
            ulong position = ulong.MaxValue;
            Log.ReadHistory(null, 0, &position);                // the end: the history holds MiB, the module its tail
            ulong room = PreviousLogBytes - (ulong)at - 1;
            position = position > room ? position - room : 0;
            int copied;
            while ((copied = Log.ReadHistory(s_previousLog + at, (int)PreviousLogBytes - at - 1, &position)) > 0)
                at += copied;
            s_previousLogFile->Size = (ulong)at;
        }

        /// <summary>
        /// Bus mastering off on every PCI function but bridges, MSI off and MSI-X masked, legacy INTx disabled, and every
        /// I/O APIC input masked (§4): nothing a device does can reach memory or a CPU any more. A display controller no driver
        /// claimed keeps bus mastering: it scans out firmware's framebuffer, which the new nucleus writes.
        /// </summary>
        private static void QuiesceDevices()
        {
            const ushort CommandBusMaster = 1 << 2, CommandInterruptDisable = 1 << 10;
            IReadOnlyList<PciDevice> devices = PciBus.Devices;
            for (int i = 0; i < devices.Count; i++)
            {
                PciDevice device = devices[i];
                if (device.Class == 0x06 || (device.Class == 0x03 && device.Owner == null))
                    continue;
                ushort command = device.ReadWord(0x04);
                device.WriteWord(0x04, (ushort)((command & ~CommandBusMaster) | CommandInterruptDisable));
                int msi = device.NextCapability(0x05);
                if (msi != 0)
                    device.WriteWord(msi + 2, (ushort)(device.ReadWord(msi + 2) & ~1));
                int msiX = device.NextCapability(0x11);
                if (msiX != 0)
                    device.WriteWord(msiX + 2, (ushort)(device.ReadWord(msiX + 2) | 0x4000));
            }
            IoApic.MaskAll();
        }

        /// <summary>Every CPU, interrupts off: its NMI check's counter stopped and its APIC quiet, then the trampoline: the parking loop, or on the BSP the jump.</summary>
        private static void Leave()
        {
            Watchdog.StopNmiCheckOnThisCpu();
            LocalApic.QuiesceForReload();
            uint id = LocalApic.Id;
            if (id != s_bspLapicId)
            {
                for (ulong i = 0; i < s_cpuCount; i++)
                {
                    if (s_cpus[i]->LapicId == id)
                        ((delegate* unmanaged<ulong, ulong, void>)(s_trampoline + s_apEntryOffset))(s_block, (ulong)s_cpus[i]);
                }
                Cpu.HaltForever();          // a CPU the MP response does not list
            }
            var block = (Block*)s_block;
            ulong others = (ulong)Smp.OnlineCount - 1;
            ulong deadline = Tsc.Now + ParkTimeoutMicroseconds * (Tsc.Frequency / 1_000_000);
            while (Volatile.Read(ref block->Parked) < others && Tsc.Now < deadline)
                Cpu.Pause();
            if (Volatile.Read(ref block->Parked) < others)
            {
                Log.WriteLine("os.net: reload: not every CPU reached the parking loop; resetting");
                Platform.Machine.Reboot();
            }
            ((delegate* unmanaged<ulong, void>)s_trampoline)(s_block);
        }

        private static byte* Ascii(string text)
        {
            var bytes = (byte*)NativeHeap.Allocate((ulong)text.Length + 1);
            for (int i = 0; i < text.Length; i++)
                bytes[i] = text[i] < 0x80 ? (byte)text[i] : (byte)'?';
            bytes[text.Length] = 0;
            return bytes;
        }

        private static byte* Ascii(char* text, int length) => Ascii(new string(text, 0, length));
    }
}
