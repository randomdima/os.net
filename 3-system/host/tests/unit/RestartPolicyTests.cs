using OsNet.Host;

namespace OsNet.Kernel.HostTests;

public sealed class RestartPolicyTests
{
    [Fact]
    public void GivesUpAtTheLimitWithinTheWindow()
    {
        var policy = new RestartPolicy(maxFailures: 3, windowMilliseconds: 1000);
        Assert.True(policy.RecordFailure(0));
        Assert.True(policy.RecordFailure(500));
        Assert.False(policy.RecordFailure(999));
    }

    [Fact]
    public void FailuresOutsideTheWindowAreForgotten()
    {
        var policy = new RestartPolicy(maxFailures: 2, windowMilliseconds: 1000);
        Assert.True(policy.RecordFailure(0));
        Assert.True(policy.RecordFailure(1000));
        Assert.True(policy.RecordFailure(2500));
        Assert.False(policy.RecordFailure(3000));
    }
}
