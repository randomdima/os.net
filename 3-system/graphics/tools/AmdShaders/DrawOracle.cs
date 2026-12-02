using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using OsNet.Drivers.Amd.Packets;
using OsNet.Drivers.Amd.Shaders;

namespace OsNet.Tools.AmdShaders;

/// <summary>
/// The draws oracle (GPU-Device-Plan.md R10): RADV records the samples' frames (<see cref="FrameScenario.Samples"/>) on
/// the drm-shim, its command streams are replayed, and every draw's register state is written out, each register RADV
/// had set by then with its value: what the AMD backend's state at the same draw must equal
/// (<c>3-system/graphics/tests/unit/AmdDraws.txt</c>).
/// </summary>
/// <remarks>
/// RADV runs with <c>nodcc</c> and <c>nohiz</c>: the backend's images are never compressed, and RADV's would be (DCC on
/// large colour targets, HTILE on depth), which changes the framebuffer registers. Nothing else differs from RADV's
/// defaults.
/// </remarks>
internal static class DrawOracle
{
    private const string Header = """
        # RADV's register state at each draw of GPU-Device-Plan.md R10's sample frames (amd-shaders' FrameScenario.Samples:
        # 640x400, a linear B8G8R8A8 colour target, an optimal D32 depth target for cubes, viewport and scissor whole, push
        # constants 0x5eed0000 + dword), RADV 26.2.6 on the amdgpu drm-shim's phoenix with RADV_DEBUG=nodcc,nohiz (the
        # backend never compresses). Made by dotnet build -t:AmdDraws (common/build/tests.targets: amd-shaders draws).
        # Each draw: "draw FRAME INDEX PACKET COUNT INSTANCES INITIATOR", then "SPACE OFFSET NAME VALUE" per register, in the
        # SET_*_REG windows' offsets. Regenerate when the Mesa pin, a sample's pipeline or the frames change.
        """;

    public static int Run(string mesaBuild, string manifest, string output, string work, IReadOnlyList<string> assemblies)
    {
        mesaBuild = Path.GetFullPath(mesaBuild);
        work = Path.GetFullPath(work ?? Path.Combine(Path.GetTempPath(), "amd-shaders-draws"));
        Directory.CreateDirectory(work);
        string dump = Path.Combine(work, "draws-ibs.txt");
        string mesa = "Mesa " + Compiler.MesaVersionOf(mesaBuild, work);
        Compiler.RunWorker(mesaBuild, "frames", ["--manifest=" + Path.GetFullPath(manifest), "--driver=" + mesa, "--device=" + Compiler.RadvGpu],
            assemblies, dump, "dumpibs,allbos,nocache,nodcc,nohiz");
        var text = new StringBuilder(Header.Replace("\r", "", StringComparison.Ordinal)).Append('\n');
        foreach (Submission submission in IbDump.Read(dump))
            Replay(submission, text);
        File.WriteAllText(output, text.ToString());
        Console.WriteLine($"amd-shaders: {IbDump.Read(dump).Count} frames' draws in {output}");
        return 0;
    }

    /// <summary>The worker, under the drm-shim: records each frame after a marker naming it.</summary>
    public static int Frames(string manifest, string driver, string device, IReadOnlyList<string> assemblies)
    {
        Dictionary<string, ManifestPipeline> pipelines = Manifest.Read(manifest, new SpirvSource(assemblies)).ToDictionary(p => p.Name);
        using var session = new RadvSession(driver, device);
        for (int i = 0; i < FrameScenario.Samples.Length; i++)
        {
            FrameScenario frame = FrameScenario.Samples[i];
            int index = i;
            session.Frame(frame, pipelines, () =>
            {
                Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{Capture.Marker}{index} 0 {frame.Name}"));
                Console.Error.Flush();
            });
        }
        Console.Error.WriteLine(Capture.Marker + "end");
        return 0;
    }

    private static void Replay(Submission submission, StringBuilder text)
    {
        var registers = new SortedDictionary<(RegisterSpace, uint), (string Name, uint Value)>();
        int draws = 0;
        uint instances = 1;
        string frame = submission.Pipeline.Split(' ')[2];
        foreach (IndirectBuffer buffer in submission.Buffers)
            Execute(buffer);

        void Execute(IndirectBuffer buffer)
        {
            List<uint> d = buffer.Dwords;
            int call = 0, i = 0;
            while (i < d.Count)
            {
                uint header = d[i];
                if (header >> 30 == 2 || header == 0xFFFF1000)
                {
                    i++;
                    continue;
                }
                byte opcode = (byte)(header >> 8);
                int count = (int)((header >> 16) & 0x3FFF) + 1;
                int body = i + 1;
                switch (opcode)
                {
                    case Pm4.Opcode.SET_SH_REG:
                    case Pm4.Opcode.SET_SH_REG_INDEX:
                        Set(RegisterSpace.Sh);
                        break;
                    case Pm4.Opcode.SET_CONTEXT_REG:
                    case Pm4.Opcode.SET_CONTEXT_REG_INDEX:
                        Set(RegisterSpace.Context);
                        break;
                    case Pm4.Opcode.SET_UCONFIG_REG:
                    case Pm4.Opcode.SET_UCONFIG_REG_INDEX:
                        Set(RegisterSpace.Uconfig);
                        break;
                    case Pm4.Opcode.INDIRECT_BUFFER when (d[body + 2] & (1u << 20)) == 0:
                        if (call >= buffer.Calls.Count)
                            throw new FormatException($"{frame}: an IB was not dumped (is RADV_DEBUG=allbos set?)");
                        Execute(buffer.Calls[call++].Buffer);
                        break;
                    case Pm4.Opcode.NUM_INSTANCES:
                        instances = d[body];
                        break;
                    case Pm4.Opcode.DRAW_INDEX_AUTO:
                        Draw("DRAW_INDEX_AUTO", d[body], d[body + 1]);
                        break;
                    case Pm4.Opcode.DRAW_INDEX_2:
                        Draw("DRAW_INDEX_2", d[body + 3], d[body + 4]);
                        break;
                    case Pm4.Opcode.DISPATCH_DIRECT:
                        Draw("DISPATCH_DIRECT", d[body] * d[body + 1] * d[body + 2], d[body + 3]);
                        break;
                }
                i = body + count;

                void Set(RegisterSpace space)
                {
                    uint first = d[body] & 0xFFFF;
                    for (int r = 1; r < count; r++)
                        registers[(space, first + (uint)(r - 1))] = (buffer.Names[body + r], d[body + r]);
                }
            }
        }

        void Draw(string packet, uint workCount, uint initiator)
        {
            text.Append(CultureInfo.InvariantCulture, $"draw {frame} {draws++} {packet} {workCount} {instances} 0x{initiator:x8}\n");
            foreach (((RegisterSpace space, uint offset), (string name, uint value)) in registers)
                text.Append(CultureInfo.InvariantCulture, $"{space} 0x{offset:x3} {(name.Length == 0 ? "?" : name)} 0x{value:x8}\n");
        }
    }
}
