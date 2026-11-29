using System.Reflection;
using System.Runtime.ExceptionServices;
using Android.Content;
using OsNet.Ui.App;

namespace OsNet.AndroidHost;

/// <summary>
/// The app this APK packs (the runtime option <see cref="AppData"/>, from `make android APP=...`): its assembly is in the
/// APK; its files, which the engine reads from disk, are assets copied into the app's files directory once per install.
/// </summary>
internal static class PackedApp
{
    private const string AppData = "OsNet.Android.App";
    private const string Stamp = ".installed";

    public static string Name => AppContext.GetData(AppData) as string ?? throw new InvalidOperationException($"the APK names no app ({AppData})");

    /// <summary>Copies the assets (the fonts) where the engine looks for the app's files, when this install has not yet.</summary>
    public static void Prepare(Context context)
    {
        string directory = context.FilesDir!.AbsolutePath;
        string installed = File.GetLastWriteTimeUtc(context.ApplicationInfo!.SourceDir!).Ticks.ToString();
        string stamp = Path.Combine(directory, Stamp);
        if (!File.Exists(stamp) || File.ReadAllText(stamp) != installed)
        {
            foreach (string folder in (string[])["fonts"])
            {
                Directory.CreateDirectory(Path.Combine(directory, folder));
                foreach (string file in context.Assets!.List(folder) ?? [])
                {
                    using Stream asset = context.Assets.Open($"{folder}/{file}");
                    using FileStream copy = File.Create(Path.Combine(directory, folder, file));
                    asset.CopyTo(copy);
                }
            }
            File.WriteAllText(stamp, installed);
        }
        AppContext.SetData(UiHost.AppDirectoryData, directory);
    }

    /// <summary>Runs the app's entry point on this thread; its exit code.</summary>
    public static int Run()
    {
        MethodInfo main = Assembly.Load(Name).EntryPoint ?? throw new InvalidOperationException($"{Name} has no entry point");
        try
        {
            object code = main.Invoke(null, main.GetParameters().Length == 1 ? [Array.Empty<string>()] : []);
            return code is int exit ? exit : 0;
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            ExceptionDispatchInfo.Throw(e.InnerException);
            throw;
        }
    }
}
