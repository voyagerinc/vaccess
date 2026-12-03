using Voyager.Shared;
using Xunit;

namespace Voyager.Tests;

public sealed class VoyagerVersionTests
{
    [Theory]
    [InlineData("1.1.0", "1.0.0", true)]
    [InlineData("1.10.0", "1.9.9", true)]   // numeric, not text, comparison
    [InlineData("1.0.0", "1.0.0", false)]
    [InlineData("1.0.0", "1.1.0", false)]   // never downgrade
    [InlineData("v2.0", "1.9.9", true)]
    [InlineData("1.2.3+abc", "1.2.2", true)]
    [InlineData("1.0.0", "", true)]         // unknown installed version counts as older
    [InlineData("garbage", "1.0.0", false)] // an unreadable release is never offered
    public void IsNewer(string candidate, string installed, bool expected) =>
        Assert.Equal(expected, VoyagerVersion.IsNewer(candidate, installed));

    [Fact]
    public void CurrentComesFromTheBuild() =>
        Assert.Matches(@"^\d+\.\d+\.\d+$", VoyagerVersion.Current);
}
