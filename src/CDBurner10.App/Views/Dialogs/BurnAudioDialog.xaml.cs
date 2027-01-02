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
    private TaskCompletionSource<bool>? _nextCopyTcs;
    private DiscInfoModel? _currentDiscInfo;
    private int _mediaRefreshGeneration;
    private bool _isInitialized;
    private bool _updatingModeControls;
    private bool _savedFinalizeChecked;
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

        _savedFinalizeChecked = s.AudioCloseDisc;
        CdTextCheckBox.IsChecked = s.CDTextEnabled;
        FinalizeCheckBox.IsChecked = s.AudioCloseDisc;
        EjectCheckBox.IsChecked = s.AudioBurnEject;

        var drives = AppServices.Current.Drives;
        DriveComboBox.ItemsSource = drives;
        DriveComboBox.DisplayMemberPath = nameof(DriveModel.DisplayName);
        DriveComboBox.SelectedItem = drives.FirstOrDefault(d => d.Letter == preferredDrive?.Letter)
                                     ?? drives.FirstOrDefault();

        PopulateSpeeds();
        _isInitialized = true;
        UpdateGapInputs();
        UpdateRepeatedFailureBanner();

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
        else
        {
            _ = RefreshSelectedDriveAsync(DriveComboBox.SelectedItem as DriveModel);
        }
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

    private void PopulateSpeeds(int preferredSpeedKBps = -1)
    {
        var drive = DriveComboBox.SelectedItem as DriveModel;
        var speeds = Loc.LocalizeSpeeds(drive?.SupportedWriteSpeeds ?? [new DriveSpeedModel(0, 0)]);
        SpeedComboBox.ItemsSource = speeds;
        SpeedComboBox.DisplayMemberPath = nameof(DriveSpeedModel.DisplayText);

        int idx = 0;
        if (preferredSpeedKBps >= 0)
        {
            int found = speeds.FindIndex(s => s.SpeedKBps == preferredSpeedKBps);
            if (found >= 0) idx = found;
        }
        SpeedComboBox.SelectedIndex = idx;
    }

    private void DriveComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var drive = DriveComboBox.SelectedItem as DriveModel;
        PopulateSpeeds();
        if (_isInitialized && !_isBurning)
        {
            _ = RefreshSelectedDriveAsync(drive);
        }
    }

    private async Task RefreshSelectedDriveAsync(DriveModel? drive)
    {
        int generation = ++_mediaRefreshGeneration;
        if (_isBurning) return;

        if (drive is null)
        {
            _currentDiscInfo = null;
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Title = Loc.T("No Optical Drive Detected");
            StatusInfoBar.Message = Loc.T("Connect a CD writer before burning an Audio CD.");
            StatusInfoBar.IsOpen = true;
            IsPrimaryButtonEnabled = false;
            UpdateGapInputs();
            return;
        }

        if (_compilation.Tracks.Count == 0)
        {
            _currentDiscInfo = null;
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Title = Loc.T("No Tracks");
            StatusInfoBar.Message = Loc.T("Add at least one audio track to the compilation first.");
            StatusInfoBar.IsOpen = true;
            IsPrimaryButtonEnabled = false;
            UpdateGapInputs();
            return;
        }

        int prevSpeed = (SpeedComboBox.SelectedItem as DriveSpeedModel)?.SpeedKBps ?? -1;
        DiscInfoModel info;
        try
        {
            info = await drive.RefreshDiscInfoAsync();
        }
        catch (Exception ex)
        {
            if (generation != _mediaRefreshGeneration || _isBurning) return;
            _currentDiscInfo = null;
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Title = Loc.T("Drive Refresh Failed");
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
            IsPrimaryButtonEnabled = false;
            UpdateGapInputs();
            return;
        }

        if (generation != _mediaRefreshGeneration || _isBurning) return;

        _currentDiscInfo = info;
        PopulateSpeeds(prevSpeed);

        if (!info.HasDisc)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Title = Loc.T("No Disc Inserted");
            StatusInfoBar.Message = Loc.T("Insert a writable CD-R or CD-RW disc to burn an Audio CD.");
            StatusInfoBar.IsOpen = true;
            IsPrimaryButtonEnabled = false;
        }
        else if (!info.IsCd)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Title = Loc.T("Not a CD");
            StatusInfoBar.Message = Loc.F("Inserted media ({0}) is not a CD. Audio CD burning requires a writable CD-R or CD-RW disc.", info.DiscTypeDescription);
            StatusInfoBar.IsOpen = true;
            IsPrimaryButtonEnabled = false;
        }
        else if (!info.IsBlank && !info.IsNextSessionAllowed)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Title = Loc.T("Disc Not Writable");
            StatusInfoBar.Message = Loc.T("The inserted CD is finalized or not writable. Insert a blank or appendable CD-R/CD-RW disc.");
            StatusInfoBar.IsOpen = true;
            IsPrimaryButtonEnabled = false;
        }
        else if (!info.IsBlank)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Informational;
            StatusInfoBar.Title = Loc.T("Appendable CD Detected");
            StatusInfoBar.Message = Loc.T("This CD already contains data. Track-at-Once (TAO) will be used without CD-Text.");
            StatusInfoBar.IsOpen = true;
            IsPrimaryButtonEnabled = true;
        }
        else
        {
            StatusInfoBar.IsOpen = false;
            IsPrimaryButtonEnabled = true;
        }

        UpdateGapInputs();
    }

    private void GapModeRadio_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateGapInputs();

    private void PauseSecondsBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args) => UpdateGapInputs();

    private void ModeOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_updatingModeControls) return;
        if (ReferenceEquals(sender, FinalizeCheckBox) && FinalizeCheckBox.IsEnabled)
        {
            _savedFinalizeChecked = FinalizeCheckBox.IsChecked == true;
        }
        UpdateGapInputs();
    }

    private void UpdateGapInputs()
    {
        if (PauseSecondsBox is null || CrossfadeSecondsBox is null || FinalizeCheckBox is null || CdTextCheckBox is null || WriteMethodHintText is null)
            return;

        var gapMode = GetGapMode();
        bool daoForced = gapMode != AudioGapMode.TaoPause;
        PauseSecondsBox.IsEnabled = gapMode == AudioGapMode.TaoPause;
        CrossfadeSecondsBox.IsEnabled = gapMode == AudioGapMode.Crossfade;

        _updatingModeControls = true;
        try
        {
            if (daoForced)
            {
                FinalizeCheckBox.IsChecked = true;
                FinalizeCheckBox.IsEnabled = false;
            }
            else
            {
                FinalizeCheckBox.IsEnabled = true;
                FinalizeCheckBox.IsChecked = _savedFinalizeChecked;
            }
        }
        finally
        {
            _updatingModeControls = false;
        }

        int pauseVal = (int)Math.Round(SanitizeNumberBoxValue(PauseSecondsBox.Value, 0, 10, 2));
        bool cdTextOn = CdTextCheckBox.IsChecked == true;
        bool finalizeOn = FinalizeCheckBox.IsChecked == true;
        bool simulateOn = SimulateCheckBox?.IsChecked == true;
        bool isBlank = _currentDiscInfo is null || !_currentDiscInfo.HasDisc || _currentDiscInfo.IsBlank;
        bool willUseDao = isBlank && (daoForced || (cdTextOn && finalizeOn && AudioBurner.HasAnyCdText(_compilation)));

        var hints = new List<string>();
        if (daoForced)
        {
            hints.Add(Loc.T("Disc-at-Once (DAO) always finalizes the disc."));
        }
        else if (pauseVal != 2 && !willUseDao)
        {
            hints.Add(Loc.F("Custom {0}s pauses require Disc-at-Once (DAO) with CD-Text and Finalize on a blank CD; Track-at-Once (TAO) uses a fixed 2-second pause.", pauseVal));
        }
        else if (willUseDao)
        {
            hints.Add(Loc.T("Will write in Disc-at-Once (DAO) mode to preserve CD-Text and pause lengths. The disc will be finalized."));
        }

        if (simulateOn && !willUseDao)
        {
            hints.Add(Loc.T("Test burns (simulation) require Disc-at-Once (DAO) mode on a blank CD-R/CD-RW."));
        }

        if (hints.Count > 0)
        {
            WriteMethodHintText.Text = string.Join(" ", hints);
            WriteMethodHintText.Visibility = Visibility.Visible;
        }
        else
        {
            WriteMethodHintText.Text = string.Empty;
            WriteMethodHintText.Visibility = Visibility.Collapsed;
        }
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

        bool finalizeDisc = gapMode != AudioGapMode.TaoPause || _savedFinalizeChecked;
        var s = AppServices.Current.Settings.Current;
        s.AudioPauseLength = pauseSeconds;
        s.AudioBurnGapless = gapMode == AudioGapMode.DaoGapless;
        s.AudioCrossfadingDuration = gapMode == AudioGapMode.Crossfade ? crossfadeSeconds : 0;
        s.CDTextEnabled = CdTextCheckBox.IsChecked == true;
        s.AudioCloseDisc = _savedFinalizeChecked;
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
            FinalizeDisc = finalizeDisc,
            TestBurn = SimulateCheckBox.IsChecked == true,
            EjectAfterBurn = EjectCheckBox.IsChecked == true,
            Copies = copies,
            ConfirmNextCopyAsync = (nextCopy, totalCopies, ct) => ShowNextCopyPromptAsync(nextCopy, totalCopies, ct)
        };

        _isBurning = true;
        OptionsPanel.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;
        BurnProgressBar.Value = 0;
        IsPrimaryButtonEnabled = false;
        CloseButtonText = string.Empty;
        StatusInfoBar.IsOpen = false;
        CancelBurnButton.IsEnabled = true;

        var logLines = new List<string>();
        bool logFlushQueued = false;
        void FlushLog()
        {
            logFlushQueued = false;
            EventLogBox.Text = string.Join(Environment.NewLine, logLines);
        }
        void AppendLog(string msg)
        {
            logLines.Add($"[{DateTime.Now:HH:mm:ss}] {msg}");
            if (logLines.Count > 500)
                logLines.RemoveRange(0, logLines.Count - 500);
            if (!logFlushQueued)
            {
                logFlushQueued = true;
                if (DispatcherQueue is { } dq)
                    dq.TryEnqueue(FlushLog);
                else
                    FlushLog();
            }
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
            registerForWindowClose: true);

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

        var mediaType = _currentDiscInfo is { HasDisc: true } info
            ? TelemetryMappers.MapMediaType(info.DiscType)
            : AppServices.Current.GetMediaTypeForDrive(drive);
        var driveManufacturer = AppServices.GetDriveManufacturer(drive);
        TelemetryAudioMode GetEffectiveAudioMode() =>
            _burner.EffectiveAudioMode != TelemetryAudioMode.None
                ? _burner.EffectiveAudioMode
                : TelemetryMappers.MapAudioMode(gapMode);

        try
        {
            await _burner.BurnAsync(_compilation, options, progress, _cts.Token);
            var audioMode = GetEffectiveAudioMode();
            if (_burner.IsCancelled)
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
                StatusInfoBar.Message = Loc.T("Multi-copy burn stopped. Remaining copies were cancelled.");
                StatusInfoBar.IsOpen = true;
                IsPrimaryButtonEnabled = _compilation.Tracks.Count > 0 && DriveComboBox.SelectedItem is DriveModel;
            }
            else
            {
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
        }
        catch (OperationCanceledException)
        {
            var audioMode = GetEffectiveAudioMode();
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
            IsPrimaryButtonEnabled = _compilation.Tracks.Count > 0 && DriveComboBox.SelectedItem is DriveModel;
        }
        catch (Exception ex)
        {
            var audioMode = GetEffectiveAudioMode();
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
            IsPrimaryButtonEnabled = _compilation.Tracks.Count > 0 && DriveComboBox.SelectedItem is DriveModel;
        }
        finally
        {
            NextCopyOverlay.Visibility = Visibility.Collapsed;
            _nextCopyTcs?.TrySetResult(false);
            _nextCopyTcs = null;
            _cancelGuard.EndSession();
            _cts?.Dispose();
            _cts = null;
            _isBurning = false;
            CancelBurnButton.IsEnabled = false;
            CloseButtonText = Loc.T("Close");
        }
    }

    private Task<bool> ShowNextCopyPromptAsync(int nextCopy, int totalCopies, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Show()
        {
            _nextCopyTcs?.TrySetResult(false);
            _nextCopyTcs = tcs;
            NextCopyTitleText.Text = Loc.F("Insert Blank Disc (Copy {0} of {1})", nextCopy, totalCopies);
            NextCopyMessageText.Text = Loc.F("Copy {0} finished. Insert a blank CD-R or CD-RW disc into the selected drive, then click Burn Next Copy to continue.", nextCopy - 1);
            NextCopyOverlay.Visibility = Visibility.Visible;
            NextCopyContinueButton.Focus(FocusState.Programmatic);
        }

        if (DispatcherQueue is { } dq)
            dq.TryEnqueue(Show);
        else
            Show();

        var reg = ct.Register(() =>
        {
            void Dismiss()
            {
                if (ReferenceEquals(_nextCopyTcs, tcs))
                {
                    NextCopyOverlay.Visibility = Visibility.Collapsed;
                    _nextCopyTcs = null;
                    tcs.TrySetResult(false);
                }
            }
            if (DispatcherQueue is { } dq2)
                dq2.TryEnqueue(Dismiss);
            else
                Dismiss();
        });
        _ = tcs.Task.ContinueWith(_ => reg.Dispose(), TaskScheduler.Default);
        return tcs.Task;
    }

    private void NextCopyContinueButton_Click(object sender, RoutedEventArgs e)
    {
        NextCopyOverlay.Visibility = Visibility.Collapsed;
        var tcs = _nextCopyTcs;
        _nextCopyTcs = null;
        tcs?.TrySetResult(true);
    }

    private void NextCopyCancelButton_Click(object sender, RoutedEventArgs e)
    {
        NextCopyOverlay.Visibility = Visibility.Collapsed;
        var tcs = _nextCopyTcs;
        _nextCopyTcs = null;
        tcs?.TrySetResult(false);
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
