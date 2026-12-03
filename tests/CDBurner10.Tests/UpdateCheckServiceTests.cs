using System.Text.Json;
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

    [Fact]
    public void FindMsiAsset_PrefersWinX64MsiAndIgnoresUnsafeOrNonMsiAssets()
    {
        const string json = """
        {
          "assets": [
            { "name": "CDBurner10-10.8.2-win-x64.msi", "size": 123456, "browser_download_url": "http://insecure.example/bad.msi" },
            { "name": "checksums.txt", "size": 100, "browser_download_url": "https://github.com/Stevekk11/CDBurner10/releases/download/v10.8.2/checksums.txt" },
            { "name": "CDBurner10-10.8.2-win-x64.msi", "size": 98765432, "browser_download_url": "https://github.com/Stevekk11/CDBurner10/releases/download/v10.8.2/CDBurner10-10.8.2-win-x64.msi" }
          ]
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var (url, fileName, size) = UpdateCheckService.FindMsiAsset(doc.RootElement);

        Assert.Equal("https://github.com/Stevekk11/CDBurner10/releases/download/v10.8.2/CDBurner10-10.8.2-win-x64.msi", url);
        Assert.Equal("CDBurner10-10.8.2-win-x64.msi", fileName);
        Assert.Equal(98765432L, size);
    }
}
