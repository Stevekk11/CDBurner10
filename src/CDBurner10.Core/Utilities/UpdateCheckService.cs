using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;

namespace CDBurner10.Core.Utilities;

public sealed record UpdateCheckResult(
    bool IsUpdateAvailable,
    string CurrentVersion,
    string LatestVersion,
    string ReleaseUrl,
    string? ReleaseName = null);

/// <summary>
/// Checks GitHub Releases (read-only, no telemetry) for a newer version of CDBurner10.
/// </summary>
public static class UpdateCheckService
{
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/Stevekk11/CDBurner10/releases/latest";
    public const string ReleasesPageUrl = "https://github.com/Stevekk11/CDBurner10/releases/latest";

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(6)
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("CDBurner10", "10.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    public static Version GetCurrentVersion()
    {
        var ver = Assembly.GetEntryAssembly()?.GetName().Version
                  ?? typeof(UpdateCheckService).Assembly.GetName().Version
                  ?? new Version(10, 0, 0, 0);
        return NormalizeVersion(ver);
    }

    public static string FormatShortVersion(Version version) =>
        $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";

    public static bool TryParseReleaseVersion(string? tagOrVersion, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(tagOrVersion))
            return false;

        string trimmed = tagOrVersion.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
            trimmed = trimmed[1..];

        // Ignore unrelated tags such as "upscaler-v10.6.3"
        if (trimmed.Length == 0 || !char.IsAsciiDigit(trimmed[0]))
            return false;

        int suffixIdx = trimmed.IndexOfAny(['-', '+']);
        if (suffixIdx >= 0)
            trimmed = trimmed[..suffixIdx];

        if (!Version.TryParse(trimmed, out var parsed) || parsed is null)
            return false;

        version = NormalizeVersion(parsed);
        return true;
    }

    public static bool IsNewerVersion(Version current, Version candidate) =>
        NormalizeVersion(candidate) > NormalizeVersion(current);

    public static async Task<UpdateCheckResult?> CheckForUpdatesAsync(
        Version? currentVersionOverride = null,
        CancellationToken ct = default)
    {
        try
        {
            using var response = await Http.GetAsync(LatestReleaseApiUrl, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            var root = doc.RootElement;

            if (root.TryGetProperty("draft", out var draftProp) && draftProp.ValueKind == JsonValueKind.True)
                return null;
            if (root.TryGetProperty("prerelease", out var preProp) && preProp.ValueKind == JsonValueKind.True)
                return null;

            string? tagName = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() : null;
            if (!TryParseReleaseVersion(tagName, out var latestVer))
                return null;

            var currentVer = NormalizeVersion(currentVersionOverride ?? GetCurrentVersion());
            bool available = IsNewerVersion(currentVer, latestVer);

            string releaseUrl = ReleasesPageUrl;
            if (root.TryGetProperty("html_url", out var urlProp) &&
                urlProp.GetString() is string rawUrl &&
                Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) &&
                uri.Scheme == Uri.UriSchemeHttps &&
                uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
            {
                releaseUrl = uri.ToString();
            }

            string? releaseName = root.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;

            return new UpdateCheckResult(
                available,
                FormatShortVersion(currentVer),
                FormatShortVersion(latestVer),
                releaseUrl,
                releaseName);
        }
        catch
        {
            return null;
        }
    }

    private static Version NormalizeVersion(Version v) =>
        new(
            Math.Max(0, v.Major),
            Math.Max(0, v.Minor),
            Math.Max(0, v.Build),
            Math.Max(0, v.Revision));
}
