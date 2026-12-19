using System.Text.Json;
using CDBurner10.Core.Utilities;

namespace CDBurner10.Tests;

public sealed class UpdateCheckServiceTests
{
    [Fact]
    public void FindMsiAndPortableAssets_ReturnSeparateAssetsFromSingleRelease()
    {
        const string json = """
            {
              "assets": [
                {
                  "name": "CDBurner10-11.1.0-win-x64.msi",
                  "browser_download_url": "https://github.com/Stevekk11/CDBurner10/releases/download/v11.1.0/CDBurner10-11.1.0-win-x64.msi",
                  "size": 123456
                },
                {
                  "name": "CDBurner10-11.1.0-win-x64-portable.zip",
                  "browser_download_url": "https://github.com/Stevekk11/CDBurner10/releases/download/v11.1.0/CDBurner10-11.1.0-win-x64-portable.zip",
                  "size": 654321
                }
              ]
            }
            """;

        using var doc = JsonDocument.Parse(json);
        var (msiUrl, msiName, msiSize) = UpdateCheckService.FindMsiAsset(doc.RootElement);
        var (zipUrl, zipName, zipSize) = UpdateCheckService.FindPortableZipAsset(doc.RootElement);

        Assert.Equal("https://github.com/Stevekk11/CDBurner10/releases/download/v11.1.0/CDBurner10-11.1.0-win-x64.msi", msiUrl);
        Assert.Equal("CDBurner10-11.1.0-win-x64.msi", msiName);
        Assert.Equal(123456, msiSize);

        Assert.Equal("https://github.com/Stevekk11/CDBurner10/releases/download/v11.1.0/CDBurner10-11.1.0-win-x64-portable.zip", zipUrl);
        Assert.Equal("CDBurner10-11.1.0-win-x64-portable.zip", zipName);
        Assert.Equal(654321, zipSize);
    }

    [Fact]
    public void FindPortableZipAsset_IgnoresNonPortableAndHttpAssets()
    {
        const string json = """
            {
              "assets": [
                {
                  "name": "CDBurner10-11.1.0-win-x64.zip",
                  "browser_download_url": "https://github.com/Stevekk11/CDBurner10/releases/download/v11.1.0/CDBurner10-11.1.0-win-x64.zip",
                  "size": 100
                },
                {
                  "name": "CDBurner10-11.1.0-win-x64-portable.zip",
                  "browser_download_url": "http://example.com/CDBurner10-11.1.0-win-x64-portable.zip",
                  "size": 200
                }
              ]
            }
            """;

        using var doc = JsonDocument.Parse(json);
        var (zipUrl, zipName, zipSize) = UpdateCheckService.FindPortableZipAsset(doc.RootElement);

        Assert.Null(zipUrl);
        Assert.Null(zipName);
        Assert.Null(zipSize);
    }

    [Fact]
    public void GetDownloadsDirectory_ReturnsNonEmptyPath()
    {
        string path = UpdateCheckService.GetDownloadsDirectory();
        Assert.False(string.IsNullOrWhiteSpace(path));
    }

    [Theory]
    [InlineData("v11.1.0", true, "11.1.0")]
    [InlineData("v11.1.0-portable", true, "11.1.0")]
    [InlineData("upscaler-v10.6.3", false, "")]
    public void TryParseReleaseVersion_HandlesExpectedTags(string tag, bool expectedOk, string expectedVersion)
    {
        bool ok = UpdateCheckService.TryParseReleaseVersion(tag, out var parsed);
        Assert.Equal(expectedOk, ok);
        if (expectedOk)
            Assert.Equal(expectedVersion, UpdateCheckService.FormatShortVersion(parsed));
    }

    [Fact]
    public void ParseLatestMatchingRelease_SelectsHighestNonDraftUpscalerRelease()
    {
        const string json = """
            [
              {
                "tag_name": "v12.0.0",
                "name": "CDBurner10 v12.0.0",
                "html_url": "https://github.com/Stevekk11/CDBurner10/releases/tag/v12.0.0",
                "draft": false,
                "prerelease": false,
                "assets": [
                  {
                    "name": "CDBurner10-12.0.0-win-x64.msi",
                    "browser_download_url": "https://github.com/Stevekk11/CDBurner10/releases/download/v12.0.0/CDBurner10-12.0.0-win-x64.msi",
                    "size": 999
                  }
                ]
              },
              {
                "tag_name": "upscaler-v11.5.0",
                "name": "CDBurner10 Upscaler v11.5.0",
                "html_url": "https://github.com/Stevekk11/CDBurner10/releases/tag/upscaler-v11.5.0",
                "draft": false,
                "prerelease": true,
                "assets": []
              },
              {
                "tag_name": "upscaler-v11.2.0",
                "name": "CDBurner10 Upscaler v11.2.0",
                "html_url": "https://github.com/Stevekk11/CDBurner10/releases/tag/upscaler-v11.2.0",
                "draft": false,
                "prerelease": false,
                "assets": [
                  {
                    "name": "CDBurner10-Upscaler-11.2.0-win-x64.msi",
                    "browser_download_url": "https://github.com/Stevekk11/CDBurner10/releases/download/upscaler-v11.2.0/CDBurner10-Upscaler-11.2.0-win-x64.msi",
                    "size": 555
                  }
                ]
              },
              {
                "tag_name": "upscaler-v11.1.0",
                "name": "CDBurner10 Upscaler v11.1.0",
                "html_url": "https://github.com/Stevekk11/CDBurner10/releases/tag/upscaler-v11.1.0",
                "draft": false,
                "prerelease": false,
                "assets": []
              }
            ]
            """;

        using var doc = JsonDocument.Parse(json);
        var result = UpdateCheckService.ParseLatestMatchingRelease(doc.RootElement, "upscaler-v", new Version(11, 1, 0, 0));

        Assert.NotNull(result);
        Assert.True(result.IsUpdateAvailable);
        Assert.Equal("11.1.0", result.CurrentVersion);
        Assert.Equal("11.2.0", result.LatestVersion);
        Assert.Equal("CDBurner10-Upscaler-11.2.0-win-x64.msi", result.InstallerFileName);
        Assert.Equal(555, result.InstallerSizeBytes);
        Assert.Equal("https://github.com/Stevekk11/CDBurner10/releases/tag/upscaler-v11.2.0", result.ReleaseUrl);

        var upToDate = UpdateCheckService.ParseLatestMatchingRelease(doc.RootElement, "upscaler-v", new Version(11, 2, 0, 0));
        Assert.NotNull(upToDate);
        Assert.False(upToDate.IsUpdateAvailable);
    }

    [Fact]
    public void ParseLatestMatchingRelease_ReturnsNullWhenNoPrefixMatches()
    {
        const string json = """
            [
              {
                "tag_name": "v11.1.0",
                "draft": false,
                "prerelease": false,
                "assets": []
              }
            ]
            """;

        using var doc = JsonDocument.Parse(json);
        Assert.Null(UpdateCheckService.ParseLatestMatchingRelease(doc.RootElement, "upscaler-v", new Version(11, 1, 0, 0)));
    }
}
