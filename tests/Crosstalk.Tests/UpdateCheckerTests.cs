using Crosstalk.Updates;

namespace Crosstalk.Tests;

public class UpdateCheckerTests
{
    [Theory]
    [InlineData("0.3.0", "0.2.0", true)]
    [InlineData("v1.0", "0.9.9", true)]
    [InlineData("0.2.0", "0.2.0", false)]
    [InlineData("0.1.9", "0.2.0", false)]
    [InlineData("0.3.0-beta", "0.2.0", true)]
    [InlineData("garbage", "0.2.0", false)]
    public void Newer_version_detection(string candidate, string current, bool expected)
    {
        Assert.Equal(expected, UpdateChecker.IsNewer(candidate, current));
    }

    [Fact]
    public void Current_version_is_three_part()
    {
        Assert.Matches(@"^\d+\.\d+\.\d+$", AppVersion.Current);
    }
}
