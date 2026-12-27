using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Dvd;
using CDBurner10.Core.Lan;
using CDBurner10.Core.Settings;
using CDBurner10.Core.Telemetry;

namespace CDBurner10.Tests;

public sealed class TelemetryServiceTests
{
    [Fact]
    public void ConfigLoader_MissingOrEmptyTokenOrInvalidHost_IsNotConfigured()
    {
        using var tmp = new TempDirectory();

        var missing = TelemetryConfigLoader.Load(
            Path.Combine(tmp.Path, "does_not_exist.json"),
            _ => null);
        Assert.False(missing.IsConfigured);
        Assert.Equal(string.Empty, missing.ProjectToken);
        Assert.Equal(new Uri(TelemetryConfigLoader.DefaultHostUrl), missing.HostUri);

        var emptyTokenPath = tmp.CreateTextFile("empty.json", """
            {
              "PostHog": {
                "ProjectToken": "   ",
                "HostUrl": "https://us.i.posthog.com"
              }
            }
            """);
        var emptyToken = TelemetryConfigLoader.Load(emptyTokenPath, _ => null);
        Assert.False(emptyToken.IsConfigured);
        Assert.Equal(string.Empty, emptyToken.ProjectToken);

        var httpHostPath = tmp.CreateTextFile("insecure.json", """
            {
              "PostHog": {
                "ProjectToken": "phc_test_token",
                "HostUrl": "http://us.i.posthog.com"
              }
            }
            """);
        var httpHost = TelemetryConfigLoader.Load(httpHostPath, _ => null);
        Assert.False(httpHost.IsConfigured);

        var malformedPath = tmp.CreateTextFile("bad.json", "{ not json");
        var malformed = TelemetryConfigLoader.Load(malformedPath, _ => null);
        Assert.False(malformed.IsConfigured);
    }

    [Fact]
    public void ConfigLoader_ValidFileAndEnvOverrides_WorkCorrectly()
    {
        using var tmp = new TempDirectory();
        var configPath = tmp.CreateTextFile("telemetry.config.json", """
            {
              "PostHog": {
                "ProjectToken": "phc_from_file",
                "HostUrl": "https://eu.i.posthog.com"
              }
            }
            """);

        var fromFile = TelemetryConfigLoader.Load(configPath, _ => null);
        Assert.True(fromFile.IsConfigured);
        Assert.Equal("phc_from_file", fromFile.ProjectToken);
        Assert.Equal(new Uri("https://eu.i.posthog.com"), fromFile.HostUri);

        var fromEnv = TelemetryConfigLoader.Load(
            configPath,
            key => key switch
            {
                TelemetryConfigLoader.TokenEnvVar => "phc_from_env",
                TelemetryConfigLoader.HostEnvVar => "https://us.i.posthog.com",
                _ => null
            });
        Assert.True(fromEnv.IsConfigured);
        Assert.Equal("phc_from_env", fromEnv.ProjectToken);
        Assert.Equal(new Uri("https://us.i.posthog.com"), fromEnv.HostUri);

        var badEnvHost = TelemetryConfigLoader.Load(
            configPath,
            key => key == TelemetryConfigLoader.HostEnvVar ? "ftp://invalid.example" : null);
        Assert.False(badEnvHost.IsConfigured);
    }

    [Fact]
    public async Task NoOpService_NeverThrowsAndReportsDisabled()
    {
        var svc = NoOpTelemetryService.Instance;
        Assert.False(svc.IsEnabled);
        Assert.False(svc.IsConfigured);

        svc.TrackAppLaunched(new TelemetryLaunchInfo(AppLaunchSource.Gui, "10.8.4", "10.0.22631", "en-US", false));
        svc.TrackOperationCompleted(new TelemetryOperationRecord(AppLaunchSource.Cli, TelemetryOperation.BurnData, TelemetryOutcome.Succeeded));
        svc.TrackFeatureAction(TelemetryFeatureAction.CoverPrinted, "10.8.4");
        await svc.FlushAndShutdownAsync(TimeSpan.FromMilliseconds(50));
        svc.Dispose();
    }

    [Fact]
    public void Mappers_ProduceAllowlistedSnakeCaseAndCategories()
    {
        Assert.Equal("gui", TelemetryMappers.ToSnakeCase(AppLaunchSource.Gui));
        Assert.Equal("cli", TelemetryMappers.ToSnakeCase(AppLaunchSource.Cli));
        Assert.Equal("burn_blu_ray", TelemetryMappers.ToSnakeCase(TelemetryOperation.BurnBluRay));
        Assert.Equal("iso9660_joliet", TelemetryMappers.ToSnakeCase(TelemetryFileSystem.Iso9660Joliet));
        Assert.Equal("cpu_libx264", TelemetryMappers.ToSnakeCase(TelemetryEncoder.CpuLibx264));
        Assert.Equal("legacy_dxp_imported", TelemetryMappers.ToSnakeCase(TelemetryFeatureAction.LegacyDxpImported));
        Assert.Equal("tao", TelemetryMappers.ToSnakeCase(TelemetryAudioMode.Tao));
        Assert.Equal("dao", TelemetryMappers.ToSnakeCase(TelemetryAudioMode.Dao));
        Assert.Equal("custom_gaps", TelemetryMappers.ToSnakeCase(TelemetryAudioMode.CustomGaps));
        Assert.Equal("crossfade", TelemetryMappers.ToSnakeCase(TelemetryAudioMode.Crossfade));
        Assert.Equal(TelemetryAudioMode.Dao, TelemetryMappers.MapAudioMode(AudioGapMode.DaoGapless));
        Assert.Equal("prepare", TelemetryMappers.ToSnakeCase(TelemetryFailureStage.Prepare));
        Assert.Equal("dao_fallback_tao", TelemetryMappers.ToSnakeCase(TelemetryFailureStage.DaoFallbackTao));
        Assert.Equal("close_session", TelemetryMappers.ToSnakeCase(TelemetryFailureStage.CloseSession));

        var bugUrl = CDBurner10.Core.Utilities.CrashReportBuilder.BuildGitHubIssueUrl(
            new IOException("Write failed"),
            "11.3.0",
            "10.0.22631",
            isPortable: false,
            titlePrefix: "[Bug]",
            contextNote: "Audio CD burn failed repeatedly (mode: dao, stage: dao_fallback_tao).");
        var decodedUrl = Uri.UnescapeDataString(bugUrl);
        Assert.Contains("title=[Bug] IOException: Write failed", decodedUrl);
        Assert.Contains("stage: dao_fallback_tao", decodedUrl);

        Assert.Equal(TelemetryMediaCategory.None, TelemetryMappers.MapMediaCategory(OpticalDiscType.None));
        Assert.Equal(TelemetryMediaCategory.Cd, TelemetryMappers.MapMediaCategory(OpticalDiscType.CdR));
        Assert.Equal(TelemetryMediaCategory.Dvd, TelemetryMappers.MapMediaCategory(OpticalDiscType.DvdPlusRDl));
        Assert.Equal(TelemetryMediaCategory.BluRay, TelemetryMappers.MapMediaCategory(OpticalDiscType.BdRe));

        Assert.Equal(TelemetryMediaType.None, TelemetryMappers.MapMediaType(OpticalDiscType.None));
        Assert.Equal(TelemetryMediaType.CdRom, TelemetryMappers.MapMediaType(OpticalDiscType.CdRom));
        Assert.Equal(TelemetryMediaType.CdR, TelemetryMappers.MapMediaType(OpticalDiscType.CdR));
        Assert.Equal(TelemetryMediaType.CdRw, TelemetryMappers.MapMediaType(OpticalDiscType.CdRw));
        Assert.Equal(TelemetryMediaType.DvdRom, TelemetryMappers.MapMediaType(OpticalDiscType.DvdRom));
        Assert.Equal(TelemetryMediaType.DvdR, TelemetryMappers.MapMediaType(OpticalDiscType.DvdR));
        Assert.Equal(TelemetryMediaType.DvdRw, TelemetryMappers.MapMediaType(OpticalDiscType.DvdRw));
        Assert.Equal(TelemetryMediaType.DvdRDl, TelemetryMappers.MapMediaType(OpticalDiscType.DvdRDl));
        Assert.Equal(TelemetryMediaType.DvdPlusR, TelemetryMappers.MapMediaType(OpticalDiscType.DvdPlusR));
        Assert.Equal(TelemetryMediaType.DvdPlusRw, TelemetryMappers.MapMediaType(OpticalDiscType.DvdPlusRw));
        Assert.Equal(TelemetryMediaType.DvdPlusRDl, TelemetryMappers.MapMediaType(OpticalDiscType.DvdPlusRDl));
        Assert.Equal(TelemetryMediaType.DvdRam, TelemetryMappers.MapMediaType(OpticalDiscType.DvdRam));
        Assert.Equal(TelemetryMediaType.BdRom, TelemetryMappers.MapMediaType(OpticalDiscType.BdRom));
        Assert.Equal(TelemetryMediaType.BdR, TelemetryMappers.MapMediaType(OpticalDiscType.BdR));
        Assert.Equal(TelemetryMediaType.BdRDl, TelemetryMappers.MapMediaType(OpticalDiscType.BdRDl));
        Assert.Equal(TelemetryMediaType.BdRe, TelemetryMappers.MapMediaType(OpticalDiscType.BdRe));
        Assert.Equal("dvd_plus_r_dl", TelemetryMappers.ToSnakeCase(TelemetryMediaType.DvdPlusRDl));
        Assert.Equal("bd_re", TelemetryMappers.ToSnakeCase(TelemetryMediaType.BdRe));
        Assert.Equal("cd_r", TelemetryMappers.ToSnakeCase(TelemetryMediaType.CdR));

        Assert.Equal(TelemetryDriveManufacturer.None, TelemetryMappers.MapDriveManufacturer(null, null));
        Assert.Equal(TelemetryDriveManufacturer.Asus, TelemetryMappers.MapDriveManufacturer("ASUS", "BW-16D1HT"));
        Assert.Equal(TelemetryDriveManufacturer.HitachiLg, TelemetryMappers.MapDriveManufacturer("HL-DT-ST", "BD-RE WH16NS60"));
        Assert.Equal(TelemetryDriveManufacturer.Panasonic, TelemetryMappers.MapDriveManufacturer("MATSHITA", "BD-MLT UJ260AF"));
        Assert.Equal(TelemetryDriveManufacturer.Pioneer, TelemetryMappers.MapDriveManufacturer("PIONEER", "BD-RW BDR-212U"));
        Assert.Equal(TelemetryDriveManufacturer.LiteOn, TelemetryMappers.MapDriveManufacturer("ATAPI", "iHAS124 F"));
        Assert.Equal(TelemetryDriveManufacturer.ToshibaSamsung, TelemetryMappers.MapDriveManufacturer("TSSTcorp", "CDDVDW SH-224DB"));
        Assert.Equal(TelemetryDriveManufacturer.PhilipsLiteOn, TelemetryMappers.MapDriveManufacturer("PLDS", "DVD-RW DU8A5SH"));
        Assert.Equal(TelemetryDriveManufacturer.Virtual, TelemetryMappers.MapDriveManufacturer("Msft", "Virtual DVD-ROM"));
        Assert.Equal(TelemetryDriveManufacturer.Other, TelemetryMappers.MapDriveManufacturer("ACME-SECRET-SERIAL-12345", "MODEL-XYZ"));
        Assert.Equal("hitachi_lg", TelemetryMappers.ToSnakeCase(TelemetryDriveManufacturer.HitachiLg));
        Assert.Equal("panasonic", TelemetryMappers.ToSnakeCase(TelemetryDriveManufacturer.Panasonic));
        Assert.Equal("other", TelemetryMappers.ToSnakeCase(TelemetryDriveManufacturer.Other));

        Assert.Equal(TelemetryFileSystem.Iso9660Joliet, TelemetryMappers.MapFileSystem(DataFileSystem.IsoJoliet));
        Assert.Equal(TelemetryFileSystem.Udf, TelemetryMappers.MapFileSystem(DataFileSystem.Udf));

        Assert.Equal(TelemetryEncoder.Nvenc, TelemetryMappers.MapEncoder(DvdVideoEncoder.Auto, "h264_nvenc"));
        Assert.Equal(TelemetryEncoder.CpuLibx264, TelemetryMappers.MapEncoder(DvdVideoEncoder.Software));

        Assert.Equal(TelemetryErrorCategory.None, TelemetryMappers.MapExceptionToErrorCategory(null));
        Assert.Equal(TelemetryErrorCategory.Cancelled, TelemetryMappers.MapExceptionToErrorCategory(new OperationCanceledException()));
        Assert.Equal(TelemetryErrorCategory.Validation, TelemetryMappers.MapExceptionToErrorCategory(new FileTooBigException("secret.iso", 5_000_000_000L)));
        Assert.Equal(TelemetryErrorCategory.NetworkOrAuth, TelemetryMappers.MapExceptionToErrorCategory(new LanSecurityException("bad pass")));
        Assert.Equal(TelemetryErrorCategory.NetworkOrAuth, TelemetryMappers.MapExceptionToErrorCategory(new SocketException()));
        Assert.Equal(TelemetryErrorCategory.IoOrMedia, TelemetryMappers.MapExceptionToErrorCategory(new COMException("imapi", unchecked((int)0x80004005))));
        Assert.Equal(TelemetryErrorCategory.IoOrMedia, TelemetryMappers.MapExceptionToErrorCategory(new IOException("disk full")));
        Assert.Equal(TelemetryErrorCategory.EncodingOrTool, TelemetryMappers.MapExceptionToErrorCategory(new InvalidOperationException("ffmpeg failed")));
        Assert.Equal(TelemetryErrorCategory.Unknown, TelemetryMappers.MapExceptionToErrorCategory(new Exception("generic")));
    }

    [Fact]
    public void Manager_OptInOptOutAndResetId_ManageSettingsLifecycleCorrectly()
    {
        using var tmp = new TempDirectory();
        var settingsSvc = new SettingsService(tmp.Path);
        var config = new TelemetryConfig("phc_test_123", new Uri("https://us.i.posthog.com"), true);

        using var manager = new TelemetryServiceManager(settingsSvc, config);

        // Default is OFF and empty anonymous ID
        Assert.False(settingsSvc.Current.TelemetryEnabled);
        Assert.Equal(string.Empty, settingsSvc.Current.TelemetryAnonymousId);
        Assert.False(manager.IsEnabled);

        // ResetAnonymousId while disabled is a no-op
        Assert.Equal(string.Empty, manager.ResetAnonymousId());
        Assert.Equal(string.Empty, settingsSvc.Current.TelemetryAnonymousId);

        // Opt-in generates a random UUID and persists it
        manager.SetEnabled(true);
        Assert.True(settingsSvc.Current.TelemetryEnabled);
        Assert.True(Guid.TryParse(settingsSvc.Current.TelemetryAnonymousId, out var firstId));

        // Second opt-in does not overwrite valid existing UUID
        manager.SetEnabled(true);
        Assert.Equal(firstId.ToString("D"), settingsSvc.Current.TelemetryAnonymousId);

        // ResetAnonymousId replaces UUID without clearing TelemetryEnabled
        var resetId = manager.ResetAnonymousId();
        Assert.True(Guid.TryParse(resetId, out var secondId));
        Assert.NotEqual(firstId, secondId);
        Assert.Equal(resetId, settingsSvc.Current.TelemetryAnonymousId);

        // Opt-out clears ID immediately and persists OFF
        manager.SetEnabled(false);
        Assert.False(settingsSvc.Current.TelemetryEnabled);
        Assert.Equal(string.Empty, settingsSvc.Current.TelemetryAnonymousId);
        Assert.False(manager.IsEnabled);

        var reloaded = new SettingsService(tmp.Path).Load();
        Assert.False(reloaded.TelemetryEnabled);
        Assert.Equal(string.Empty, reloaded.TelemetryAnonymousId);
    }

    [Fact]
    public void Manager_OptInWithCorruptAnonymousId_ReplacesWithValidGuid()
    {
        using var tmp = new TempDirectory();
        var settingsSvc = new SettingsService(tmp.Path);
        settingsSvc.Current.TelemetryAnonymousId = "not-a-guid";

        var config = new TelemetryConfig("phc_test_123", new Uri("https://us.i.posthog.com"), true);
        using var manager = new TelemetryServiceManager(settingsSvc, config);

        manager.SetEnabled(true);
        Assert.True(Guid.TryParse(settingsSvc.Current.TelemetryAnonymousId, out _));
        Assert.NotEqual("not-a-guid", settingsSvc.Current.TelemetryAnonymousId);
    }

#if ENABLE_TELEMETRY
    [Fact]
    public async Task PostHogService_EmitsAllowlistedSnakeCaseEventsWithNullIpAndGeoIpDisabled()
    {
        var handler = new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"status\":1}", Encoding.UTF8, "application/json")
        });
        var config = new TelemetryConfig("phc_public_test_key", new Uri("https://us.i.posthog.com"), true);
        var distinctId = Guid.NewGuid().ToString("D");

        using var service = new PostHogTelemetryService(
            config,
            distinctId,
            handler,
            enableCompression: true,
            flushInterval: TimeSpan.FromSeconds(30),
            flushAt: 20);

        Assert.True(service.IsConfigured);
        Assert.True(service.IsEnabled);

        service.TrackAppLaunched(new TelemetryLaunchInfo(
            AppLaunchSource.Gui,
            "10.8.4+abc123",
            "10.0.22631",
            "en-US",
            IsPortable: true));

        service.TrackOperationCompleted(new TelemetryOperationRecord(
            AppLaunchSource.Cli,
            TelemetryOperation.BurnVideoDvd,
            TelemetryOutcome.Failed,
            TelemetryMediaCategory.Dvd,
            TelemetryFileSystem.VideoDvd,
            TelemetryEncoder.Mpeg2,
            DurationSeconds: 42,
            IsVerifyEnabled: true,
            IsLanExecution: false,
            ErrorCategory: TelemetryErrorCategory.IoOrMedia,
            MediaType: TelemetryMediaType.DvdPlusR,
            DriveManufacturer: TelemetryDriveManufacturer.HitachiLg,
            AudioMode: TelemetryAudioMode.Dao,
            FailureStage: TelemetryFailureStage.DaoFallbackTao));

        service.TrackFeatureAction(TelemetryFeatureAction.CoverExportedPng, "10.8.4");

        await service.FlushAndShutdownAsync(TimeSpan.FromSeconds(5));

        Assert.False(service.IsEnabled);
        Assert.Single(handler.Requests);
        var req = handler.Requests[0];
        Assert.Equal("/batch", req.RequestUri.AbsolutePath);

        using var doc = JsonDocument.Parse(req.BodyJson);
        var root = doc.RootElement;
        Assert.Equal("phc_public_test_key", root.GetProperty("api_key").GetString());

        var batch = root.GetProperty("batch");
        Assert.Equal(3, batch.GetArrayLength());

        // Event 0: app_launched
        var e0 = batch[0];
        Assert.Equal("app_launched", e0.GetProperty("event").GetString());
        Assert.Equal(distinctId, e0.GetProperty("distinct_id").GetString());
        var p0 = e0.GetProperty("properties");
        AssertCommonPrivacyProperties(p0, distinctId);
        Assert.Equal("gui", p0.GetProperty("launch_source").GetString());
        Assert.Equal("10.8.4", p0.GetProperty("app_version").GetString());
        Assert.Equal("10.0.22631", p0.GetProperty("os_version").GetString());
        Assert.Equal("en-US", p0.GetProperty("app_locale").GetString());
        Assert.True(p0.GetProperty("is_portable").GetBoolean());

        // Event 1: operation_completed
        var e1 = batch[1];
        Assert.Equal("operation_completed", e1.GetProperty("event").GetString());
        Assert.Equal(distinctId, e1.GetProperty("distinct_id").GetString());
        var p1 = e1.GetProperty("properties");
        AssertCommonPrivacyProperties(p1, distinctId);
        Assert.Equal("cli", p1.GetProperty("surface").GetString());
        Assert.Equal("burn_video_dvd", p1.GetProperty("operation").GetString());
        Assert.Equal("failed", p1.GetProperty("outcome").GetString());
        Assert.Equal("dvd", p1.GetProperty("media_category").GetString());
        Assert.Equal("dao", p1.GetProperty("audio_mode").GetString());
        Assert.Equal("dao_fallback_tao", p1.GetProperty("failure_stage").GetString());
        Assert.Equal("dvd_plus_r", p1.GetProperty("media_type").GetString());
        Assert.Equal("hitachi_lg", p1.GetProperty("drive_manufacturer").GetString());
        Assert.Equal("video_dvd", p1.GetProperty("file_system").GetString());
        Assert.Equal("mpeg2", p1.GetProperty("encoder").GetString());
        Assert.Equal(42, p1.GetProperty("duration_seconds").GetInt32());
        Assert.True(p1.GetProperty("is_verify_enabled").GetBoolean());
        Assert.False(p1.GetProperty("is_lan_execution").GetBoolean());
        Assert.Equal("io_or_media", p1.GetProperty("error_category").GetString());

        // Event 2: feature_action
        var e2 = batch[2];
        Assert.Equal("feature_action", e2.GetProperty("event").GetString());
        var p2 = e2.GetProperty("properties");
        AssertCommonPrivacyProperties(p2, distinctId);
        Assert.Equal("cover_exported_png", p2.GetProperty("action").GetString());
        Assert.Equal("10.8.4", p2.GetProperty("app_version").GetString());
    }

    [Fact]
    public async Task PostHogService_OfflineAndServer500_NeverThrow()
    {
        var offlineHandler = new RecordingHttpMessageHandler(_ => throw new HttpRequestException("offline"));
        var config = new TelemetryConfig("phc_public_test_key", new Uri("https://us.i.posthog.com"), true);

        using (var offlineSvc = new PostHogTelemetryService(config, Guid.NewGuid().ToString("D"), offlineHandler))
        {
            offlineSvc.TrackFeatureAction(TelemetryFeatureAction.DropBoxUsed, "10.8.4");
            await offlineSvc.FlushAndShutdownAsync(TimeSpan.FromSeconds(2));
        }

        var errorHandler = new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("server error")
        });

        using (var errorSvc = new PostHogTelemetryService(config, Guid.NewGuid().ToString("D"), errorHandler))
        {
            errorSvc.TrackFeatureAction(TelemetryFeatureAction.LanClusterPaired, "10.8.4");
            await errorSvc.FlushAndShutdownAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task PostHogService_SlowNetwork_RespectsFlushAndShutdownTimeout()
    {
        var slowHandler = new RecordingHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var config = new TelemetryConfig("phc_public_test_key", new Uri("https://us.i.posthog.com"), true);

        using var service = new PostHogTelemetryService(config, Guid.NewGuid().ToString("D"), slowHandler);
        service.TrackFeatureAction(TelemetryFeatureAction.UpdateCheckAvailable, "10.8.4");

        var sw = Stopwatch.StartNew();
        await service.FlushAndShutdownAsync(TimeSpan.FromMilliseconds(150));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Shutdown took too long: {sw.Elapsed}");
    }

    [Fact]
    public async Task PostHogService_OptOutDropsQueuedEventsWithoutFlushing()
    {
        var handler = new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"status\":1}", Encoding.UTF8, "application/json")
        });
        var config = new TelemetryConfig("phc_public_test_key", new Uri("https://us.i.posthog.com"), true);

        var service = new PostHogTelemetryService(
            config,
            Guid.NewGuid().ToString("D"),
            handler,
            flushInterval: TimeSpan.FromMinutes(5),
            flushAt: 50);

        service.TrackFeatureAction(TelemetryFeatureAction.CoverPrinted, "10.8.4");
        service.TrackOperationCompleted(new TelemetryOperationRecord(AppLaunchSource.Gui, TelemetryOperation.BurnIso, TelemetryOutcome.Succeeded));

        await service.DropWithoutFlushAsync();

        Assert.False(service.IsEnabled);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Manager_ResetAnonymousId_SwitchesDistinctIdWithoutAliasRequest()
    {
        using var tmp = new TempDirectory();
        var settingsSvc = new SettingsService(tmp.Path);
        var handler = new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"status\":1}", Encoding.UTF8, "application/json")
        });
        var config = new TelemetryConfig("phc_public_test_key", new Uri("https://us.i.posthog.com"), true);

        using var manager = new TelemetryServiceManager(
            settingsSvc,
            config,
            (cfg, id) => new PostHogTelemetryService(
                cfg,
                id,
                handler,
                flushInterval: TimeSpan.FromMinutes(5),
                flushAt: 50));

        manager.SetEnabled(true);
        var firstId = settingsSvc.Current.TelemetryAnonymousId;
        manager.TrackFeatureAction(TelemetryFeatureAction.CoverPrinted, "10.8.4");

        var secondId = manager.ResetAnonymousId();
        Assert.NotEqual(firstId, secondId);
        manager.TrackFeatureAction(TelemetryFeatureAction.CoverExportedPng, "10.8.4");

        await manager.FlushAndShutdownAsync(TimeSpan.FromSeconds(5));

        Assert.Single(handler.Requests);
        Assert.DoesNotContain(handler.Requests, r => r.RequestUri.AbsolutePath.Contains("alias", StringComparison.OrdinalIgnoreCase));

        using var doc = JsonDocument.Parse(handler.Requests[0].BodyJson);
        var batch = doc.RootElement.GetProperty("batch");
        Assert.Equal(2, batch.GetArrayLength());
        Assert.Equal(firstId, batch[0].GetProperty("distinct_id").GetString());
        Assert.Equal(secondId, batch[1].GetProperty("distinct_id").GetString());
    }

    private static void AssertCommonPrivacyProperties(JsonElement props, string expectedDistinctId)
    {
        Assert.True(props.TryGetProperty("$ip", out var ipProp));
        Assert.Equal(JsonValueKind.Null, ipProp.ValueKind);
        Assert.True(props.TryGetProperty("$geoip_disable", out var geoProp));
        Assert.True(geoProp.GetBoolean());
        Assert.Equal(expectedDistinctId, props.GetProperty("distinct_id").GetString());
        Assert.False(props.TryGetProperty("$is_server", out _));
    }

    private sealed record RecordedRequest(Uri RequestUri, string BodyJson);

    private sealed class RecordingHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;
        public ConcurrentBag<RecordedRequest> RequestsBag { get; } = new();
        public List<RecordedRequest> Requests => RequestsBag.ToList();

        public RecordingHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
            : this((req, _) => Task.FromResult(responder(req)))
        {
        }

        public RecordingHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = string.Empty;
            if (request.Content is not null)
            {
                var bytes = await request.Content.ReadAsByteArrayAsync(cancellationToken);
                if (request.Content.Headers.ContentEncoding.Contains("gzip", StringComparer.OrdinalIgnoreCase))
                {
                    using var ms = new MemoryStream(bytes);
                    using var gzip = new GZipStream(ms, CompressionMode.Decompress);
                    using var reader = new StreamReader(gzip, Encoding.UTF8);
                    body = await reader.ReadToEndAsync(cancellationToken);
                }
                else
                {
                    body = Encoding.UTF8.GetString(bytes);
                }
            }

            RequestsBag.Add(new RecordedRequest(request.RequestUri!, body));
            return await _responder(request, cancellationToken);
        }
    }
#else
    [Fact]
    public async Task TelemetryDisabledAtCompileTime_ManagerAlwaysStaysNoOp()
    {
        using var tmp = new TempDirectory();
        var settingsSvc = new SettingsService(tmp.Path);
        var config = new TelemetryConfig("phc_public_test_key", new Uri("https://us.i.posthog.com"), true);

        using var manager = new TelemetryServiceManager(settingsSvc, config);
        manager.SetEnabled(true);

        Assert.False(manager.IsConfigured);
        Assert.False(manager.IsEnabled);
        Assert.Same(NoOpTelemetryService.Instance, manager.Current);

        manager.TrackAppLaunched(new TelemetryLaunchInfo(AppLaunchSource.Gui, "10.8.4", "10.0.22631", "en-US", false));
        await manager.FlushAndShutdownAsync(TimeSpan.FromMilliseconds(50));
    }
#endif
}
