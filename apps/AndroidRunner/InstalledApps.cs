using System.IO.Compression;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.Loader;

namespace OsNet.AndroidRunner;

/// <summary>
/// The apps the runner has, one folder each under <c>apps/</c> in its external files directory, named as the app's
/// assembly: a portable build as `dotnet NAME.dll` runs it on the desktop. They come by adb push or as a zip opened with
/// the runner; nothing in them is native.
/// </summary>
internal sealed class InstalledApps(string directory)
{
    /// <summary>UiHost.AppDirectoryData: the app's fonts and documents are in its folder, not beside the runner.</summary>
    private const string AppDirectoryData = "OsNet.Ui.AppDirectory";

    private const string RuntimeConfig = ".runtimeconfig.json";

    private static string s_running;

    public string Directory => directory;

    public IReadOnlyList<string> Names
        => System.IO.Directory.Exists(directory)
            ? [.. System.IO.Directory.EnumerateDirectories(directory).Select(Path.GetFileName).Where(n => File.Exists(Path.Combine(directory, n, n + ".dll"))).Order()]
            : [];

    /// <summary>
    /// Unpacks a zip with an app in it (a release zip: the app's folder, at its root or one level down), replacing the app
    /// of the same name; its name. The app is the folder with a <c>NAME.runtimeconfig.json</c>.
    /// </summary>
    /// <exception cref="InvalidDataException">The zip has no .NET app.</exception>
    public string Import(Stream zip)
    {
        string staging = Path.Combine(directory, ".import");    // beside the apps: the move stays on one filesystem
        if (System.IO.Directory.Exists(staging))
            System.IO.Directory.Delete(staging, recursive: true);
        ZipFile.ExtractToDirectory(zip, staging);
        string config = System.IO.Directory.EnumerateFiles(staging, "*" + RuntimeConfig, SearchOption.AllDirectories).FirstOrDefault()
            ?? throw new InvalidDataException($"no .NET app in it: no *{RuntimeConfig}");
        string name = Path.GetFileName(config)[..^RuntimeConfig.Length];
        string target = Path.Combine(directory, name);
        if (System.IO.Directory.Exists(target))
            System.IO.Directory.Delete(target, recursive: true);
        System.IO.Directory.Move(Path.GetDirectoryName(config), target);
        System.IO.Directory.Delete(staging, recursive: true);
        return name;
    }

    /// <summary>
    /// Runs the app's entry point on this thread; its exit code. The runner's own assemblies (the runtime's, Razor's, the
    /// platform's) win over the app's copies; the rest load from the app's folder. One app per process.
    /// </summary>
    public int Run(string name)
    {
        string folder = Path.Combine(directory, name);
        if (Interlocked.CompareExchange(ref s_running, folder, null) is { } running && running != folder)
            throw new InvalidOperationException($"{Path.GetFileName(running)} ran in this process already");
        AppContext.SetData(AppDirectoryData, folder);
        AssemblyLoadContext.Default.Resolving += FromFolder;
        try
        {
            Assembly app = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(folder, name + ".dll"));
            MethodInfo main = app.EntryPoint ?? throw new InvalidDataException($"{name}.dll has no entry point");
            object code = main.Invoke(null, main.GetParameters().Length == 1 ? [Array.Empty<string>()] : []);
            return code is int exit ? exit : 0;
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            ExceptionDispatchInfo.Throw(e.InnerException);
            throw;
        }
        finally
        {
            AssemblyLoadContext.Default.Resolving -= FromFolder;
        }

        Assembly FromFolder(AssemblyLoadContext context, AssemblyName assembly)
        {
            string path = Path.Combine(folder, assembly.Name + ".dll");
            return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
        }
    }
}
