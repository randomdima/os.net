using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using OsNet.Drivers.Amd.Packets;
using OsNet.Drivers.Amd.Shaders;

namespace OsNet.Tools.AmdShaders;

/// <summary>
/// Turns one pipeline's capture into an <see cref="AmdPipeline"/> (GPU-Pipeline-Format.md): the shaders from RADV's
/// binaries, their user SGPRs given meaning from <c>radv_shader_info</c>'s locations and checked against the values the
/// stream wrote, and the stream's registers sorted into the pipeline's (static, code addresses, runtime) and the queue's.
/// </summary>
internal sealed partial class Converter(RadvLayout layout)
{
    private const uint ApiVertex = 0x1, ApiFragment = 0x10, ApiCompute = 0x20;

    private readonly List<AmdPipeline> _pipelines = [];
    private readonly Dictionary<PipelineKind, (string From, List<RegisterEntry> Registers)> _queues = [];
    private readonly Dictionary<(RegisterSpace, ushort), string> _names = [];

    /// <summary>
    /// Registers the backend sets from what the pipeline does not fix: the attachments and render area, the viewport
    /// and scissor (dynamic in every census pipeline), scratch, and addresses of memory RADV allocated. A register
    /// whose value differs between the two captures must match one of these, or the conversion fails.
    /// </summary>
    [GeneratedRegex(@"^(CB_COLOR\d_|DB_Z_|DB_STENCIL_|DB_DEPTH_(VIEW|SIZE_XY|CLEAR)|DB_HTILE|DB_RENDER_CONTROL|DB_COUNT_CONTROL|PA_SC_WINDOW_|PA_SC_SCREEN_SCISSOR_|PA_SC_GENERIC_SCISSOR_|PA_SC_VPORT_|PA_CL_VPORT_|PA_CL_GB_|PA_SU_HARDWARE_SCREEN_OFFSET|PA_SC_CLIPRECT_|COMPUTE_TMPRING_SIZE|SPI_TMPRING_SIZE|.*SCRATCH_BASE|.*BASE_ADDR(_HI)?$|.*_BASE(_LO|_HI|_EXT)?$|SPI_SHADER_PGM_(LO|HI)_|COMPUTE_PGM_(LO|HI)$|.*USER_DATA_)")]
    private static partial Regex RuntimeName();

    private static readonly Dictionary<HardwareStage, (string Lo, string Hi, string UserData)> StageRegisters = new()
    {
        [HardwareStage.Compute] = ("COMPUTE_PGM_LO", "COMPUTE_PGM_HI", "COMPUTE_USER_DATA_0"),
        // GFX11's merged geometry stage takes its address in the ES registers (RADV's radv_emit_hw_ngg()).
        [HardwareStage.Gs] = ("SPI_SHADER_PGM_LO_ES", "SPI_SHADER_PGM_HI_ES", "SPI_SHADER_USER_DATA_GS_0"),
        [HardwareStage.Ps] = ("SPI_SHADER_PGM_LO_PS", "SPI_SHADER_PGM_HI_PS", "SPI_SHADER_USER_DATA_PS_0"),
    };

    /// <summary>Notes for the listing: what the conversion learned beyond the bundle.</summary>
    public List<string> Notes { get; } = [];

    public void Add(ManifestPipeline manifest, CaptureRecord record, byte[][] blobs, Submission[] captures)
    {
        string name = manifest.Name;
        bool compute = manifest.Description.Kind == PipelineKind.Compute;
        byte expected = compute ? Pm4.Opcode.DISPATCH_DIRECT : Pm4.Opcode.DRAW_INDEX_AUTO;
        CapturedWork[] works = captures.Select(c => Pm4Replay.Run(c, expected)).ToArray();
        foreach (CapturedWork work in works)
        {
            foreach (CapturedRegister r in work.Registers.Values)
            {
                if (r.Name.Length != 0)
                    _names[(r.Space, (ushort)r.Offset)] = r.Name;
            }
        }
        CapturedWork first = works[0], second = works[1];
        if (first.Opcode != second.Opcode || first.Body[^1] != second.Body[^1])
            throw new FormatException($"{name}: the two captures' work packets differ");
        if (first.OtherWork != 0)
            Notes.Add($"{name}: RADV issued work of its own before the capture's ({first.OtherWork} packet, its metadata initialisation); its registers are left out");

        // The shaders, in stage order, as RADV's binaries give them.
        var radv = blobs.Select((b, i) => RadvBinary.Parse(layout, b, $"{name} shader {i}")).ToArray();
        var shaders = new List<AmdShader>();
        var stages = new List<HardwareStage>();
        foreach (RadvBinary binary in radv)
        {
            (uint api, HardwareStage stage) = binary.Stage == layout["stage.compute"] ? (ApiCompute, HardwareStage.Compute)
                : binary.Stage == layout["stage.vertex"] && binary.IsNgg ? (ApiVertex, HardwareStage.Gs)
                : binary.Stage == layout["stage.fragment"] ? (ApiFragment, HardwareStage.Ps)
                : throw new FormatException($"{name}: a shader of Mesa stage {binary.Stage} (NGG {binary.IsNgg}), which the format does not run");
            if (binary.SpilledSgprs != 0 || binary.SpilledVgprs != 0 || binary.ScratchBytesPerWave != 0)
                throw new FormatException($"{name}: {stage} spills or uses scratch, which the format leaves for later");
            CheckStatistics(name, record, api, binary);
            ushort userData = Offset(StageRegisters[stage].UserData);
            shaders.Add(new AmdShader
            {
                ApiStage = api, HardwareStage = stage, WaveSize = (byte)binary.WaveSize,
                Sgprs = (ushort)binary.Sgprs, Vgprs = (ushort)binary.Vgprs, SharedVgprs = (ushort)binary.SharedVgprs,
                LdsBytes = (uint)binary.LdsBytes, ScratchBytesPerWave = (uint)binary.ScratchBytesPerWave,
                Code = binary.Code, ExecutableBytes = (uint)binary.ExecutableBytes, EntryOffset = 0,
                UserDataOffset = userData, UserData = UserData(name, binary, stage, userData, first, second),
            });
            stages.Add(stage);
        }
        if (!shaders.Select(s => s.ApiStage).Order().SequenceEqual(manifest.Description.Stages.Select(s => s.Stage).Order()))
            throw new FormatException($"{name}: RADV's binaries are for other stages than the pipeline's");

        // The registers: those the command buffer wrote are the pipeline's; the preamble's the queue's, but for the
        // shaders' code addresses, whose high halves RADV sets once in its preamble.
        var codeRegisters = new Dictionary<(RegisterSpace, ushort), RegisterEntry>();
        for (int s = 0; s < stages.Count; s++)
        {
            codeRegisters[(RegisterSpace.Sh, Offset(StageRegisters[stages[s]].Lo))] = new RegisterEntry(RegisterSpace.Sh, Offset(StageRegisters[stages[s]].Lo), 0, RegisterUse.CodeAddressLo, (byte)s);
            codeRegisters[(RegisterSpace.Sh, Offset(StageRegisters[stages[s]].Hi))] = new RegisterEntry(RegisterSpace.Sh, Offset(StageRegisters[stages[s]].Hi), 0, RegisterUse.CodeAddressHi, (byte)s);
        }
        var userDataRegisters = new HashSet<(RegisterSpace, ushort)>();
        foreach (AmdShader shader in shaders)
        {
            foreach (UserDataSlot slot in shader.UserData)
            {
                for (int k = 0; k < slot.Count; k++)
                    userDataRegisters.Add((RegisterSpace.Sh, (ushort)(shader.UserDataOffset + slot.FirstSgpr + k)));
            }
        }
        var registers = new List<RegisterEntry>();
        var queue = new List<RegisterEntry>();
        foreach (CapturedRegister r in first.Registers.Values.OrderBy(r => r.Space).ThenBy(r => r.Offset))
        {
            var at = (r.Space, (ushort)r.Offset);
            // A compute pipeline's state is the COMPUTE_ registers; the rest of the stream (a graphics queue's state, or
            // RADV's own dispatches before a draw) is not this pipeline's.
            if (r.Name.StartsWith("COMPUTE_", StringComparison.Ordinal) != compute && !r.FromPreamble)
                continue;
            if (codeRegisters.TryGetValue(at, out RegisterEntry code))
            {
                // RADV keeps its code in its 32-bit window, so the high address byte its preamble wrote is that window's.
                if (code.Use == RegisterUse.CodeAddressHi && (r.Value & 0xFF) != (Address32High >> 8 & 0xFF))
                    throw new FormatException($"{name}: {r.Name} is {r.Value:x8}: RADV's 32-bit window is not at {Address32High:x8}_00000000");
                registers.Add(code);
                codeRegisters.Remove(at);
                continue;
            }
            bool differs = !second.Registers.TryGetValue((r.Space, r.Offset), out CapturedRegister other) || other.Value != r.Value || other.FromPreamble != r.FromPreamble;
            bool runtime = RuntimeName().IsMatch(r.Name);
            if (differs && !runtime)
                throw new FormatException($"{name}: {r.Name} ({r.Space}+0x{r.Offset:x}) differs between the captures ({r.Value:x8}, {other?.Value:x8}) but is not a runtime register");
            if (r.FromPreamble)
            {
                queue.Add(new RegisterEntry(r.Space, (ushort)r.Offset, r.Value, runtime ? RegisterUse.Runtime : RegisterUse.Static));
            }
            else if (!userDataRegisters.Contains(at))
            {
                if (r.Name.Contains("USER_DATA_", StringComparison.Ordinal))
                    throw new FormatException($"{name}: RADV wrote {r.Name}, which no user-data slot of the pipeline's shaders names");
                registers.Add(new RegisterEntry(r.Space, (ushort)r.Offset, r.Value, runtime ? RegisterUse.Runtime : RegisterUse.Static));
            }
        }
        foreach (CapturedRegister r in second.Registers.Values.Where(r => !first.Registers.ContainsKey((r.Space, r.Offset)) && !RuntimeName().IsMatch(r.Name)))
            throw new FormatException($"{name}: only the second capture wrote {r.Name}, which is not a runtime register");
        if (codeRegisters.Count != 0)
            throw new FormatException($"{name}: RADV never wrote {string.Join(", ", codeRegisters.Keys.Select(k => _names.GetValueOrDefault(k, k.ToString())))}");
        AddQueue(manifest.Description.Kind, name, queue);

        var pipeline = new AmdPipeline
        {
            Key = manifest.Description.Key,
            Name = name,
            Kind = manifest.Description.Kind,
            Description = manifest.Description.Canonical(),
            Shaders = shaders,
            Registers = registers,
            SetLayouts = record.SetLayouts,
            WorkOpcode = first.Opcode,
            WorkInitiator = first.Body[^1],
        };
        if (_pipelines.Any(p => p.Key.Equals(pipeline.Key)))
            throw new FormatException($"{name}: the same pipeline as {_pipelines.First(p => p.Key.Equals(pipeline.Key)).Name}");
        _pipelines.Add(pipeline);
    }

    public PipelineBundle Bundle(string target, string producer) => new PipelineBundle
    {
        Target = target,
        Producer = producer,
        Address32High = Address32High,
        Queues = _queues.OrderBy(q => q.Key).Select(q => new QueueState(q.Key, q.Value.Registers)).ToArray(),
        RegisterNames = _names,
        Pipelines = _pipelines.OrderBy(p => p.Key).ToArray(),
    };

    /// <summary>
    /// The high half of RADV's 32-bit address window (<c>radeon_info.address32_hi</c>, from libdrm's
    /// <c>amdgpu_query_sw_info()</c>; the same under the drm-shim as under the kernel driver): a shader builds a 64-bit
    /// address from a 32-bit user SGPR with it (<c>s_movk_i32 0x8000</c>), so it is part of the code. Checked against
    /// the PGM_HI byte RADV's preamble writes.
    /// </summary>
    private const uint Address32High = 0xFFFF8000;

    private void AddQueue(PipelineKind kind, string name, List<RegisterEntry> registers)
    {
        if (!_queues.TryGetValue(kind, out var known))
        {
            _queues[kind] = (name, registers);
            return;
        }
        // The same queue, the same preamble: a difference outside the runtime registers would make the bundle's one queue state wrong for some pipeline.
        var a = known.Registers.Where(r => r.Use == RegisterUse.Static).ToHashSet();
        var b = registers.Where(r => r.Use == RegisterUse.Static).ToHashSet();
        if (!a.SetEquals(b))
        {
            RegisterEntry diff = a.Except(b).Concat(b.Except(a)).First();
            throw new FormatException($"{name}: the {kind} queue's preamble differs from {known.From}'s at {_names.GetValueOrDefault((diff.Space, diff.Offset))}");
        }
    }

    private ushort Offset(string registerName)
    {
        var found = _names.Where(n => n.Value == registerName).Select(n => n.Key).ToArray();
        if (found.Length != 1)
            throw new FormatException($"the captures name {registerName} {found.Length} times, not once");
        if (found[0].Item1 != RegisterSpace.Sh)
            throw new FormatException($"{registerName} is not an SH register");
        return found[0].Item2;
    }

    /// <summary>The shader's user SGPRs, from RADV's locations, each checked against the value the stream gave it.</summary>
    private IReadOnlyList<UserDataSlot> UserData(string name, RadvBinary binary, HardwareStage stage, ushort userData, CapturedWork first, CapturedWork second)
    {
        var slots = new List<UserDataSlot>();
        foreach (RadvUserData set in binary.DescriptorSets)
        {
            if (set.Count != 1)
                throw new FormatException($"{name}: descriptor set {set.Index} in {set.Count} SGPRs");
            slots.Add(new UserDataSlot((byte)set.Sgpr, 1, UserDataKind.DescriptorSet, (uint)set.Index));
        }
        bool vertex = stage == HardwareStage.Gs, compute = stage == HardwareStage.Compute;
        foreach (RadvUserData data in binary.ShaderData)
        {
            int index = data.Index;
            if (index == layout["ud.scratch_ring_offsets"] && data.Count == 2)
            {
                // A merged (NGG) shader takes the ring table in system SGPRs s[0:1], from SPI_SHADER_PGM_LO/HI_GS,
                // which RADV writes in its preamble (radv_emit_graphics_shader_pointers()): queue state, not user data.
                if (!vertex)
                    slots.Add(new UserDataSlot((byte)data.Sgpr, 2, UserDataKind.RingTableAddress, 0));
            }
            else if (index == layout["ud.push_constants"] && data.Count == 1)
            {
                slots.Add(new UserDataSlot((byte)data.Sgpr, 1, UserDataKind.PushConstantsAddress, 0));
            }
            else if (index == layout["ud.inline_push_constants"])
            {
                // One SGPR per set bit of the mask, in bit order: runs of consecutive dwords become one slot each.
                int[] dwords = Enumerable.Range(0, 64).Where(b => (binary.InlinePushConstantMask >> b & 1) != 0).ToArray();
                if (dwords.Length != data.Count)
                    throw new FormatException($"{name}: {data.Count} SGPRs of inline push constants for a mask of {dwords.Length}");
                int start = 0;
                for (int k = 1; k <= dwords.Length; k++)
                {
                    if (k == dwords.Length || dwords[k] != dwords[k - 1] + 1)
                    {
                        slots.Add(new UserDataSlot((byte)(data.Sgpr + start), (byte)(k - start), UserDataKind.PushConstants, (uint)dwords[start]));
                        start = k;
                    }
                }
            }
            else if ((index == layout["ud.ngg_state"] || index == layout["ud.ngg_lds_layout"]) && vertex || index == layout["ud.ps_state"] && stage == HardwareStage.Ps)
            {
                for (int k = 0; k < data.Count; k++)
                    slots.Add(new UserDataSlot((byte)(data.Sgpr + k), 1, UserDataKind.Constant, Constant(data.Sgpr + k)));
            }
            else if (vertex && index == layout["ud.vs_vertex_buffers"] && data.Count == 1)
            {
                slots.Add(new UserDataSlot((byte)data.Sgpr, 1, UserDataKind.VertexBufferTable, 0));
            }
            else if (vertex && index == layout["ud.vs_base_vertex_start_instance"])
            {
                var kinds = new List<UserDataKind> { UserDataKind.BaseVertex };
                if (binary.NeedsDrawId)
                    kinds.Add(UserDataKind.DrawId);
                if (binary.NeedsBaseInstance)
                    kinds.Add(UserDataKind.StartInstance);
                if (kinds.Count != data.Count)
                    throw new FormatException($"{name}: {data.Count} SGPRs for {string.Join(", ", kinds)}");
                for (int k = 0; k < kinds.Count; k++)
                    slots.Add(new UserDataSlot((byte)(data.Sgpr + k), 1, kinds[k], 0));
            }
            else if (compute && index == layout["ud.cs_grid_size"] && data.Count == 3)
            {
                slots.Add(new UserDataSlot((byte)data.Sgpr, 3, UserDataKind.GridSize, 0));
            }
            else
            {
                throw new FormatException($"{name}: {stage} user data of RADV's kind {index} in {data.Count} SGPRs, which the format cannot describe");
            }
        }
        slots.Sort((a, b) => a.FirstSgpr.CompareTo(b.FirstSgpr));
        for (int k = 1; k < slots.Count; k++)
        {
            if (slots[k].FirstSgpr < slots[k - 1].FirstSgpr + slots[k - 1].Count)
                throw new FormatException($"{name}: {stage}'s user-data slots overlap at SGPR {slots[k].FirstSgpr}: {string.Join(", ", slots)}");
        }
        foreach (UserDataSlot slot in slots)
        {
            // The ring table's pointer is queue state, which RADV's preamble writes (radv_emit_graphics_shader_pointers()).
            if (slot.Kind == UserDataKind.RingTableAddress)
            {
                if (!first.Registers.ContainsKey((RegisterSpace.Sh, (uint)(userData + slot.FirstSgpr))))
                    throw new FormatException($"{name}: nothing wrote {stage}'s ring table pointer");
                continue;
            }
            for (int k = 0; k < slot.Count; k++)
            {
                uint value = Value(slot.FirstSgpr + k, first);
                if (slot.Kind == UserDataKind.PushConstants && value != RadvSession.PushMarker + slot.Argument + (uint)k)
                    throw new FormatException($"{name}: {stage}'s user SGPR {slot.FirstSgpr + k} holds {value:x8}, not push-constant dword {slot.Argument + k}'s marker");
                if (slot.Kind == UserDataKind.DescriptorSet && value == 0)
                    throw new FormatException($"{name}: {stage}'s user SGPR {slot.FirstSgpr} holds no descriptor set");
            }
        }
        return slots;

        uint Value(int sgpr, CapturedWork work) =>
            work.Registers.TryGetValue((RegisterSpace.Sh, (uint)(userData + sgpr)), out CapturedRegister r) && !r.FromPreamble
                ? r.Value
                : throw new FormatException($"{name}: the command buffer never wrote {stage}'s user SGPR {sgpr}");

        uint Constant(int sgpr)
        {
            uint a = Value(sgpr, first), b = Value(sgpr, second);
            if (a != b)
                throw new FormatException($"{name}: {stage}'s state word in user SGPR {sgpr} differs between the captures ({a:x8}, {b:x8})");
            return a;
        }
    }

    /// <summary>The binary's register counts and code size against VK_KHR_pipeline_executable_properties' statistics, which do not depend on the layout probe.</summary>
    private void CheckStatistics(string name, CaptureRecord record, uint api, RadvBinary binary)
    {
        RadvExecutable executable = record.Executables.SingleOrDefault(e => (e.Stages & api) != 0)
            ?? throw new FormatException($"{name}: no executable statistics for stage {api:x}");
        void Expect(string statistic, long value)
        {
            if (!executable.Statistics.TryGetValue(statistic, out ulong reported))
                throw new FormatException($"{name}: RADV reports no '{statistic}' statistic (it has {string.Join(", ", executable.Statistics.Keys)})");
            if ((long)reported != value)
                throw new FormatException($"{name}: the binary says {statistic} {value}, the statistics {reported}");
        }
        Expect("VGPRs", binary.Vgprs);
        Expect("Code size", binary.ExecutableBytes);
        Expect("LDS size", binary.LdsBytes);
        Expect("Scratch size", binary.ScratchBytesPerWave);
        if (executable.SubgroupSize != (uint)binary.WaveSize)
            throw new FormatException($"{name}: the binary says wave {binary.WaveSize}, the executable subgroup size {executable.SubgroupSize}");
    }
}
