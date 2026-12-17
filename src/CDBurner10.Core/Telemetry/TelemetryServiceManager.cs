using CDBurner10.Core.Settings;

namespace CDBurner10.Core.Telemetry;

public sealed class TelemetryServiceManager : ITelemetryService
{
    private readonly object _syncLock = new();
    private readonly SettingsService _settingsService;
    private readonly TelemetryConfig _config;
    private readonly Func<TelemetryConfig, string, ITelemetryService>? _serviceFactory;
    private ITelemetryService _current = NoOpTelemetryService.Instance;

    public ITelemetryService Current => Volatile.Read(ref _current);

    public bool IsEnabled => Current.IsEnabled;

#if ENABLE_TELEMETRY
    public bool IsConfigured => _config.IsConfigured;
#else
    public bool IsConfigured => false;
#endif

    public TelemetryServiceManager(SettingsService settingsService)
        : this(settingsService, TelemetryConfigLoader.Load(), serviceFactory: null)
    {
    }

    internal TelemetryServiceManager(
        SettingsService settingsService,
        TelemetryConfig config,
        Func<TelemetryConfig, string, ITelemetryService>? serviceFactory = null)
    {
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _serviceFactory = serviceFactory;
        SyncFromSettings();
    }

    public void SyncFromSettings()
    {
        lock (_syncLock)
        {
            var settings = _settingsService.Current;
            if (!settings.TelemetryEnabled)
            {
                DropActiveServiceLocked();
                return;
            }

            bool idUpdated = false;
            if (!Guid.TryParse(settings.TelemetryAnonymousId, out _))
            {
                settings.TelemetryAnonymousId = Guid.NewGuid().ToString("D");
                idUpdated = true;
            }

            if (idUpdated)
            {
                try
                {
                    _settingsService.Save();
                }
                catch
                {
                    // Best-effort save when normalizing missing ID on startup.
                }
            }

            ActivateServiceLocked(settings.TelemetryAnonymousId);
        }
    }

    public void SetEnabled(bool enabled)
    {
        lock (_syncLock)
        {
            var settings = _settingsService.Current;
            if (enabled)
            {
                settings.TelemetryEnabled = true;
                if (!Guid.TryParse(settings.TelemetryAnonymousId, out _))
                {
                    settings.TelemetryAnonymousId = Guid.NewGuid().ToString("D");
                }

                _settingsService.Save();
                ActivateServiceLocked(settings.TelemetryAnonymousId);
            }
            else
            {
                settings.TelemetryEnabled = false;
                settings.TelemetryAnonymousId = string.Empty;
                _settingsService.Save();
                DropActiveServiceLocked();
            }
        }
    }

    public string ResetAnonymousId()
    {
        lock (_syncLock)
        {
            var settings = _settingsService.Current;
            if (!settings.TelemetryEnabled)
            {
                return string.Empty;
            }

            var newId = Guid.NewGuid().ToString("D");
            settings.TelemetryAnonymousId = newId;
            _settingsService.Save();

#if ENABLE_TELEMETRY
            if (_current is PostHogTelemetryService postHog)
            {
                postHog.UpdateDistinctId(newId);
                return newId;
            }
#endif

            if (!ReferenceEquals(_current, NoOpTelemetryService.Instance))
            {
                DropActiveServiceLocked();
                ActivateServiceLocked(newId);
            }

            return newId;
        }
    }

    public void TrackAppLaunched(TelemetryLaunchInfo info) => Current.TrackAppLaunched(info);

    public void TrackOperationCompleted(TelemetryOperationRecord record) => Current.TrackOperationCompleted(record);

    public void TrackFeatureAction(TelemetryFeatureAction action, string appVersion) =>
        Current.TrackFeatureAction(action, appVersion);

    public async Task FlushAndShutdownAsync(TimeSpan timeout)
    {
        ITelemetryService toShutdown;
        lock (_syncLock)
        {
            toShutdown = _current;
            Volatile.Write(ref _current, NoOpTelemetryService.Instance);
        }

        if (!ReferenceEquals(toShutdown, NoOpTelemetryService.Instance))
        {
            await toShutdown.FlushAndShutdownAsync(timeout).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        lock (_syncLock)
        {
            DropActiveServiceLocked();
        }
    }

    private void ActivateServiceLocked(string distinctId)
    {
#if ENABLE_TELEMETRY
        if (!_config.IsConfigured)
        {
            DropActiveServiceLocked();
            return;
        }

        if (_current is PostHogTelemetryService existing && existing.IsEnabled)
        {
            existing.UpdateDistinctId(distinctId);
            return;
        }

        DropActiveServiceLocked();
        var created = _serviceFactory is not null
            ? _serviceFactory(_config, distinctId)
            : new PostHogTelemetryService(_config, distinctId);
        Volatile.Write(ref _current, created);
#else
        DropActiveServiceLocked();
#endif
    }

    private void DropActiveServiceLocked()
    {
        var previous = _current;
        Volatile.Write(ref _current, NoOpTelemetryService.Instance);

        if (ReferenceEquals(previous, NoOpTelemetryService.Instance))
        {
            return;
        }

#if ENABLE_TELEMETRY
        if (previous is PostHogTelemetryService postHog)
        {
            postHog.DropWithoutFlush();
            return;
        }
#endif

        previous.Dispose();
    }
}
