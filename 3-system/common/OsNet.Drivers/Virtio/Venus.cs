using System;
using System.Buffers.Binary;

namespace OsNet.Drivers.Virtio
{
    /// <summary>
    /// Venus's capability set (virglrenderer's <c>struct virgl_renderer_capset_venus</c>, src/venus_hw.h): the protocol
    /// versions the host's renderer speaks.
    /// </summary>
    public readonly record struct VenusCapset(
        uint WireFormatVersion, uint VkXmlVersion, uint CommandSerializationSpecVersion, uint VenusProtocolSpecVersion,
        bool SupportsBlobId0, bool AllowVkWaitSyncs, bool SupportsMultipleTimelines, bool UseGuestVram)
    {
        /// <summary>Five words, the 32-word extension mask, then three more flags; older renderers stop earlier.</summary>
        private const int ExtensionMaskWords = 32;

        public static bool TryParse(ReadOnlySpan<byte> data, out VenusCapset capset)
        {
            capset = default;
            if (data.Length < 5 * 4)
                return false;
            const int after = 5 + ExtensionMaskWords;
            capset = new VenusCapset(Word(data, 0), Word(data, 1), Word(data, 2), Word(data, 3), Word(data, 4) != 0,
                Word(data, after) != 0, Word(data, after + 1) != 0, Word(data, after + 2) != 0);
            return true;
        }

        /// <summary>The renderer's extension mask (bit n: extension number n), 32 words after the five version words; empty if absent.</summary>
        public static uint[] ExtensionMask(ReadOnlySpan<byte> data)
        {
            if (data.Length < (5 + ExtensionMaskWords) * 4)
                return [];
            var mask = new uint[ExtensionMaskWords];
            for (int i = 0; i < ExtensionMaskWords; i++)
                mask[i] = Word(data, 5 + i);
            return mask;
        }

        private static uint Word(ReadOnlySpan<byte> data, int index)
            => (index + 1) * 4 <= data.Length ? BinaryPrimitives.ReadUInt32LittleEndian(data[(index * 4)..]) : 0;

        /// <summary>A packed Vulkan version (VK_MAKE_API_VERSION) as major.minor.patch.</summary>
        public static string VulkanVersion(uint version) => $"{(version >> 22) & 0x7F}.{(version >> 12) & 0x3FF}.{version & 0xFFF}";
    }

    /// <summary>
    /// The few Venus commands V2 sends by hand, encoded as venus-protocol's generated encoder does
    /// (VK_EXT_command_serialization: a command type, command flags, then the arguments; 32-bit words little-endian,
    /// <c>size_t</c> and array sizes as 64 bits, a pointer as an array size of 0 or 1 then its value; output pointers
    /// carry the size only). V3 generates the full encoder from <c>vk.xml</c> and venus-protocol's XML.
    /// </summary>
    /// <remarks>
    /// Command types from venus-protocol <c>xmls/VK_EXT_command_serialization.xml</c>; the reply stream commands from
    /// <c>xmls/VK_MESA_venus_protocol.xml</c>, handled by virglrenderer's <c>src/venus/vkr_transport.c</c>.
    /// </remarks>
    public static class VenusCommands
    {
        public const int EnumerateInstanceVersion = 137;
        public const int SetReplyCommandStream = 178;
        public const int SeekReplyCommandStream = 179;
        public const int ExecuteCommandStreams = 180;
        /// <summary>VK_COMMAND_GENERATE_REPLY_BIT_EXT: the renderer writes the command's reply to the reply stream.</summary>
        public const uint GenerateReply = 1;

        public const int SetReplyCommandStreamBytes = 36;
        public const int SeekReplyCommandStreamBytes = 16;
        public const int EnumerateInstanceVersionBytes = 16;
        public const int ExecuteCommandStreamsBytes = 64;
        public const int EnumerateInstanceVersionReplyBytes = 20;

        /// <summary>vkSetReplyCommandStreamMESA: replies go to <paramref name="size"/> bytes of resource <paramref name="resourceId"/> at <paramref name="offset"/>.</summary>
        public static int WriteSetReplyCommandStream(Span<byte> to, uint resourceId, ulong offset, ulong size)
        {
            int at = Header(to, SetReplyCommandStream, 0);
            at = Put64(to, at, 1);                      // pStream
            at = Put32(to, at, resourceId);
            at = Put64(to, at, offset);
            return Put64(to, at, size);
        }

        /// <summary>vkSeekReplyCommandStreamMESA: the next reply goes <paramref name="position"/> bytes into the reply stream.</summary>
        public static int WriteSeekReplyCommandStream(Span<byte> to, ulong position)
            => Put64(to, Header(to, SeekReplyCommandStream, 0), position);

        /// <summary>
        /// vkEnumerateInstanceVersion(pApiVersion), asking for its reply; without one it is the cheapest command the
        /// renderer runs in any state (no reply stream needed), the submission benchmark's payload.
        /// </summary>
        public static int WriteEnumerateInstanceVersion(Span<byte> to, bool reply = true)
            => Put64(to, Header(to, EnumerateInstanceVersion, reply ? GenerateReply : 0), 1);       // pApiVersion: out

        /// <summary>vkExecuteCommandStreamsMESA of one stream: the renderer runs <paramref name="size"/> bytes of resource <paramref name="resourceId"/> at <paramref name="offset"/>.</summary>
        public static int WriteExecuteCommandStreams(Span<byte> to, uint resourceId, ulong offset, ulong size)
        {
            int at = Header(to, ExecuteCommandStreams, 0);
            at = Put32(to, at, 1);                      // streamCount
            at = Put64(to, at, 1);                      // pStreams[1]
            at = Put32(to, at, resourceId);
            at = Put64(to, at, offset);
            at = Put64(to, at, size);
            at = Put64(to, at, 0);                      // pReplyPositions: null
            at = Put32(to, at, 0);                      // dependencyCount
            at = Put64(to, at, 0);                      // pDependencies: null
            return Put32(to, at, 0);                    // flags
        }

        /// <summary>Decodes vkEnumerateInstanceVersion's reply: false unless it is one, with its VkResult and version.</summary>
        public static bool TryReadEnumerateInstanceVersionReply(ReadOnlySpan<byte> reply, out int result, out uint version)
        {
            result = 0;
            version = 0;
            if (reply.Length < EnumerateInstanceVersionReplyBytes
                || BinaryPrimitives.ReadInt32LittleEndian(reply) != EnumerateInstanceVersion
                || BinaryPrimitives.ReadUInt64LittleEndian(reply[8..]) != 1)
                return false;
            result = BinaryPrimitives.ReadInt32LittleEndian(reply[4..]);
            version = BinaryPrimitives.ReadUInt32LittleEndian(reply[16..]);
            return true;
        }

        private static int Header(Span<byte> to, int type, uint flags) => Put32(to, Put32(to, 0, (uint)type), flags);

        private static int Put32(Span<byte> to, int at, uint value)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(to[at..], value);
            return at + 4;
        }

        private static int Put64(Span<byte> to, int at, ulong value)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(to[at..], value);
            return at + 8;
        }
    }

    /// <summary>
    /// The smallest Venus exchange that proves the V2 plumbing end to end: a Venus context, a host shared-memory blob
    /// (blob id 0, mappable) mapped into the host-visible region as the reply stream, and vkEnumerateInstanceVersion with
    /// a reply, sent two ways. Directly, in the submission. Indirectly, written by the CPU into the blob through its
    /// mapping and run by vkExecuteCommandStreamsMESA, so the renderer reads what the guest wrote and the guest reads
    /// what the renderer wrote, both through the mapping.
    /// </summary>
    public sealed unsafe class VenusProbe : IDisposable
    {
        private const ulong BlobBytes = 64 * 1024;
        private const ulong StreamOffset = 0;
        private const ulong ReplyOffset = 4096;
        private const ulong ReplyBytes = 4096;
        private const byte Poison = 0xA5;

        private readonly byte[] _commands = new byte[256];

        public VenusProbe(VirtioGpu gpu)
        {
            Context = gpu.CreateContext(VirtioGpuCapset.Venus, "os.net venus probe");
            try
            {
                Blob = gpu.CreateBlob(Context, VirtioGpuBlobMemory.Host3D, VirtioGpuBlobFlags.Mappable, BlobBytes);
                Blob.Map();
            }
            catch
            {
                Context.Dispose();
                throw;
            }
        }

        public VirtioGpuContext Context { get; }
        public VirtioGpuBlob Blob { get; }

        /// <summary>vkEnumerateInstanceVersion in the submission itself; returns the host's version, or throws.</summary>
        public uint EnumerateDirect()
        {
            Span<byte> commands = _commands;
            int length = VenusCommands.WriteSetReplyCommandStream(commands, Blob.Id, ReplyOffset, ReplyBytes);
            length += VenusCommands.WriteSeekReplyCommandStream(commands[length..], 0);
            length += VenusCommands.WriteEnumerateInstanceVersion(commands[length..]);
            return RunAndReadReply(commands[..length]);
        }

        /// <summary>vkEnumerateInstanceVersion written into the blob through the mapping, run from there.</summary>
        public uint EnumerateThroughBlob()
        {
            Span<byte> stream = Blob.Span(StreamOffset, VenusCommands.EnumerateInstanceVersionBytes);
            VenusCommands.WriteEnumerateInstanceVersion(stream);
            Span<byte> commands = _commands;
            int length = VenusCommands.WriteSetReplyCommandStream(commands, Blob.Id, ReplyOffset, ReplyBytes);
            length += VenusCommands.WriteSeekReplyCommandStream(commands[length..], 0);
            length += VenusCommands.WriteExecuteCommandStreams(commands[length..], Blob.Id, StreamOffset, (ulong)VenusCommands.EnumerateInstanceVersionBytes);
            return RunAndReadReply(commands[..length]);
        }

        private uint RunAndReadReply(ReadOnlySpan<byte> commands)
        {
            Span<byte> reply = Blob.Span(ReplyOffset, VenusCommands.EnumerateInstanceVersionReplyBytes);
            reply.Fill(Poison);
            Context.SubmitAndWait(commands);
            if (!VenusCommands.TryReadEnumerateInstanceVersionReply(reply, out int result, out uint version))
                throw new VirtioGpuException(0, "venus: no vkEnumerateInstanceVersion reply in the reply stream (" + Convert.ToHexString(reply[..8]) + "…)");
            if (result != 0)
                throw new VirtioGpuException(0, "venus: vkEnumerateInstanceVersion returned VkResult " + result);
            return version;
        }

        public void Dispose() => Context.Dispose();
    }
}
