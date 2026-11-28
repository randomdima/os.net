using OsNet.Ui.Layout;

namespace OsNet.Ui.Tests;

internal static class TextPorts
{
    /// <summary>The text library over the vendored fonts, shared: loading the fonts once is enough for every test.</summary>
    public static readonly ITextPort Vendored = OsNet.Ui.Text.TextPort.Load(Repository.Path("third_party", "fonts", "liberation"));
}
