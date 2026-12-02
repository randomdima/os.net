using System;
using System.Buffers.Binary;

namespace OsNet.Drivers.Amd.Firmware
{
    /// <summary>
    /// The ring commands os.net sends the PSP: a closed list (GPU-Device-Bringup.md §8), by <c>enum psp_gfx_cmd_id</c>
    /// (psp_gfx_if.h, Linux v7.3, MIT). No other command can be built.
    /// </summary>
    public enum PspCommand : uint
    {
        SetupTmr = 0x05,
        LoadIpFw = 0x06,
        DestroyTmr = 0x07,
        LoadToc = 0x20,
        AutoloadRlc = 0x21,
    }

    /// <summary>
    /// The commands written straight to the mailbox register <c>C2PMSG_64</c> (<c>enum psp_gfx_crtl_cmd_id</c>): creating
    /// the kernel-mode ring is <c>PSP_RING_TYPE__KM &lt;&lt; 16</c> (<c>psp_v13_0_4_ring_create()</c>), the same value as
    /// <c>GFX_CTRL_CMD_ID_INIT_GPCOM_RING</c>.
    /// </summary>
    public enum PspMailboxCommand : uint
    {
        CreateKernelRing = 2u << 16,
        DestroyRings = 0x0003_0000,
    }

    /// <summary>
    /// The PSP's in-memory structures, ported by hand from psp_gfx_if.h (GPU-Device-Bringup.md §6: C types are not
    /// generated): the 1,024-byte <c>struct psp_gfx_cmd_resp</c> a command and its answer share, and the 64-byte
    /// <c>struct psp_gfx_rb_frame</c> the ring holds. Offsets are the header's own comments (<c>+864 response</c>).
    /// </summary>
    public static class PspLayout
    {
        public const int CommandBytes = 1024;
        public const int FrameBytes = 64;

        /// <summary><c>psp_gfx_cmd_resp.cmd_id</c>; <c>buf_size</c> and <c>buf_version</c> before it stay 0, as amdgpu leaves them.</summary>
        public const int CommandId = 8;

        /// <summary><c>psp_gfx_cmd_resp.cmd</c>, the union of every command's fields.</summary>
        public const int Command = 28;

        /// <summary><c>psp_gfx_cmd_resp.resp</c>: <c>status</c>, <c>session_id</c>, <c>fw_addr_lo/hi</c>, <c>tmr_size</c>.</summary>
        public const int ResponseStatus = 864;
        public const int ResponseFirmwareAddressLow = 872;
        public const int ResponseFirmwareAddressHigh = 876;
        public const int ResponseTmrSize = 880;

        /// <summary><c>psp_gfx_cmd_setup_tmr.bitfield.virt_phy_addr</c>, its second bit: the physical address follows the GPU's.</summary>
        public const uint TmrFlagVirtualAndPhysical = 1u << 1;

        public const int FrameCommandLow = 0, FrameCommandHigh = 4, FrameFenceLow = 12, FrameFenceHigh = 16, FrameFenceValue = 20;

        /// <summary>A command buffer: zeroed, its ID and up to six dwords of <c>cmd</c>, as <c>acquire_psp_cmd_buf()</c> and the <c>psp_prep_*</c> functions fill it.</summary>
        public static void Build(Span<byte> buffer, PspCommand command, ReadOnlySpan<uint> fields)
        {
            if (buffer.Length < CommandBytes || fields.Length > 6)
                throw new ArgumentException("a PSP command is 1,024 bytes with at most six dwords of fields");
            buffer[..CommandBytes].Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(buffer[CommandId..], (uint)command);
            for (int i = 0; i < fields.Length; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(buffer[(Command + i * 4)..], fields[i]);
        }

        /// <summary>A ring frame: the command buffer's and the fence's GPU addresses and the fence value (<c>psp_ring_cmd_submit()</c>).</summary>
        public static void Frame(Span<byte> frame, ulong commandAddress, ulong fenceAddress, uint fenceValue)
        {
            frame[..FrameBytes].Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(frame[FrameCommandLow..], (uint)commandAddress);
            BinaryPrimitives.WriteUInt32LittleEndian(frame[FrameCommandHigh..], (uint)(commandAddress >> 32));
            BinaryPrimitives.WriteUInt32LittleEndian(frame[FrameFenceLow..], (uint)fenceAddress);
            BinaryPrimitives.WriteUInt32LittleEndian(frame[FrameFenceHigh..], (uint)(fenceAddress >> 32));
            BinaryPrimitives.WriteUInt32LittleEndian(frame[FrameFenceValue..], fenceValue);
        }

        /// <summary><c>psp_gfx_cmd_name()</c>'s names, for the log.</summary>
        public static string Name(PspCommand command) => command switch
        {
            PspCommand.SetupTmr => "SETUP_TMR",
            PspCommand.LoadIpFw => "LOAD_IP_FW",
            PspCommand.DestroyTmr => "DESTROY_TMR",
            PspCommand.LoadToc => "LOAD_TOC",
            PspCommand.AutoloadRlc => "AUTOLOAD_RLC",
            _ => $"0x{(uint)command:x}",
        };
    }
}
