using System.Diagnostics;
using System.Text;
using CDBurner10.App.Converters;
using CDBurner10.App.Services;
using CDBurner10.App.Views.Dialogs;
using CDBurner10.Core.BluRay;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Lan;
using CDBurner10.Core.Native;
using CDBurner10.Core.Telemetry;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace CDBurner10.App.Views;

public sealed partial class BluRayVideoPage : Page
{
    private readonly BluRayVideoBurner _burner = new();
    private readonly BurnCancelCoordinator _cancelGuard = new();
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _probeCts;
    private bool _isBusy;

    public BluRayVideoPage()
    {
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Required;
        Loaded += BluRayVideoPage_Loaded;
        Unloaded += BluRayVideoPage_Unloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (!_isBusy && e.Parameter is string folder && !string.IsNullOrWhiteSpace(folder))
        {
            BdmvPathBox.Text = folder;
        }
    }

    private void BluRayVideoPage_Loaded(object sender, RoutedEventArgs e)
    {
        AppServices.Current.DrivesRefreshed += OnDrivesRefreshed;
        if (_isBusy) return;

        EjectCheckBox.IsChecked = AppServices.Current.Settings.Current.DataBurnEject;
        UpdateTsMuxerAvailabilityBanner();
        PopulateDrives();
        ValidateFolder();
    }

    private void BluRayVideoPage_Unloaded(object sender, RoutedEventArgs e)
    {
        AppServices.Current.DrivesRefreshed -= OnDrivesRefreshed;
    }

    private void OnDrivesRefreshed(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(PopulateDrives);
    }

    private void UpdateTsMuxerAvailabilityBanner()
    {
        if (!TsMuxerService.IsAvailable)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Title = Loc.T("tsMuxeR Not Found");
            StatusInfoBar.Message = Loc.T(TsMuxerService.InstallHint);
            StatusInfoBar.IsClosable = false;
            StatusInfoBar.IsOpen = true;
        }
        else if (StatusInfoBar.Title == Loc.T("tsMuxeR Not Found"))
        {
            StatusInfoBar.IsClosable = true;
            StatusInfoBar.IsOpen = false;
        }
    }

    private void PopulateDrives()
    {
        var drives = AppServices.Current.Drives;
        var prev = DriveComboBox.SelectedItem as DriveModel ?? AppServices.Current.SelectedDrive;
        DriveComboBox.ItemsSource = null;
        DriveComboBox.ItemsSource = drives;
        DriveComboBox.DisplayMemberPath = nameof(DriveModel.DisplayName);
        DriveComboBox.SelectedItem = drives.FirstOrDefault(d => d.Letter == prev?.Letter) ?? drives.FirstOrDefault();

        if (!TsMuxerService.IsAvailable)
            return;

        if (drives.Count == 0)
        {
            ShowStatus(InfoBarSeverity.Informational, "No Optical Drive Detected",
                "Connect a Blu-ray writer to burn directly to disc, or use 'Save as ISO...' to create a UDF 2.50 Blu-ray image file.");
        }
        else if (StatusInfoBar.Title == Loc.T("No Optical Drive Detected"))
        {
            StatusInfoBar.IsOpen = false;
        }

        PopulateSpeeds();
    }

    private void PopulateSpeeds()
    {
        var drive = DriveComboBox.SelectedItem as DriveModel;
        var speeds = Loc.LocalizeSpeeds(drive?.SupportedWriteSpeeds ?? [new DriveSpeedModel(0, 0)]);
        SpeedComboBox.ItemsSource = speeds;
        SpeedComboBox.DisplayMemberPath = nameof(DriveSpeedModel.DisplayText);
        SpeedComboBox.SelectedIndex = 0;
    }

    private void DriveComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        PopulateSpeeds();
    }

    private async void Browse_Click(object sender, RoutedEventArgs e)
    {
        string? path = await FilePickerHelper.PickFolderAsync();
        if (!string.IsNullOrWhiteSpace(path))
            BdmvPathBox.Text = path;
    }

    private void BdmvPathBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ValidateFolder();
    }

    private bool ValidateFolder()
    {
        string path = BdmvPathBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            ValidationInfoBar.IsOpen = false;
            return false;
        }

        var (isValid, message, totalBytes, resolvedRoot) = BluRayVideoBurner.ValidateBdmvFolder(path);
        ValidationInfoBar.Severity = isValid ? InfoBarSeverity.Success : InfoBarSeverity.Warning;
        ValidationInfoBar.Title = isValid
            ? Loc.F("Valid BDMV ({0})", FormatHelper.FormatBytes(totalBytes))
            : Loc.T("Invalid BDMV Folder");
        ValidationInfoBar.Message = Loc.T(message);
        ValidationInfoBar.IsOpen = true;

        if (isValid && resolvedRoot is not null && TsMuxerService.IsAvailable)
        {
            _ = ProbeDiscSummaryAsync(resolvedRoot, totalBytes, message);
        }

        return isValid;
    }

    private async Task ProbeDiscSummaryAsync(string resolvedRoot, long totalBytes, string baseMessage)
    {
        var cts = new CancellationTokenSource();
        var prev = _probeCts;
        _probeCts = cts;
        prev?.Cancel();

        try
        {
            TsMuxerDiscInfo discInfo = await TsMuxerService.ProbeDiscAsync(resolvedRoot, cts.Token);
            if (cts.IsCancellationRequested || !ReferenceEquals(_probeCts, cts))
                return;

            TsMuxerDiscTitleInfo? main = discInfo.Titles.FirstOrDefault(t => t.IsMain) ?? discInfo.Titles.FirstOrDefault();
            if (main is not null)
            {
                ValidationInfoBar.Title = Loc.F(
                    "Valid BDMV ({0} • {1} title(s))",
                    FormatHelper.FormatBytes(totalBytes),
                    discInfo.Titles.Count);
                ValidationInfoBar.Message =
                    $"{Loc.T(baseMessage)} • {Loc.F("Main playlist {0} ({1}, {2}p)", main.Playlist, FormatHelper.FormatDuration(main.Duration), main.PictureLines)}";
            }
        }
        catch
        {
            // Folder validation message remains intact if probe cannot read playlists.
        }
    }

    private BluRayDiscType GetSelectedTargetDisc() => DiscTypeCombo.SelectedIndex switch
    {
        1 => BluRayDiscType.Bd50,
        2 => BluRayDiscType.BdRe25,
        _ => BluRayDiscType.Bd25
    };

    private BluRayVideoBurnOptions BuildOptions(DriveModel? drive)
    {
        int speed = (SpeedComboBox.SelectedItem as DriveSpeedModel)?.SpeedKBps ?? 0;
        return new BluRayVideoBurnOptions
        {
            Drive = drive,
            BdmvDirectory = BdmvPathBox.Text.Trim(),
            VolumeName = string.IsNullOrWhiteSpace(DiscLabelBox.Text) ? "MY_BLURAY" : DiscLabelBox.Text.Trim(),
            TargetDisc = GetSelectedTargetDisc(),
            WriteSpeedKBps = speed,
            KeepExtraFiles = KeepExtraFilesCheckBox.IsChecked == true,
            VerifyData = VerifyCheckBox.IsChecked == true,
            EjectAfterBurn = EjectCheckBox.IsChecked == true,
            Copies = Math.Max(1, (int)CopiesBox.Value)
        };
    }

    private async void BurnButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (!TsMuxerService.IsAvailable)
        {
            UpdateTsMuxerAvailabilityBanner();
            return;
        }

        if (!ValidateFolder())
        {
            ShowStatus(InfoBarSeverity.Error, "Invalid BDMV Folder",
                "Please select a valid Blu-ray BDMV folder containing index.bdmv, PLAYLIST, and STREAM.");
            return;
        }

        var drive = DriveComboBox.SelectedItem as DriveModel;
        if (drive is null)
        {
            ShowStatus(InfoBarSeverity.Warning, "No Drive Selected",
                "Select an optical Blu-ray writer before burning, or use 'Save as ISO...'.");
            return;
        }

        var options = BuildOptions(drive);
        await ExecuteOperationAsync(
            Loc.F("Burning Video Blu-ray to {0}", drive.DisplayName),
            (progress, ct) => _burner.BurnAsync(options, progress, ct),
            allowShutdown: ShutdownCheckBox.IsChecked == true,
            targetDrive: drive);
    }

    private async void SaveIsoButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (!TsMuxerService.IsAvailable)
        {
            UpdateTsMuxerAvailabilityBanner();
            return;
        }

        if (!ValidateFolder())
        {
            ShowStatus(InfoBarSeverity.Error, "Invalid BDMV Folder",
                "Please select a valid Blu-ray BDMV folder before saving an ISO.");
            return;
        }

        string suggested = string.IsNullOrWhiteSpace(DiscLabelBox.Text) ? "MY_BLURAY" : DiscLabelBox.Text.Trim();
        string? isoPath = await FilePickerHelper.PickSaveFileAsync(suggested, new Dictionary<string, IList<string>>
        {
            [Loc.T("ISO Disc Image")] = [".iso"]
        });
        if (string.IsNullOrWhiteSpace(isoPath)) return;

        var options = BuildOptions(null);
        await ExecuteOperationAsync(
            Loc.F("Saving Video Blu-ray ISO to {0}", Path.GetFileName(isoPath)),
            (progress, ct) => _burner.SaveIsoAsync(options, isoPath, progress, ct),
            allowShutdown: false,
            targetDrive: null);
    }

    private async void BurnAcrossLanButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (!TsMuxerService.IsAvailable)
        {
            UpdateTsMuxerAvailabilityBanner();
            return;
        }

        if (!ValidateFolder())
        {
            ShowStatus(InfoBarSeverity.Error, "Invalid BDMV Folder",
                "Please select a valid Blu-ray BDMV folder before burning across LAN.");
            return;
        }

        string discLabel = string.IsNullOrWhiteSpace(DiscLabelBox.Text) ? "MY_BLURAY" : DiscLabelBox.Text.Trim();
        var picked = await LanPeerPickerDialog.ShowAsync(
            XamlRoot,
            Loc.T("Burn Video Blu-ray Across LAN"),
            Loc.F("Builds a temporary UDF 2.50 Blu-ray ISO for '{0}' and distributes it to all selected LAN machines.", discLabel));
        if (picked is null) return;

        var options = BuildOptions(null);
        int writeSpeed = (SpeedComboBox.SelectedItem as DriveSpeedModel)?.SpeedKBps ?? 0;
        int copies = Math.Clamp((int)CopiesBox.Value, 1, 99);

        try
        {
            var spec = new LanBatchOperationSpec
            {
                OperationType = LanOperationType.BurnIso,
                Title = Loc.F("Burn Video Blu-ray: {0} ({1} Peer(s))", discLabel, picked.Targets.Count),
                Targets = picked.Targets,
                LocalIsoBuilder = (isoPath, progress, ct) => _burner.SaveIsoAsync(options, isoPath, progress, ct),
                DeleteLocalIsoOnCompletion = true,
                WriteSpeedKBps = writeSpeed,
                FinalizeDisc = true,
                VerifyData = VerifyCheckBox.IsChecked == true,
                EjectAfterBurn = EjectCheckBox.IsChecked == true,
                Copies = copies
            };

            var batch = AppServices.Current.Lan.StartBatchOperation(spec);
            AppServices.Current.ShowLanProgressWindow(batch);
            ShowStatus(InfoBarSeverity.Success, Loc.T("LAN Burn Started"),
                Loc.F("Started '{0}' across {1} machine(s).", spec.Title, picked.Targets.Count));
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, Loc.T("Could Not Start LAN Operation"), ex.Message);
        }
    }

    private async Task ExecuteOperationAsync(
        string startMessage,
        Func<IProgress<BurnProgress>, CancellationToken, Task> work,
        bool allowShutdown,
        DriveModel? targetDrive)
    {
        _isBusy = true;
        SetBusyUi(true);
        ProgressCard.Visibility = Visibility.Visible;
        BurnProgressBar.Value = 0;
        ProgressPhaseText.Text = startMessage;
        ProgressTimeText.Text = $"{Loc.T("Elapsed")}: 00:00";

        var log = new StringBuilder();
        void AppendLog(string msg)
        {
            log.AppendLine($"[{DateTime.Now:HH:mm:ss}] {msg}");
            EventLogBox.Text = log.ToString();
            CDBurner10.Core.Utilities.DiagnosticLogger.Info("VideoBluRay", msg);
        }

        AppendLog(startMessage);
        var sw = Stopwatch.StartNew();
        _cts = new CancellationTokenSource();
        string lastLoggedMsg = string.Empty;

        _cancelGuard.BeginSession(
            targetDrive,
            isTestBurn: targetDrive is null,
            CancelButton,
            () => XamlRoot,
            () =>
            {
                _cts?.Cancel();
                _burner.Cancel();
            });

        using var op = AppServices.Current.Operations.Begin(Loc.T("Video Blu-ray"), startMessage);

        var progress = new Progress<BurnProgress>(p =>
        {
            _cancelGuard.ReportProgress(p);
            BurnProgressBar.Value = Math.Clamp(p.Percent, 0, 100);
            ProgressPhaseText.Text = string.IsNullOrWhiteSpace(p.Message)
                ? $"{Loc.T(p.Phase.ToString())} ({p.Percent}%)"
                : Loc.TranslateDynamicStatus(p.Message);
            string remText = p.TimeRemaining > TimeSpan.Zero
                ? $" • {Loc.T("Remaining")}: {FormatHelper.FormatDuration(p.TimeRemaining)}"
                : string.Empty;
            ProgressTimeText.Text = $"{Loc.T("Elapsed")}: {FormatHelper.FormatDuration(sw.Elapsed)}{remText}";
            op.Report(p);

            if (!string.IsNullOrWhiteSpace(p.Message) && p.Message != lastLoggedMsg && p.Phase != BurnPhase.Burning)
            {
                lastLoggedMsg = p.Message;
                AppendLog(p.Message);
            }
        });

        var telemetryMedia = targetDrive is null ? TelemetryMediaCategory.ImageFile : TelemetryMediaCategory.BluRay;
        var telemetryMediaType = targetDrive is null ? TelemetryMediaType.None : AppServices.Current.GetMediaTypeForDrive(targetDrive);
        var driveManufacturer = AppServices.GetDriveManufacturer(targetDrive);
        bool isVerify = targetDrive is not null && VerifyCheckBox.IsChecked == true;

        try
        {
            await work(progress, _cts.Token);
            sw.Stop();
            BurnProgressBar.Value = 100;
            ProgressPhaseText.Text = Loc.T("Completed");
            ProgressTimeText.Text = $"{Loc.T("Elapsed")}: {FormatHelper.FormatDuration(sw.Elapsed)}";
            AppendLog("Operation completed successfully.");
            ShowStatus(InfoBarSeverity.Success, "Completed", "Blu-ray Video operation finished successfully.");
            op.Complete(Loc.T("Blu-ray Video operation finished successfully."));
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.BurnBluRay,
                TelemetryOutcome.Succeeded,
                telemetryMedia,
                TelemetryFileSystem.BluRayBdmv,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                isVerifyEnabled: isVerify,
                mediaType: telemetryMediaType,
                driveManufacturer: driveManufacturer);

            if (allowShutdown && !_cts.IsCancellationRequested)
            {
                AppendLog("Initiating system shutdown...");
                SystemPowerHelper.ShutdownComputer();
            }
        }
        catch (OperationCanceledException)
        {
            op.Cancel();
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.BurnBluRay,
                TelemetryOutcome.Cancelled,
                telemetryMedia,
                TelemetryFileSystem.BluRayBdmv,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                isVerifyEnabled: isVerify,
                errorCategory: TelemetryErrorCategory.Cancelled,
                mediaType: telemetryMediaType,
                driveManufacturer: driveManufacturer);
            AppendLog("Operation cancelled by user.");
            ShowStatus(InfoBarSeverity.Warning, "Cancelled", "Blu-ray Video operation was cancelled.");
        }
        catch (Exception ex)
        {
            op.Fail(ex.Message);
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.BurnBluRay,
                TelemetryOutcome.Failed,
                telemetryMedia,
                TelemetryFileSystem.BluRayBdmv,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                isVerifyEnabled: isVerify,
                errorCategory: TelemetryMappers.MapExceptionToErrorCategory(ex),
                mediaType: telemetryMediaType,
                driveManufacturer: driveManufacturer);
            AppendLog($"ERROR: {ex.Message}");
            ShowStatus(InfoBarSeverity.Error, "Operation Failed", ex.Message);
        }
        finally
        {
            _cancelGuard.EndSession();
            _cts?.Dispose();
            _cts = null;
            _isBusy = false;
            SetBusyUi(false);
        }
    }

    private async void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        await _cancelGuard.RequestCancelAsync();
    }

    private void SetBusyUi(bool busy)
    {
        BurnButton.IsEnabled = !busy;
        SaveIsoButton.IsEnabled = !busy;
        BurnAcrossLanButton.IsEnabled = !busy;
        BrowseBdmvButton.IsEnabled = !busy;
        DriveComboBox.IsEnabled = !busy;
        SpeedComboBox.IsEnabled = !busy;
        DiscTypeCombo.IsEnabled = !busy;
        CancelButton.IsEnabled = busy;
    }

    private void ShowStatus(InfoBarSeverity severity, string title, string message)
    {
        StatusInfoBar.Severity = severity;
        StatusInfoBar.Title = Loc.T(title);
        StatusInfoBar.Message = Loc.T(message);
        StatusInfoBar.IsClosable = true;
        StatusInfoBar.IsOpen = true;
    }

    private void BurnFromFile_Click(object sender, RoutedEventArgs e) => AppServices.Current.NavigateTo("bdfile");
}
