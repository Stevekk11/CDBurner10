using System.Text.Json;

namespace CDBurner10.Core.Telemetry;

public sealed record TelemetryConfig(string ProjectToken, Uri HostUri, bool IsConfigured);

public static class TelemetryConfigLoader
{
    public const string DefaultHostUrl = "https://eu.i.posthog.com";
    public const string TokenEnvVar = "CDBURNER10_POSTHOG_TOKEN";
    public const string HostEnvVar = "CDBURNER10_POSTHOG_HOST";

    private sealed class TelemetryConfigRoot
    {
        public PostHogSection? PostHog { get; set; }
    }

    private sealed class PostHogSection
    {
        public string? ProjectToken { get; set; }
        public string? HostUrl { get; set; }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static TelemetryConfig Load(
        string? configPath = null,
        Func<string, string?>? getEnvironmentVariable = null)
    {
        var path = string.IsNullOrWhiteSpace(configPath)
            ? Path.Combine(AppContext.BaseDirectory, "telemetry.config.json")
            : configPath;
        var envGetter = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;

        string projectToken = string.Empty;
        string hostUrl = DefaultHostUrl;

        if (File.Exists(path))
        {
            try
            {
                var json = File.ReadAllText(path);
                var parsed = JsonSerializer.Deserialize<TelemetryConfigRoot>(json, JsonOptions);
                if (parsed?.PostHog is not null)
                {
                    if (!string.IsNullOrWhiteSpace(parsed.PostHog.ProjectToken))
                    {
                        projectToken = parsed.PostHog.ProjectToken.Trim();
                    }

                    if (!string.IsNullOrWhiteSpace(parsed.PostHog.HostUrl))
                    {
                        hostUrl = parsed.PostHog.HostUrl.Trim();
                    }
                }
            }
            catch
            {
                // Ignore malformed config file and fall back cleanly.
            }
        }

        var envToken = envGetter(TokenEnvVar);
        if (!string.IsNullOrWhiteSpace(envToken))
        {
            projectToken = envToken.Trim();
        }

        var envHost = envGetter(HostEnvVar);
        if (!string.IsNullOrWhiteSpace(envHost))
        {
            hostUrl = envHost.Trim();
        }

        bool validHttpsHost =
            Uri.TryCreate(hostUrl, UriKind.Absolute, out var parsedHostUri) &&
            parsedHostUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

        var safeHostUri = validHttpsHost ? parsedHostUri! : new Uri(DefaultHostUrl);
        bool isConfigured = !string.IsNullOrWhiteSpace(projectToken) && validHttpsHost;

        return new TelemetryConfig(
            isConfigured ? projectToken : string.Empty,
            safeHostUri,
            isConfigured);
    }
}
