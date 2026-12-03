using System.Runtime.InteropServices;

namespace OsNet.Kernel.Boot
{
    // Limine's responses (limine.h), apart from Limine.cs so the host unit tests can build them (Remote-Diagnostics-Plan.md A4).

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
        private fixed byte _unused[7];
        /// <summary>The display's EDID as the firmware read it (UEFI's EDID protocols), in bootloader-reclaimable memory; 0 and null when it gave none.</summary>
        public ulong EdidSize;
        public byte* Edid;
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
