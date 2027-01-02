using System.Collections.ObjectModel;
using System.Diagnostics;
using CDBurner10.Core.Audio;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Lan;
using CDBurner10.Core.Settings;
using CDBurner10.Core.Telemetry;
using CDBurner10.Core.Utilities;
using CDBurner10.WinUI.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CDBurner10.App.Services;

public sealed partial class AppServices : ObservableObject, IDisposable
{
    public static AppServices Current { get; } = new();

    public SettingsService Settings => SettingsService.Default;
    public TelemetryServiceManager Telemetry { get; }
    public AudioPlayerService AudioPlayer { get; } = new();
    public DataCompilation ActiveDataCompilation { get; } = new();
    public AudioCompilation ActiveAudioCompilation { get; } = new();
    public LanCoordinatorService Lan { get; } = new(SettingsService.Default);

    public OperationTracker Operations { get; } = new(new OperationTrackerOptions(
        "CDBurner10",
        "cdburner10-op",
        () => SettingsService.Default.Current.ShowNotifications,
        () => SettingsService.Default.Current.ShowProgressNotifications,
        LocalizationService.Current.Translate));

    public ObservableCollection<DriveModel> Drives { get; } = [];

    /// <summary>
    /// Replaceable by ui-dialogs with the full WinUI 3 ContentDialog implementation.
    /// </summary>
    public IDialogService Dialogs { get; set; } = new DefaultDialogService();

    [ObservableProperty] private DriveModel? _selectedDrive;

    [ObservableProperty] private DiscInfoModel _selectedDriveDiscInfo = DiscInfoModel.Empty;

    [ObservableProperty] private string _engineStatusMessage = Loc.T("Initializing burning engine...");

    [ObservableProperty] private bool _isEngineInitialized;

    /// <summary>
    /// Tracks whether the user is currently working on "Data" or "Audio" so DropBox routes files accordingly.
    /// </summary>
    public string ActiveCompilationMode { get; set; } = "Data";

    public Action<string, object?>? NavigationHandler { get; set; }
    public Action<LanBatchExecution?>? ShowLanProgressWindowHandler { get; set; }

    public event EventHandler<IReadOnlyList<string>>? FilesDroppedForData;
    public event EventHandler<IReadOnlyList<string>>? FilesDroppedForAudio;
    public event EventHandler? DrivesRefreshed;

    private AppServices()
    {
        Telemetry = new TelemetryServiceManager(Settings);
        Lan.BatchStarted += (_, batch) => batch.BatchCompleted += (_, _) => TrackLanBatchCompleted(batch);
        ActiveDataCompilation.Name = string.IsNullOrWhiteSpace(Settings.Current.DataLabel)
            ? "Disc"
            : DataCompilation.ReplaceDiscLabelVariables(Settings.Current.DataLabel);
        ApplyDefaultDataBurnerSettings(forceIfNonEmpty: true);
    }

    public static string AppVersionString =>
        UpdateCheckService.FormatShortVersion(UpdateCheckService.GetCurrentVersion());

    public void TrackAppLaunched()
    {
        Telemetry.TrackAppLaunched(new TelemetryLaunchInfo(
            AppLaunchSource.Gui,
            AppVersionString,
            TelemetryMappers.GetSafeOsVersion(),
            LocalizationService.Current.CurrentCulture,
            Settings.IsPortableMode));
    }

    public void TrackFeatureAction(TelemetryFeatureAction action) =>
        Telemetry.TrackFeatureAction(action, AppVersionString);

    public int ConsecutiveAudioBurnFailures { get; private set; }
    public Exception? LastAudioBurnException { get; private set; }
    public string? LastAudioBurnContext { get; private set; }

    public void RecordAudioBurnFailure(Exception exception, string contextNote)
    {
        ConsecutiveAudioBurnFailures++;
        LastAudioBurnException = exception;
        LastAudioBurnContext = contextNote;
    }

    public void ResetAudioBurnFailures()
    {
        ConsecutiveAudioBurnFailures = 0;
        LastAudioBurnException = null;
        LastAudioBurnContext = null;
    }

    public void TrackOperationCompleted(
        TelemetryOperation operation,
        TelemetryOutcome outcome,
        TelemetryMediaCategory mediaCategory = TelemetryMediaCategory.None,
        TelemetryFileSystem fileSystem = TelemetryFileSystem.None,
        TelemetryEncoder encoder = TelemetryEncoder.None,
        int durationSeconds = 0,
        bool isVerifyEnabled = false,
        TelemetryErrorCategory errorCategory = TelemetryErrorCategory.None,
        TelemetryMediaType mediaType = TelemetryMediaType.None,
        TelemetryDriveManufacturer driveManufacturer = TelemetryDriveManufacturer.None,
        TelemetryAudioMode audioMode = TelemetryAudioMode.None,
        TelemetryFailureStage failureStage = TelemetryFailureStage.None)
    {
        Telemetry.TrackOperationCompleted(new TelemetryOperationRecord(
            AppLaunchSource.Gui,
            operation,
            outcome,
            mediaCategory,
            fileSystem,
            encoder,
            durationSeconds,
            isVerifyEnabled,
            IsLanExecution: false,
            errorCategory,
            mediaType,
            driveManufacturer,
            audioMode,
            failureStage));
    }

    public TelemetryMediaCategory GetMediaCategoryForDrive(DriveModel? drive)
    {
        if (drive is null || !SelectedDriveDiscInfo.HasDisc)
            return TelemetryMediaCategory.None;

        if (!string.Equals(drive.Letter, SelectedDrive?.Letter, StringComparison.OrdinalIgnoreCase))
            return TelemetryMediaCategory.None;

        return TelemetryMappers.MapMediaCategory(SelectedDriveDiscInfo.DiscType);
    }

    public TelemetryMediaType GetMediaTypeForDrive(DriveModel? drive)
    {
        if (drive is null)
            return TelemetryMediaType.None;

        if (string.Equals(drive.Letter, SelectedDrive?.Letter, StringComparison.OrdinalIgnoreCase) &&
            SelectedDriveDiscInfo.HasDisc)
        {
            return TelemetryMappers.MapMediaType(SelectedDriveDiscInfo.DiscType);
        }

        try
        {
            var info = drive.GetDiscInfo(refresh: false);
            return info.HasDisc
                ? TelemetryMappers.MapMediaType(info.DiscType)
                : TelemetryMediaType.None;
        }
        catch
        {
            return TelemetryMediaType.None;
        }
    }

    public static TelemetryDriveManufacturer GetDriveManufacturer(DriveModel? drive) =>
        drive is null
            ? TelemetryDriveManufacturer.None
            : TelemetryMappers.MapDriveManufacturer(drive.Vendor, drive.Product);

    private void TrackLanBatchCompleted(LanBatchExecution batch)
    {
        int duration = (int)Math.Max(0, ((batch.FinishedAtUtc ?? DateTime.UtcNow) - batch.StartedAtUtc).TotalSeconds);
        var outcome = batch.FailedCount > 0
            ? TelemetryOutcome.Failed
            : batch.CancelledCount > 0 && batch.CompletedCount == 0
                ? TelemetryOutcome.Cancelled
                : TelemetryOutcome.Succeeded;
        var errorCategory = outcome switch
        {
            TelemetryOutcome.Cancelled => TelemetryErrorCategory.Cancelled,
            TelemetryOutcome.Failed => TelemetryErrorCategory.NetworkOrAuth,
            _ => TelemetryErrorCategory.None
        };

        Telemetry.TrackOperationCompleted(new TelemetryOperationRecord(
            AppLaunchSource.Gui,
            TelemetryOperation.LanBatch,
            outcome,
            MediaCategory: TelemetryMediaCategory.None,
            FileSystem: TelemetryFileSystem.None,
            Encoder: TelemetryEncoder.None,
            DurationSeconds: duration,
            IsVerifyEnabled: false,
            IsLanExecution: true,
            ErrorCategory: errorCategory));
    }

    public void ApplyDefaultDataBurnerSettings(bool forceIfNonEmpty = false)
    {
        var burner = ActiveDataCompilation.DataBurner;
        if (!forceIfNonEmpty && (burner.FileCount > 0 || burner.FolderCount > 0))
            return;

        var s = Settings.Current;
        var fs = s.DataFileSystemType == 1 ? DataFileSystem.Udf : DataFileSystem.IsoJoliet;
        try
        {
            burner.SetFileSystemType(fs);
        }
        catch
        {
            // Keep current FS if a >4GiB file prevents switching to ISO9660
        }

        burner.UdfVersion = s.DataUdfVersion >= 0
            ? GenericDataBurner.MapLegacyIntToUdfVersion(s.DataUdfVersion)
            : UdfVersion.V1_02;
    }

    public void InitializeEngines()
    {
        try
        {
            BurningEngine.Initialize();
            IsEngineInitialized = BurningEngine.IsInitialized;
            EngineStatusMessage = IsEngineInitialized
                ? Loc.T("IMAPI2 / SPTI ready")
                : Loc.T("Burning engine unavailable");
        }
        catch (Exception ex)
        {
            IsEngineInitialized = false;
            EngineStatusMessage = Loc.F("Burning engine error: {0}", ex.Message);
        }

        try
        {
            BassAudioEngine.Initialize();
        }
        catch
        {
            // BASS init is best-effort; audio playback/tags will retry when used
        }

        RestoreAudioSession();

        if (Settings.Current.LanEnabled)
        {
            try
            {
                Lan.ApplySettingsAndRestart();
            }
            catch
            {
                // Best-effort LAN startup; user can inspect status on LAN Control page
            }
        }
    }

    private string AudioSessionFilePath => Path.Combine(Settings.SettingsDirectory, "audio_session.axp");

    public void SaveAudioSession()
    {
        string? tempPath = null;
        try
        {
            var sessionPath = AudioSessionFilePath;
            var dir = Path.GetDirectoryName(sessionPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            tempPath = $"{sessionPath}.{Guid.NewGuid():N}.tmp";
            ActiveAudioCompilation.Save(tempPath, copyTempRipFiles: false);
            File.Move(tempPath, sessionPath, overwrite: true);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to save audio session: {ex.Message}");
            if (tempPath is not null)
                PathHelper.TryDeleteFile(tempPath);
        }
    }

    public void RestoreAudioSession()
    {
        try
        {
            if (File.Exists(AudioSessionFilePath))
            {
                var errors = ActiveAudioCompilation.Load(AudioSessionFilePath);
                if (errors.Length > 0)
                    Debug.WriteLine($"Audio session restored with {errors.Length} error(s).");
                return;
            }

            // First launch with existing temp rips: recover only valid RIFF/WAVE files in Temp\Rip
            var ripDir = Settings.GetTempRipDirectory();
            if (Directory.Exists(ripDir))
            {
                var wavs = Directory.EnumerateFiles(ripDir, "*.wav", SearchOption.TopDirectoryOnly)
                    .Where(IsValidRiffWav)
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (wavs.Count > 0)
                {
                    foreach (var wav in wavs)
                    {
                        try
                        {
                            ActiveAudioCompilation.Tracks.Add(AudioTrackItem.FromFile(wav,
                                Settings.Current.AudioAutoCDText));
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"Skipped recovering temp rip '{wav}': {ex.Message}");
                        }
                    }

                    SaveAudioSession();
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to restore audio session: {ex.Message}");
        }
    }

    private static bool IsValidRiffWav(string filePath)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (info.Length < 44) return false;
            Span<byte> header = stackalloc byte[12];
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Read(header) < 12) return false;
            return header[0] == (byte)'R' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'F' &&
                   header[8] == (byte)'W' && header[9] == (byte)'A' && header[10] == (byte)'V' && header[11] == (byte)'E';
        }
        catch
        {
            return false;
        }
    }

    public async Task RefreshDrivesAsync()
    {
        if (!IsEngineInitialized)
        {
            Drives.Clear();
            SelectedDrive = null;
            SelectedDriveDiscInfo = DiscInfoModel.Empty;
            DrivesRefreshed?.Invoke(this, EventArgs.Empty);
            return;
        }

        var drives = await Task.Run(() =>
        {
            try
            {
                return BurningEngine.RefreshDrives();
            }
            catch
            {
                return (IReadOnlyList<DriveModel>)[];
            }
        });

        var previousLetter = SelectedDrive?.Letter;
        Drives.Clear();
        foreach (var d in drives)
            Drives.Add(d);

        SelectedDrive = Drives.FirstOrDefault(d => d.Letter.Equals(previousLetter, StringComparison.OrdinalIgnoreCase))
                        ?? Drives.FirstOrDefault();

        await RefreshSelectedDiscInfoAsync();
        DrivesRefreshed?.Invoke(this, EventArgs.Empty);
    }

    public async Task RefreshSelectedDiscInfoAsync()
    {
        if (SelectedDrive is null)
        {
            SelectedDriveDiscInfo = DiscInfoModel.Empty;
            return;
        }

        try
        {
            SelectedDriveDiscInfo = await SelectedDrive.RefreshDiscInfoAsync();
        }
        catch
        {
            SelectedDriveDiscInfo = DiscInfoModel.Empty;
        }
    }

    public async Task EjectSelectedDriveAsync()
    {
        if (SelectedDrive is null) return;
        try
        {
            await SelectedDrive.EjectAsync();
            await RefreshSelectedDiscInfoAsync();
        }
        catch
        {
            // Ignore tray command errors
        }
    }

    public async Task LoadSelectedDriveAsync()
    {
        if (SelectedDrive is null) return;
        try
        {
            await SelectedDrive.LoadAsync();
            await RefreshSelectedDiscInfoAsync();
        }
        catch
        {
            // Ignore tray command errors
        }
    }

    public void NavigateTo(string pageTag, object? parameter = null)
    {
        NavigationHandler?.Invoke(pageTag, parameter);
    }

    public void ShowLanProgressWindow(LanBatchExecution? batch = null)
    {
        ShowLanProgressWindowHandler?.Invoke(batch);
    }

    public void RouteDroppedFiles(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;

        if (ActiveCompilationMode.Equals("Audio", StringComparison.OrdinalIgnoreCase))
        {
            NavigateTo("audio");
            FilesDroppedForAudio?.Invoke(this, paths);
        }
        else
        {
            NavigateTo("data");
            FilesDroppedForData?.Invoke(this, paths);
        }
    }

    public void Dispose()
    {
        Lan.Dispose();
        Operations.Dispose();
        SaveAudioSession();
        AudioPlayer.Dispose();
        try
        {
            BassAudioEngine.Shutdown();
        }
        catch
        {
        }

        try
        {
            BurningEngine.Uninitialize();
        }
        catch
        {
        }

        try
        {
            Task.Run(() => Telemetry.FlushAndShutdownAsync(TimeSpan.FromSeconds(2))).GetAwaiter().GetResult();
        }
        catch
        {
        }

        try
        {
            Settings.Save();
        }
        catch
        {
        }
    }
}