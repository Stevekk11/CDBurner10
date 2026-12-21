using CDBurner10.Core.Utilities;

namespace CDBurner10.Tests;

public sealed class CrashReportBuilderTests
{
    [Fact]
    public void BuildGitHubIssueUrl_IncludesVersionExceptionAndStackTrace()
    {
        Exception captured;
        try
        {
            throw new InvalidOperationException("Boom\nwith newline");
        }
        catch (Exception ex)
        {
            captured = ex;
        }

        string url = CrashReportBuilder.BuildGitHubIssueUrl(
            captured,
            appVersion: "11.1.1",
            osVersion: "Windows 11",
            isPortable: true,
            timestampUtc: new DateTimeOffset(2026, 12, 21, 17, 0, 0, TimeSpan.Zero));

        Assert.StartsWith(CrashReportBuilder.GitHubNewIssueUrl + "?title=", url);

        string decoded = Uri.UnescapeDataString(url);
        Assert.Contains("Crash: InvalidOperationException: Boom with newline", decoded);
        Assert.Contains("CDBurner10 Version: v11.1.1 (Portable)", decoded);
        Assert.Contains("OS: Windows 11", decoded);
        Assert.Contains("InvalidOperationException", decoded);
        Assert.Contains("BuildGitHubIssueUrl_IncludesVersionExceptionAndStackTrace", decoded);
    }

    [Fact]
    public void BuildGitHubIssueUrl_TruncatesLongStackTracesWithinLimit()
    {
        string hugeMessage = new('X', 20_000);
        var ex = new Exception(hugeMessage);

        const int maxLen = 4000;
        string url = CrashReportBuilder.BuildGitHubIssueUrl(
            ex,
            appVersion: "11.1.1",
            osVersion: "Windows 11",
            isPortable: false,
            maxUrlLength: maxLen);

        Assert.True(url.Length <= maxLen, $"Expected URL length <= {maxLen}, got {url.Length}.");
        string decoded = Uri.UnescapeDataString(url);
        Assert.Contains("truncated", decoded, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildGitHubIssueTitle_StripsNewlinesAndCapsLength()
    {
        var ex = new ArgumentException("Line 1\r\nLine 2\t" + new string('a', 150));
        string title = CrashReportBuilder.BuildGitHubIssueTitle(ex);

        Assert.DoesNotContain("\r", title);
        Assert.DoesNotContain("\n", title);
        Assert.EndsWith("...", title);
    }
}
