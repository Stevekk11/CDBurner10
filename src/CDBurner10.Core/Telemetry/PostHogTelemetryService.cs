#if ENABLE_TELEMETRY
using PostHog;
using PostHog.Api;

namespace CDBurner10.Core.Telemetry;

public sealed class PostHogTelemetryService : ITelemetryService
{
    private static readonly TimeSpan HttpRequestTimeout = TimeSpan.FromSeconds(4);

    private readonly PostHogClient _client;
    private readonly bool _isConfigured;
    private string _distinctId;
    private int _disposed;
    private bool _suppressSend;

    public bool IsConfigured => _isConfigured;
    public bool IsEnabled => _isConfigured && Volatile.Read(ref _disposed) == 0 && !Volatile.Read(ref _suppressSend);

    public PostHogTelemetryService(TelemetryConfig config, string distinctId)
        : this(config, distinctId, httpMessageHandler: null, enableCompression: true, flushInterval: null, flushAt: null)
    {
    }

    internal PostHogTelemetryService(
        TelemetryConfig config,
        string distinctId,
        HttpMessageHandler? httpMessageHandler,
        bool enableCompression = true,
        TimeSpan? flushInterval = null,
        int? flushAt = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        _isConfigured = config.IsConfigured && Guid.TryParse(distinctId, out _);
        _distinctId = _isConfigured ? distinctId : string.Empty;

        var options = new PostHogOptions
        {
            ProjectToken = _isConfigured ? config.ProjectToken : string.Empty,
            HostUrl = config.HostUri,
            Disabled = !_isConfigured,
            CaptureUnhandledExceptions = false,
            IsServer = false,
            MaxRetries = 1,
            InitialRetryDelay = TimeSpan.FromMilliseconds(250),
            MaxRetryDelay = TimeSpan.FromSeconds(1),
            FlushInterval = flushInterval ?? TimeSpan.FromSeconds(10),
            FlushAt = flushAt ?? 20,
            MaxQueueSize = 500,
            EnableCompression = enableCompression,
            BeforeSend = SanitizeEvent
        };

        var factory = new TelemetryHttpClientFactory(HttpRequestTimeout, httpMessageHandler);
        _client = new PostHogClient(options, httpClientFactory: factory);
    }

    internal void UpdateDistinctId(string newDistinctId)
    {
        if (Guid.TryParse(newDistinctId, out _))
        {
            Volatile.Write(ref _distinctId, newDistinctId);
        }
    }

    public void TrackAppLaunched(TelemetryLaunchInfo info)
    {
        if (!IsEnabled || info is null)
        {
            return;
        }

        var distinctId = Volatile.Read(ref _distinctId);
        if (string.IsNullOrEmpty(distinctId))
        {
            return;
        }

        var properties = new Dictionary<string, object>
        {
            ["launch_source"] = TelemetryMappers.ToSnakeCase(info.LaunchSource),
            ["app_version"] = TelemetryMappers.NormalizeAppVersion(info.AppVersion),
            ["os_version"] = string.IsNullOrWhiteSpace(info.OsVersion)
                ? TelemetryMappers.GetSafeOsVersion()
                : TelemetryMappers.NormalizeVersionString(info.OsVersion),
            ["app_locale"] = TelemetryMappers.NormalizeLocale(info.AppLocale),
            ["is_portable"] = info.IsPortable,
            ["$ip"] = null!,
            ["$geoip_disable"] = true
        };

        TryCapture(distinctId, "app_launched", properties);
    }

    public void TrackOperationCompleted(TelemetryOperationRecord record)
    {
        if (!IsEnabled || record is null)
        {
            return;
        }

        var distinctId = Volatile.Read(ref _distinctId);
        if (string.IsNullOrEmpty(distinctId))
        {
            return;
        }

        var properties = new Dictionary<string, object>
        {
            ["surface"] = TelemetryMappers.ToSnakeCase(record.Surface),
            ["operation"] = TelemetryMappers.ToSnakeCase(record.Operation),
            ["outcome"] = TelemetryMappers.ToSnakeCase(record.Outcome),
            ["media_category"] = TelemetryMappers.ToSnakeCase(record.MediaCategory),
            ["media_type"] = TelemetryMappers.ToSnakeCase(record.MediaType),
            ["drive_manufacturer"] = TelemetryMappers.ToSnakeCase(record.DriveManufacturer),
            ["file_system"] = TelemetryMappers.ToSnakeCase(record.FileSystem),
            ["encoder"] = TelemetryMappers.ToSnakeCase(record.Encoder),
            ["duration_seconds"] = Math.Max(0, record.DurationSeconds),
            ["is_verify_enabled"] = record.IsVerifyEnabled,
            ["is_lan_execution"] = record.IsLanExecution,
            ["error_category"] = TelemetryMappers.ToSnakeCase(record.ErrorCategory),
            ["audio_mode"] = TelemetryMappers.ToSnakeCase(record.AudioMode),
            ["failure_stage"] = TelemetryMappers.ToSnakeCase(record.FailureStage),
            ["$ip"] = null!,
            ["$geoip_disable"] = true
        };

        TryCapture(distinctId, "operation_completed", properties);
    }

    public void TrackFeatureAction(TelemetryFeatureAction action, string appVersion)
    {
        if (!IsEnabled)
        {
            return;
        }

        var distinctId = Volatile.Read(ref _distinctId);
        if (string.IsNullOrEmpty(distinctId))
        {
            return;
        }

        var properties = new Dictionary<string, object>
        {
            ["action"] = TelemetryMappers.ToSnakeCase(action),
            ["app_version"] = TelemetryMappers.NormalizeAppVersion(appVersion),
            ["$ip"] = null!,
            ["$geoip_disable"] = true
        };

        TryCapture(distinctId, "feature_action", properties);
    }

    public async Task FlushAndShutdownAsync(TimeSpan timeout)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var effectiveTimeout = timeout <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : timeout;
        var shutdownTask = Task.Run(async () =>
        {
            try
            {
                await _client.FlushAsync().ConfigureAwait(false);
            }
            catch
            {
                // Telemetry failures must never propagate on shutdown.
            }

            try
            {
                await _client.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Telemetry failures must never propagate on shutdown.
            }
        });

        await Task.WhenAny(shutdownTask, Task.Delay(effectiveTimeout)).ConfigureAwait(false);
    }

    internal Task DropWithoutFlushAsync()
    {
        Volatile.Write(ref _suppressSend, true);
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return Task.CompletedTask;
        }

        return Task.Run(async () =>
        {
            try
            {
                await _client.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore disposal errors when dropping client on opt-out.
            }
        });
    }

    internal void DropWithoutFlush() => _ = DropWithoutFlushAsync();

    public void Dispose()
    {
        DropWithoutFlush();
    }

    private void TryCapture(string distinctId, string eventName, Dictionary<string, object> properties)
    {
        try
        {
            _client.Capture(distinctId, eventName, properties, groups: null, flags: null);
        }
        catch
        {
            // Non-blocking and exception-safe: never disrupt application workflows.
        }
    }

    private CapturedEvent? SanitizeEvent(CapturedEvent? evt)
    {
        if (evt is null || Volatile.Read(ref _suppressSend))
        {
            return null;
        }

        evt.Properties["$ip"] = null!;
        evt.Properties["$geoip_disable"] = true;
        return evt;
    }

    private sealed class TelemetryHttpClientFactory : IHttpClientFactory
    {
        private readonly TimeSpan _timeout;
        private readonly HttpMessageHandler? _handler;

        public TelemetryHttpClientFactory(TimeSpan timeout, HttpMessageHandler? handler)
        {
            _timeout = timeout;
            _handler = handler;
        }

        public HttpClient CreateClient(string name)
        {
            var client = _handler is not null
                ? new HttpClient(_handler, disposeHandler: false)
                : new HttpClient();
            client.Timeout = _timeout;
            return client;
        }
    }
}
#endif
