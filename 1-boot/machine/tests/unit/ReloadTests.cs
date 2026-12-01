using System.Runtime.InteropServices;
using System.Text;
using OsNet.Kernel.Boot;
using OsNet.Kernel.Reload;

namespace OsNet.Kernel.HostTests;

/// <summary>
/// The reload's handover (Remote-Diagnostics-Plan.md A4) built from synthetic inputs, as Limine would build it: the ELF
/// check and load, the requests found and answered, the memory map, the page tables and the responses.
/// </summary>
public sealed unsafe class ReloadTests : IDisposable
{
    private const ulong KernelBase = 0xFFFF_FFFF_8000_0000;
    private const ulong Hhdm = 0xFFFF_8000_0000_0000;
    private const ulong Page = 4096;

    private readonly List<nint> _allocations = [];

    public void Dispose()
    {
        foreach (nint allocation in _allocations)
            NativeMemory.AlignedFree((void*)allocation);
    }

    private byte* Allocate(ulong bytes)
    {
        void* block = NativeMemory.AlignedAlloc((nuint)bytes, 4096);
        NativeMemory.Clear(block, (nuint)bytes);
        _allocations.Add((nint)block);
        return (byte*)block;
    }

    private byte* Ascii(string text)
    {
        byte* bytes = Allocate((ulong)text.Length + 1);
        Encoding.ASCII.GetBytes(text, new Span<byte>(bytes, text.Length));
        return bytes;
    }

    // ---- ELF ----

    /// <summary>A text segment (R X, entry at +0x10) and a data segment (R W, 0x3000 in memory, 0x800 in the file).</summary>
    private static byte[] Elf(ulong entry = KernelBase + 0x10, ulong textAddress = KernelBase, ushort type = 2)
    {
        var file = new byte[0x3000];
        file[0] = 0x7F; file[1] = (byte)'E'; file[2] = (byte)'L'; file[3] = (byte)'F';
        file[4] = 2; file[5] = 1; file[6] = 1;
        BitConverter.TryWriteBytes(file.AsSpan(16), type);
        BitConverter.TryWriteBytes(file.AsSpan(18), (ushort)62);
        BitConverter.TryWriteBytes(file.AsSpan(24), entry);
        BitConverter.TryWriteBytes(file.AsSpan(32), 64UL);
        BitConverter.TryWriteBytes(file.AsSpan(54), (ushort)56);
        BitConverter.TryWriteBytes(file.AsSpan(56), (ushort)2);
        Segment(file, 0, offset: 0x1000, textAddress, fileBytes: 0x1000, memoryBytes: 0x1000, flags: 5);
        Segment(file, 1, offset: 0x2000, KernelBase + 0x2000, fileBytes: 0x800, memoryBytes: 0x3000, flags: 6);
        file.AsSpan(0x1000, 0x1000).Fill(0xC3);
        file.AsSpan(0x2000, 0x800).Fill(0xDA);
        return file;
    }

    private static void Segment(byte[] file, int index, ulong offset, ulong address, ulong fileBytes, ulong memoryBytes, uint flags)
    {
        Span<byte> header = file.AsSpan(64 + index * 56);
        BitConverter.TryWriteBytes(header, 1u);
        BitConverter.TryWriteBytes(header[4..], flags);
        BitConverter.TryWriteBytes(header[8..], offset);
        BitConverter.TryWriteBytes(header[16..], address);
        BitConverter.TryWriteBytes(header[32..], fileBytes);
        BitConverter.TryWriteBytes(header[40..], memoryBytes);
    }

    private static string Parse(byte[] file, out ElfLayout layout)
    {
        fixed (byte* bytes = file)
        fixed (ElfLayout* result = &layout)
            return ElfImage.Parse(bytes, (ulong)file.Length, result);
    }

    [Fact]
    public void An_elf_is_loaded_as_limine_loads_it()
    {
        byte[] file = Elf();
        Assert.Null(Parse(file, out ElfLayout layout));
        Assert.Equal(KernelBase + 0x10, layout.Entry);
        Assert.Equal(KernelBase, layout.VirtualBase);
        Assert.Equal(0x5000UL, layout.ImageBytes);
        Assert.Equal(2, layout.SegmentCount);

        byte* image = Allocate(layout.ImageBytes);
        fixed (byte* bytes = file)
            ElfImage.Load(bytes, &layout, image);
        Assert.Equal(0xC3, image[0]);
        Assert.Equal(0xC3, image[0xFFF]);
        Assert.Equal(0xDA, image[0x2000]);
        Assert.Equal(0xDA, image[0x27FF]);
        Assert.Equal(0, image[0x2800]);     // .bss stays zero
        Assert.Equal(0, image[0x4FFF]);
    }

    [Fact]
    public void A_bad_elf_is_refused()
    {
        byte[] corrupt = Elf();
        corrupt[1] = (byte)'X';
        Assert.NotNull(Parse(corrupt, out _));
        Assert.NotNull(Parse(Elf(entry: KernelBase + 0x2010), out _));          // the entry is in the data segment
        Assert.NotNull(Parse(Elf(textAddress: 0x40_0000), out _));               // below Limine's higher half
        Assert.NotNull(Parse(Elf(type: 3), out _));                              // not an executable
        Assert.NotNull(Parse(Elf()[..0x1800], out _));                           // truncated: a segment outside the file
        Assert.NotNull(Parse(Elf(textAddress: KernelBase + 0x2000), out _));     // overlapping segments
    }

    // ---- requests ----

    private static readonly (ulong, ulong)[] RequestIds =
    [
        (0xf55038d8e2a1202f, 0x279426fcf5f59740), (0x48dcf1cb8ad2b852, 0x63984e959a98244b), (0x67cf3d9d378a806f, 0xe304acdfc50c3c62),
        (0x71ba76863cc55f63, 0xb2644a48c516a487), (0x4b161536e598651e, 0xb390ad4a2f1f303a), (0x10f2ee1d87d195e4, 0xf747a2b78f6ddb31),
        (0x9d5827dcd881dd75, 0xa3148604f6fab11b), (0xc5e77b6b397e7b43, 0x27637845accdcf3c), (0x3e7e279702be32af, 0xca1c4f3bd1280cee),
        (0x95a67b819a1b857e, 0xa0b61b723b6a73e0),
    ];

    /// <summary>os.net's request block as entry.S lays it out, at <paramref name="at"/> in an image of <paramref name="bytes"/>.</summary>
    private byte* RequestImage(ulong bytes, int at, ulong baseRevision = 6, (ulong, ulong)? extra = null, ulong mpFlags = 0)
    {
        byte* image = Allocate(bytes);
        var q = (ulong*)(image + at);
        int w = 0;
        foreach (ulong word in new ulong[] { 0xf6b8f4b39de7d1ae, 0xfab91a6940fcb9cf, 0x785c6ed015d3e316, 0x181e920a7852b9d9 })
            q[w++] = word;
        q[w++] = 0xf9562b2d5c95a6c8;
        q[w++] = 0x6a7b384944536bdc;
        q[w++] = baseRevision;
        IEnumerable<(ulong, ulong)> ids = extra == null ? RequestIds : RequestIds.Append(extra.Value);
        foreach ((ulong id2, ulong id3) in ids)
        {
            q[w++] = 0xc7b1dd30df4c8b88;
            q[w++] = 0x0a82e883a194f07b;
            q[w++] = id2;
            q[w++] = id3;
            q[w++] = 0;
            q[w++] = 0;
        }
        q[w++] = mpFlags;                                       // the MP request's flags, after the last request
        q[w++] = 0xadc0e0531bb10d03;
        q[w++] = 0x9572709f31764c62;
        return image;
    }

    [Fact]
    public void The_requests_are_found_between_the_delimiters()
    {
        byte* image = RequestImage(0x2000, at: 0x1000);
        RequestLayout found;
        Assert.Null(LimineRequests.Find(image, 0x2000, &found));
        Assert.Equal(0x1000 + 32L, found.BaseRevision);
        for (int i = 0; i < (int)LimineFeature.Count; i++)
            Assert.Equal(0x1000 + 56L + i * 48, found.Offset[i]);

        LimineRequests.AnswerBaseRevision(image, &found);
        var tag = (ulong*)(image + found.BaseRevision);
        Assert.Equal(6UL, tag[1]);                              // the revision loaded, from base revision 3 on
        Assert.Equal(0UL, tag[2]);                              // supported
    }

    [Fact]
    public void An_image_asking_for_what_a_reload_cannot_give_is_refused()
    {
        RequestLayout found;
        Assert.NotNull(LimineRequests.Find(RequestImage(0x2000, 0x100, baseRevision: 5), 0x2000, &found));
        Assert.NotNull(LimineRequests.Find(RequestImage(0x2000, 0x100, extra: (0x224ef0460a8e8926, 0xe1cb0fc25f46ea3d)), 0x2000, &found));
        // x2APIC: the MP request's flags are its own field after the header (here the request is the last one).
        byte* x2apic = RequestImage(0x2000, 0x100);
        *(ulong*)(x2apic + 0x100 + 56 + 9 * 48 + 48) = 1;
        Assert.NotNull(LimineRequests.Find(x2apic, 0x2000, &found));
        Assert.NotNull(LimineRequests.Find(Allocate(0x1000), 0x1000, &found));     // no base revision tag at all
    }

    // ---- memory map ----

    private static MemmapEntry E(ulong start, ulong end, MemmapType type) => new() { Base = start, Length = end - start, Type = type };

    private static readonly MemmapEntry[] FirstBoot =
    [
        E(0x1000, 0x9F000, MemmapType.Usable),
        E(0x9F000, 0x100000, MemmapType.Reserved),
        E(0x100000, 0x7000_0000, MemmapType.Usable),
        E(0x7000_0000, 0x7100_0000, MemmapType.BootloaderReclaimable),
        E(0x7100_0000, 0x7400_0000, MemmapType.ExecutableAndModules),
        E(0x7400_0000, 0x7FF0_0000, MemmapType.Usable),
        E(0x7FF0_0000, 0x8000_0000, MemmapType.AcpiReclaimable),
        E(0xE000_0000, 0xE100_0000, MemmapType.Framebuffer),
        E(0xFEC0_0000, 0x1_0000_0000, MemmapType.Reserved),
        E(0x1_0000_0000, 0x2_0000_0000, MemmapType.Usable),
    ];

    [Fact]
    public void The_memory_map_frees_what_the_old_nucleus_used_except_the_claims()
    {
        MemoryClaim[] claims =
        [
            new() { Base = 0x7200_0000, Length = 0x80_0000, Type = MemmapType.ExecutableAndModules },        // a carried RAM disk
            new() { Base = 0x1_0000_0000, Length = 0x100_0000, Type = MemmapType.ExecutableAndModules },     // the new image
            new() { Base = 0x1_0100_0000, Length = 0x40_0000, Type = MemmapType.ExecutableAndModules },      // its modules
            new() { Base = 0x1_8000_0000, Length = 0x20_0000 + 0x10, Type = MemmapType.BootloaderReclaimable },
        ];
        var map = new MemmapEntry[64];
        int count = HandoverMemoryMap.Build(FirstBoot, claims, map, out string error);
        Assert.Null(error);
        MemmapEntry[] expected =
        [
            E(0x1000, 0x9F000, MemmapType.Usable),
            E(0x9F000, 0x100000, MemmapType.Reserved),
            E(0x100000, 0x7200_0000, MemmapType.Usable),
            E(0x7200_0000, 0x7280_0000, MemmapType.ExecutableAndModules),
            E(0x7280_0000, 0x7FF0_0000, MemmapType.Usable),
            E(0x7FF0_0000, 0x8000_0000, MemmapType.AcpiReclaimable),
            E(0xE000_0000, 0xE100_0000, MemmapType.Framebuffer),
            E(0xFEC0_0000, 0x1_0000_0000, MemmapType.Reserved),
            E(0x1_0000_0000, 0x1_0140_0000, MemmapType.ExecutableAndModules),     // adjacent claims of a type merge
            E(0x1_0140_0000, 0x1_8000_0000, MemmapType.Usable),
            E(0x1_8000_0000, 0x1_8020_1000, MemmapType.BootloaderReclaimable),    // page-rounded
            E(0x1_8020_1000, 0x2_0000_0000, MemmapType.Usable),
        ];
        Assert.Equal(expected, map[..count]);
        Assert.Equal(HandoverMemoryMap.RamBytes(FirstBoot), HandoverMemoryMap.RamBytes(map.AsSpan(0, count)));

        // A second reload starts from the first one's map: the same RAM, the old claims free again.
        var again = new MemmapEntry[64];
        int againCount = HandoverMemoryMap.Build(map.AsSpan(0, count), [claims[0]], again, out error);
        Assert.Null(error);
        Assert.Equal(HandoverMemoryMap.RamBytes(FirstBoot), HandoverMemoryMap.RamBytes(again.AsSpan(0, againCount)));
        Assert.Equal(E(0x7280_0000, 0x7FF0_0000, MemmapType.Usable), again[4]);
        Assert.Equal(E(0xFEC0_0000, 0x1_0000_0000, MemmapType.Reserved), again[7]);
        Assert.Equal(E(0x1_0000_0000, 0x2_0000_0000, MemmapType.Usable), again[8]);
        Assert.Equal(9, againCount);
    }

    [Fact]
    public void A_claim_outside_free_ram_is_refused()
    {
        var map = new MemmapEntry[64];
        Assert.Equal(-1, HandoverMemoryMap.Build(FirstBoot, [new() { Base = 0x7FF0_0000, Length = 0x1000, Type = MemmapType.BootloaderReclaimable }], map, out string acpi));
        Assert.NotNull(acpi);
        Assert.Equal(-1, HandoverMemoryMap.Build(FirstBoot, [new() { Base = 0x1_0000_0800, Length = 0x1000, Type = MemmapType.BootloaderReclaimable }], map, out string unaligned));
        Assert.NotNull(unaligned);
        Assert.Equal(-1, HandoverMemoryMap.Build(FirstBoot, [], new MemmapEntry[4], out string full));
        Assert.NotNull(full);
    }

    // ---- page tables ----

    private HandoverArena* Arena(ulong physical, ulong bytes)
    {
        var arena = (HandoverArena*)Allocate((ulong)sizeof(HandoverArena));
        *arena = new HandoverArena(Allocate(bytes), physical, bytes);
        return arena;
    }

    [Fact]
    public void Page_tables_use_the_largest_pages_each_range_allows()
    {
        HandoverArena* arena = Arena(0x10_0000, 64 * Page);
        var tables = new HandoverPageTables(arena, gigabytePages: true, noExecute: true);
        // An HHDM range from 1 MiB to 2 GiB + 12 KiB: 4 KiB pages to 2 MiB, 2 MiB pages to 1 GiB, one 1 GiB page, 4 KiB pages after.
        Assert.True(tables.Map(Hhdm + 0x10_0000, 0x10_0000, 0x8000_3000 - 0x10_0000, HandoverAccess.Write | HandoverAccess.Execute));
        Assert.Equal(0x12_3456UL, tables.Translate(Hhdm + 0x12_3456, out ulong small));
        Assert.Equal(0UL, small & 0x80);                                    // a 4 KiB page
        Assert.Equal(0x5432_1000UL, tables.Translate(Hhdm + 0x5432_1000, out ulong medium));
        Assert.Equal(0x80UL, medium & 0x80);
        Assert.Equal(0x7FFF_FFFFUL, tables.Translate(Hhdm + 0x7FFF_FFFF, out ulong huge));
        Assert.Equal(0x80UL, huge & 0x80);
        Assert.Equal(0x8000_2FFFUL, tables.Translate(Hhdm + 0x8000_2FFF));
        Assert.Equal(ulong.MaxValue, tables.Translate(Hhdm + 0x8000_3000));
        Assert.Equal(ulong.MaxValue, tables.Translate(Hhdm + 0x0F_F000));
        Assert.Equal(0UL, huge >> 63);                                      // HHDM: rwx, as Limine maps it

        // A neighbouring range sharing a 4 KiB page with the first: already mapped pages stay as they are.
        Assert.True(tables.Map(Hhdm + 0x8000_2800, 0x8000_2800, 0x2000, HandoverAccess.Write));
        Assert.Equal(0x8000_4000UL, tables.Translate(Hhdm + 0x8000_4000));
        Assert.Equal(6 * Page, arena->Used);            // root, PDPT, a PD and a PT for each end; none for the 1 GiB page or the second range
    }

    [Fact]
    public void The_executable_and_the_framebuffer_get_limine_s_permissions_and_cache_mode()
    {
        HandoverArena* arena = Arena(0x10_0000, 64 * Page);
        var tables = new HandoverPageTables(arena, gigabytePages: false, noExecute: true);
        Assert.True(tables.Map(KernelBase, 0x200_0000, 0x1000, HandoverAccess.Execute));
        Assert.True(tables.Map(KernelBase + 0x2000, 0x200_2000, 0x3000, HandoverAccess.Write));
        Assert.True(tables.Map(Hhdm + 0xE000_0000, 0xE000_0000, 0x40_0000, HandoverAccess.Write | HandoverAccess.WriteCombining));

        Assert.Equal(0x200_0000UL, tables.Translate(KernelBase, out ulong text));
        Assert.Equal(0UL, text & 2);                                        // not writable
        Assert.Equal(0UL, text >> 63);                                      // executable
        Assert.Equal(0x200_4FFFUL, tables.Translate(KernelBase + 0x4FFF, out ulong data));
        Assert.Equal(2UL, data & 2);
        Assert.Equal(1UL, data >> 63);                                      // NX
        Assert.Equal(ulong.MaxValue, tables.Translate(KernelBase + 0x1000));
        tables.Translate(Hhdm + 0xE020_0000, out ulong framebuffer);
        Assert.Equal(0x1088UL, framebuffer & 0x1098);                       // 2 MiB page, PAT index 5: PAT (bit 12) and PWT, not PCD
    }

    [Fact]
    public void Page_tables_report_a_full_arena()
    {
        HandoverArena* arena = Arena(0x10_0000, 2 * Page);
        var tables = new HandoverPageTables(arena, gigabytePages: false, noExecute: true);
        Assert.False(tables.Map(Hhdm, 0, 0x40_0000, HandoverAccess.Write));
    }

    // ---- responses ----

    private T* New<T>(T value) where T : unmanaged
    {
        var p = (T*)Allocate((ulong)sizeof(T) + 64);       // room for the fields past the C# struct the writer copies
        *p = value;
        return p;
    }

    private OriginalBoot Original(out byte* edid)
    {
        var cpus = (MpInfo**)Allocate(3 * 8);
        for (uint i = 0; i < 3; i++)
            cpus[i] = New(new MpInfo { ProcessorId = i, LapicId = i * 2, GotoAddress = 0xDEAD });
        edid = Allocate(128);
        edid[0] = 0x00; edid[1] = 0xFF; edid[127] = 0x5A;
        var framebuffer = (byte*)Allocate(80);
        *(ulong*)framebuffer = Hhdm + 0xE000_0000;
        *(ulong*)(framebuffer + 8) = 2560;
        *(ulong*)(framebuffer + 16) = 1440;
        *(ulong*)(framebuffer + 48) = 128;
        *(ulong*)(framebuffer + 56) = (ulong)edid;
        var framebuffers = (LimineFramebuffer**)Allocate(8);
        framebuffers[0] = (LimineFramebuffer*)framebuffer;
        var entries = (MemmapEntry**)Allocate(8);
        entries[0] = New(E(0x1000, 0x9F000, MemmapType.Usable));
        return new OriginalBoot
        {
            BootloaderInfo = New(new BootloaderInfoResponse { Revision = 0, Name = Ascii("Limine"), Version = Ascii("12.11.1") }),
            Hhdm = New(new HhdmResponse { Offset = Hhdm }),
            Memmap = New(new MemmapResponse { EntryCount = 1, Entries = entries }),
            TscFrequency = New(new TscFrequencyResponse { Frequency = 3_000_000_000 }),
            Framebuffer = New(new FramebufferResponse { Revision = 0, FramebufferCount = 1, Framebuffers = framebuffers }),
            Rsdp = New(new RsdpResponse { Address = Hhdm + 0xF_5000 }),
            Modules = New(new ModuleResponse { Revision = 1 }),
            Mp = New(new MpResponse { BspLapicId = 2, CpuCount = 3, Cpus = cpus }),
        };
    }

    /// <summary>An arena address the writer handed out (an HHDM address) as the test reads it.</summary>
    private static T* Read<T>(HandoverArena* arena, ulong hhdmAddress) where T : unmanaged => (T*)arena->At(hhdmAddress - Hhdm);

    [Fact]
    public void Every_request_gets_the_response_limine_would_give()
    {
        const ulong ArenaPhysical = 0x1_8000_0000;
        HandoverArena* arena = Arena(ArenaPhysical, 1024 * Page);
        byte* image = RequestImage(0x2000, 0x100);
        var found = (RequestLayout*)Allocate((ulong)sizeof(RequestLayout));
        Assert.Null(LimineRequests.Find(image, 0x2000, found));
        var layout = new ElfLayout { Entry = KernelBase + 0x10, VirtualBase = KernelBase, VirtualEnd = KernelBase + 0x2000 };
        OriginalBoot original = Original(out _);
        var template = (LimineFile*)Allocate(HandoverResponses.FileBytes);
        template->Revision = 3;
        ((uint*)template)[10] = 1;                                         // media type: optical
        var modules = (HandoverModule*)Allocate((ulong)sizeof(HandoverModule) * 2);
        modules[0] = new HandoverModule { Physical = 0x1_0100_0000, Size = 6656, Path = Ascii("boot():/apps/diskbench.dll"), Template = template };
        modules[1] = new HandoverModule { Physical = 0x7200_0000, Size = 0x800_0000, Path = Ascii("boot():/disks/disk0.img"), String = Ascii("data"), Template = template };
        MemmapEntry[] map = [E(0x1000, 0x9F000, MemmapType.Usable), E(0x1_8000_0000, 0x1_8040_0000, MemmapType.BootloaderReclaimable)];
        HandoverResult result;

        string error = HandoverResponses.Write(arena, Hhdm, image, &layout, 0x1_0000_0000, found, &original, Ascii("test reload.boot=1"),
                                               modules, 2, map, &result);
        Assert.Null(error);

        ulong Response(LimineFeature feature) => ResponseOf(image, found, feature);
        foreach (LimineFeature feature in Enum.GetValues<LimineFeature>().Where(f => f != LimineFeature.Count))
            Assert.InRange(Response(feature), Hhdm + ArenaPhysical, Hhdm + ArenaPhysical + arena->Used);
        Assert.Equal(0UL, ((ulong*)(image + found->BaseRevision))[2]);

        var info = Read<BootloaderInfoResponse>(arena, Response(LimineFeature.BootloaderInfo));
        Assert.Equal("Limine", Marshal.PtrToStringAnsi((nint)Read<byte>(arena, (ulong)info->Name)));
        Assert.Equal(Hhdm, Read<HhdmResponse>(arena, Response(LimineFeature.Hhdm))->Offset);
        var exe = Read<ExecutableAddressResponse>(arena, Response(LimineFeature.ExecutableAddress));
        Assert.Equal((0x1_0000_0000UL, KernelBase), (exe->PhysicalBase, exe->VirtualBase));
        var line = Read<ExecutableCommandLineResponse>(arena, Response(LimineFeature.ExecutableCommandLine));
        Assert.Equal("test reload.boot=1", Marshal.PtrToStringAnsi((nint)Read<byte>(arena, (ulong)line->CommandLine)));
        Assert.Equal(3_000_000_000UL, Read<TscFrequencyResponse>(arena, Response(LimineFeature.TscFrequency))->Frequency);
        Assert.Equal(Hhdm + 0xF_5000, Read<RsdpResponse>(arena, Response(LimineFeature.Rsdp))->Address);

        var memmap = Read<MemmapResponse>(arena, Response(LimineFeature.Memmap));
        Assert.Equal(2UL, memmap->EntryCount);
        Assert.Equal(map[1], *Read<MemmapEntry>(arena, (ulong)Read<ulong>(arena, (ulong)memmap->Entries)[1]));

        // The framebuffer is a copy, its EDID too: nothing points into the old boot's memory.
        var framebuffers = Read<FramebufferResponse>(arena, Response(LimineFeature.Framebuffer));
        var framebuffer = (byte*)Read<byte>(arena, *Read<ulong>(arena, (ulong)framebuffers->Framebuffers));
        Assert.Equal(Hhdm + 0xE000_0000, *(ulong*)framebuffer);
        Assert.Equal(2560UL, *(ulong*)(framebuffer + 8));
        byte* edidCopy = Read<byte>(arena, *(ulong*)(framebuffer + 56));
        Assert.Equal(0x5A, edidCopy[127]);

        var moduleResponse = Read<ModuleResponse>(arena, Response(LimineFeature.Modules));
        Assert.Equal((1UL, 2UL), (moduleResponse->Revision, moduleResponse->ModuleCount));
        var disk = Read<LimineFile>(arena, Read<ulong>(arena, (ulong)moduleResponse->Modules)[1]);
        Assert.Equal((3UL, Hhdm + 0x7200_0000, 0x800_0000UL), (disk->Revision, (ulong)disk->Address, disk->Size));
        Assert.Equal(1u, ((uint*)disk)[10]);
        Assert.Equal("boot():/disks/disk0.img", Marshal.PtrToStringAnsi((nint)Read<byte>(arena, (ulong)disk->Path)));
        Assert.Equal("data", Marshal.PtrToStringAnsi((nint)Read<byte>(arena, (ulong)disk->String)));

        // Every CPU is listed with no goto address; each AP has a parking stack in the arena, the BSP its own stack.
        var mp = Read<MpResponse>(arena, Response(LimineFeature.Mp));
        Assert.Equal((0u, 2u, 3UL), (mp->Flags, mp->BspLapicId, mp->CpuCount));
        ulong* cpus = Read<ulong>(arena, (ulong)mp->Cpus);
        for (int i = 0; i < 3; i++)
        {
            MpInfo* cpu = Read<MpInfo>(arena, cpus[i]);
            Assert.Equal(((uint)i, (uint)i * 2, 0UL), (cpu->ProcessorId, cpu->LapicId, cpu->GotoAddress));
            if (cpu->LapicId == 2)
                Assert.Equal(0UL, cpu->Reserved);
            else
                Assert.InRange(cpu->Reserved, Hhdm + ArenaPhysical + HandoverResponses.StackBytes, Hhdm + ArenaPhysical + arena->Used);
        }
        Assert.Equal(3UL, result.CpuCount);
        Assert.Equal(0UL, result.StackTop % 16);
        Assert.InRange(result.StackTop, Hhdm + ArenaPhysical + HandoverResponses.StackBytes, Hhdm + ArenaPhysical + arena->Used);
    }

    private static ulong ResponseOf(byte* image, RequestLayout* found, LimineFeature feature)
        => *(ulong*)(image + found->Offset[(int)feature] + LimineRequests.ResponseOffset);

    [Fact]
    public void A_handover_that_does_not_fit_is_refused()
    {
        HandoverArena* arena = Arena(0x1_8000_0000, 8 * Page);
        byte* image = RequestImage(0x2000, 0x100);
        RequestLayout found;
        LimineRequests.Find(image, 0x2000, &found);
        var layout = new ElfLayout { VirtualBase = KernelBase };
        OriginalBoot original = Original(out _);
        HandoverResult result;
        Assert.NotNull(HandoverResponses.Write(arena, Hhdm, image, &layout, 0, &found, &original, Ascii(""), null, 0, [], &result));
        Assert.Equal(6UL, ((ulong*)(image + found.BaseRevision))[2]);      // not answered: the old nucleus keeps running
    }
}
