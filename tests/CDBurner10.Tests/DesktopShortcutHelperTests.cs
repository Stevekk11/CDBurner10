using CDBurner10.Core.Utilities;

namespace CDBurner10.Tests;

public sealed class DesktopShortcutHelperTests
{
    [Theory]
    [InlineData("isoeditor", "/oie")]
    [InlineData("data", "/od")]
    [InlineData("audio", "/oa")]
    [InlineData("iso", "/oi")]
    [InlineData("video", "/ov")]
    [InlineData("copy", "/oc")]
    [InlineData("mp4", "/omp4")]
    [InlineData("erase", "/oe")]
    [InlineData("finalize", "/of")]
    [InlineData("convert", "/tool:convert")]
    [InlineData("cover", "/tool:cover")]
    public void GetLaunchArgumentForRoute_ReturnsExpectedSwitch(string route, string expectedArg)
    {
        Assert.Equal(expectedArg, DesktopShortcutHelper.GetLaunchArgumentForRoute(route));
    }

    [Theory]
    [InlineData("/oie", "isoeditor")]
    [InlineData("/ISOEDITOR", "isoeditor")]
    [InlineData("/tool:isoeditor", "isoeditor")]
    [InlineData("--tool=convert", "convert")]
    [InlineData("/od+update", "data")]
    [InlineData("/oa", "audio")]
    [InlineData("/oi", "iso")]
    [InlineData("/omp4", "mp4")]
    [InlineData("/of", "finalize")]
    public void TryResolveRouteFromLaunchArg_ResolvesToolRoutes(string arg, string expectedRoute)
    {
        Assert.True(DesktopShortcutHelper.TryResolveRouteFromLaunchArg(arg, out string route));
        Assert.Equal(expectedRoute, route);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("C:\\Temp\\disc.iso")]
    [InlineData("/tool:")]
    [InlineData("--tool=")]
    [InlineData("/unknown")]
    public void TryResolveRouteFromLaunchArg_ReturnsFalseForNonToolArgs(string? arg)
    {
        Assert.False(DesktopShortcutHelper.TryResolveRouteFromLaunchArg(arg, out _));
    }

    [Fact]
    public void BuildDesktopShortcutPath_SanitizesNameAndBuildsLnkPath()
    {
        string path = DesktopShortcutHelper.BuildDesktopShortcutPath("ISO Editor", "/tmp/desktop");
        Assert.Equal(Path.Combine("/tmp/desktop", "CDBurner10 - ISO Editor.lnk"), path);

        string safe = DesktopShortcutHelper.SanitizeShortcutName("Disc / Drive: Info");
        Assert.DoesNotContain('/', safe);
    }
}
