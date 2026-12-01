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
}
