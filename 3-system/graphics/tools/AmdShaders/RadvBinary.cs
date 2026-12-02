using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace OsNet.Tools.AmdShaders;

/// <summary>
/// The layout of RADV's serialized shader as radv-layout.c printed it for the pinned Mesa: member offsets, sizes and
/// constants by name, and a bit-field's byte and mask.
/// </summary>
internal sealed class RadvLayout
{
    private readonly Dictionary<string, string[]> _values = [];

    public RadvLayout(IEnumerable<string> lines)
    {
        foreach (string line in lines)
        {
            string[] words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length >= 2)
                _values[words[0]] = words[1..];
        }
    }

    public string MesaVersion => Get("mesa_version")[0];

    public int this[string name] => int.Parse(Get(name)[0], CultureInfo.InvariantCulture);

    /// <summary>A bit-field's byte offset and mask.</summary>
    public (int Byte, byte Mask) Bits(string name)
    {
        string[] value = Get(name);
        if (value.Length != 2)
            throw new FormatException($"radv-layout: {name} is not a bit-field ({string.Join(' ', value)})");
        return (int.Parse(value[0], CultureInfo.InvariantCulture), byte.Parse(value[1], CultureInfo.InvariantCulture));
    }

    private string[] Get(string name) => _values.TryGetValue(name, out string[] value) ? value : throw new FormatException($"radv-layout printed no {name}");
}

/// <summary>A user-data slot as RADV's <c>radv_userdata_info</c> gives it: the first user SGPR and how many.</summary>
internal readonly record struct RadvUserData(int Index, int Sgpr, int Count);

/// <summary>
/// One shader of VK_KHR_pipeline_binary's data on RADV: <c>struct radv_shader_binary_legacy</c> (its
/// <c>ac_shader_config</c> and <c>radv_shader_info</c>), then the statistics, the code and the debug strings
/// (<c>radv_shader_serialize()</c>, <c>src/amd/vulkan/radv_pipeline_cache.c</c>).
/// </summary>
internal sealed class RadvBinary
{
    public int Stage { get; private init; }
    public bool IsNgg { get; private init; }
    public bool NeedsDrawId { get; private init; }
    public bool NeedsBaseInstance { get; private init; }
    public int WaveSize { get; private init; }
    public int Sgprs { get; private init; }
    public int Vgprs { get; private init; }
    public int SharedVgprs { get; private init; }
    public int SpilledSgprs { get; private init; }
    public int SpilledVgprs { get; private init; }
    public int LdsBytes { get; private init; }
    public int ScratchBytesPerWave { get; private init; }
    public ulong InlinePushConstantMask { get; private init; }
    public byte[] Code { get; private init; }
    public int ExecutableBytes { get; private init; }
    /// <summary>The descriptor sets' slots (Index is the set) and the other slots (Index is RADV's <c>radv_ud_index</c>), used ones only.</summary>
    public List<RadvUserData> DescriptorSets { get; } = [];
    public List<RadvUserData> ShaderData { get; } = [];

    public static RadvBinary Parse(RadvLayout layout, byte[] blob, string what)
    {
        int headerSize = layout["binary_size"];
        if (blob.Length < headerSize)
            throw new FormatException($"{what}: {blob.Length} bytes, less than RADV's {headerSize}-byte header");
        uint U32(string name) => BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(layout[name]));
        if (U32("type") != (uint)layout["binary_type_legacy"])
            throw new FormatException($"{what}: binary type {U32("type")}, not RADV's legacy one");
        uint total = U32("total_size"), code = U32("code_size"), exec = U32("exec_size"), ir = U32("ir_size"), disasm = U32("disasm_size"),
            stats = U32("stats_size"), debugInfo = U32("debug_info_size");
        if (total != blob.Length || headerSize + (long)stats + code + ir + disasm + debugInfo != total || exec > code)
            throw new FormatException($"{what}: sizes do not add up (total {total} of {blob.Length} bytes; header {headerSize}, statistics {stats}, code {code}, executable {exec}, IR {ir}, disassembly {disasm}, debug {debugInfo})");
        bool Bit(string name)
        {
            (int b, byte mask) = layout.Bits(name);
            return (blob[b] & mask) != 0;
        }
        int stageByte = layout.Bits("info.stage").Byte;
        if (layout.Bits("info.stage").Mask != 0xFF)
            throw new FormatException("radv-layout: the stage is not a whole byte");
        if (Bit("info.vs.has_prolog") || Bit("info.ps.has_epilog"))
            throw new FormatException($"{what}: a shader with a prolog or an epilog, which the format cannot hold");
        var binary = new RadvBinary
        {
            Stage = blob[stageByte],
            IsNgg = Bit("info.is_ngg"),
            NeedsDrawId = Bit("info.vs.needs_draw_id"),
            NeedsBaseInstance = Bit("info.vs.needs_base_instance"),
            WaveSize = blob[layout["info.wave_size"]],
            Sgprs = (int)U32("config.num_sgprs"),
            Vgprs = (int)U32("config.num_vgprs"),
            SharedVgprs = (int)U32("config.num_shared_vgprs"),
            SpilledSgprs = (int)U32("config.spilled_sgprs"),
            SpilledVgprs = (int)U32("config.spilled_vgprs"),
            LdsBytes = (int)U32("config.lds_size"),
            ScratchBytesPerWave = (int)U32("config.scratch_bytes_per_wave"),
            InlinePushConstantMask = BinaryPrimitives.ReadUInt64LittleEndian(blob.AsSpan(layout["info.inline_push_constant_mask"])),
            Code = blob.AsSpan(headerSize + (int)stats, (int)code).ToArray(),
            ExecutableBytes = (int)exec,
        };
        int infoSize = layout["user_sgprs.info_size"];
        int sgprField = layout["user_sgprs.info.sgpr_idx"], countField = layout["user_sgprs.info.num_sgprs"];
        void Slots(string array, int entries, List<RadvUserData> into)
        {
            int start = layout[array];
            for (int i = 0; i < entries; i++)
            {
                int at = start + i * infoSize;
                int sgpr = (sbyte)blob[at + sgprField];
                if (sgpr >= 0)
                    into.Add(new RadvUserData(i, sgpr, blob[at + countField]));
            }
        }
        Slots("user_sgprs.descriptor_sets", layout["user_sgprs.max_sets"], binary.DescriptorSets);
        Slots("user_sgprs.shader_data", layout["user_sgprs.max_ud"], binary.ShaderData);
        return binary;
    }
}
