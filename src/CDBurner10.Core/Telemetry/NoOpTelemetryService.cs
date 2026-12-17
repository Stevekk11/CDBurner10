namespace CDBurner10.Core.Telemetry;

public sealed class NoOpTelemetryService : ITelemetryService
{
    public static NoOpTelemetryService Instance { get; } = new();

    private NoOpTelemetryService()
    {
    }

    public bool IsEnabled => false;
    public bool IsConfigured => false;

    public void TrackAppLaunched(TelemetryLaunchInfo info)
    {
    }

    public void TrackOperationCompleted(TelemetryOperationRecord record)
    {
    }

    public void TrackFeatureAction(TelemetryFeatureAction action, string appVersion)
    {
    }

    public Task FlushAndShutdownAsync(TimeSpan timeout) => Task.CompletedTask;

    public void Dispose()
    {
    }
}
