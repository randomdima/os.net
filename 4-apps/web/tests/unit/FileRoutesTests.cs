using Admin;

namespace OsNet.Apps.Tests;

/// <summary>The admin service's file routes (Remote-Diagnostics-Plan.md A3): which paths a request may name.</summary>
public class FileRoutesTests
{
    [Theory]
    [InlineData("disk/apps/hello.dll", true, "/disk/apps/hello.dll")]
    [InlineData("disk/a", true, "/disk/a")]
    [InlineData("system/osnet.metadata", false, "/system/osnet.metadata")]
    public void PathsAreTheMachinesFromItsRoot(string route, bool writable, string expected)
        => Assert.Equal(expected, FileRoutes.GuestPath(route, writable, out _));

    [Theory]
    [InlineData("disk/../system/x.dll")]
    [InlineData("disk/./x")]
    [InlineData("disk//x")]
    [InlineData("disk/x/")]
    [InlineData("")]
    [InlineData("disk/a\\b")]
    public void PathsThatWalkOrAreEmptyAreRefused(string route)
    {
        Assert.Null(FileRoutes.GuestPath(route, writable: false, out string error));
        Assert.NotNull(error);
    }

    [Theory]
    [InlineData("system/x.dll")]
    [InlineData("disk")]
    [InlineData("diskette/x")]
    public void OnlyTheDisksFilesAreWritten(string route)
    {
        Assert.Null(FileRoutes.GuestPath(route, writable: true, out string error));
        Assert.Contains("only files under /disk/", error);
    }
}
