using OsNet.Host;

namespace OsNet.Kernel.HostTests;

public sealed class KernelCommandLineTests
{
    private static Dictionary<string, string> Parse(string text)
    {
        var options = new Dictionary<string, string>();
        foreach ((string key, string value) in KernelCommandLine.Parse(text))
            options[key] = value;
        return options;
    }

    [Fact]
    public void FlagsAreTrueAndOptionsKeepTheirValues()
    {
        var options = Parse("test  notiering Shell.MaxFailures=2 empty=");
        Assert.Equal("true", options["test"]);
        Assert.Equal("true", options["notiering"]);
        Assert.Equal("2", options["Shell:MaxFailures"]);
        Assert.Equal("", options["empty"]);
        Assert.Equal(4, options.Count);
    }

    [Fact]
    public void DotsSeparateSectionsUnlessTheNameHasColons()
    {
        var options = Parse("app.OsNet.Tests.Answer=42 Logging:LogLevel:Microsoft.Hosting.Lifetime=Warning");
        Assert.Equal("42", options["app:OsNet:Tests:Answer"]);
        Assert.Equal("Warning", options["Logging:LogLevel:Microsoft.Hosting.Lifetime"]);
    }

    [Fact]
    public void ValuesMayContainEqualsSignsAndNamesMustNotBeEmpty()
    {
        var options = Parse("=orphan key=a=b");
        Assert.Equal("a=b", options["key"]);
        Assert.Single(options);
    }

    [Fact]
    public void LaterOptionsComeLater()
    {
        Assert.Equal(new[] { "a", "b", "a" }, KernelCommandLine.Parse("a=1 b a=2").Select(option => option.Key));
    }
}
