using System;
using OsNet.Kernel.Boot;

namespace OsNet.Kernel.Reload
{
    /// <summary>
    /// The responses the first boot's bootloader gave, as the running nucleus still holds them: firmware's facts a reload
    /// passes on unchanged (Remote-Diagnostics-Plan.md §6, "firmware state used only once"). A null response was not given.
    /// </summary>
    internal unsafe struct OriginalBoot
    {
        public BootloaderInfoResponse* BootloaderInfo;
        public HhdmResponse* Hhdm;
        public MemmapResponse* Memmap;
        public ExecutableAddressResponse* ExecutableAddress;
        public ExecutableCommandLineResponse* CommandLine;
        public TscFrequencyResponse* TscFrequency;
        public FramebufferResponse* Framebuffer;
        public RsdpResponse* Rsdp;
        public ModuleResponse* Modules;
        public MpResponse* Mp;
    }

    /// <summary>A module the reload hands over: its contents already in place at <see cref="Physical"/>.</summary>
    internal unsafe struct HandoverModule
    {
        public ulong Physical;
        public ulong Size;
        /// <summary>NUL-terminated, in Limine's syntax (<c>boot():/system/x.dll</c>).</summary>
        public byte* Path;
        /// <summary>NUL-terminated <c>module_string</c>; null for none.</summary>
        public byte* String;
        /// <summary>The bootloader's own record of this module (a carried RAM disk), or of any module, for the fields beyond the path.</summary>
        public LimineFile* Template;
    }

    /// <summary>What the trampoline needs from the written handover.</summary>
    internal unsafe struct HandoverResult
    {
        /// <summary>The bootstrap CPU's stack top (HHDM address), 64 KiB as Limine's.</summary>
        public ulong StackTop;
        /// <summary>The MP response's CPUs (HHDM addresses); null without an MP response.</summary>
        public MpInfo** Cpus;
        public ulong CpuCount;
        /// <summary>The last module's record, as the writer sees it (the nucleus: an HHDM address), for a size known only later.</summary>
        public LimineFile* LastModule;
    }

    /// <summary>
    /// Writes Limine's responses for a loaded image into a <see cref="HandoverArena"/> and points the image's requests at
    /// them. Pure logic, shared with the host unit tests.
    /// </summary>
    /// <remarks>
    /// Everything a response points to is copied into the arena (strings, the framebuffer's EDID and modes, the CPUs), so
    /// nothing the old boot's bootloader-reclaimable memory held is needed once the new nucleus runs. Pointers are HHDM
    /// addresses at the old boot's offset, which the reload keeps: the RSDP and framebuffer addresses stay valid as given.
    /// </remarks>
    internal static unsafe class HandoverResponses
    {
        public const ulong StackBytes = 64 * 1024;
        /// <summary><c>struct limine_file</c> through <c>part_uuid</c>.</summary>
        public const int FileBytes = 112;
        public const int MaxModules = 1024;
        /// <summary>A reload's map gains an entry per run of free memory its modules landed in: 93 to 345 entries were seen in QEMU.</summary>
        public const int MaxMemmapEntries = 2048;
        private const int VideoModeBytes = 40;
        /// <summary>Absorbs the writes of allocations made once the arena is full, so a failed write ends in one check: the largest single allocation.</summary>
        private const ulong SpillBytes = MaxMemmapEntries * 24 + 4096;

        public static string Write(HandoverArena* arena, ulong hhdmOffset, byte* image, ElfLayout* layout, ulong imagePhysical,
            RequestLayout* requests, OriginalBoot* original, byte* commandLine, HandoverModule* modules, int moduleCount,
            ReadOnlySpan<MemmapEntry> memmap, HandoverResult* result)
        {
            *result = default;
            if (moduleCount > MaxModules || memmap.Length > MaxMemmapEntries)
                return "too many modules or memory map entries";
            ulong spill = arena->Allocate(SpillBytes, 4096);
            if (spill == 0)
                return "the handover's structures do not fit its memory";
            var w = new Writer(arena, hhdmOffset, arena->At(spill));

            if (original->BootloaderInfo != null)
            {
                var info = (BootloaderInfoResponse*)w.Allocate((ulong)sizeof(BootloaderInfoResponse));
                info->Revision = original->BootloaderInfo->Revision;
                info->Name = (byte*)w.String(original->BootloaderInfo->Name);
                info->Version = (byte*)w.String(original->BootloaderInfo->Version);
                w.Answer(image, requests, LimineFeature.BootloaderInfo, info);
            }

            var hhdm = (HhdmResponse*)w.Allocate((ulong)sizeof(HhdmResponse));
            hhdm->Revision = original->Hhdm->Revision;
            hhdm->Offset = hhdmOffset;
            w.Answer(image, requests, LimineFeature.Hhdm, hhdm);

            var entries = (MemmapEntry*)w.Allocate((ulong)(memmap.Length * sizeof(MemmapEntry)));
            var entryPointers = (MemmapEntry**)w.Allocate((ulong)(memmap.Length * sizeof(ulong)));
            for (int i = 0; i < memmap.Length; i++)
            {
                entries[i] = memmap[i];
                entryPointers[i] = (MemmapEntry*)w.Virtual(&entries[i]);
            }
            var map = (MemmapResponse*)w.Allocate((ulong)sizeof(MemmapResponse));
            map->Revision = original->Memmap->Revision;
            map->EntryCount = (ulong)memmap.Length;
            map->Entries = (MemmapEntry**)w.Virtual(entryPointers);
            w.Answer(image, requests, LimineFeature.Memmap, map);

            var executable = (ExecutableAddressResponse*)w.Allocate((ulong)sizeof(ExecutableAddressResponse));
            executable->Revision = original->ExecutableAddress != null ? original->ExecutableAddress->Revision : 0;
            executable->PhysicalBase = imagePhysical;
            executable->VirtualBase = layout->VirtualBase;
            w.Answer(image, requests, LimineFeature.ExecutableAddress, executable);

            var line = (ExecutableCommandLineResponse*)w.Allocate((ulong)sizeof(ExecutableCommandLineResponse));
            line->Revision = original->CommandLine != null ? original->CommandLine->Revision : 0;
            line->CommandLine = (byte*)w.String(commandLine);
            w.Answer(image, requests, LimineFeature.ExecutableCommandLine, line);

            if (original->TscFrequency != null)
            {
                var tsc = (TscFrequencyResponse*)w.Allocate((ulong)sizeof(TscFrequencyResponse));
                *tsc = *original->TscFrequency;
                w.Answer(image, requests, LimineFeature.TscFrequency, tsc);
            }

            if (original->Framebuffer != null)
                w.Answer(image, requests, LimineFeature.Framebuffer, CopyFramebuffers(ref w, original->Framebuffer));

            if (original->Rsdp != null)
            {
                var rsdp = (RsdpResponse*)w.Allocate((ulong)sizeof(RsdpResponse));
                *rsdp = *original->Rsdp;
                w.Answer(image, requests, LimineFeature.Rsdp, rsdp);
            }

            if (moduleCount > 0)
            {
                var files = (LimineFile**)w.Allocate((ulong)moduleCount * sizeof(ulong));
                for (int i = 0; i < moduleCount; i++)
                {
                    HandoverModule* module = &modules[i];
                    var file = (LimineFile*)w.Allocate(FileBytes);
                    if (module->Template != null)
                        Copy((byte*)file, (byte*)module->Template, FileBytes);
                    file->Address = (byte*)(hhdmOffset + module->Physical);
                    file->Size = module->Size;
                    file->Path = (byte*)w.String(module->Path);
                    file->String = (byte*)w.String(module->String);
                    files[i] = (LimineFile*)w.Virtual(file);
                    result->LastModule = file;
                }
                var response = (ModuleResponse*)w.Allocate((ulong)sizeof(ModuleResponse));
                response->Revision = original->Modules != null ? original->Modules->Revision : 0;
                response->ModuleCount = (ulong)moduleCount;
                response->Modules = (LimineFile**)w.Virtual(files);
                w.Answer(image, requests, LimineFeature.Modules, response);
            }

            if (original->Mp != null)
            {
                ulong count = original->Mp->CpuCount;
                var cpus = (MpInfo**)w.Allocate(count * sizeof(ulong));
                for (ulong i = 0; i < count; i++)
                {
                    MpInfo* source = (MpInfo*)(original->Mp->Cpus[i]);
                    var cpu = (MpInfo*)w.Allocate((ulong)sizeof(MpInfo));
                    cpu->ProcessorId = source->ProcessorId;
                    cpu->LapicId = source->LapicId;
                    if (source->LapicId != original->Mp->BspLapicId)
                        cpu->Reserved = w.Stack();          // the parking loop's stack (Limine keeps its own there too)
                    cpus[i] = (MpInfo*)w.Virtual(cpu);
                }
                var mp = (MpResponse*)w.Allocate((ulong)sizeof(MpResponse));
                mp->Revision = original->Mp->Revision;
                mp->Flags = 0;
                mp->BspLapicId = original->Mp->BspLapicId;
                mp->CpuCount = count;
                mp->Cpus = (MpInfo**)w.Virtual(cpus);
                w.Answer(image, requests, LimineFeature.Mp, mp);
                result->Cpus = (MpInfo**)w.Virtual(cpus);
                result->CpuCount = count;
            }

            result->StackTop = w.Stack();
            if (w.Full)
                return "the handover's structures do not fit its memory";
            LimineRequests.AnswerBaseRevision(image, requests);
            return null;
        }

        private static FramebufferResponse* CopyFramebuffers(ref Writer w, FramebufferResponse* source)
        {
            ulong count = source->FramebufferCount;
            int bytes = source->Revision >= 2 ? 88 : source->Revision >= 1 ? 80 : 64;
            var pointers = (LimineFramebuffer**)w.Allocate(count * sizeof(ulong));
            for (ulong i = 0; i < count; i++)
            {
                byte* from = (byte*)(source->Framebuffers[i]);
                byte* to = w.Allocate((ulong)bytes);
                Copy(to, from, bytes);
                ulong edidBytes = *(ulong*)(from + 48);
                if (*(ulong*)(from + 56) != 0 && edidBytes != 0 && edidBytes <= 4096)
                {
                    byte* edid = w.Allocate(edidBytes);
                    Copy(edid, (byte*)(*(void**)(from + 56)), (int)edidBytes);
                    *(ulong*)(to + 56) = w.Virtual(edid);
                }
                else
                {
                    *(ulong*)(to + 48) = 0;
                    *(ulong*)(to + 56) = 0;
                }
                if (source->Revision >= 1)
                {
                    ulong modes = *(ulong*)(from + 64);
                    var modeSources = (byte**)(*(void**)(from + 72));
                    var modePointers = (ulong*)w.Allocate(modes * sizeof(ulong));
                    for (ulong m = 0; m < modes; m++)
                    {
                        byte* mode = w.Allocate(VideoModeBytes);
                        Copy(mode, (byte*)(modeSources[m]), VideoModeBytes);
                        modePointers[m] = w.Virtual(mode);
                    }
                    *(ulong*)(to + 72) = w.Virtual(modePointers);
                }
                pointers[i] = (LimineFramebuffer*)w.Virtual(to);
            }
            var response = (FramebufferResponse*)w.Allocate((ulong)sizeof(FramebufferResponse));
            response->Revision = source->Revision;
            response->FramebufferCount = count;
            response->Framebuffers = (LimineFramebuffer**)w.Virtual(pointers);
            return response;
        }

        private static void Copy(byte* to, byte* from, int bytes) => new ReadOnlySpan<byte>(from, bytes).CopyTo(new Span<byte>(to, bytes));

        /// <summary>Allocations in the arena, seen through its window, and their HHDM addresses for the new nucleus.</summary>
        private struct Writer(HandoverArena* arena, ulong hhdmOffset, byte* spill)
        {
            public bool Full;

            public byte* Allocate(ulong bytes)
            {
                ulong physical = arena->Allocate(bytes, 16);
                if (physical != 0)
                    return arena->At(physical);
                Full = true;
                return spill;
            }

            /// <summary>The HHDM address of arena memory seen at <paramref name="local"/>.</summary>
            public ulong Virtual(void* local) => hhdmOffset + arena->Physical + (ulong)((byte*)local - arena->Window);

            /// <summary>A copy of a NUL-terminated string, as an HHDM address; 0 for null.</summary>
            public ulong String(byte* text)
            {
                if (text == null)
                    return 0;
                ulong length = 0;
                while (text[length] != 0)
                    length++;
                byte* copy = Allocate(length + 1);
                if (Full)
                    return 0;
                Copy(copy, text, (int)length);
                copy[length] = 0;
                return Virtual(copy);
            }

            /// <summary>A zeroed 16-byte aligned stack of <see cref="StackBytes"/>; its top as an HHDM address.</summary>
            public ulong Stack()
            {
                ulong physical = arena->Allocate(StackBytes, 4096);
                if (physical == 0)
                {
                    Full = true;
                    return 0;
                }
                return hhdmOffset + physical + StackBytes;
            }

            public void Answer(byte* image, RequestLayout* requests, LimineFeature feature, void* response)
                => LimineRequests.Answer(image, requests, feature, Virtual(response));
        }
    }
}
