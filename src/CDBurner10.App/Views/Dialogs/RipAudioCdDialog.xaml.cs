using System.Diagnostics;
using CDBurner10.App.Converters;
using CDBurner10.App.Services;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Ripping;
using CDBurner10.Core.Telemetry;
using CDBurner10.Core.Utilities;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace CDBurner10.App.Views.Dialogs;

public sealed record AudioCdTrackRow(int TrackNumber, string TrackLabel, string SizeLabel, string DurationLabel);

public sealed partial class RipAudioCdDialog : ContentDialog
{
    private CancellationTokenSource? _ripCts;
    private DiscGrabber? _activeGrabber;
    private bool _isRipping;
    private bool _isLoadingTracks;
    private int _loadGeneration;
    private List<string>? _pendingPrimaryResult;

    public IReadOnlyList<string> RippedFiles { get; private set; } = [];

    public RipAudioCdDialog(DriveModel? preferredDrive)
    {
        InitializeComponent();

        var drives = AppServices.Current.Drives;
        DriveComboBox.ItemsSource = drives;
        DriveComboBox.DisplayMemberPath = nameof(DriveModel.DisplayName);
        DriveComboBox.SelectedItem = drives.FirstOrDefault(d => d.Letter == preferredDrive?.Letter)
                                     ?? drives.FirstOrDefault();

        AudioTracksListView.SelectionChanged += (_, _) =>
        {
            _pendingPrimaryResult = null;
            UpdateActionButtonsState();
        };

        IsPrimaryButtonEnabled = false;
        IsSecondaryButtonEnabled = false;
        PopulateReadSpeeds(DriveComboBox.SelectedItem as DriveModel);
        _ = LoadTracksAsync();
    }

    private void PopulateReadSpeeds(DriveModel? drive)
    {
        int prevSpeed = (ReadSpeedComboBox.SelectedItem as DriveSpeedModel)?.SpeedKBps ?? 0;
        var speeds = Loc.LocalizeSpeeds(DriveModel.BuildReadSpeedPresets(drive?.MaxReadSpeed ?? 0, OpticalDiscType.CdRom));
        ReadSpeedComboBox.ItemsSource = speeds;
        ReadSpeedComboBox.DisplayMemberPath = nameof(DriveSpeedModel.DisplayText);
        ReadSpeedComboBox.SelectedItem = speeds.FirstOrDefault(s => s.SpeedKBps == prevSpeed) ?? speeds[0];
    }

    private async Task LoadTracksAsync()
    {
        int generation = ++_loadGeneration;
        _pendingPrimaryResult = null;
        _isLoadingTracks = false;

        var drive = DriveComboBox.SelectedItem as DriveModel;
        PopulateReadSpeeds(drive);
        if (drive is null)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Informational;
            StatusInfoBar.Title = Loc.T("No Optical Drive");
            StatusInfoBar.Message = Loc.T("Connect an optical drive containing an Audio CD.");
            StatusInfoBar.IsOpen = true;
            AudioTracksListView.ItemsSource = null;
            RipStatusText.Text = string.Empty;
            UpdateActionButtonsState();
            return;
        }

        _isLoadingTracks = true;
        UpdateActionButtonsState();
        RipStatusText.Text = Loc.T("Scanning Audio CD tracks...");

        try
        {
            var info = await drive.RefreshDiscInfoAsync();
            if (generation != _loadGeneration || _isRipping)
                return;

            PopulateReadSpeeds(drive);
            var audioTracks = info.Sessions
                .SelectMany(s => s.Tracks)
                .Where(t => t.IsAudio)
                .Select(t => new AudioCdTrackRow(
                    t.TrackNumber,
                    Loc.F("Track {0:D2}", t.TrackNumber),
                    FormatHelper.FormatBytes(t.SizeBytes),
                    FormatHelper.FormatDuration(t.AudioDuration)))
                .ToList();

            AudioTracksListView.ItemsSource = audioTracks;
            if (audioTracks.Count == 0)
            {
                StatusInfoBar.Severity = InfoBarSeverity.Warning;
                StatusInfoBar.Title = Loc.T("No Audio Tracks Found");
                StatusInfoBar.Message = Loc.T("Insert an Audio CD into the selected drive and click Refresh.");
                StatusInfoBar.IsOpen = true;
                RipStatusText.Text = string.Empty;
            }
            else
            {
                StatusInfoBar.IsOpen = false;
                AudioTracksListView.SelectAll();
                RipStatusText.Text = Loc.F("{0} audio track(s) available.", audioTracks.Count);
            }
        }
        catch (Exception ex)
        {
            if (generation != _loadGeneration || _isRipping)
                return;

            AudioTracksListView.ItemsSource = null;
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = Loc.T("Disc Scan Failed");
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
            RipStatusText.Text = string.Empty;
        }
        finally
        {
            if (generation == _loadGeneration)
            {
                _isLoadingTracks = false;
                UpdateActionButtonsState();
            }
        }
    }

    private void UpdateActionButtonsState()
    {
        bool canAct = !_isRipping &&
                      !_isLoadingTracks &&
                      DriveComboBox.SelectedItem is DriveModel &&
                      AudioTracksListView.SelectedItems.Count > 0;
        IsPrimaryButtonEnabled = canAct;
        IsSecondaryButtonEnabled = canAct;
    }

    private void DriveComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isRipping) _ = LoadTracksAsync();
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_isRipping) _ = LoadTracksAsync();
    }

    private void CancelRipButton_Click(object sender, RoutedEventArgs e)
    {
        CancelRipButton.IsEnabled = false;
        RipStatusText.Text = Loc.T("Cancelling rip...");
        _ripCts?.Cancel();
        _activeGrabber?.Cancel();
    }

    private void ContentDialog_Closing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (_isRipping && args.Result == ContentDialogResult.None)
        {
            args.Cancel = true;
            CancelRipButton.IsEnabled = false;
            RipStatusText.Text = Loc.T("Cancelling rip...");
            _ripCts?.Cancel();
            _activeGrabber?.Cancel();
            return;
        }

        _loadGeneration++;
    }

    private async void ContentDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_pendingPrimaryResult is { Count: > 0 } pending)
        {
            RippedFiles = pending;
            _pendingPrimaryResult = null;
            return;
        }

        var deferral = args.GetDeferral();
        try
        {
            var outcome = await RipSelectedAsync(exportFolder: null);
            if (outcome is null || outcome.RippedPaths.Count == 0)
            {
                args.Cancel = true;
                return;
            }

            RippedFiles = outcome.RippedPaths;

            if (outcome.TotalPaddedSectors > 0 || outcome.SkippedTracks.Count > 0)
            {
                var details = BuildWarningDetails(outcome);
                StatusInfoBar.Severity = InfoBarSeverity.Warning;
                StatusInfoBar.Title = Loc.T("Rip Completed with Read Warnings");
                StatusInfoBar.Message = Loc.F("Ripped {0} WAV track(s) ({1}).", outcome.RippedPaths.Count, string.Join("; ", details));
                StatusInfoBar.IsOpen = true;
                _pendingPrimaryResult = outcome.RippedPaths;
                args.Cancel = true;
            }
        }
        finally
        {
            deferral.Complete();
        }
    }

    private static List<string> BuildWarningDetails(RipBatchOutcome outcome)
    {
        var details = new List<string>();
        if (outcome.TotalPaddedSectors > 0)
            details.Add(Loc.F("{0} scratched sector(s) padded across {1}", outcome.TotalPaddedSectors, string.Join(", ", outcome.PaddedTracks)));
        if (outcome.SkippedTracks.Count > 0)
            details.Add(Loc.F("skipped unreadable: {0}", string.Join(", ", outcome.SkippedTracks)));
        return details;
    }

    private async void ContentDialog_SecondaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true; // Keep dialog open to show export result
        var deferral = args.GetDeferral();
        try
        {
            var folder = await FilePickerHelper.PickFolderAsync(PickerLocationId.MusicLibrary);
            if (string.IsNullOrWhiteSpace(folder)) return;

            var outcome = await RipSelectedAsync(exportFolder: folder);
            if (outcome is { RippedPaths.Count: > 0 })
            {
                if (outcome.TotalPaddedSectors > 0 || outcome.SkippedTracks.Count > 0)
                {
                    var details = BuildWarningDetails(outcome);
                    StatusInfoBar.Severity = InfoBarSeverity.Warning;
                    StatusInfoBar.Title = Loc.T("Tracks Exported with Read Warnings");
                    StatusInfoBar.Message = Loc.F("Exported {0} WAV track(s) to '{1}' ({2}).", outcome.RippedPaths.Count, folder, string.Join("; ", details));
                    StatusInfoBar.IsOpen = true;
                }
                else
                {
                    StatusInfoBar.Severity = InfoBarSeverity.Success;
                    StatusInfoBar.Title = Loc.T("Tracks Exported");
                    StatusInfoBar.Message = Loc.F("Exported {0} WAV track(s) to '{1}'.", outcome.RippedPaths.Count, folder);
                    StatusInfoBar.IsOpen = true;
                }
            }
        }
        finally
        {
            deferral.Complete();
        }
    }

    private sealed record RipBatchOutcome(
        List<string> RippedPaths,
        int TotalPaddedSectors,
        List<string> PaddedTracks,
        List<string> SkippedTracks);

    private async Task<RipBatchOutcome?> RipSelectedAsync(string? exportFolder)
    {
        var drive = DriveComboBox.SelectedItem as DriveModel;
        var selected = AudioTracksListView.SelectedItems.OfType<AudioCdTrackRow>().ToList();
        if (drive is null || selected.Count == 0) return null;

        _isRipping = true;
        _ripCts = new CancellationTokenSource();
        var ct = _ripCts.Token;

        StatusInfoBar.IsOpen = false;
        SetRipBusyUi(true);
        RipProgressBar.Value = 0;
        _ = RiplockBadge.RefreshForReadAsync(drive.Letter);

        var grabber = new DiscGrabber();
        _activeGrabber = grabber;
        var ripped = new List<string>();
        var paddedTracks = new List<string>();
        var skippedTracks = new List<string>();
        int totalPaddedSectors = 0;
        bool recoverScratches = RecoverBadSectorsCheckBox.IsChecked == true;
        int readSpeed = (ReadSpeedComboBox.SelectedItem as DriveSpeedModel)?.SpeedKBps ?? 0;

        using var op = AppServices.Current.Operations.Begin(
            Loc.T("Rip Audio CD"),
            Loc.F("Ripping {0} track(s) from {1}...", selected.Count, drive.DisplayName));
        var sw = Stopwatch.StartNew();
        var mediaType = AppServices.Current.GetMediaTypeForDrive(drive);
        var driveManufacturer = AppServices.GetDriveManufacturer(drive);

        try
        {
            RipStatusText.Text = Loc.T("Refreshing Audio CD table of contents...");
            var freshInfo = await drive.RefreshDiscInfoAsync();
            ct.ThrowIfCancellationRequested();
            var freshAudioTrackNumbers = freshInfo.Sessions
                .SelectMany(s => s.Tracks)
                .Where(t => t.IsAudio)
                .Select(t => t.TrackNumber)
                .ToHashSet();
            if (selected.Any(t => !freshAudioTrackNumbers.Contains(t.TrackNumber)))
            {
                throw new InvalidOperationException(Loc.T("The disc changed since the last scan. Click Refresh and try again."));
            }

            for (int i = 0; i < selected.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var tr = selected[i];
                var wavPath = string.IsNullOrWhiteSpace(exportFolder)
                    ? AppServices.Current.Settings.GetTempRipFileName($"Track_{tr.TrackNumber:D2}", ".wav")
                    : GetUniqueExportPath(exportFolder, $"Track_{tr.TrackNumber:D2}", ".wav");
                int idx = i;
                var prog = new Progress<BurnProgress>(p =>
                {
                    double combined = Math.Clamp((idx * 100.0 + p.Percent) / selected.Count, 0, 100);
                    RipProgressBar.Value = combined;
                    string spd = p.ReadSpeedKBps > 0
                        ? $" • {DriveModel.CalculateSpeedMultiplier(p.ReadSpeedKBps, OpticalDiscType.CdRom):0.0}×"
                        : string.Empty;
                    RipStatusText.Text = Loc.F("Ripping Track {0:D2} ({1}/{2})... {3}%", tr.TrackNumber, idx + 1, selected.Count, p.Percent) +
                                         spd +
                                         $" • {Loc.T("Drive Read Buffer")}: {Math.Clamp(p.BufferPercent, 0, 100)}%";
                    op.Report(combined, BurnPhase.Grabbing, p.TimeRemaining);
                });

                var opts = new GrabOptions
                {
                    Drive = drive,
                    TargetPath = wavPath,
                    ReadSpeedKBps = readSpeed,
                    IgnoreBadBlocks = recoverScratches,
                    NumberOfReadRetries = 3
                };

                try
                {
                    var result = await grabber.GrabTrackAsync(opts, tr.TrackNumber, isAudio: true, prog, ct);
                    ripped.Add(wavPath);
                    if (result.BadSectorCount > 0)
                    {
                        totalPaddedSectors += result.BadSectorCount;
                        paddedTracks.Add($"Track {tr.TrackNumber:D2} ({result.BadSectorCount})");
                    }
                }
                catch (OperationCanceledException)
                {
                    PathHelper.TryDeleteFile(wavPath);
                    throw;
                }
                catch (Exception trackEx)
                {
                    PathHelper.TryDeleteFile(wavPath);
                    skippedTracks.Add(Loc.F("Track {0:D2}", tr.TrackNumber));
                    RipStatusText.Text = Loc.F("Skipped unreadable Track {0:D2}: {1}", tr.TrackNumber, trackEx.Message);
                }
            }

            if (ripped.Count == 0 && skippedTracks.Count > 0)
            {
                string failMsg = Loc.F("Could not read any selected track ({0}). Enable scratch recovery or lower the read speed.", string.Join(", ", skippedTracks));
                StatusInfoBar.Severity = InfoBarSeverity.Error;
                StatusInfoBar.Title = Loc.T("Rip Failed");
                StatusInfoBar.Message = failMsg;
                StatusInfoBar.IsOpen = true;
                RipStatusText.Text = Loc.T("No tracks could be ripped.");
                op.Fail(failMsg);
                AppServices.Current.TrackOperationCompleted(
                    TelemetryOperation.RipAudio,
                    TelemetryOutcome.Failed,
                    TelemetryMediaCategory.Cd,
                    TelemetryFileSystem.AudioCd,
                    durationSeconds: (int)sw.Elapsed.TotalSeconds,
                    errorCategory: TelemetryErrorCategory.IoOrMedia,
                    mediaType: mediaType,
                    driveManufacturer: driveManufacturer);
                return null;
            }

            string warnSuffix = totalPaddedSectors > 0 || skippedTracks.Count > 0
                ? $" ({Loc.F("{0} sector(s) padded, {1} skipped", totalPaddedSectors, skippedTracks.Count)})"
                : string.Empty;
            RipStatusText.Text = Loc.F("Finished ripping {0} track(s){1}.", ripped.Count, warnSuffix);
            op.Complete(Loc.F("Ripped {0} track(s){1}.", ripped.Count, warnSuffix));
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.RipAudio,
                TelemetryOutcome.Succeeded,
                TelemetryMediaCategory.Cd,
                TelemetryFileSystem.AudioCd,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                mediaType: mediaType,
                driveManufacturer: driveManufacturer);
            return new RipBatchOutcome(ripped, totalPaddedSectors, paddedTracks, skippedTracks);
        }
        catch (OperationCanceledException)
        {
            op.Cancel();
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.RipAudio,
                TelemetryOutcome.Cancelled,
                TelemetryMediaCategory.Cd,
                TelemetryFileSystem.AudioCd,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                errorCategory: TelemetryErrorCategory.Cancelled,
                mediaType: mediaType,
                driveManufacturer: driveManufacturer);
            if (string.IsNullOrWhiteSpace(exportFolder))
            {
                foreach (var tempFile in ripped)
                    PathHelper.TryDeleteFile(tempFile);
            }

            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Title = Loc.T("Rip Cancelled");
            StatusInfoBar.Message = string.IsNullOrWhiteSpace(exportFolder) || ripped.Count == 0
                ? Loc.T("Audio CD ripping was cancelled.")
                : Loc.F("Cancelled after exporting {0} completed track(s).", ripped.Count);
            StatusInfoBar.IsOpen = true;
            RipStatusText.Text = Loc.T("Rip cancelled.");
            return null;
        }
        catch (Exception ex)
        {
            op.Fail(ex.Message);
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.RipAudio,
                TelemetryOutcome.Failed,
                TelemetryMediaCategory.Cd,
                TelemetryFileSystem.AudioCd,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                errorCategory: TelemetryMappers.MapExceptionToErrorCategory(ex),
                mediaType: mediaType,
                driveManufacturer: driveManufacturer);
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = Loc.T("Rip Failed");
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
            return null;
        }
        finally
        {
            RiplockBadge.Reset();
            _activeGrabber = null;
            _ripCts?.Dispose();
            _ripCts = null;
            _isRipping = false;
            SetRipBusyUi(false);
        }
    }

    private void SetRipBusyUi(bool busy)
    {
        if (busy)
        {
            IsPrimaryButtonEnabled = false;
            IsSecondaryButtonEnabled = false;
        }
        else
        {
            UpdateActionButtonsState();
        }
        DriveComboBox.IsEnabled = !busy;
        ReadSpeedComboBox.IsEnabled = !busy;
        RefreshButton.IsEnabled = !busy;
        AudioTracksListView.IsEnabled = !busy;
        RecoverBadSectorsCheckBox.IsEnabled = !busy;
        RipProgressBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CancelRipButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CancelRipButton.IsEnabled = busy;
    }

    private static string GetUniqueExportPath(string folder, string baseName, string extension)
    {
        string candidate = Path.Combine(folder, baseName + extension);
        int suffix = 1;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(folder, $"{baseName}_{suffix}{extension}");
            suffix++;
        }
        return candidate;
    }
}
