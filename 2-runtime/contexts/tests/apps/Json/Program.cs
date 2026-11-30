using System.Text.Json;

namespace OsNet.Apps.Json
{
    /// <summary>
    /// Round-trips an object of its own type through System.Text.Json's default options. Their metadata cache, in the
    /// shared context, then holds the app's type: unless the host clears it when the app ends, the app stays loaded.
    /// </summary>
    public static class Program
    {
        public static int Main()
        {
            string json = JsonSerializer.Serialize(new Release { Name = "os.net", Version = 11 });
            Release back = JsonSerializer.Deserialize<Release>(json);
            Console.WriteLine($"json: {json}");
            return back is { Name: "os.net", Version: 11 } ? 0 : 1;
        }

        public sealed class Release
        {
            public string Name { get; set; }
            public int Version { get; set; }
        }
    }
}
