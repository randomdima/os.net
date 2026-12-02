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

    [Theory]
    [InlineData("watchdog=10 watchdog=off", "10")]
    [InlineData("watchdogs=5 watchdog", null)]
    [InlineData("", null)]
    public void FirstValueReadsAsTheNucleusDoes(string text, string expected)
        => Assert.Equal(expected, KernelCommandLine.FirstValue(text, "watchdog"));

    /// <summary>A reload keeps this boot's watchdog unless the new line sets its own (Remote-Diagnostics-Plan.md A7).</summary>
    [Theory]
    [InlineData("Apps.Start=admin reload.boot=1", "Apps.Start=admin watchdog=10", "Apps.Start=admin reload.boot=1 watchdog=10")]
    [InlineData("Apps.Start=admin reload.boot=1 watchdog=off", "Apps.Start=admin watchdog=10", "Apps.Start=admin reload.boot=1 watchdog=off")]
    [InlineData("watchdog=30 reload.boot=1", "watchdog=10", "watchdog=30 reload.boot=1")]
    [InlineData("Apps.Start=admin reload.boot=2", "Apps.Start=admin reload.boot=1", "Apps.Start=admin reload.boot=2")]
    public void AReloadInheritsTheWatchdog(string newLine, string currentLine, string expected)
        => Assert.Equal(expected, KernelCommandLine.WithInheritedWatchdog(newLine, currentLine));
}
