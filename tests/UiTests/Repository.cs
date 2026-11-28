namespace OsNet.Ui.Tests;

/// <summary>Paths in the repository, found from the test assembly's location (build/bin/...).</summary>
internal static class Repository
{
    public static readonly string Root = FindRoot();

    public static string Path(params string[] parts) => System.IO.Path.Combine([Root, .. parts]);

    private static string FindRoot()
    {
        for (string directory = AppContext.BaseDirectory; directory != null; directory = System.IO.Path.GetDirectoryName(directory))
        {
            if (File.Exists(System.IO.Path.Combine(directory, "UI-Engine-Plan.md")))
                return directory;
        }
        throw new InvalidOperationException("the repository root is not above " + AppContext.BaseDirectory);
    }
}
