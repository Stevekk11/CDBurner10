using System.Diagnostics;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace CDBurner10.Core.Utilities;

public sealed record UpdateCheckResult(
    bool IsUpdateAvailable,
    string CurrentVersion,
    string LatestVersion,
    string ReleaseUrl,
    string? ReleaseName = null,
    string? InstallerDownloadUrl = null,
    string? InstallerFileName = null,
    long? InstallerSizeBytes = null,
    string? PortableDownloadUrl = null,
    string? PortableFileName = null,
    long? PortableSizeBytes = null);

/// <summary>
/// Checks GitHub Releases (read-only, no telemetry) for a newer version of CDBurner10
/// and downloads/launches the Windows Installer (.msi) or downloads the portable ZIP.
/// </summary>
public static class UpdateCheckService
{
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/Stevekk11/CDBurner10/releases/latest";
    public const string ReleasesListApiUrl = "https://api.github.com/repos/Stevekk11/CDBurner10/releases?per_page=100";
    public const string ReleasesPageUrl = "https://github.com/Stevekk11/CDBurner10/releases/latest";
    public const string AllReleasesPageUrl = "https://github.com/Stevekk11/CDBurner10/releases";

    private static readonly HttpClient Http = CreateHttpClient(TimeSpan.FromSeconds(6));
    private static readonly HttpClient DownloadHttp = CreateHttpClient(TimeSpan.FromMinutes(5));

    private static HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var client = new HttpClient
        {
            Timeout = timeout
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
            return BuildUpdateCheckResult(root, latestVer, currentVer, ReleasesPageUrl);
        }
        catch
        {
            return null;
        }
    }

    public static async Task<UpdateCheckResult?> CheckForTagPrefixUpdatesAsync(
        string tagPrefix,
        Version? currentVersionOverride = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(tagPrefix))
            return null;

        try
        {
            using var response = await Http.GetAsync(ReleasesListApiUrl, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            var currentVer = NormalizeVersion(currentVersionOverride ?? GetCurrentVersion());
            return ParseLatestMatchingRelease(doc.RootElement, tagPrefix, currentVer);
        }
        catch
        {
            return null;
        }
    }

    internal static UpdateCheckResult? ParseLatestMatchingRelease(
        JsonElement releasesArray,
        string tagPrefix,
        Version currentVersion)
    {
        if (releasesArray.ValueKind != JsonValueKind.Array || string.IsNullOrWhiteSpace(tagPrefix))
            return null;

        JsonElement? bestRelease = null;
        Version? bestVersion = null;

        foreach (var release in releasesArray.EnumerateArray())
        {
            if (release.TryGetProperty("draft", out var draftProp) && draftProp.ValueKind == JsonValueKind.True)
                continue;
            if (release.TryGetProperty("prerelease", out var preProp) && preProp.ValueKind == JsonValueKind.True)
                continue;

            string? tagName = release.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(tagName) || !tagName.StartsWith(tagPrefix, StringComparison.OrdinalIgnoreCase))
                continue;

            string versionPart = tagName[tagPrefix.Length..];
            if (!TryParseReleaseVersion(versionPart, out var parsedVer))
                continue;

            if (bestVersion is null || parsedVer > bestVersion)
            {
                bestVersion = parsedVer;
                bestRelease = release;
            }
        }

        if (bestRelease is null || bestVersion is null)
            return null;

        return BuildUpdateCheckResult(bestRelease.Value, bestVersion, NormalizeVersion(currentVersion), AllReleasesPageUrl);
    }

    private static UpdateCheckResult BuildUpdateCheckResult(
        JsonElement releaseRoot,
        Version latestVer,
        Version currentVer,
        string fallbackReleaseUrl)
    {
        bool available = IsNewerVersion(currentVer, latestVer);

        string releaseUrl = fallbackReleaseUrl;
        if (releaseRoot.TryGetProperty("html_url", out var urlProp) &&
            urlProp.GetString() is string rawUrl &&
            Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps &&
            uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            releaseUrl = uri.ToString();
        }

        string? releaseName = releaseRoot.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
        var (installerUrl, installerName, installerSize) = FindMsiAsset(releaseRoot);
        var (portableUrl, portableName, portableSize) = FindPortableZipAsset(releaseRoot);

        return new UpdateCheckResult(
            available,
            FormatShortVersion(currentVer),
            FormatShortVersion(latestVer),
            releaseUrl,
            releaseName,
            installerUrl,
            installerName,
            installerSize,
            portableUrl,
            portableName,
            portableSize);
    }

    internal static (string? DownloadUrl, string? FileName, long? SizeBytes) FindMsiAsset(JsonElement releaseRoot)
    {
        if (!releaseRoot.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return (null, null, null);

        (string? Url, string? Name, long? Size)? fallback = null;
        foreach (var asset in assets.EnumerateArray())
        {
            string? name = asset.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
            string? rawUrl = asset.TryGetProperty("browser_download_url", out var urlEl) ? urlEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(name) ||
                !name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) ||
                !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps)
            {
                continue;
            }

            long? size = asset.TryGetProperty("size", out var sizeEl) && sizeEl.TryGetInt64(out long s) ? s : null;
            if (name.Contains("win-x64", StringComparison.OrdinalIgnoreCase))
                return (uri.ToString(), Path.GetFileName(name), size);

            fallback ??= (uri.ToString(), Path.GetFileName(name), size);
        }

        return fallback ?? (null, null, null);
    }

    internal static (string? DownloadUrl, string? FileName, long? SizeBytes) FindPortableZipAsset(JsonElement releaseRoot)
    {
        if (!releaseRoot.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return (null, null, null);

        (string? Url, string? Name, long? Size)? fallback = null;
        foreach (var asset in assets.EnumerateArray())
        {
            string? name = asset.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
            string? rawUrl = asset.TryGetProperty("browser_download_url", out var urlEl) ? urlEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(name) ||
                !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                !name.Contains("portable", StringComparison.OrdinalIgnoreCase) ||
                !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps)
            {
                continue;
            }

            long? size = asset.TryGetProperty("size", out var sizeEl) && sizeEl.TryGetInt64(out long s) ? s : null;
            if (name.Contains("win-x64", StringComparison.OrdinalIgnoreCase))
                return (uri.ToString(), Path.GetFileName(name), size);

            fallback ??= (uri.ToString(), Path.GetFileName(name), size);
        }

        return fallback ?? (null, null, null);
    }

    public static string GetDownloadsDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            nint pathPtr = nint.Zero;
            try
            {
                if (SHGetKnownFolderPath(DownloadsFolderGuid, 0, nint.Zero, out pathPtr) == 0 && pathPtr != nint.Zero)
                {
                    string? path = Marshal.PtrToStringUni(pathPtr);
                    if (!string.IsNullOrWhiteSpace(path))
                        return path;
                }
            }
            catch
            {
                // Fall back to %USERPROFILE%\Downloads
            }
            finally
            {
                if (pathPtr != nint.Zero)
                    Marshal.FreeCoTaskMem(pathPtr);
            }
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
            return Path.Combine(userProfile, "Downloads");

        return Path.GetTempPath();
    }

    public static Task<string> DownloadInstallerAsync(
        string downloadUrl,
        string? fileName = null,
        long? expectedBytes = null,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        string updateDir = Path.Combine(Path.GetTempPath(), "CDBurner10-Update");
        return DownloadAssetAsync(
            downloadUrl,
            updateDir,
            fileName,
            defaultFileName: "CDBurner10-update.msi",
            requiredExtension: ".msi",
            emptyErrorMessage: "Downloaded installer file is empty.",
            expectedBytes,
            progress,
            ct);
    }

    public static Task<string> DownloadPortableZipAsync(
        string downloadUrl,
        string? fileName = null,
        long? expectedBytes = null,
        IProgress<double>? progress = null,
        string? destinationDirectory = null,
        CancellationToken ct = default)
    {
        string targetDir = string.IsNullOrWhiteSpace(destinationDirectory)
            ? GetDownloadsDirectory()
            : destinationDirectory;
        return DownloadAssetAsync(
            downloadUrl,
            targetDir,
            fileName,
            defaultFileName: "CDBurner10-portable.zip",
            requiredExtension: ".zip",
            emptyErrorMessage: "Downloaded portable archive is empty.",
            expectedBytes,
            progress,
            ct);
    }

    private static async Task<string> DownloadAssetAsync(
        string downloadUrl,
        string destinationDirectory,
        string? fileName,
        string defaultFileName,
        string requiredExtension,
        string emptyErrorMessage,
        long? expectedBytes,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Invalid download URL.");

        string safeName = Path.GetFileName(string.IsNullOrWhiteSpace(fileName) ? defaultFileName : fileName);
        if (!safeName.EndsWith(requiredExtension, StringComparison.OrdinalIgnoreCase))
            safeName += requiredExtension;

        Directory.CreateDirectory(destinationDirectory);

        string destPath = Path.Combine(destinationDirectory, safeName);
        string tempPath = destPath + $".{Guid.NewGuid():N}.tmp";

        try
        {
            using var response = await DownloadHttp.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"Download failed (HTTP {(int)response.StatusCode} {response.ReasonPhrase}).");
            }

            long? totalBytes = response.Content.Headers.ContentLength ?? expectedBytes;
            await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                byte[] buffer = new byte[81920];
                long downloaded = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    downloaded += read;
                    if (totalBytes is > 0)
                        progress?.Report(Math.Clamp((double)downloaded / totalBytes.Value * 100.0, 0, 100));
                }

                if (downloaded == 0)
                    throw new InvalidOperationException(emptyErrorMessage);
            }

            File.Move(tempPath, destPath, overwrite: true);
            progress?.Report(100);
            return destPath;
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch
            {
                // Best-effort cleanup
            }
            throw;
        }
    }

    private static readonly Guid DownloadsFolderGuid = new("374DE290-123F-4565-9164-39C4925E467B");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(
        [MarshalAs(UnmanagedType.LPStruct)] Guid rfid,
        uint dwFlags,
        nint hToken,
        out nint ppszPath);

    public static void LaunchInstallerAndScheduleRelaunch(string msiPath, string? relaunchExePath = null)
    {
        if (string.IsNullOrWhiteSpace(msiPath) || !File.Exists(msiPath))
            throw new FileNotFoundException("Downloaded MSI installer was not found.", msiPath);

        string fullMsi = Path.GetFullPath(msiPath);
        string relaunchCmd = !string.IsNullOrWhiteSpace(relaunchExePath) && File.Exists(relaunchExePath)
            ? $" && if exist \"{Path.GetFullPath(relaunchExePath)}\" start \"\" \"{Path.GetFullPath(relaunchExePath)}\""
            : string.Empty;

        // Wait briefly so the running app can exit and release locked files before msiexec upgrades them.
        string cmdArgs = $"/c timeout /t 2 /nobreak >nul && msiexec /i \"{fullMsi}\" /passive{relaunchCmd}";
        Process.Start(new ProcessStartInfo("cmd.exe", cmdArgs)
        {
            UseShellExecute = false,
            CreateNoWindow = true
        });
    }

    private static Version NormalizeVersion(Version v) =>
        new(
            Math.Max(0, v.Major),
            Math.Max(0, v.Minor),
            Math.Max(0, v.Build),
            Math.Max(0, v.Revision));
}
