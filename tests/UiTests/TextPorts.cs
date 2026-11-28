using OsNet.Ui.Layout;

namespace OsNet.Ui.Tests;

internal static class TextPorts
{
    /// <summary>The tests that use <see cref="Vendored"/>: the port, like the engine, belongs to one thread at a time.</summary>
    public const string Collection = "vendored text port";

    /// <summary>The text library over the vendored fonts, shared: loading the fonts once is enough for every test.</summary>
    public static readonly ITextPort Vendored = OsNet.Ui.Text.TextPort.Load(Repository.Path("third_party", "fonts", "liberation"));
}
