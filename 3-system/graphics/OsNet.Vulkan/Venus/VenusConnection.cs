using System;
using System.Threading;
using OsNet.Drivers.Hardware;
using OsNet.Drivers.Virtio;
using static OsNet.Vulkan.Venus.VenusProtocol;

namespace OsNet.Vulkan.Venus
{
    /// <summary>
    /// One Venus context and its two streams (GPU-Plan.md V3): commands, encoded into DMA memory and submitted to the
    /// context, and replies, which the renderer writes into a host blob mapped in the host-visible region.
    /// </summary>
    /// <remarks>
    /// <para>Commands without a reply wait in the stream until something needs the renderer: a call with a reply, a queue
    /// submission, or a full buffer. Ring 0 retires a submission's fence as soon as the renderer ran it, so a call blocks
    /// for one round trip (about 0.1 ms); queue submissions fence on their queue's own ring, which retires once the GPU
    /// finished, and go inline in the command's slot so the stream buffer is free again at once.</para>
    /// <para>Callers encode under <see cref="Sync"/>: <c>do { enc = Begin(..); vn_encode_..(enc, ..); } while (Retry());</c>,
    /// then <see cref="Commit"/> or <see cref="Call"/>. A command that does not fit flushes what is pending, or grows the
    /// buffer, and is encoded again. Nothing allocates once the buffer has its size.</para>
    /// <para>The context is lost (Tech-Debt S36) when a submission fails or is not answered in time, or a reply does not
    /// come (the renderer drops a context's commands after a malformed one, while still retiring its fences): every ring
    /// then fails, waiters wake, and every later call throws VK_ERROR_DEVICE_LOST.</para>
    /// </remarks>
    internal sealed unsafe class VenusConnection : IDisposable
    {
        private const uint GenerateReply = 1;
        private const int ReplyBytes = 256 * 1024;
        private const int InitialCommandBytes = 64 * 1024;
        /// <summary>Pending commands beyond this are sent without waiting for a reason to.</summary>
        private const int FlushThreshold = 48 * 1024;
        /// <summary>No reply has this command type: a reply area still holding it was never written.</summary>
        private const uint ReplyPoison = 0xFFFFFFFF;

        private readonly VirtioGpu _gpu;
        private readonly DmaBuffer _codecState;
        private readonly VnEncoder* _enc;
        private readonly VnDecoder* _dec;
        private readonly VirtioGpuContext _context;
        private readonly VirtioGpuBlob _reply;
        private readonly byte[] _noop = new byte[VenusCommands.EnumerateInstanceVersionBytes];
        private DmaBuffer _commands;
        private int _pending;
        private int _nextRing = 1;
        private string _lost;
        private int _disposed;
        private long _calls;
        private long _flushes;

        public VenusConnection(VirtioGpu gpu, string name)
        {
            _gpu = gpu;
            VenusCommands.WriteEnumerateInstanceVersion(_noop, reply: false);
            _codecState = DmaBuffer.Allocate(4096);
            _enc = (VnEncoder*)_codecState.Pointer;
            _dec = (VnDecoder*)(_codecState.Pointer + 256);
            _commands = DmaBuffer.Allocate(InitialCommandBytes);
            _context = gpu.CreateContext(VirtioGpuCapset.Venus, name);
            try
            {
                _reply = gpu.CreateBlob(_context, VirtioGpuBlobMemory.Host3D, VirtioGpuBlobFlags.Mappable, ReplyBytes);
                _reply.Map();
                lock (Sync)
                {
                    VnEncoder* enc;
                    do
                    {
                        enc = Begin(reply: false);
                        var stream = new VkCommandStreamDescriptionMESA { resourceId = _reply.Id, offset = 0, size = ReplyBytes };
                        vn_encode_vkSetReplyCommandStreamMESA(enc, 0, &stream);
                    }
                    while (Retry());
                    Commit();
                }
            }
            catch
            {
                _context.Dispose();
                _commands.Dispose();
                _codecState.Dispose();
                throw;
            }
        }

        /// <summary>Held while a command is encoded and its reply read.</summary>
        public Lock Sync { get; } = new Lock();

        public VirtioGpu Gpu => _gpu;
        public VirtioGpuContext Context => _context;
        public bool IsLost => Volatile.Read(ref _lost) != null;
        public long Calls => Interlocked.Read(ref _calls);
        public long Flushes => Interlocked.Read(ref _flushes);

        /// <summary>The next ring a queue can be bound to (ring 0 is the CPU's: it retires as soon as the renderer ran a submission).</summary>
        public int AllocateRing()
        {
            int ring = Interlocked.Increment(ref _nextRing) - 1;
            if (ring >= VirtioGpu.MaxRings)
                throw new VulkanException(VkResult.VK_ERROR_INITIALIZATION_FAILED, "venus: no free ring for another queue");
            return ring;
        }

        /// <summary>Starts a command after the pending ones; for a call, after a seek that puts its reply at the start of the reply area.</summary>
        public VnEncoder* Begin(bool reply)
        {
            ThrowIfLost();
            _enc->Start = _commands.Pointer;
            _enc->Cursor = _commands.Pointer + _pending;
            _enc->End = _commands.Pointer + _commands.Length;
            _enc->Overflowed = false;
            if (reply)
                vn_encode_vkSeekReplyCommandStreamMESA(_enc, 0, 0);
            return _enc;
        }

        /// <summary>The flags a command is encoded with: a call's asks for its reply.</summary>
        public static uint Flags(bool reply) => reply ? GenerateReply : 0;

        /// <summary>Whether the command did not fit and must be encoded again; makes room first.</summary>
        public bool Retry()
        {
            if (!_enc->Overflowed)
                return false;
            if (_pending > 0)
                FlushPending();
            else
                Grow();
            return true;
        }

        private void Grow()
        {
            DmaBuffer larger = DmaBuffer.Allocate(_commands.Length * 2);
            _commands.Dispose();
            _commands = larger;
        }

        /// <summary>The command joins the pending stream.</summary>
        public void Commit()
        {
            _pending = _enc->Length;
            if (_pending > FlushThreshold)
                FlushPending();
        }

        /// <summary>Sends the stream with the command and waits for the renderer; returns its reply.</summary>
        /// <exception cref="VulkanException">VK_ERROR_DEVICE_LOST: the context is lost.</exception>
        public VnDecoder* Call()
        {
            _pending = _enc->Length;
            byte* reply = _reply.At(0, ReplyBytes);
            *(uint*)reply = ReplyPoison;
            FlushPending();
            Interlocked.Increment(ref _calls);
            if (*(uint*)reply == ReplyPoison)
                throw Lose("the renderer wrote no reply (it dropped the context's commands)");
            *_dec = new VnDecoder(reply, ReplyBytes);
            return _dec;
        }

        /// <summary>After decoding a reply: one that contradicts its command means the stream is out of step.</summary>
        public void EndCall()
        {
            if (_dec->Fatal)
                throw Lose("a reply did not match its command");
        }

        /// <summary>Sends what is pending and waits for the renderer to have run it.</summary>
        public void Flush()
        {
            ThrowIfLost();
            if (_pending > 0)
                FlushPending();
        }

        /// <summary>
        /// Sends what is pending fenced on <paramref name="ring"/>: the fence retires once the queue bound to the ring has
        /// run everything submitted to it before. Returns the fence.
        /// </summary>
        public long Fence(int ring)
        {
            ThrowIfLost();
            try
            {
                if (_pending > 0 && _pending <= VirtioGpu.MaxInlineSubmitBytes)
                {
                    long fence = _context.Submit(new ReadOnlySpan<byte>(_commands.Pointer, _pending), ring);
                    _pending = 0;
                    Interlocked.Increment(ref _flushes);
                    return fence;
                }
                if (_pending > 0)
                    FlushPending();
                return _context.Submit(_noop, ring);
            }
            catch (Exception e) when (e is VirtioGpuException or TimeoutException)
            {
                _pending = 0;
                throw Lose(e.Message);
            }
        }

        private void FlushPending()
        {
            try
            {
                long fence = _context.Submit(_commands, 0, _pending, 0);
                _context.Ring(0).Wait(fence);
                Interlocked.Increment(ref _flushes);
            }
            catch (Exception e) when (e is VirtioGpuException or TimeoutException)
            {
                throw Lose(e.Message);
            }
            finally
            {
                _pending = 0;
            }
        }

        private void ThrowIfLost()
        {
            if (Volatile.Read(ref _lost) is { } reason)
                throw VulkanException.DeviceLost("venus: the context is lost: " + reason);
        }

        /// <summary>Marks the context lost, fails its rings so every waiter wakes; returns the exception to throw.</summary>
        public VulkanException Lose(string reason)
        {
            if (Interlocked.CompareExchange(ref _lost, reason, null) == null)
            {
                Console.WriteLine("venus: context " + _context.Id + " (" + _context.Name + ") lost: " + reason);
                _context.Abort(new VirtioGpuException(0, "venus: context " + _context.Id + " lost: " + reason));
            }
            return VulkanException.DeviceLost("venus: the context is lost: " + reason);
        }

        /// <summary>
        /// Test hook: a command the renderer does not know, which makes it treat the context's stream as corrupt and drop
        /// what follows while it still retires fences (the way a malformed stream fails, Tech-Debt S36).
        /// </summary>
        internal void InjectMalformedCommand()
        {
            lock (Sync)
            {
                ThrowIfLost();
                *(uint*)(_commands.Pointer + _pending) = 0x7FFFFFFF;
                *(uint*)(_commands.Pointer + _pending + 4) = 0;
                _pending += 8;
                FlushPending();
            }
        }

        /// <summary>Test hook: a fence on a ring no queue is bound to, which ends the context in the render server (Tech-Debt S36).</summary>
        internal void InjectUnboundRingFence()
        {
            lock (Sync)
            {
                ThrowIfLost();
                int ring = VirtioGpu.MaxRings - 1;
                _context.Ring(ring).Wait(_context.Submit(_noop, ring));
            }
        }

        /// <summary>Destroys the context, and with it every host object and blob made in it; work in flight is abandoned.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            lock (Sync)
            {
                _pending = 0;
                try
                {
                    _context.Dispose();
                }
                catch (Exception e) when (e is VirtioGpuException or TimeoutException or ObjectDisposedException)
                {
                    Console.WriteLine("venus: destroying context " + _context.Id + ": " + e.Message);
                }
                _commands.Dispose();
                _codecState.Dispose();
            }
        }
    }
}
