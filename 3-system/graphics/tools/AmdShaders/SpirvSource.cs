using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

namespace OsNet.Tools.AmdShaders;

/// <summary>
/// The SPIR-V the image's apps carry: the uint[] fields of each assembly's Shaders class (common/build/shaders.targets
/// writes them), read from the very assemblies the image holds, so a pipeline is compiled from the words its app passes.
/// </summary>
/// <remarks>The assemblies are loaded for reflection in a context of their own and never run; a field's static
/// initialiser is the class's only code that executes.</remarks>
internal sealed class SpirvSource(IReadOnlyList<string> assemblies)
{
    private readonly AssemblyLoadContext _context = new AssemblyLoadContext("amd-shaders sources", isCollectible: true);
    private readonly Dictionary<string, Assembly> _loaded = [];

    public uint[] Get(string assemblyName, string field)
    {
        if (!_loaded.TryGetValue(assemblyName, out Assembly assembly))
        {
            string path = assemblies.FirstOrDefault(a => Path.GetFileNameWithoutExtension(a) == assemblyName)
                ?? throw new FormatException($"no assembly {assemblyName} among the sources given ({string.Join(", ", assemblies.Select(Path.GetFileName))})");
            assembly = _context.LoadFromAssemblyPath(Path.GetFullPath(path));
            _loaded[assemblyName] = assembly;
        }
        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            // Types whose dependencies are not beside the assembly; the Shaders class has none.
            types = e.Types.Where(t => t != null).ToArray();
        }
        Type[] classes = types.Where(t => t.Name == "Shaders" && t.IsAbstract && t.IsSealed).ToArray();
        if (classes.Length != 1)
            throw new FormatException($"{assemblyName} has {classes.Length} Shaders classes, not one");
        FieldInfo info = classes[0].GetField(field, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new FormatException($"{classes[0].FullName} has no field {field}");
        if (info.GetValue(null) is not uint[] words || words.Length < 5 || words[0] != 0x07230203)
            throw new FormatException($"{classes[0].FullName}.{field} is not SPIR-V");
        return words;
    }
}
