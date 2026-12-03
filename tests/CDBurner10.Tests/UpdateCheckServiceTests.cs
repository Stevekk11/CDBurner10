using CDBurner10.Core.Utilities;

namespace CDBurner10.Tests;

public sealed class UpdateCheckServiceTests
{
    [Theory]
    [InlineData("v10.7.2", 10, 7, 2, 0)]
    [InlineData("10.7.3.0", 10, 7, 3, 0)]
    [InlineData("v10.9.0-rc1", 10, 9, 0, 0)]
    public void TryParseReleaseVersion_ParsesValidTags(
        string input, int major, int minor, int build, int revision)
    {
        Assert.True(UpdateCheckService.TryParseReleaseVersion(input, out var parsed));
        Assert.Equal(new Version(major, minor, build, revision), parsed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("upscaler-v10.6.3")]
    public void TryParseReleaseVersion_RejectsInvalidOrUnrelatedTags(string? input) =>
        Assert.False(UpdateCheckService.TryParseReleaseVersion(input, out _));

    [Theory]
    [InlineData("10.7.2.0", "10.7.3.0", true)]
    [InlineData("10.7.2.0", "10.7.2.0", false)]
    [InlineData("10.7.2.0", "10.6.9.0", false)]
    public void IsNewerVersion_ComparesCorrectly(string currentStr, string candidateStr, bool expected) =>
        Assert.Equal(expected, UpdateCheckService.IsNewerVersion(Version.Parse(currentStr), Version.Parse(candidateStr)));
}
