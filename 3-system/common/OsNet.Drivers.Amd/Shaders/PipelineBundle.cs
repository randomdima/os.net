using System;
using System.Collections.Generic;
using System.Linq;

namespace OsNet.Drivers.Amd.Shaders
{
    /// <summary>The PM4 register space a register is written in; its <c>Offset</c> is from that space's window (<c>Pm4.RegisterWindow</c>).</summary>
    public enum RegisterSpace : byte
    {
        /// <summary>SET_SH_REG, from dword 0x2C00.</summary>
        Sh = 1,
        /// <summary>SET_CONTEXT_REG, from dword 0xA000.</summary>
        Context = 2,
        /// <summary>SET_UCONFIG_REG, from dword 0xC000.</summary>
        Uconfig = 3,
    }

    /// <summary>How the backend writes a register (GPU-Pipeline-Format.md §4).</summary>
    public enum RegisterUse : byte
    {
        /// <summary>Its value, as it stands.</summary>
        Static = 1,
        /// <summary>Bits 8–39 of the code address of the shader <see cref="RegisterEntry.Shader"/> (SPI_SHADER_PGM_LO_*).</summary>
        CodeAddressLo = 2,
        /// <summary>Bits 40–47 of that address (SPI_SHADER_PGM_HI_*).</summary>
        CodeAddressHi = 3,
        /// <summary>
        /// The backend computes it from state the pipeline does not fix (attachments, viewport, scissor, memory it
        /// allocated); the value is what RADV wrote for the capture's state, for reference only.
        /// </summary>
        Runtime = 4,
    }

    public readonly record struct RegisterEntry(RegisterSpace Space, ushort Offset, uint Value, RegisterUse Use, byte Shader = 0);

    /// <summary>The hardware stage a shader runs as on GFX11.</summary>
    public enum HardwareStage : byte
    {
        Compute = 1,
        /// <summary>The primitive shader (NGG): a vertex shader, user data from SPI_SHADER_USER_DATA_GS_0.</summary>
        Gs = 2,
        Ps = 3,
    }

    /// <summary>What a run of user SGPRs holds when the shader starts (GPU-Pipeline-Format.md §5).</summary>
    public enum UserDataKind : byte
    {
        /// <summary>The low 32 bits of descriptor set <c>Argument</c>'s address; the high half is <see cref="PipelineBundle.Address32High"/>.</summary>
        DescriptorSet = 1,
        /// <summary>Push-constant dwords from dword <c>Argument</c> of the push-constant data, one per SGPR.</summary>
        PushConstants = 2,
        /// <summary>The low 32 bits of a buffer holding all the push-constant data (in the 32-bit window).</summary>
        PushConstantsAddress = 3,
        /// <summary>Two SGPRs: the 64-bit address of the ring table (RADV's: the GFX11 attribute ring's descriptor at byte 0xa0).</summary>
        RingTableAddress = 4,
        /// <summary>The low 32 bits of the vertex-buffer descriptor table: one 16-byte buffer descriptor per vertex binding, by binding.</summary>
        VertexBufferTable = 5,
        BaseVertex = 6,
        DrawId = 7,
        StartInstance = 8,
        /// <summary>Three SGPRs: the dispatch's workgroup counts.</summary>
        GridSize = 9,
        /// <summary>The value <c>Argument</c>: state RADV computes from what the pipeline fixes (NGG and PS state words).</summary>
        Constant = 10,
    }

    public readonly record struct UserDataSlot(byte FirstSgpr, byte Count, UserDataKind Kind, uint Argument);

    /// <summary>One shader of a pipeline: its code and what the backend needs to start it.</summary>
    public sealed class AmdShader
    {
        /// <summary>The API stage, one <c>VkShaderStageFlagBits</c> bit.</summary>
        public uint ApiStage { get; init; }
        public HardwareStage HardwareStage { get; init; }
        public byte WaveSize { get; init; }
        public ushort Sgprs { get; init; }
        public ushort Vgprs { get; init; }
        public ushort SharedVgprs { get; init; }
        public uint LdsBytes { get; init; }
        public uint ScratchBytesPerWave { get; init; }
        /// <summary>The code, uploaded as it is at a 256-byte-aligned address; the shader starts at <see cref="EntryOffset"/>.</summary>
        public byte[] Code { get; init; } = [];
        /// <summary>How much of <see cref="Code"/> is instructions; the rest is constant data the code reads.</summary>
        public uint ExecutableBytes { get; init; }
        public uint EntryOffset { get; init; }
        /// <summary>The SH register of user SGPR 0 (its offset in the SH window): user SGPR <c>n</c> is written at this plus <c>n</c>.</summary>
        public ushort UserDataOffset { get; init; }
        public IReadOnlyList<UserDataSlot> UserData { get; init; } = [];
    }

    public sealed record DescriptorBindingLayout
    {
        public uint Binding { get; init; }
        /// <summary>A <c>VkDescriptorType</c>.</summary>
        public uint Type { get; init; }
        public uint Count { get; init; }
        /// <summary>Where element 0 starts in the set, in bytes.</summary>
        public uint Offset { get; init; }
        /// <summary>Bytes from one element to the next.</summary>
        public uint Stride { get; init; }
        /// <summary>Where in an element the image descriptor starts, or <see cref="None"/>.</summary>
        public uint ImageOffset { get; init; } = None;
        /// <summary>Where in an element the sampler descriptor starts, or <see cref="None"/>.</summary>
        public uint SamplerOffset { get; init; } = None;
        /// <summary>An immutable sampler's descriptor, four dwords per element, which the backend writes at <see cref="SamplerOffset"/>; empty otherwise.</summary>
        public uint[] ImmutableSamplerWords { get; init; } = [];

        public const uint None = uint.MaxValue;
    }

    public sealed record DescriptorSetLayout(uint Size, IReadOnlyList<DescriptorBindingLayout> Bindings);

    /// <summary>A compiled pipeline: its shaders, the registers to write when it is bound, and the descriptor layout its shaders read.</summary>
    public sealed class AmdPipeline
    {
        public PipelineKey Key { get; init; }
        /// <summary>APP/PIPELINE, for messages only.</summary>
        public string Name { get; init; }
        public PipelineKind Kind { get; init; }
        /// <summary>The canonical bytes of the <see cref="PipelineDescription"/> it was compiled for (<see cref="Key"/> is their hash).</summary>
        public byte[] Description { get; init; } = [];
        public IReadOnlyList<AmdShader> Shaders { get; init; } = [];
        /// <summary>Every register RADV had written when it dispatched or drew with the pipeline, except the shaders' user SGPRs, by space and offset.</summary>
        public IReadOnlyList<RegisterEntry> Registers { get; init; } = [];
        public IReadOnlyList<DescriptorSetLayout> SetLayouts { get; init; } = [];
        /// <summary>The PM4 opcode RADV issued the work with: DISPATCH_DIRECT or DRAW_INDEX_AUTO.</summary>
        public byte WorkOpcode { get; init; }
        /// <summary>That packet's initiator: COMPUTE_DISPATCH_INITIATOR or VGT_DRAW_INITIATOR.</summary>
        public uint WorkInitiator { get; init; }

        public PipelineDescription DescribedAs() => PipelineDescription.FromCanonical(Description);
    }

    /// <summary>
    /// The register state RADV gives a queue before any command buffer (its preamble): what a backend's queue
    /// initialisation writes. Static registers are device settings; Runtime ones carry addresses of memory RADV allocated.
    /// </summary>
    public sealed record QueueState(PipelineKind Queue, IReadOnlyList<RegisterEntry> Registers);

    /// <summary>
    /// os.net's AMD pipeline bundle (GPU-Pipeline-Format.md): the pipelines the image's apps make, compiled for one GPU,
    /// found by <see cref="PipelineKey"/>. Built on the development machine (OS-Plan.md D71); read in place by the backend.
    /// </summary>
    public sealed class PipelineBundle
    {
        public const ushort MajorVersion = 1, MinorVersion = 0;
        public static ReadOnlySpan<byte> Magic => "OSNAMDPL"u8;

        /// <summary>Where every image carries the bundle for <paramref name="target"/> (<c>SystemFile</c> items, 3-system/layer.targets).</summary>
        public static string SystemPath(string target) => $"/system/amd-{target}.pipelines";

        public ushort Major { get; init; } = MajorVersion;
        public ushort Minor { get; init; } = MinorVersion;
        /// <summary>The GPU the code is for, as LLVM names it (gfx1103).</summary>
        public string Target { get; init; }
        /// <summary>What compiled it (the compiler and its version), for messages.</summary>
        public string Producer { get; init; }
        /// <summary>The high 32 bits of every address a shader builds from a 32-bit user SGPR (descriptor sets, push-constant and vertex-buffer tables).</summary>
        public uint Address32High { get; init; }
        public IReadOnlyList<QueueState> Queues { get; init; } = [];
        /// <summary>Mesa's names for the registers the bundle writes, for listings and messages.</summary>
        public IReadOnlyDictionary<(RegisterSpace, ushort), string> RegisterNames { get; init; } = new Dictionary<(RegisterSpace, ushort), string>();
        /// <summary>In key order.</summary>
        public IReadOnlyList<AmdPipeline> Pipelines { get; init; } = [];

        public string NameOf(RegisterEntry register) => RegisterNames.TryGetValue((register.Space, register.Offset), out string name) ? name : $"{register.Space}+0x{register.Offset:x}";

        /// <summary>The pipeline compiled for <paramref name="key"/>, or null.</summary>
        public AmdPipeline Find(PipelineKey key)
        {
            int low = 0, high = Pipelines.Count - 1;
            while (low <= high)
            {
                int middle = (low + high) / 2;
                int order = Pipelines[middle].Key.CompareTo(key);
                if (order == 0)
                    return Pipelines[middle];
                if (order < 0)
                    low = middle + 1;
                else
                    high = middle - 1;
            }
            return null;
        }

        public byte[] Write()
        {
            AmdPipeline[] pipelines = Pipelines.OrderBy(p => p.Key).ToArray();
            for (int i = 1; i < pipelines.Length; i++)
            {
                if (pipelines[i].Key.Equals(pipelines[i - 1].Key))
                    throw new InvalidOperationException($"{pipelines[i - 1].Name} and {pipelines[i].Name} have the same key");
            }
            var w = new FormatWriter();
            w.Raw(Magic);
            w.U16(MajorVersion);
            w.U16(MinorVersion);
            int directoryAt = w.Position;
            w.U32(0);
            w.String(Target);
            w.String(Producer);
            w.U32(Address32High);
            w.U32((uint)Queues.Count);
            foreach (QueueState queue in Queues)
            {
                w.U8((byte)queue.Queue);
                WriteRegisters(w, queue.Registers);
            }
            var names = RegisterNames.OrderBy(n => n.Key.Item1).ThenBy(n => n.Key.Item2).ToArray();
            w.U32((uint)names.Length);
            foreach (var name in names)
            {
                w.U8((byte)name.Key.Item1);
                w.U16(name.Key.Item2);
                w.String(name.Value);
            }
            var offsets = new int[pipelines.Length];
            for (int i = 0; i < pipelines.Length; i++)
            {
                offsets[i] = w.Position;
                WritePipeline(w, pipelines[i]);
            }
            w.PatchU32(directoryAt, (uint)w.Position);
            w.U32((uint)pipelines.Length);
            for (int i = 0; i < pipelines.Length; i++)
            {
                w.Raw(pipelines[i].Key.Bytes);
                w.U32((uint)offsets[i]);
            }
            return w.ToArray();
        }

        private static void WriteRegisters(FormatWriter w, IReadOnlyList<RegisterEntry> registers)
        {
            w.U32((uint)registers.Count);
            foreach (RegisterEntry r in registers)
            {
                w.U8((byte)r.Space);
                w.U16(r.Offset);
                w.U8((byte)r.Use);
                w.U8(r.Shader);
                w.U32(r.Value);
            }
        }

        private static void WritePipeline(FormatWriter w, AmdPipeline p)
        {
            int lengthAt = w.Position;
            w.U32(0);
            w.String(p.Name);
            w.U8((byte)p.Kind);
            w.Bytes(p.Description);
            w.U8(p.WorkOpcode);
            w.U32(p.WorkInitiator);
            w.U32((uint)p.Shaders.Count);
            foreach (AmdShader s in p.Shaders)
            {
                w.U32(s.ApiStage);
                w.U8((byte)s.HardwareStage);
                w.U8(s.WaveSize);
                w.U16(s.Sgprs);
                w.U16(s.Vgprs);
                w.U16(s.SharedVgprs);
                w.U32(s.LdsBytes);
                w.U32(s.ScratchBytesPerWave);
                w.U32(s.ExecutableBytes);
                w.U32(s.EntryOffset);
                w.U16(s.UserDataOffset);
                w.U32((uint)s.UserData.Count);
                foreach (UserDataSlot slot in s.UserData)
                {
                    w.U8(slot.FirstSgpr);
                    w.U8(slot.Count);
                    w.U8((byte)slot.Kind);
                    w.U32(slot.Argument);
                }
                w.Bytes(s.Code);
            }
            WriteRegisters(w, p.Registers);
            w.U32((uint)p.SetLayouts.Count);
            foreach (DescriptorSetLayout set in p.SetLayouts)
            {
                w.U32(set.Size);
                w.U32((uint)set.Bindings.Count);
                foreach (DescriptorBindingLayout b in set.Bindings)
                {
                    w.U32(b.Binding);
                    w.U32(b.Type);
                    w.U32(b.Count);
                    w.U32(b.Offset);
                    w.U32(b.Stride);
                    w.U32(b.ImageOffset);
                    w.U32(b.SamplerOffset);
                    w.U32((uint)b.ImmutableSamplerWords.Length);
                    foreach (uint word in b.ImmutableSamplerWords)
                        w.U32(word);
                }
            }
            w.PatchU32(lengthAt, (uint)(w.Position - lengthAt));
        }

        /// <summary>
        /// Reads a bundle; a newer minor version's additions are skipped. Throws <see cref="FormatException"/> for another
        /// major version, a malformed file, or a pipeline whose description does not hash to its key.
        /// </summary>
        public static PipelineBundle Read(ReadOnlySpan<byte> bytes)
        {
            var r = new FormatReader(bytes);
            if (!r.Take(8).SequenceEqual(Magic))
                throw new FormatException("not an os.net AMD pipeline bundle");
            ushort major = r.U16(), minor = r.U16();
            if (major != MajorVersion)
                throw new FormatException($"pipeline bundle version {major}.{minor}; this reader takes {MajorVersion}.x");
            int directory = (int)r.U32();
            string target = r.String(), producer = r.String();
            uint address32High = r.U32();
            var queues = new QueueState[r.Count(5)];
            for (int i = 0; i < queues.Length; i++)
            {
                var kind = (PipelineKind)r.U8();
                queues[i] = new QueueState(kind, ReadRegisters(ref r));
            }
            int nameCount = r.Count(7);
            var names = new Dictionary<(RegisterSpace, ushort), string>(nameCount);
            for (int i = 0; i < nameCount; i++)
            {
                var space = (RegisterSpace)r.U8();
                names[(space, r.U16())] = r.String();
            }
            r.Seek(directory);
            var pipelines = new AmdPipeline[r.Count(36)];
            var keys = new PipelineKey[pipelines.Length];
            var offsets = new int[pipelines.Length];
            for (int i = 0; i < pipelines.Length; i++)
            {
                keys[i] = new PipelineKey(r.Take(PipelineKey.Size));
                offsets[i] = (int)r.U32();
                if (i > 0 && keys[i].CompareTo(keys[i - 1]) <= 0)
                    throw new FormatException("the pipeline directory is not in key order");
            }
            for (int i = 0; i < pipelines.Length; i++)
            {
                if (offsets[i] >= directory)
                    throw new FormatException($"pipeline {keys[i]} lies past the directory");
                r.Seek(offsets[i]);
                pipelines[i] = ReadPipeline(ref r, keys[i], minor);
            }
            return new PipelineBundle
            {
                Major = major, Minor = minor, Target = target, Producer = producer, Address32High = address32High,
                Queues = queues, RegisterNames = names, Pipelines = pipelines,
            };
        }

        private static RegisterEntry[] ReadRegisters(ref FormatReader r)
        {
            var registers = new RegisterEntry[r.Count(9)];
            for (int i = 0; i < registers.Length; i++)
            {
                var space = (RegisterSpace)r.U8();
                ushort offset = r.U16();
                var use = (RegisterUse)r.U8();
                byte shader = r.U8();
                uint value = r.U32();
                if (space is < RegisterSpace.Sh or > RegisterSpace.Uconfig || use is < RegisterUse.Static or > RegisterUse.Runtime)
                    throw new FormatException($"register {i}: space {(int)space}, use {(int)use}");
                registers[i] = new RegisterEntry(space, offset, value, use, shader);
            }
            return registers;
        }

        private static AmdPipeline ReadPipeline(ref FormatReader r, PipelineKey key, ushort minor)
        {
            int start = r.Position;
            int length = (int)r.U32();
            string name = r.String();
            var kind = (PipelineKind)r.U8();
            byte[] description = r.Bytes().ToArray();
            byte workOpcode = r.U8();
            uint workInitiator = r.U32();
            var shaders = new AmdShader[r.Count(39)];
            for (int i = 0; i < shaders.Length; i++)
            {
                uint apiStage = r.U32();
                var hardware = (HardwareStage)r.U8();
                byte wave = r.U8();
                ushort sgprs = r.U16(), vgprs = r.U16(), shared = r.U16();
                uint lds = r.U32(), scratch = r.U32(), executable = r.U32(), entry = r.U32();
                ushort userData = r.U16();
                var slots = new UserDataSlot[r.Count(7)];
                for (int s = 0; s < slots.Length; s++)
                    slots[s] = new UserDataSlot(r.U8(), r.U8(), (UserDataKind)r.U8(), r.U32());
                byte[] code = r.Bytes().ToArray();
                if (executable > code.Length || entry >= Math.Max(executable, 1))
                    throw new FormatException($"{name}: shader {i}'s entry {entry} or executable size {executable} lies outside its {code.Length} bytes");
                shaders[i] = new AmdShader
                {
                    ApiStage = apiStage, HardwareStage = hardware, WaveSize = wave, Sgprs = sgprs, Vgprs = vgprs, SharedVgprs = shared,
                    LdsBytes = lds, ScratchBytesPerWave = scratch, Code = code, ExecutableBytes = executable, EntryOffset = entry,
                    UserDataOffset = userData, UserData = slots,
                };
            }
            RegisterEntry[] registers = ReadRegisters(ref r);
            foreach (RegisterEntry register in registers)
            {
                if (register.Use is RegisterUse.CodeAddressLo or RegisterUse.CodeAddressHi && register.Shader >= shaders.Length)
                    throw new FormatException($"{name}: a code address of shader {register.Shader} of {shaders.Length}");
            }
            var sets = new DescriptorSetLayout[r.Count(8)];
            for (int i = 0; i < sets.Length; i++)
            {
                uint size = r.U32();
                var bindings = new DescriptorBindingLayout[r.Count(32)];
                for (int b = 0; b < bindings.Length; b++)
                {
                    uint binding = r.U32(), type = r.U32(), count = r.U32(), offset = r.U32(), stride = r.U32(), image = r.U32(), sampler = r.U32();
                    var words = new uint[r.Count(4)];
                    for (int k = 0; k < words.Length; k++)
                        words[k] = r.U32();
                    bindings[b] = new DescriptorBindingLayout
                    {
                        Binding = binding, Type = type, Count = count, Offset = offset, Stride = stride, ImageOffset = image, SamplerOffset = sampler,
                        ImmutableSamplerWords = words,
                    };
                }
                sets[i] = new DescriptorSetLayout(size, bindings);
            }
            int read = r.Position - start;
            if (read > length || minor == MinorVersion && read != length)
                throw new FormatException($"{name}: {read} bytes read of a {length}-byte record");
            var pipeline = new AmdPipeline
            {
                Key = key, Name = name, Kind = kind, Description = description, Shaders = shaders, Registers = registers, SetLayouts = sets,
                WorkOpcode = workOpcode, WorkInitiator = workInitiator,
            };
            if (!pipeline.DescribedAs().Key.Equals(key))
                throw new FormatException($"{name}: its description does not hash to its key {key}");
            return pipeline;
        }
    }
}
