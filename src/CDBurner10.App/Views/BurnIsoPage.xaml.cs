using System.Diagnostics;
using System.Text;
using CDBurner10.App.Converters;
using CDBurner10.App.Services;
using CDBurner10.App.Views.Dialogs;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Lan;
using CDBurner10.Core.Native;
using CDBurner10.Core.Telemetry;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace CDBurner10.App.Views;

public sealed partial class BurnIsoPage : Page
{
    private readonly ImageBurner _burner = new();
    private readonly BurnCancelCoordinator _cancelGuard = new();
    private CancellationTokenSource? _cts;
    private bool _isBusy;
    private string? _navigatedPath;

    public BurnIsoPage()
    {
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Required;
        Loaded += BurnIsoPage_Loaded;
        Unloaded += BurnIsoPage_Unloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (!_isBusy && e.Parameter is string path && !string.IsNullOrWhiteSpace(path))
        {
            _navigatedPath = path;
            IsoPathBox.Text = path;
        }
    }

    private void BurnIsoPage_Loaded(object sender, RoutedEventArgs e)
    {
        AppServices.Current.DrivesRefreshed += OnDrivesRefreshed;
        if (_isBusy) return;

        var s = AppServices.Current.Settings.Current;
        FinalizeCheckBox.IsChecked = s.IsoFinalize;
        EjectCheckBox.IsChecked = s.IsoEjectDisc;
        Mode2XaCheckBox.IsChecked = s.IsoMode2XA;
        if (string.IsNullOrWhiteSpace(_navigatedPath) &&
            string.IsNullOrWhiteSpace(IsoPathBox.Text) &&
            !string.IsNullOrWhiteSpace(s.LastUsedIsoPath) &&
            File.Exists(s.LastUsedIsoPath))
        {
            IsoPathBox.Text = s.LastUsedIsoPath;
        }

        PopulateDrives();
        UpdateImageInfo();
    }

    private void BurnIsoPage_Unloaded(object sender, RoutedEventArgs e)
    {
        AppServices.Current.DrivesRefreshed -= OnDrivesRefreshed;
    }

    private void OnDrivesRefreshed(object? sender, EventArgs e)
    {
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
                "Connect a CD/DVD/Blu-ray burner to burn an ISO image.");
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
        SpeedComboBox.ItemsSource = Loc.LocalizeSpeeds(drive?.SupportedWriteSpeeds ?? [new DriveSpeedModel(0, 0)]);
        SpeedComboBox.DisplayMemberPath = nameof(DriveSpeedModel.DisplayText);
        SpeedComboBox.SelectedIndex = 0;
    }

    private void DriveComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => PopulateSpeeds();

    private async void BrowseIsoButton_Click(object sender, RoutedEventArgs e)
    {
        var path = await FilePickerHelper.PickSingleFileAsync([".iso", ".bin", ".nrg", ".b5i"]);
        if (!string.IsNullOrWhiteSpace(path))
        {
            IsoPathBox.Text = path;
        }
    }

    private void IsoPathBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateImageInfo();

    private void UpdateImageInfo()
    {
        var path = IsoPathBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            ImageSizeText.Visibility = Visibility.Collapsed;
            ConvertHintBar.IsOpen = false;
            return;
        }

        var fi = new FileInfo(path);
        ImageSizeText.Text = Loc.F("Image size: {0} ({1:N0} bytes)", FormatHelper.FormatBytes(fi.Length), fi.Length);
        ImageSizeText.Visibility = Visibility.Visible;

        var ext = Path.GetExtension(path).ToLowerInvariant();
        ConvertHintBar.IsOpen = ext is ".bin" or ".nrg" or ".b5i";
    }

    private void ConvertToIsoLink_Click(object sender, RoutedEventArgs e)
    {
        AppServices.Current.NavigateTo("convert", IsoPathBox.Text?.Trim());
    }

    private WriteMode GetSelectedWriteMode()
    {
        var tag = (WriteModeComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        return tag switch
        {
            "TAO" => WriteMode.TAO,
            "SAO" => WriteMode.SAO,
            "DAO96" => WriteMode.DAO96,
            _ => WriteMode.Auto
        };
    }

    private async void BurnButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var path = IsoPathBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            ShowStatus(InfoBarSeverity.Error, "Image File Missing", "Please select an existing .iso image file.");
            return;
        }

        var drive = DriveComboBox.SelectedItem as DriveModel;
        if (drive is null)
        {
            ShowStatus(InfoBarSeverity.Warning, "No Drive Selected", "Connect and select an optical writer to burn this image.");
            return;
        }

        var s = AppServices.Current.Settings.Current;
        s.LastUsedIsoPath = path;
        s.IsoFinalize = FinalizeCheckBox.IsChecked == true;
        s.IsoEjectDisc = EjectCheckBox.IsChecked == true;
        s.IsoMode2XA = Mode2XaCheckBox.IsChecked == true;
        AppServices.Current.Settings.Save();

        var options = new ImageBurnOptions
        {
            Drive = drive,
            ImageFileName = path,
            WriteSpeedKBps = (SpeedComboBox.SelectedItem as DriveSpeedModel)?.SpeedKBps ?? 0,
            Mode = GetSelectedWriteMode(),
            IsXaCdRom = Mode2XaCheckBox.IsChecked == true,
            Padding = PaddingCheckBox.IsChecked == true,
            FinalizeDisc = FinalizeCheckBox.IsChecked == true,
            VerifyData = VerifyCheckBox.IsChecked == true,
            TestBurn = SimulateCheckBox.IsChecked == true,
            EjectAfterBurn = EjectCheckBox.IsChecked == true,
            Copies = Math.Max(1, (int)CopiesBox.Value)
        };

        _isBusy = true;
        SetBusyUi(true);
        ProgressCard.Visibility = Visibility.Visible;
        BurnProgressBar.Value = 0;
        var log = new StringBuilder();
        void AppendLog(string msg)
        {
            log.AppendLine($"[{DateTime.Now:HH:mm:ss}] {msg}");
            EventLogBox.Text = log.ToString();
            CDBurner10.Core.Utilities.DiagnosticLogger.Info("BurnIso", msg);
        }

        string isoName = Path.GetFileName(path);
        AppendLog($"Starting burn of '{isoName}' to {drive.DisplayName}...");
        var sw = Stopwatch.StartNew();
        _cts = new CancellationTokenSource();
        string lastLogged = string.Empty;

        _cancelGuard.BeginSession(
            drive,
            options.TestBurn,
            CancelButton,
            () => XamlRoot,
            () =>
            {
                _cts?.Cancel();
                _burner.Cancel();
            });

        using var op = AppServices.Current.Operations.Begin(
            Loc.T("Burn ISO Image"),
            Loc.F("Burning '{0}' to {1}...", isoName, drive.DisplayName));

        var progress = new Progress<BurnProgress>(p =>
        {
            _cancelGuard.ReportProgress(p);
            BurnProgressBar.Value = Math.Clamp(p.Percent, 0, 100);
            ProgressPhaseText.Text = string.IsNullOrWhiteSpace(p.Message) ? $"{Loc.T(p.Phase.ToString())} ({p.Percent}%)" : Loc.TranslateDynamicStatus(p.Message);
            var rem = p.TimeRemaining > TimeSpan.Zero ? $" • {Loc.T("Remaining")}: {FormatHelper.FormatDuration(p.TimeRemaining)}" : string.Empty;
            ProgressTimeText.Text = $"{Loc.T("Elapsed")}: {FormatHelper.FormatDuration(sw.Elapsed)}{rem}";
            op.Report(p);
            if (!string.IsNullOrWhiteSpace(p.Message) && p.Message != lastLogged && p.Phase != BurnPhase.Burning)
            {
                lastLogged = p.Message;
                AppendLog(p.Message);
            }
        });

        var mediaCategory = AppServices.Current.GetMediaCategoryForDrive(drive);
        var mediaType = AppServices.Current.GetMediaTypeForDrive(drive);
        var driveManufacturer = AppServices.GetDriveManufacturer(drive);

        try
        {
            await _burner.BurnAsync(options, progress, _cts.Token);
            AppendLog("ISO image burned successfully.");
            ShowStatus(InfoBarSeverity.Success, "Burn Completed", Loc.F("Successfully burned '{0}'.", isoName));
            op.Complete(Loc.F("Successfully burned '{0}'.", isoName));
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.BurnIso,
                TelemetryOutcome.Succeeded,
                mediaCategory,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                isVerifyEnabled: options.VerifyData,
                mediaType: mediaType,
                driveManufacturer: driveManufacturer);

            if (ShutdownCheckBox.IsChecked == true && !_cts.IsCancellationRequested)
            {
                AppendLog("Initiating system shutdown...");
                SystemPowerHelper.ShutdownComputer();
            }
        }
        catch (OperationCanceledException)
        {
            op.Cancel();
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.BurnIso,
                TelemetryOutcome.Cancelled,
                mediaCategory,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                isVerifyEnabled: options.VerifyData,
                errorCategory: TelemetryErrorCategory.Cancelled,
                mediaType: mediaType,
                driveManufacturer: driveManufacturer);
            AppendLog("Burn cancelled by user.");
            ShowStatus(InfoBarSeverity.Warning, "Cancelled", "Image burn was cancelled.");
        }
        catch (Exception ex)
        {
            op.Fail(ex.Message);
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.BurnIso,
                TelemetryOutcome.Failed,
                mediaCategory,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                isVerifyEnabled: options.VerifyData,
                errorCategory: TelemetryMappers.MapExceptionToErrorCategory(ex),
                mediaType: mediaType,
                driveManufacturer: driveManufacturer);
            AppendLog($"ERROR: {ex.Message}");
            ShowStatus(InfoBarSeverity.Error, "Burn Failed", ex.Message);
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
        BrowseIsoButton.IsEnabled = !busy;
        DriveComboBox.IsEnabled = !busy;
        SpeedComboBox.IsEnabled = !busy;
        CancelButton.IsEnabled = busy;
    }

    private async void BurnAcrossLanButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;

        string path = IsoPathBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            ShowStatus(InfoBarSeverity.Warning, "ISO File Missing", "Select an existing .iso image file to burn.");
            return;
        }

        string isoName = Path.GetFileName(path);
        var picked = await LanPeerPickerDialog.ShowAsync(
            XamlRoot,
            Loc.T("Burn ISO Across LAN"),
            Loc.F("Stream '{0}' over TLS and burn on all selected LAN machines using your current burn settings.", isoName));
        if (picked is null) return;

        try
        {
            var spec = new LanBatchOperationSpec
            {
                OperationType = LanOperationType.BurnIso,
                Title = Loc.F("Burn ISO: {0}", isoName),
                Targets = picked.Targets,
                LocalIsoFilePath = path,
                WriteSpeedKBps = (SpeedComboBox.SelectedItem as DriveSpeedModel)?.SpeedKBps ?? 0,
                WriteMode = GetSelectedWriteMode(),
                FinalizeDisc = FinalizeCheckBox.IsChecked == true,
                VerifyData = VerifyCheckBox.IsChecked == true,
                TestBurn = SimulateCheckBox.IsChecked == true,
                EjectAfterBurn = EjectCheckBox.IsChecked == true,
                Copies = Math.Max(1, (int)CopiesBox.Value)
            };

            var batch = AppServices.Current.Lan.StartBatchOperation(spec);
            AppServices.Current.ShowLanProgressWindow(batch);
            ShowStatus(InfoBarSeverity.Success, Loc.T("LAN Burn Started"), Loc.F("Started '{0}' across {1} machine(s).", spec.Title, picked.Targets.Count));
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, Loc.T("Could Not Start LAN Operation"), ex.Message);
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
