using System.Diagnostics;
using CDBurner10.App.Services;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Ripping;
using CDBurner10.Core.Telemetry;
using CDBurner10.Core.Utilities;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CDBurner10.App.Views;

public sealed partial class FinalizeDiscPage : Page
{
    private readonly DvdFinalizerService _finalizer = new();
    private CancellationTokenSource? _scanCts;
    private UnfinalizedDiscAnalysis? _analysis;
    private bool _isBusy;

    public FinalizeDiscPage()
    {
        InitializeComponent();
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        Loaded += FinalizeDiscPage_Loaded;
        Unloaded += FinalizeDiscPage_Unloaded;
    }

    private void FinalizeDiscPage_Loaded(object sender, RoutedEventArgs e)
    {
        AppServices.Current.DrivesRefreshed += OnDrivesRefreshed;
        if (_isBusy) return;
        PopulateDrives();
    }

    private void FinalizeDiscPage_Unloaded(object sender, RoutedEventArgs e)
    {
        AppServices.Current.DrivesRefreshed -= OnDrivesRefreshed;
    }

    private void OnDrivesRefreshed(object? sender, EventArgs e)
    {
        if (_isBusy) return;
        DispatcherQueue.TryEnqueue(PopulateDrives);
    }

    private void PopulateDrives()
    {
        var drives = AppServices.Current.Drives;
        var prev = DriveComboBox.SelectedItem as DriveModel ?? AppServices.Current.SelectedDrive;
        DriveComboBox.ItemsSource = null;
        DriveComboBox.ItemsSource = drives;
        DriveComboBox.DisplayMemberPath = nameof(DriveModel.DisplayName);
        DriveComboBox.SelectedItem = drives.FirstOrDefault(d => d.Letter == prev?.Letter) ?? drives.FirstOrDefault();

        if (drives.Count == 0)
        {
            ShowStatus(InfoBarSeverity.Informational, "No Optical Drive Detected",
                "Connect an optical drive containing an unfinalized DVD-R disc to inspect and finalize it.");
        }

        _ = ScanDiscAsync();
    }

    private async Task ScanDiscAsync()
    {
        if (_isBusy) return;

        _scanCts?.Cancel();
        _scanCts?.Dispose();
        var cts = new CancellationTokenSource();
        _scanCts = cts;

        var drive = DriveComboBox.SelectedItem as DriveModel;
        if (drive is null)
        {
            _analysis = null;
            MediaTypeText.Text = Loc.T("No Drive");
            DiscStatusText.Text = "—";
            Track1StatusText.Text = "—";
            TitlesCountText.Text = "0";
            TitlesSection.Visibility = Visibility.Collapsed;
            TitlesListView.ItemsSource = null;
            FinalizeButton.IsEnabled = false;
            return;
        }

        MediaTypeText.Text = Loc.T("Scanning...");
        DiscStatusText.Text = Loc.T("Reading tracks...");
        Track1StatusText.Text = "—";
        TitlesCountText.Text = "—";
        FinalizeButton.IsEnabled = false;
        RefreshButton.IsEnabled = false;

        try
        {
            var analysis = await _finalizer.InspectDiscAsync(drive, cts.Token);
            if (cts.IsCancellationRequested) return;

            _analysis = analysis;

            if (!analysis.HasDisc)
            {
                MediaTypeText.Text = Loc.T("No Disc Inserted");
                DiscStatusText.Text = Loc.T("Empty Tray");
                Track1StatusText.Text = "—";
                TitlesCountText.Text = "0";
                TitlesSection.Visibility = Visibility.Collapsed;
                TitlesListView.ItemsSource = null;
                FinalizeButton.IsEnabled = false;
                ShowStatus(InfoBarSeverity.Informational, "Insert Unfinalized DVD",
                    Loc.F("Insert an unfinalized DVD-R disc into {0} and click Scan Disc.", drive.DisplayName));
                return;
            }

            MediaTypeText.Text = analysis.MediaProfileName;
            DiscStatusText.Text = Loc.T(analysis.DiscStatusText);
            Track1StatusText.Text = analysis.Track1IsBlankReserved
                ? Loc.F("Open ({0} sectors)", analysis.Track1FreeSectors)
                : Loc.T("Closed / Not Reserved");
            TitlesCountText.Text = analysis.Titles.Count.ToString();

            if (analysis.Titles.Count > 0)
            {
                TitlesListView.ItemsSource = analysis.Titles;
                TitlesSection.Visibility = Visibility.Visible;
            }
            else
            {
                TitlesListView.ItemsSource = null;
                TitlesSection.Visibility = Visibility.Collapsed;
            }

            VolumeLabelBox.Text = analysis.SuggestedVolumeLabel;
            IncludePlayAllCheckBox.IsEnabled = analysis.Titles.Count > 1;
            FinalizeButton.IsEnabled = analysis.CanFinalize;

            if (analysis.CanFinalize)
            {
                string recorderNote = analysis.IsLgRecorderDisc ? " (LG DVD Recorder)" : string.Empty;
                ShowStatus(
                    InfoBarSeverity.Success,
                    "Ready to Finalize",
                    $"Found {analysis.Titles.Count} intact DVD-Video title(s){recorderNote} totaling {FileSizeFormatter.Format(analysis.TotalWrittenBytes)}. Click Finalize Disc to write the DVD-Video filesystem and close the disc.");
            }
            else
            {
                ShowStatus(
                    analysis.DiscStatus == 2 ? InfoBarSeverity.Informational : InfoBarSeverity.Warning,
                    "Cannot Finalize Disc",
                    analysis.BlockingReason);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _analysis = null;
            FinalizeButton.IsEnabled = false;
            ShowStatus(InfoBarSeverity.Error, "Scan Failed", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_scanCts, cts))
                RefreshButton.IsEnabled = !_isBusy;
        }
    }

    private void DriveComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _ = ScanDiscAsync();
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        _ = ScanDiscAsync();
    }

    private async void EjectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (DriveComboBox.SelectedItem is DriveModel drive)
        {
            await drive.EjectAsync();
            await ScanDiscAsync();
        }
    }

    private async void FinalizeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _analysis is null || !_analysis.CanFinalize) return;
        var drive = DriveComboBox.SelectedItem as DriveModel;
        if (drive is null) return;

        string volLabel = DvdFinalizerService.SanitizeVolumeLabel(VolumeLabelBox.Text);
        VolumeLabelBox.Text = volLabel;

        bool confirmed = await AppServices.Current.Dialogs.ConfirmAsync(
            XamlRoot,
            Loc.T("Confirm Finalize DVD"),
            $"Finalize the {_analysis.MediaProfileName} in {drive.DisplayName}?\n\n" +
            $"Volume Label: {volLabel}\n" +
            $"Titles: {_analysis.Titles.Count} ({FileSizeFormatter.Format(_analysis.TotalWrittenBytes)})\n\n" +
            "This permanently writes Track 1 (UDF/ISO9660 + VIDEO_TS) and closes the write-once disc. Do not interrupt or eject until complete.",
            "Finalize",
            "Cancel");
        if (!confirmed) return;

        _isBusy = true;
        FinalizeButton.IsEnabled = false;
        DriveComboBox.IsEnabled = false;
        RefreshButton.IsEnabled = false;
        EjectButton.IsEnabled = false;
        VolumeLabelBox.IsEnabled = false;
        IncludePlayAllCheckBox.IsEnabled = false;
        EjectAfterFinalizeCheckBox.IsEnabled = false;
        ProgressCard.Visibility = Visibility.Visible;
        FinalizeProgressBar.Value = 0;
        ProgressStatusText.Text = Loc.T("Preparing finalization...");
        ProgressPercentText.Text = "0%";

        using var op = AppServices.Current.Operations.Begin(
            Loc.T("Finalize DVD"),
            $"Finalizing {volLabel} in {drive.DisplayName} ({_analysis.Titles.Count} title(s))...");

        var progress = new Progress<BurnProgress>(p =>
        {
            FinalizeProgressBar.Value = Math.Clamp(p.Percent, 0, 100);
            ProgressStatusText.Text = string.IsNullOrWhiteSpace(p.Message)
                ? $"Finalizing... {p.Percent}%"
                : p.Message;
            ProgressPercentText.Text = $"{p.Percent}%";
            op.Report(p);
        });

        var mediaType = AppServices.Current.GetMediaTypeForDrive(drive);
        var driveManufacturer = AppServices.GetDriveManufacturer(drive);
        var sw = Stopwatch.StartNew();
        try
        {
            var opts = new DvdFinalizationOptions
            {
                Drive = drive,
                VolumeLabel = volLabel,
                EjectAfterFinalize = EjectAfterFinalizeCheckBox.IsChecked == true,
                IncludePlayAllTitle = IncludePlayAllCheckBox.IsChecked == true && _analysis.Titles.Count > 1
            };

            var result = await _finalizer.FinalizeDiscAsync(opts, _analysis, progress);
            string summary = $"Finalized '{result.VolumeLabel}' ({result.TitlesFinalized} title(s), {result.FilesMapped} files in VIDEO_TS) in {result.Elapsed.TotalSeconds:0.1}s.";
            ShowStatus(InfoBarSeverity.Success, "Disc Finalized", summary);
            op.Complete(summary);
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.FinalizeDvd,
                TelemetryOutcome.Succeeded,
                TelemetryMediaCategory.Dvd,
                TelemetryFileSystem.VideoDvd,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                mediaType: mediaType,
                driveManufacturer: driveManufacturer);
            await AppServices.Current.RefreshDrivesAsync();
        }
        catch (OperationCanceledException)
        {
            op.Cancel();
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.FinalizeDvd,
                TelemetryOutcome.Cancelled,
                TelemetryMediaCategory.Dvd,
                TelemetryFileSystem.VideoDvd,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                errorCategory: TelemetryErrorCategory.Cancelled,
                mediaType: mediaType,
                driveManufacturer: driveManufacturer);
        }
        catch (Exception ex)
        {
            op.Fail(ex.Message);
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.FinalizeDvd,
                TelemetryOutcome.Failed,
                TelemetryMediaCategory.Dvd,
                TelemetryFileSystem.VideoDvd,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                errorCategory: TelemetryMappers.MapExceptionToErrorCategory(ex),
                mediaType: mediaType,
                driveManufacturer: driveManufacturer);
            ShowStatus(InfoBarSeverity.Error, "Finalization Failed", ex.Message);
        }
        finally
        {
            _isBusy = false;
            DriveComboBox.IsEnabled = true;
            RefreshButton.IsEnabled = true;
            EjectButton.IsEnabled = true;
            VolumeLabelBox.IsEnabled = true;
            IncludePlayAllCheckBox.IsEnabled = _analysis?.Titles.Count > 1;
            EjectAfterFinalizeCheckBox.IsEnabled = true;
            await ScanDiscAsync();
        }
    }

    private void ShowStatus(InfoBarSeverity severity, string title, string message)
    {
        StatusInfoBar.Severity = severity;
        StatusInfoBar.Title = Loc.T(title);
        StatusInfoBar.Message = Loc.T(message);
        StatusInfoBar.IsOpen = true;
    }
}
