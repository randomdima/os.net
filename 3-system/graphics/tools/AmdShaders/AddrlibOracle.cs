using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace OsNet.Tools.AmdShaders;

/// <summary>
/// <c>addrlib</c>: addrlib-probe.cpp compiled as Mesa's build compiled addrlib's <c>addrinterface.cpp</c> (the same
/// headers and flags), linked with the build's <c>libaddrlib.a</c> and run; its lines, under a header with the recipe,
/// are the reference table of the backend's port of addrlib (<c>3-system/graphics/tests/unit/AmdAddrlib.txt</c>).
/// </summary>
internal static class AddrlibOracle
{
    public const string Table = "3-system/graphics/tests/unit/AmdAddrlib.txt";

    public static int Run(string mesaBuild, string output, string work)
    {
        mesaBuild = Path.GetFullPath(mesaBuild);
        work = Path.GetFullPath(work ?? Path.Combine(Path.GetTempPath(), "amd-shaders-addrlib"));
        Directory.CreateDirectory(work);
        string library = Path.Combine(mesaBuild, "src/amd/addrlib/libaddrlib.a");
        if (!File.Exists(library))
            throw new InvalidOperationException($"{library} is missing: build Mesa first (dotnet build -t:AmdMesa)");

        using JsonDocument commands = JsonDocument.Parse(File.ReadAllText(Path.Combine(mesaBuild, "compile_commands.json")));
        JsonElement entry = commands.RootElement.EnumerateArray().SingleOrDefault(e => e.GetProperty("file").GetString().EndsWith("/addrlib/src/addrinterface.cpp", StringComparison.Ordinal));
        if (entry.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"{mesaBuild}/compile_commands.json has no addrlib addrinterface.cpp: is it a RADV build?");
        List<string> words = Compiler.ShellWords(entry.GetProperty("command").GetString());
        string version = words.Select(w => w.StartsWith("-DPACKAGE_VERSION=", StringComparison.Ordinal) ? w["-DPACKAGE_VERSION=".Length..].Trim('"') : null)
            .SingleOrDefault(v => v != null) ?? throw new InvalidOperationException("addrinterface.cpp's command defines no PACKAGE_VERSION");
        var arguments = new List<string>();
        for (int i = 1; i < words.Count; i++)
        {
            string word = words[i];
            if (word is "-o" or "-MF" or "-MQ")
                i++;
            else if (word is not ("-c" or "-MD") && !word.EndsWith("addrinterface.cpp", StringComparison.Ordinal))
                arguments.Add(word);
        }
        string probe = Path.Combine(work, "addrlib-probe");
        arguments.Add(Path.Combine(AppContext.BaseDirectory, "addrlib-probe.cpp"));
        arguments.Add(library);
        arguments.Add("-o");
        arguments.Add(probe);
        // Relative paths in Mesa's commands are the build directory's, wherever that directory now is.
        Compiler.Run(words[0], arguments, mesaBuild, null, null);
        var lines = new List<string>();
        Compiler.Run(probe, [], work, null, lines);

        var text = new StringBuilder();
        text.Append($"""
            # addrlib's GFX11 2D surface layouts and element addresses, the oracle of OsNet.Drivers.Amd's Gfx11Surfaces
            # (GPU-Device-Plan.md R10): Mesa {version}'s addrlib, built by dotnet build -t:AmdMesa, asked by
            # 3-system/graphics/tools/AmdShaders/addrlib-probe.cpp. Made once and checked in; to make it again, from the
            # repository's root:
            #   dotnet build/host/AmdShaders/Release/net11.0/amd-shaders.dll addrlib --mesa=build/deps/mesa-{version}-radv --out={Table}
            # surface GB_ADDR_CONFIG MODE BYTES-PER-ELEMENT WIDTHxHEIGHTxLAYERS PIPE-BANK-XOR = PITCH HEIGHT BLOCK-WIDTH
            #   BLOCK-HEIGHT SLICE-BYTES SIZE BASE-ALIGNMENT : X,Y,LAYER=ADDRESS (hex) ...; "= invalid" where
            #   Addr2ComputeSurfaceInfo refuses the surface, ": invalid" where Addr2ComputeSurfaceAddrFromCoord refuses.
            # prefer USAGE BYTES-PER-ELEMENT : WIDTHxHEIGHTxLAYERS=MODE ...: the mode RADV picks for an optimal-tiling image
            #   (Addr2GetPreferredSurfaceSetting as ac_surface.c asks it on an APU, GB_ADDR_CONFIG 0x00000242); USAGE is
            #   Gfx11Surfaces' SurfaceUsage.
            # pipebankxor GB_ADDR_CONFIG MODE : SURFACE-INDEX=XOR ...: Addr2ComputePipeBankXor as ac_surface.c asks it for
            #   a colour image's tile_swizzle.

            """);
        foreach (string line in lines)
            text.Append(line).Append('\n');
        if (output == null)
        {
            Console.Write(text);
        }
        else
        {
            File.WriteAllText(output, text.ToString());
            Console.WriteLine($"amd-shaders: {lines.Count} lines from Mesa {version}'s addrlib in {output}");
        }
        return 0;
    }
}
