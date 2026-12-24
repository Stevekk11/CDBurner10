using System.Diagnostics;
using System.Text;
using CDBurner10.App.Converters;
using CDBurner10.App.Services;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Native;
using CDBurner10.Core.Telemetry;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CDBurner10.App.Views.Dialogs;

public sealed partial class BurnDataDialog : ContentDialog
{
    private readonly DataCompilation _compilation;
    private readonly BurnCancelCoordinator _cancelGuard = new();
    private CancellationTokenSource? _cts;
    private bool _isBurning;

    public BurnDataDialog(DataCompilation compilation, DriveModel? preferredDrive, bool autoStart = false)
    {
        InitializeComponent();
        _compilation = compilation;

        var burner = compilation.DataBurner;
        CompilationSummaryText.Text =
            Loc.F("{0} file(s), {1} folder(s) • {2} • FS: {3}",
                burner.FileCount,
                burner.FolderCount,
                FormatHelper.FormatBytes(burner.TotalSizeBytes),
                burner.FileSystemType == DataFileSystem.Udf ? $"UDF ({burner.UdfVersion})" : "ISO9660 / Joliet");

        var s = AppServices.Current.Settings.Current;
        FinalizeRadio.SelectedIndex = s.DataBurnFinalize ? 1 : 0;
        VerifyCheckBox.IsChecked = s.DataBurnVerify;
        EjectCheckBox.IsChecked = s.DataBurnEject;

        VolumeLabelBox.Text = burner.VolumeName;
        PublisherBox.Text = burner.PublisherName;
        AppNameBox.Text = burner.ApplicationName;
        BootStatusText.Text = burner.BootImage.Enabled
            ? Loc.F("Bootable disc enabled: {0} ({1})", Path.GetFileName(burner.BootImage.FileName), burner.BootImage.EmulationType)
            : Loc.T("Bootable disc: Disabled (configure via Boot Options toolbar button)");

        var drives = AppServices.Current.Drives;
        DriveComboBox.ItemsSource = drives;
        DriveComboBox.DisplayMemberPath = nameof(DriveModel.DisplayName);
        DriveComboBox.SelectedItem = drives.FirstOrDefault(d => d.Letter == preferredDrive?.Letter)
                                     ?? drives.FirstOrDefault();

        if (drives.Count == 0)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Title = Loc.T("No Optical Drive Detected");
            StatusInfoBar.Message = Loc.T("Connect an optical writer before burning. You can still save this compilation as an ISO from the toolbar.");
            StatusInfoBar.IsOpen = true;
            IsPrimaryButtonEnabled = false;
        }

        PopulateSpeeds();

        if (autoStart && DriveComboBox.SelectedItem is DriveModel selectedDrive)
        {
            Loaded += async (_, _) =>
            {
                if (!_isBurning)
                    await StartBurnAsync(selectedDrive);
            };
        }
    }

    private void PopulateSpeeds()
    {
        var drive = DriveComboBox.SelectedItem as DriveModel;
        SpeedComboBox.ItemsSource = Loc.LocalizeSpeeds(drive?.SupportedWriteSpeeds ?? [new DriveSpeedModel(0, 0)]);
        SpeedComboBox.DisplayMemberPath = nameof(DriveSpeedModel.DisplayText);
        SpeedComboBox.SelectedIndex = 0;
    }

    private void DriveComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => PopulateSpeeds();

    private async void ContentDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        if (_isBurning) return;

        var drive = DriveComboBox.SelectedItem as DriveModel;
        if (drive is null)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = Loc.T("No Drive Selected");
            StatusInfoBar.Message = Loc.T("Select an optical writer first.");
            StatusInfoBar.IsOpen = true;
            return;
        }

        await StartBurnAsync(drive);
    }

    private async Task StartBurnAsync(DriveModel drive)
    {
        if (_isBurning) return;

        var burner = _compilation.DataBurner;
        burner.VolumeName = string.IsNullOrWhiteSpace(VolumeLabelBox.Text) ? "Disc" : VolumeLabelBox.Text.Trim();
        burner.PublisherName = PublisherBox.Text?.Trim() ?? string.Empty;
        burner.ApplicationName = string.IsNullOrWhiteSpace(AppNameBox.Text) ? "CDBurner10" : AppNameBox.Text.Trim();

        int customSpeed = (int)CustomSpeedBox.Value;
        int speedKBps = customSpeed > 0
            ? customSpeed
            : (SpeedComboBox.SelectedItem as DriveSpeedModel)?.SpeedKBps ?? 0;

        bool finalize = FinalizeRadio.SelectedIndex == 1;
        var s = AppServices.Current.Settings.Current;
        s.DataBurnFinalize = finalize;
        s.DataBurnVerify = VerifyCheckBox.IsChecked == true;
        s.DataBurnEject = EjectCheckBox.IsChecked == true;
        AppServices.Current.Settings.Save();

        var options = new DataBurnOptions
        {
            Drive = drive,
            WriteSpeedKBps = speedKBps,
            TestBurn = SimulateCheckBox.IsChecked == true,
            FinalizeDisc = finalize,
            VerifyData = VerifyCheckBox.IsChecked == true,
            EjectAfterBurn = EjectCheckBox.IsChecked == true,
            Copies = Math.Max(1, (int)CopiesBox.Value),
            VolumeName = burner.VolumeName,
            PublisherName = burner.PublisherName,
            ApplicationName = burner.ApplicationName
        };

        // Switch to Phase 2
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
            CDBurner10.Core.Utilities.DiagnosticLogger.Info("BurnData", msg);
        }

        AppendLog(Loc.F("Starting data burn to {0}...", drive.DisplayName));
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
                burner.Cancel();
            },
            customConfirmAsync: (title, msg, dismissCt) => CancelConfirmOverlay.ShowConfirmAsync(title, msg, dismissCt),
            registerForWindowClose: false);

        using var op = AppServices.Current.Operations.Begin(
            Loc.T("Burn Data Disc"),
            Loc.F("Burning '{0}' ({1} file(s)) to {2}...", burner.VolumeName, burner.FileCount, drive.DisplayName));

        var progress = new Progress<BurnProgress>(p =>
        {
            _cancelGuard.ReportProgress(p);
            WriteProgressBar.Value = Math.Clamp(p.Percent, 0, 100);
            WritePercentText.Text = $"{Loc.T("Write Progress")}: {p.Percent}%";
            BufferProgressBar.Value = Math.Clamp(p.BufferPercent, 0, 100);
            BufferPercentText.Text = $"{Loc.T("Device Buffer")}: {p.BufferPercent}%";
            PhaseText.Text = string.IsNullOrWhiteSpace(p.Message) ? Loc.T(p.Phase.ToString()) : Loc.TranslateDynamicStatus(p.Message);
            var rem = p.TimeRemaining > TimeSpan.Zero ? $" • {Loc.T("Remaining")}: {FormatHelper.FormatDuration(p.TimeRemaining)}" : string.Empty;
            TimeText.Text = $"{Loc.T("Elapsed")}: {FormatHelper.FormatDuration(sw.Elapsed)}{rem}";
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
        var fileSystem = TelemetryMappers.MapFileSystem(burner.FileSystemType);

        try
        {
            await burner.BurnAsync(options, progress, _cts.Token);
            AppendLog(Loc.T("Burn completed successfully."));
            StatusInfoBar.Severity = InfoBarSeverity.Success;
            StatusInfoBar.Title = Loc.T("Burn Completed");
            StatusInfoBar.Message = Loc.T("Your data disc has been burned successfully.");
            StatusInfoBar.IsOpen = true;
            op.Complete(Loc.T("Your data disc has been burned successfully."));
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.BurnData,
                TelemetryOutcome.Succeeded,
                mediaCategory,
                fileSystem,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                isVerifyEnabled: options.VerifyData,
                mediaType: mediaType,
                driveManufacturer: driveManufacturer);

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
                TelemetryOperation.BurnData,
                TelemetryOutcome.Cancelled,
                mediaCategory,
                fileSystem,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                isVerifyEnabled: options.VerifyData,
                errorCategory: TelemetryErrorCategory.Cancelled,
                mediaType: mediaType,
                driveManufacturer: driveManufacturer);
            AppendLog(Loc.T("Burn cancelled by user."));
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Title = Loc.T("Burn Cancelled");
            StatusInfoBar.Message = Loc.T("The burn operation was cancelled.");
            StatusInfoBar.IsOpen = true;
        }
        catch (Exception ex)
        {
            op.Fail(ex.Message);
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.BurnData,
                TelemetryOutcome.Failed,
                mediaCategory,
                fileSystem,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                isVerifyEnabled: options.VerifyData,
                errorCategory: TelemetryMappers.MapExceptionToErrorCategory(ex),
                mediaType: mediaType,
                driveManufacturer: driveManufacturer);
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
