using System.Text;

namespace CDBurner10.Core.Utilities;

/// <summary>
/// Formats unhandled exception details and builds pre-filled GitHub issue URLs
/// with automatic truncation so long stack traces stay within browser/GitHub URL limits.
/// </summary>
public static class CrashReportBuilder
{
    public const string GitHubNewIssueUrl = "https://github.com/Stevekk11/CDBurner10/issues/new";

    public static string FormatExceptionDetails(
        Exception exception,
        string appVersion,
        string osVersion,
        bool isPortable,
        DateTimeOffset? timestampUtc = null)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var ts = (timestampUtc ?? DateTimeOffset.UtcNow).ToString("yyyy-MM-ddTHH:mm:ssZ");
        string mode = isPortable ? "Portable" : "Installed";

        var sb = new StringBuilder();
        sb.AppendLine($"CDBurner10 Version: v{appVersion} ({mode})");
        sb.AppendLine($"OS: {osVersion}");
        sb.AppendLine($"Time (UTC): {ts}");
        sb.AppendLine($"Exception: {exception.GetType().FullName}");
        sb.AppendLine($"Message: {exception.Message}");
        sb.AppendLine();
        sb.AppendLine("Stack Trace:");
        sb.Append(exception.ToString());
        return sb.ToString();
    }

    public static string BuildGitHubIssueTitle(Exception exception, string titlePrefix = "Crash")
    {
        ArgumentNullException.ThrowIfNull(exception);

        string prefix = string.IsNullOrWhiteSpace(titlePrefix) ? "Crash" : titlePrefix.Trim();
        string typeName = exception.GetType().Name;
        string rawMessage = (exception.Message ?? string.Empty)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace('\t', ' ')
            .Trim();

        const int maxMsgLen = 100;
        if (rawMessage.Length > maxMsgLen)
            rawMessage = rawMessage[..maxMsgLen].TrimEnd() + "...";

        string sep = prefix.EndsWith(']') ? " " : ": ";
        return string.IsNullOrEmpty(rawMessage)
            ? $"{prefix}{sep}{typeName}"
            : $"{prefix}{sep}{typeName}: {rawMessage}";
    }

    public static string BuildGitHubIssueUrl(
        Exception exception,
        string appVersion,
        string osVersion,
        bool isPortable,
        int maxUrlLength = 7500,
        DateTimeOffset? timestampUtc = null,
        string titlePrefix = "Crash",
        string? contextNote = null)
    {
        ArgumentNullException.ThrowIfNull(exception);

        string title = BuildGitHubIssueTitle(exception, titlePrefix);
        string details = FormatExceptionDetails(exception, appVersion, osVersion, isPortable, timestampUtc);
        if (!string.IsNullOrWhiteSpace(contextNote))
        {
            details = contextNote.Trim() + Environment.NewLine + Environment.NewLine + details;
        }

        string BuildBody(string content) =>
            $"### Description\n" +
            $"*(Optional: briefly describe what you were doing when this happened.)*\n\n" +
            $"### Error Details & Stack Trace\n" +
            $"```text\n{content}\n```\n";

        string encodedTitle = Uri.EscapeDataString(title);
        string prefix = $"{GitHubNewIssueUrl}?title={encodedTitle}&body=";
        string fullUrl = prefix + Uri.EscapeDataString(BuildBody(details));

        if (fullUrl.Length <= maxUrlLength)
            return fullUrl;

        const string truncationNotice = "\n... (truncated to fit URL length — full details copied to clipboard)";
        int maxEncodedBody = Math.Max(128, maxUrlLength - prefix.Length);

        int lo = 0;
        int hi = details.Length;
        string bestBody = BuildBody(truncationNotice.TrimStart());

        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            string candidateBody = BuildBody(details[..mid].TrimEnd() + truncationNotice);
            string encoded = Uri.EscapeDataString(candidateBody);
            if (encoded.Length <= maxEncodedBody)
            {
                bestBody = candidateBody;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return prefix + Uri.EscapeDataString(bestBody);
    }
}
