using System.Diagnostics;
using System.Text;
using CDBurner10.App.Converters;
using CDBurner10.App.Services;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Native;
using CDBurner10.Core.Telemetry;
using CDBurner10.Core.Utilities;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace CDBurner10.App.Views.Dialogs;

public sealed partial class BurnAudioDialog : ContentDialog
{
    private readonly AudioCompilation _compilation;
    private readonly AudioBurner _burner = new();
    private readonly BurnCancelCoordinator _cancelGuard = new();
    private CancellationTokenSource? _cts;
    private bool _isBurning;

    public BurnAudioDialog(AudioCompilation compilation, DriveModel? preferredDrive)
    {
        InitializeComponent();
        _compilation = compilation;

        SummaryText.Text = Loc.F("{0} track(s) • Total duration: {1}", compilation.Tracks.Count, FormatHelper.FormatDuration(compilation.TotalDuration));

        var s = AppServices.Current.Settings.Current;
        double savedCrossfade = double.IsFinite(s.AudioCrossfadingDuration) && s.AudioCrossfadingDuration > 0
            ? Math.Clamp(s.AudioCrossfadingDuration, 0.5, 15.0)
            : 0;
        PauseSecondsBox.Value = Math.Clamp(s.AudioPauseLength, 0, 10);
        CrossfadeSecondsBox.Value = savedCrossfade > 0 ? savedCrossfade : 3.0;
        if (savedCrossfade > 0) GapModeRadio.SelectedIndex = 3;
        else if (s.AudioBurnGapless) GapModeRadio.SelectedIndex = 1;
        else GapModeRadio.SelectedIndex = 0;

        CdTextCheckBox.IsChecked = s.CDTextEnabled;
        FinalizeCheckBox.IsChecked = s.AudioCloseDisc;
        EjectCheckBox.IsChecked = s.AudioBurnEject;

        var drives = AppServices.Current.Drives;
        DriveComboBox.ItemsSource = drives;
        DriveComboBox.DisplayMemberPath = nameof(DriveModel.DisplayName);
        DriveComboBox.SelectedItem = drives.FirstOrDefault(d => d.Letter == preferredDrive?.Letter)
                                     ?? drives.FirstOrDefault();

        if (drives.Count == 0)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Title = Loc.T("No Optical Drive Detected");
            StatusInfoBar.Message = Loc.T("Connect a CD writer before burning an Audio CD.");
            StatusInfoBar.IsOpen = true;
            IsPrimaryButtonEnabled = false;
        }
        else if (compilation.Tracks.Count == 0)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Title = Loc.T("No Tracks");
            StatusInfoBar.Message = Loc.T("Add at least one audio track to the compilation first.");
            StatusInfoBar.IsOpen = true;
            IsPrimaryButtonEnabled = false;
        }

        PopulateSpeeds();
        UpdateGapInputs();
        UpdateRepeatedFailureBanner();
    }

    private void UpdateRepeatedFailureBanner()
    {
        int failures = AppServices.Current.ConsecutiveAudioBurnFailures;
        if (failures >= 3)
        {
            RepeatedFailureInfoBar.Title = Loc.T("Having repeated burn issues?");
            RepeatedFailureInfoBar.Message = Loc.F(
                "Audio CD burning has failed {0} times in a row. You can report this bug on GitHub with the error details and stack trace included.",
                failures);
            RepeatedFailureInfoBar.IsOpen = true;
        }
        else
        {
            RepeatedFailureInfoBar.IsOpen = false;
        }
    }

    private void ReportBugButton_Click(object sender, RoutedEventArgs e)
    {
        var ex = AppServices.Current.LastAudioBurnException;
        if (ex is null) return;

        string appVer = AppServices.AppVersionString;
        string osVer = TelemetryMappers.GetSafeOsVersion();
        bool isPortable = AppServices.Current.Settings.IsPortableMode;
        string? context = AppServices.Current.LastAudioBurnContext;

        string details = CrashReportBuilder.FormatExceptionDetails(ex, appVer, osVer, isPortable);
        if (!string.IsNullOrWhiteSpace(context))
            details = context + Environment.NewLine + Environment.NewLine + details;

        try
        {
            var dp = new DataPackage();
            dp.SetText(details);
            Clipboard.SetContent(dp);
        }
        catch { }

        string url = CrashReportBuilder.BuildGitHubIssueUrl(
            ex,
            appVer,
            osVer,
            isPortable,
            titlePrefix: "[Bug]",
            contextNote: context);
        SettingsPage.OpenExternalUrl(url);
    }

    private void PopulateSpeeds()
    {
        var drive = DriveComboBox.SelectedItem as DriveModel;
        SpeedComboBox.ItemsSource = Loc.LocalizeSpeeds(drive?.SupportedWriteSpeeds ?? [new DriveSpeedModel(0, 0)]);
        SpeedComboBox.DisplayMemberPath = nameof(DriveSpeedModel.DisplayText);
        SpeedComboBox.SelectedIndex = 0;
    }

    private void DriveComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => PopulateSpeeds();

    private void GapModeRadio_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateGapInputs();

    private void UpdateGapInputs()
    {
        if (PauseSecondsBox is null || CrossfadeSecondsBox is null) return;
        PauseSecondsBox.IsEnabled = GapModeRadio.SelectedIndex == 0;
        CrossfadeSecondsBox.IsEnabled = GapModeRadio.SelectedIndex == 3;
    }

    private AudioGapMode GetGapMode() => GapModeRadio.SelectedIndex switch
    {
        1 => AudioGapMode.DaoGapless,
        2 => AudioGapMode.CustomGaps,
        3 => AudioGapMode.Crossfade,
        _ => AudioGapMode.TaoPause
    };

    private async void ContentDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        if (_isBurning) return;

        var drive = DriveComboBox.SelectedItem as DriveModel;
        if (drive is null) return;

        var gapMode = GetGapMode();
        int pauseSeconds = (int)Math.Round(SanitizeNumberBoxValue(PauseSecondsBox.Value, 0, 10, 2));
        double crossfadeSeconds = SanitizeNumberBoxValue(CrossfadeSecondsBox.Value, 0.5, 15.0, 3.0);
        int copies = (int)Math.Round(SanitizeNumberBoxValue(CopiesBox.Value, 1, 99, 1));

        var s = AppServices.Current.Settings.Current;
        s.AudioPauseLength = pauseSeconds;
        s.AudioBurnGapless = gapMode == AudioGapMode.DaoGapless;
        s.AudioCrossfadingDuration = gapMode == AudioGapMode.Crossfade ? crossfadeSeconds : 0;
        s.CDTextEnabled = CdTextCheckBox.IsChecked == true;
        s.AudioCloseDisc = FinalizeCheckBox.IsChecked == true;
        s.AudioBurnEject = EjectCheckBox.IsChecked == true;
        AppServices.Current.Settings.Save();

        var options = new AudioBurnOptions
        {
            Drive = drive,
            WriteSpeedKBps = (SpeedComboBox.SelectedItem as DriveSpeedModel)?.SpeedKBps ?? 0,
            GapMode = gapMode,
            PauseSeconds = pauseSeconds,
            CrossfadeSeconds = gapMode == AudioGapMode.Crossfade ? crossfadeSeconds : 0,
            EnableCdText = CdTextCheckBox.IsChecked == true,
            ReplayGainMode = s.AudioReplayGain,
            FinalizeDisc = FinalizeCheckBox.IsChecked == true,
            TestBurn = SimulateCheckBox.IsChecked == true,
            EjectAfterBurn = EjectCheckBox.IsChecked == true,
            Copies = copies
        };

        _isBurning = true;
        OptionsPanel.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;
        IsPrimaryButtonEnabled = false;
        CloseButtonText = string.Empty;
        StatusInfoBar.IsOpen = false;
        CancelBurnButton.IsEnabled = true;

        var log = new StringBuilder();
        void AppendLog(string msg)
        {
            log.AppendLine($"[{DateTime.Now:HH:mm:ss}] {msg}");
            EventLogBox.Text = log.ToString();
            CDBurner10.Core.Utilities.DiagnosticLogger.Info("BurnAudio", msg);
        }

        AppendLog(Loc.F("Starting Audio CD burn ({0} tracks) to {1}...", _compilation.Tracks.Count, drive.DisplayName));
        var sw = Stopwatch.StartNew();
        _cts = new CancellationTokenSource();
        string lastLogged = string.Empty;

        _cancelGuard.BeginSession(
            drive,
            options.TestBurn,
            CancelBurnButton,
            () => XamlRoot,
            () =>
            {
                _cts?.Cancel();
                _burner.Cancel();
            },
            customConfirmAsync: (title, msg, dismissCt) => CancelConfirmOverlay.ShowConfirmAsync(title, msg, dismissCt),
            registerForWindowClose: false);

        using var op = AppServices.Current.Operations.Begin(
            Loc.T("Burn Audio CD"),
            Loc.F("Burning Audio CD ({0} track(s)) to {1}...", _compilation.Tracks.Count, drive.DisplayName));

        var progress = new Progress<BurnProgress>(p =>
        {
            _cancelGuard.ReportProgress(p);
            BurnProgressBar.Value = Math.Clamp(p.Percent, 0, 100);
            PhaseText.Text = string.IsNullOrWhiteSpace(p.Message) ? $"{Loc.T(p.Phase.ToString())} ({p.Percent}%)" : Loc.TranslateDynamicStatus(p.Message);
            BufferText.Text = $"{Loc.T("Device Buffer")}: {p.BufferPercent}%";
            var rem = p.TimeRemaining > TimeSpan.Zero ? $" • {Loc.T("Remaining")}: {FormatHelper.FormatDuration(p.TimeRemaining)}" : string.Empty;
            TimeText.Text = $"{Loc.T("Elapsed")}: {FormatHelper.FormatDuration(sw.Elapsed)}{rem}";
            op.Report(p);
            if (!string.IsNullOrWhiteSpace(p.Message) && p.Message != lastLogged && p.Phase != BurnPhase.Burning)
            {
                lastLogged = p.Message;
                AppendLog(p.Message);
            }
        });

        var mediaType = AppServices.Current.GetMediaTypeForDrive(drive);
        var driveManufacturer = AppServices.GetDriveManufacturer(drive);
        var audioMode = TelemetryMappers.MapAudioMode(gapMode);

        try
        {
            await _burner.BurnAsync(_compilation, options, progress, _cts.Token);
            AppServices.Current.ResetAudioBurnFailures();
            UpdateRepeatedFailureBanner();
            AppendLog(Loc.T("Audio CD burned successfully."));
            StatusInfoBar.Severity = InfoBarSeverity.Success;
            StatusInfoBar.Title = Loc.T("Audio CD Burned");
            StatusInfoBar.Message = Loc.T("Your Audio CD has been created successfully.");
            StatusInfoBar.IsOpen = true;
            op.Complete(Loc.T("Your Audio CD has been created successfully."));
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.BurnAudio,
                TelemetryOutcome.Succeeded,
                TelemetryMediaCategory.Cd,
                TelemetryFileSystem.AudioCd,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                mediaType: mediaType,
                driveManufacturer: driveManufacturer,
                audioMode: audioMode,
                failureStage: TelemetryFailureStage.None);

            if (ShutdownCheckBox.IsChecked == true && !_cts.IsCancellationRequested)
            {
                AppendLog(Loc.T("Initiating system shutdown..."));
                SystemPowerHelper.ShutdownComputer();
            }
        }
        catch (OperationCanceledException)
        {
            op.Cancel();
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.BurnAudio,
                TelemetryOutcome.Cancelled,
                TelemetryMediaCategory.Cd,
                TelemetryFileSystem.AudioCd,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                errorCategory: TelemetryErrorCategory.Cancelled,
                mediaType: mediaType,
                driveManufacturer: driveManufacturer,
                audioMode: audioMode,
                failureStage: _burner.LastFailureStage);
            AppendLog(Loc.T("Burn cancelled by user."));
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Title = Loc.T("Cancelled");
            StatusInfoBar.Message = Loc.T("Audio CD burn was cancelled.");
            StatusInfoBar.IsOpen = true;
        }
        catch (Exception ex)
        {
            op.Fail(ex.Message);
            var stage = _burner.LastFailureStage;
            string contextNote = $"Audio CD burn failed repeatedly (mode: {TelemetryMappers.ToSnakeCase(audioMode)}, stage: {TelemetryMappers.ToSnakeCase(stage)}, media: {TelemetryMappers.ToSnakeCase(mediaType)}, drive: {TelemetryMappers.ToSnakeCase(driveManufacturer)}, cd_text: {options.EnableCdText}, finalize: {options.FinalizeDisc}).";
            AppServices.Current.RecordAudioBurnFailure(ex, contextNote);
            UpdateRepeatedFailureBanner();
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.BurnAudio,
                TelemetryOutcome.Failed,
                TelemetryMediaCategory.Cd,
                TelemetryFileSystem.AudioCd,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                errorCategory: TelemetryMappers.MapExceptionToErrorCategory(ex),
                mediaType: mediaType,
                driveManufacturer: driveManufacturer,
                audioMode: audioMode,
                failureStage: stage);
            AppendLog($"{Loc.T("ERROR")}: {ex.Message}");
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = Loc.T("Burn Failed");
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
        finally
        {
            _cancelGuard.EndSession();
            _cts?.Dispose();
            _cts = null;
            _isBurning = false;
            CancelBurnButton.IsEnabled = false;
            CloseButtonText = Loc.T("Close");
        }
    }

    private static double SanitizeNumberBoxValue(double value, double min, double max, double defaultValue) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : defaultValue;

    private async void CancelBurnButton_Click(object sender, RoutedEventArgs e)
    {
        await _cancelGuard.RequestCancelAsync();
    }

    private void ContentDialog_Closing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (_isBurning)
        {
            args.Cancel = true;
            _ = _cancelGuard.RequestCancelAsync();
        }
    }
}
