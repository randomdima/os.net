using System.Globalization;
using System.Linq;
using System.Text;
using OsNet.Drivers.Amd.Shaders;

namespace OsNet.Tools.AmdShaders;

/// <summary>A bundle as text: every pipeline's shaders, user data, registers by Mesa's names, and descriptor layout.</summary>
internal static class Listing
{
    public static string Of(PipelineBundle bundle)
    {
        var s = new StringBuilder();
        void Line(string text) => s.Append(text).Append('\n');
        Line($"bundle {bundle.Major}.{bundle.Minor} for {bundle.Target}: {bundle.Producer}");
        Line($"address32 high 0x{bundle.Address32High:x8}; {bundle.Pipelines.Count} pipelines, {bundle.Pipelines.Sum(p => p.Shaders.Count)} shaders, " +
            $"{bundle.Pipelines.Sum(p => p.Shaders.Sum(x => x.Code.Length))} bytes of code");
        foreach (QueueState queue in bundle.Queues)
        {
            Line("");
            Line($"queue {queue.Queue}: {queue.Registers.Count} registers");
            foreach (RegisterEntry r in queue.Registers)
                Line($"  {Register(bundle, r)}");
        }
        foreach (AmdPipeline p in bundle.Pipelines)
        {
            Line("");
            Line($"pipeline {p.Name} ({p.Kind}) {p.Key}");
            Line($"  work packet 0x{p.WorkOpcode:x2}, initiator 0x{p.WorkInitiator:x8}");
            for (int i = 0; i < p.Shaders.Count; i++)
            {
                AmdShader x = p.Shaders[i];
                Line($"  shader {i}: stage 0x{x.ApiStage:x} as {x.HardwareStage}, wave{x.WaveSize}, {x.Sgprs} SGPRs, {x.Vgprs} VGPRs, LDS {x.LdsBytes}, " +
                    $"scratch {x.ScratchBytesPerWave}, {x.Code.Length} bytes ({x.ExecutableBytes} executable), user data at SH+0x{x.UserDataOffset:x}");
                foreach (UserDataSlot slot in x.UserData)
                    Line($"    s{slot.FirstSgpr}{(slot.Count > 1 ? $"..s{slot.FirstSgpr + slot.Count - 1}" : "")}: {slot.Kind} {slot.Argument.ToString(CultureInfo.InvariantCulture)}" +
                        (slot.Kind == UserDataKind.Constant ? $" (0x{slot.Argument:x8})" : ""));
            }
            foreach (RegisterEntry r in p.Registers)
                Line($"  {Register(bundle, r)}");
            for (int set = 0; set < p.SetLayouts.Count; set++)
            {
                DescriptorSetLayout layout = p.SetLayouts[set];
                Line($"  set {set}: {layout.Size} bytes");
                foreach (DescriptorBindingLayout b in layout.Bindings)
                    Line($"    binding {b.Binding}: type {b.Type} x{b.Count} at {b.Offset}, stride {b.Stride}" +
                        (b.ImageOffset != DescriptorBindingLayout.None ? $", image +{b.ImageOffset}" : "") +
                        (b.SamplerOffset != DescriptorBindingLayout.None ? $", sampler +{b.SamplerOffset}" : "") +
                        (b.ImmutableSamplerWords.Length != 0 ? ", immutable " + string.Join(' ', b.ImmutableSamplerWords.Select(w => w.ToString("x8", CultureInfo.InvariantCulture))) : ""));
            }
        }
        return s.ToString();
    }

    private static string Register(PipelineBundle bundle, RegisterEntry r) =>
        $"{r.Space,-7} 0x{r.Offset:x3} {bundle.NameOf(r),-40} " + r.Use switch
        {
            RegisterUse.Static => $"0x{r.Value:x8}",
            RegisterUse.Runtime => $"runtime (0x{r.Value:x8} in the capture)",
            RegisterUse.CodeAddressLo => $"shader {r.Shader}'s code address bits 8-39",
            _ => $"shader {r.Shader}'s code address bits 40-47",
        };
}
