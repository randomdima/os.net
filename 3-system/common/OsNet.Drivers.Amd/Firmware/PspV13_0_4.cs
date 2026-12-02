using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd.Firmware
{
    /// <summary>The buffers the PSP reads and writes, owned by the caller (GPU-Device-Bringup.md step 18).</summary>
    /// <param name="Ring">The kernel-mode ring, 4 KiB (<c>psp_ring_init()</c>).</param>
    /// <param name="Fence">The fence the PSP writes each frame's value to, 4 KiB (<c>PSP_FENCE_BUFFER_SIZE</c>).</param>
    /// <param name="Command">The command buffer, 4 KiB (<c>PSP_CMD_BUFFER_SIZE</c>), of which the first 1,024 bytes are used.</param>
    /// <param name="Private">The 1 MiB private firmware buffer <c>LOAD_TOC</c> reads the TOC from (<c>PSP_1_MEG</c>).</param>
    public sealed record PspBuffers(GpuMemory Ring, GpuMemory Fence, GpuMemory Command, GpuMemory Private);

    /// <summary>
    /// MP0 13.0.4, the platform's security processor, as <c>psp_v13_0_4.c</c> and <c>amdgpu_psp.c</c> drive it on this APU
    /// (GPU-Device-Bringup.md steps 18-25): its secure OS is already running, so the driver only creates the kernel-mode
    /// ring, then sends the commands of <see cref="PspCommand"/>, one at a time, each with its fence.
    /// </summary>
    /// <remarks>
    /// <para>Every exchange is logged (GPU-Device-Plan.md §4.3), and the first unexpected answer stops the bring-up: a
    /// mailbox that does not answer, a fence that does not come, and a non-zero response status. amdgpu only warns on a
    /// non-zero status, noting that some PSP firmware leaves the field non-zero on success (<c>psp_cmd_submit_buf()</c>);
    /// os.net stops there and the device run says whether this PSP is one of them.</para>
    /// <para>Mailbox writes are requests, never put back: they start a PSP operation. The ring's address and size stay in
    /// <c>C2PMSG_69/70/71</c> as amdgpu leaves them.</para>
    /// </remarks>
    public sealed class PspV13_0_4(Mp0Registers mp0, RegisterLog log, BringUpTimeouts timeouts)
    {
        /// <summary>The mailbox's response bits: bit 31 set, status 0 (<c>MBOX_TOS_RESP_FLAG</c>, <c>MBOX_TOS_RESP_MASK</c>).</summary>
        private const uint ResponseMask = PspGfxInterface.GFX_CMD_RESPONSE_MASK | PspGfxInterface.GFX_CMD_STATUS_MASK;

        private readonly Lock _lock = new Lock();
        private PspBuffers _buffers;
        private uint _fenceValue;
        private uint _ringBytes;

        /// <summary>Commands answered since the ring was created.</summary>
        public int Commands { get; private set; }

        /// <summary><c>psp_v13_0_4_is_sos_alive()</c>: <c>C2PMSG_81</c> non-zero.</summary>
        public bool SecureOsAlive => log.Inspect(mp0.MP0_SMN_C2PMSG_81) != 0;

        /// <summary>
        /// A kernel-mode ring is registered: <c>C2PMSG_71</c> holds a ring size. The firmware leaves 0 (R1); a driver that
        /// created a ring and did not destroy it leaves the size (tinygrad AM's test before <c>DESTROY_RINGS</c>).
        /// </summary>
        public bool RingRegistered => log.Inspect(mp0.MP0_SMN_C2PMSG_71) != 0;

        public bool HasRing => _buffers != null;

        /// <summary>
        /// <c>psp_v13_0_4_ring_create()</c>: wait for the secure OS to be ready, give it the ring's address and size, ask for
        /// a kernel-mode ring, and wait for its answer.
        /// </summary>
        public void CreateRing(PspBuffers buffers)
        {
            lock (_lock)
            {
                log.Line("psp: the kernel-mode ring (psp_v13_0_4_ring_create)");
                log.Await(mp0.MP0_SMN_C2PMSG_64, ResponseMask, PspGfxInterface.GFX_FLAG_RESPONSE, timeouts.Handshake, "MP0_SMN_C2PMSG_64 (ready)");
                _ringBytes = (uint)buffers.Ring.Length;
                buffers.Ring.Span(0, (int)_ringBytes).Clear();
                buffers.Fence.Span(0, 4).Clear();
                Interlocked.MemoryBarrier();
                log.Request(mp0.MP0_SMN_C2PMSG_69, (uint)buffers.Ring.GpuAddress);
                log.Request(mp0.MP0_SMN_C2PMSG_70, (uint)(buffers.Ring.GpuAddress >> 32));
                log.Request(mp0.MP0_SMN_C2PMSG_71, _ringBytes);
                log.Request(mp0.MP0_SMN_C2PMSG_64, (uint)PspMailboxCommand.CreateKernelRing);
                // "there might be handshake issue with hardware which needs delay"
                Thread.Sleep(timeouts.PspMailboxSettle);
                log.Await(mp0.MP0_SMN_C2PMSG_64, ResponseMask, PspGfxInterface.GFX_FLAG_RESPONSE, timeouts.Handshake, "MP0_SMN_C2PMSG_64 (ring created)");
                _buffers = buffers;
                _fenceValue = 0;
                Commands = 0;
            }
        }

        /// <summary>
        /// <c>psp_v13_0_4_ring_stop()</c>: <c>DESTROY_RINGS</c> through the mailbox, which needs no ring of the caller's, so it
        /// also ends a ring another instance left (GPU-Device-Bringup.md §4).
        /// </summary>
        public void DestroyRings()
        {
            lock (_lock)
            {
                log.Line("psp: destroy the rings (psp_v13_0_4_ring_stop)");
                log.Request(mp0.MP0_SMN_C2PMSG_64, (uint)PspMailboxCommand.DestroyRings);
                Thread.Sleep(timeouts.PspMailboxSettle);
                log.Await(mp0.MP0_SMN_C2PMSG_64, ResponseMask, PspGfxInterface.GFX_FLAG_RESPONSE, timeouts.Handshake, "MP0_SMN_C2PMSG_64 (rings destroyed)");
                _buffers = null;
            }
        }

        /// <summary><c>psp_load_toc()</c>: the TOC copied into the private buffer; returns the TMR size the PSP answers.</summary>
        public uint LoadToc(ReadOnlySpan<byte> toc)
        {
            PspBuffers buffers = Buffers();
            if (toc.Length == 0 || (ulong)toc.Length > Math.Min(buffers.Private.Length, PspDriver.PSP_1_MEG))
                throw new BringUpStoppedException($"psp: a TOC of {toc.Length} bytes does not fit the 1 MiB private buffer (psp_copy_fw)");
            Span<byte> buffer = buffers.Private.Span(0, (int)PspDriver.PSP_1_MEG);
            buffer.Clear();
            toc.CopyTo(buffer);
            return Submit(PspCommand.LoadToc, [(uint)buffers.Private.GpuAddress, (uint)(buffers.Private.GpuAddress >> 32), (uint)toc.Length]).TmrSize;
        }

        /// <summary><c>psp_tmr_load()</c>: the TMR by its GPU address and size, with its physical address (<c>virt_phy_addr</c>).</summary>
        public void SetupTmr(GpuMemory tmr)
            => Submit(PspCommand.SetupTmr, [(uint)tmr.GpuAddress, (uint)(tmr.GpuAddress >> 32), (uint)tmr.Length, PspLayout.TmrFlagVirtualAndPhysical,
                (uint)tmr.Physical, (uint)(tmr.Physical >> 32)]);

        /// <summary><c>psp_execute_ip_fw_load()</c>: one image, by the GPU address it was copied to.</summary>
        /// <returns>Where in the TMR the PSP placed it (<c>resp.fw_addr</c>).</returns>
        public ulong LoadIpFirmware(PspFirmwareType type, ulong gpuAddress, uint bytes)
        {
            PspAnswer answer = Submit(PspCommand.LoadIpFw, [(uint)gpuAddress, (uint)(gpuAddress >> 32), bytes, (uint)type], $"type {type} ({(uint)type}), {bytes} bytes");
            return answer.FirmwareAddress;
        }

        /// <summary><c>psp_rlc_autoload_start()</c>: every graphics image is in; the RLC may load them.</summary>
        public void AutoloadRlc() => Submit(PspCommand.AutoloadRlc, []);

        /// <summary><c>psp_tmr_unload()</c>.</summary>
        public void DestroyTmr() => Submit(PspCommand.DestroyTmr, []);

        private PspBuffers Buffers() => _buffers ?? throw new BringUpStoppedException("psp: no ring");

        /// <summary>
        /// <c>psp_cmd_submit_buf()</c> and <c>psp_ring_cmd_submit()</c>: the command into its buffer, a frame at the write
        /// pointer the PSP's mailbox holds, the new write pointer in dwords, then the fence polled and the answer read.
        /// </summary>
        private PspAnswer Submit(PspCommand command, ReadOnlySpan<uint> fields, string what = null)
        {
            lock (_lock)
            {
                PspBuffers buffers = Buffers();
                string name = PspLayout.Name(command);
                Span<byte> commandBuffer = buffers.Command.Span(0, (int)PspDriver.PSP_CMD_BUFFER_SIZE);
                commandBuffer.Clear();
                PspLayout.Build(commandBuffer, command, fields);
                uint fence = ++_fenceValue;

                uint ringDwords = _ringBytes / 4, frameDwords = PspLayout.FrameBytes / 4;
                uint writePointer = log.Read(mp0.MP0_SMN_C2PMSG_67);
                uint frameIndex = writePointer % ringDwords / frameDwords;
                if (writePointer % frameDwords != 0)
                    throw new BringUpStoppedException($"psp: the ring's write pointer reads 0x{writePointer:x}, not a whole frame");
                PspLayout.Frame(buffers.Ring.Span(frameIndex * PspLayout.FrameBytes, PspLayout.FrameBytes), buffers.Command.GpuAddress, buffers.Fence.GpuAddress, fence);
                Interlocked.MemoryBarrier();
                uint next = (writePointer + frameDwords) % ringDwords;
                log.Line($"psp: {name} ({(uint)command:x2}){(what != null ? ": " + what : "")}; frame {frameIndex} at write pointer 0x{writePointer:x}, fence {fence}");
                log.Request(mp0.MP0_SMN_C2PMSG_67, next);

                long started = Stopwatch.GetTimestamp();
                int polls = 0;
                ref uint fenceWord = ref Unsafe.As<byte, uint>(ref buffers.Fence.Span(0, 4)[0]);
                uint seen;
                while ((seen = Volatile.Read(ref fenceWord)) != fence)
                {
                    polls++;
                    if (Stopwatch.GetElapsedTime(started) > timeouts.PspCommand)
                    {
                        log.Line($"  fence 0x{seen:x8}, still not {fence} after {polls} polls");
                        throw new BringUpStoppedException($"psp: {name}: no fence within {timeouts.PspCommand.TotalMilliseconds} ms (fence reads 0x{seen:x8}, expected {fence})");
                    }
                    Thread.SpinWait(50);
                }
                ReadOnlySpan<byte> response = buffers.Command.Span(0, PspLayout.CommandBytes);
                var answer = new PspAnswer(
                    BinaryPrimitives.ReadUInt32LittleEndian(response[PspLayout.ResponseStatus..]),
                    BinaryPrimitives.ReadUInt32LittleEndian(response[PspLayout.ResponseTmrSize..]),
                    (ulong)BinaryPrimitives.ReadUInt32LittleEndian(response[PspLayout.ResponseFirmwareAddressHigh..]) << 32
                        | BinaryPrimitives.ReadUInt32LittleEndian(response[PspLayout.ResponseFirmwareAddressLow..]));
                log.Line($"  fence {fence} after {polls} polls, {Stopwatch.GetElapsedTime(started).TotalMicroseconds:F1} µs; status 0x{answer.Status:x8}" +
                         (command == PspCommand.LoadToc ? $", TMR size 0x{answer.TmrSize:x}" : "") +
                         (command == PspCommand.LoadIpFw ? $", placed at TMR 0x{answer.FirmwareAddress:x}" : ""));
                if (answer.Status != 0)
                    throw new BringUpStoppedException($"psp: {name} answered status 0x{answer.Status:x8}");
                Commands++;
                return answer;
            }
        }

        private readonly record struct PspAnswer(uint Status, uint TmrSize, ulong FirmwareAddress);
    }
}
