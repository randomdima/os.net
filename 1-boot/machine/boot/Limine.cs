using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace OsNet.Kernel.Boot
{
    /// <summary>
    /// Limine boot protocol (base revision 6) structures, mirroring <c>limine.h</c> from
    /// https://github.com/limine-bootloader/limine-protocol.
    /// </summary>
    /// <remarks>
    /// The request blocks themselves live in <c>1-boot/machine/boot/entry.S</c> (section <c>.limine_requests</c>) because
    /// ILC cannot place managed data in a chosen section; the layout of <see cref="BootRequests"/> must
    /// match that file exactly.
    /// </remarks>
    internal static unsafe class Limine
    {
        public const ulong SupportedBaseRevision = 6;

        [RuntimeImport("osnet_boot_requests"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern BootRequests* Requests();
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct BootRequests
    {
        /// <summary>
        /// Base revision tag <c>{magic0, magic1, revision}</c>. Limine sets <c>Revision</c> to 0 when it
        /// supports the requested revision, and overwrites <c>Magic1</c> with the revision it actually loaded.
        /// </summary>
        public ulong BaseRevisionMagic0;
        public ulong BaseRevisionMagic1;
        public ulong BaseRevision;

        public Request BootloaderInfo;
        public Request Hhdm;
        public Request Memmap;
        public Request ExecutableAddress;
        public Request ExecutableCommandLine;
        public Request TscFrequency;
        public Request Framebuffer;
        public Request Rsdp;
        public Request Modules;
        public Request Mp;
        /// <summary>The MP request's own field after the common header: 0 asks for xAPIC mode.</summary>
        public ulong MpFlags;

        public bool BaseRevisionSupported => BaseRevision == 0;
    }

    /// <summary>Common header of every Limine request.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct Request
    {
        public ulong Id0, Id1, Id2, Id3;
        public ulong Revision;
        /// <summary>Filled by the bootloader; null when the request was not honoured.</summary>
        public void* Response;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct BootloaderInfoResponse
    {
        public ulong Revision;
        public byte* Name;
        public byte* Version;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct HhdmResponse
    {
        public ulong Revision;
        /// <summary>Virtual address at which physical address 0 is mapped.</summary>
        public ulong Offset;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct MemmapResponse
    {
        public ulong Revision;
        public ulong EntryCount;
        public MemmapEntry** Entries;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MemmapEntry
    {
        public ulong Base;
        public ulong Length;
        public MemmapType Type;
    }

    internal enum MemmapType : ulong
    {
        Usable = 0,
        Reserved = 1,
        AcpiReclaimable = 2,
        AcpiNvs = 3,
        BadMemory = 4,
        BootloaderReclaimable = 5,
        ExecutableAndModules = 6,
        Framebuffer = 7,
        ReservedMapped = 8,
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ExecutableAddressResponse
    {
        public ulong Revision;
        public ulong PhysicalBase;
        public ulong VirtualBase;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct ExecutableCommandLineResponse
    {
        public ulong Revision;
        public byte* CommandLine;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct TscFrequencyResponse
    {
        public ulong Revision;
        public ulong Frequency;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct FramebufferResponse
    {
        public ulong Revision;
        public ulong FramebufferCount;
        public LimineFramebuffer** Framebuffers;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct LimineFramebuffer
    {
        /// <summary>Virtual address (in the HHDM) of the first pixel.</summary>
        public byte* Address;
        public ulong Width;
        public ulong Height;
        public ulong Pitch;
        public ushort BitsPerPixel;
        public byte MemoryModel;
        public byte RedMaskSize;
        public byte RedMaskShift;
        public byte GreenMaskSize;
        public byte GreenMaskShift;
        public byte BlueMaskSize;
        public byte BlueMaskShift;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct RsdpResponse
    {
        public ulong Revision;
        /// <summary>RSDP location: physical with base revision 3, an HHDM address otherwise.</summary>
        public ulong Address;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct ModuleResponse
    {
        public ulong Revision;
        public ulong ModuleCount;
        public LimineFile** Modules;
    }

    /// <summary>A file Limine loaded; for modules, the bytes stay in <see cref="MemmapType.ExecutableAndModules"/> memory.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct LimineFile
    {
        public ulong Revision;
        /// <summary>HHDM address of the contents.</summary>
        public byte* Address;
        public ulong Size;
        /// <summary>Path in Limine syntax, for example <c>boot():/apps/smoke.dll</c>.</summary>
        public byte* Path;
        /// <summary><c>module_string</c> from the configuration.</summary>
        public byte* String;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct MpResponse
    {
        public ulong Revision;
        public uint Flags;
        public uint BspLapicId;
        public ulong CpuCount;
        public MpInfo** Cpus;
    }

    /// <summary>One CPU. Writing <see cref="GotoAddress"/> starts a parked AP there (rdi = this structure).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct MpInfo
    {
        public uint ProcessorId;
        public uint LapicId;
        public ulong Reserved;
        public ulong GotoAddress;
        public ulong ExtraArgument;
    }
}
