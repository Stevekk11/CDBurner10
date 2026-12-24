using System.Diagnostics;
using CDBurner10.App.Converters;
using CDBurner10.App.Services;
using CDBurner10.App.Views.Dialogs;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Lan;
using CDBurner10.Core.Telemetry;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CDBurner10.App.Views;

public sealed partial class EraseDiscPage : Page
{
    private readonly DiscEraserService _eraser = new();
    private CancellationTokenSource? _cts;
    private bool _isBusy;
    private DiscInfoModel _currentDisc = DiscInfoModel.Empty;

    public EraseDiscPage()
    {
        InitializeComponent();
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        Loaded += EraseDiscPage_Loaded;
        Unloaded += EraseDiscPage_Unloaded;
    }

    private void EraseDiscPage_Loaded(object sender, RoutedEventArgs e)
    {
        AppServices.Current.DrivesRefreshed += OnDrivesRefreshed;
        if (_isBusy) return;
        PopulateDrives();
    }

    private void EraseDiscPage_Unloaded(object sender, RoutedEventArgs e)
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
                "Connect an optical drive with a rewritable disc (CD-RW, DVD±RW, BD-RE) to erase.");
        }

        _ = RefreshDiscStatusAsync();
    }

    private async Task RefreshDiscStatusAsync()
    {
        var drive = DriveComboBox.SelectedItem as DriveModel;
        if (drive is null)
        {
            _currentDisc = DiscInfoModel.Empty;
            MediaTypeText.Text = Loc.T("No Drive");
            DiscStateText.Text = "—";
            ErasableText.Text = Loc.T("No");
            EraseButton.IsEnabled = false;
            return;
        }

        MediaTypeText.Text = Loc.T("Checking...");
        _currentDisc = await drive.RefreshDiscInfoAsync();

        if (!_currentDisc.HasDisc)
        {
            MediaTypeText.Text = Loc.T("No Disc Inserted");
            DiscStateText.Text = Loc.T("Empty Tray");
            ErasableText.Text = Loc.T("No");
            EraseButton.IsEnabled = false;
            ShowStatus(InfoBarSeverity.Informational, "Insert Rewritable Disc",
                Loc.F("Insert a CD-RW, DVD±RW, or BD-RE disc into {0} and click Refresh.", drive.DisplayName));
        }
        else
        {
            MediaTypeText.Text = Loc.T(_currentDisc.DiscTypeDescription);
            DiscStateText.Text = _currentDisc.IsBlank ? Loc.T("Blank") : (_currentDisc.IsNextSessionAllowed ? Loc.T("Open") : Loc.T("Finalized"));
            ErasableText.Text = _currentDisc.IsErasable ? Loc.T("Yes (Rewritable)") : Loc.T("No (Write-Once / ROM)");
            EraseButton.IsEnabled = !_isBusy && _currentDisc.IsErasable;

            if (!_currentDisc.IsErasable)
            {
                ShowStatus(InfoBarSeverity.Warning, "Disc Not Erasable",
                    Loc.F("The inserted {0} disc cannot be erased.", Loc.T(_currentDisc.DiscTypeDescription)));
            }
            else
            {
                StatusInfoBar.IsOpen = false;
            }
        }
    }

    private void DriveComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _ = RefreshDiscStatusAsync();
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        _ = RefreshDiscStatusAsync();
    }

    private async void EjectButton_Click(object sender, RoutedEventArgs e)
    {
        if (DriveComboBox.SelectedItem is DriveModel drive)
        {
            await drive.EjectAsync();
            await RefreshDiscStatusAsync();
        }
    }

    private async void EraseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var drive = DriveComboBox.SelectedItem as DriveModel;
        if (drive is null) return;

        bool fullErase = EraseMethodRadio.SelectedIndex == 1;
        string methodLabel = fullErase ? Loc.T("Secure / Full Erase") : Loc.T("Fast Erase");
        bool confirmed = await AppServices.Current.Dialogs.ConfirmAsync(
            XamlRoot,
            Loc.T("Confirm Erase Disc"),
            Loc.F("All existing data on the {0} in {1} will be permanently erased.\n\nMethod: {2}", Loc.T(_currentDisc.DiscTypeDescription), drive.DisplayName, methodLabel),
            "Erase",
            "Cancel");
        if (!confirmed) return;

        _isBusy = true;
        EraseButton.IsEnabled = false;
        DriveComboBox.IsEnabled = false;
        EraseMethodRadio.IsEnabled = false;
        CancelButton.IsEnabled = true;
        ProgressCard.Visibility = Visibility.Visible;
        EraseProgressBar.Value = 0;
        ProgressStatusText.Text = Loc.T("Starting erase...");
        ProgressTimeText.Text = string.Empty;

        _cts = new CancellationTokenSource();
        using var op = AppServices.Current.Operations.Begin(
            Loc.T("Erase Disc"),
            Loc.F("Erasing {0} in {1} ({2})...", Loc.T(_currentDisc.DiscTypeDescription), drive.DisplayName, fullErase ? Loc.T("Full") : Loc.T("Fast")));

        var progress = new Progress<EraseProgress>(p =>
        {
            EraseProgressBar.Value = Math.Clamp(p.Percent, 0, 100);
            ProgressStatusText.Text = string.IsNullOrWhiteSpace(p.Message) ? Loc.F("Erasing... {0}%", p.Percent) : Loc.TranslateDynamicStatus(p.Message);
            ProgressTimeText.Text = p.TimeRemaining > TimeSpan.Zero
                ? $"{Loc.T("Remaining")}: {FormatHelper.FormatDuration(p.TimeRemaining)}"
                : $"{p.Percent}%";
            op.Report(p);
        });

        var mediaCategory = TelemetryMappers.MapMediaCategory(_currentDisc.DiscType);
        var mediaType = TelemetryMappers.MapMediaType(_currentDisc.DiscType);
        var driveManufacturer = AppServices.GetDriveManufacturer(drive);
        var sw = Stopwatch.StartNew();

        try
        {
            await _eraser.EraseAsync(drive, fullErase, EjectAfterEraseCheckBox.IsChecked == true, progress, _cts.Token);
            ShowStatus(InfoBarSeverity.Success, "Disc Erased", "The disc has been erased successfully.");
            op.Complete(Loc.T("The disc has been erased successfully."));
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.EraseDisc,
                TelemetryOutcome.Succeeded,
                mediaCategory,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                mediaType: mediaType,
                driveManufacturer: driveManufacturer);
        }
        catch (OperationCanceledException)
        {
            op.Cancel();
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.EraseDisc,
                TelemetryOutcome.Cancelled,
                mediaCategory,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                errorCategory: TelemetryErrorCategory.Cancelled,
                mediaType: mediaType,
                driveManufacturer: driveManufacturer);
            ShowStatus(InfoBarSeverity.Warning, "Cancelled", "Erase operation was cancelled.");
        }
        catch (Exception ex)
        {
            op.Fail(ex.Message);
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.EraseDisc,
                TelemetryOutcome.Failed,
                mediaCategory,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                errorCategory: TelemetryMappers.MapExceptionToErrorCategory(ex),
                mediaType: mediaType,
                driveManufacturer: driveManufacturer);
            ShowStatus(InfoBarSeverity.Error, "Erase Failed", ex.Message);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            _isBusy = false;
            DriveComboBox.IsEnabled = true;
            EraseMethodRadio.IsEnabled = true;
            CancelButton.IsEnabled = false;
            await RefreshDiscStatusAsync();
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        CancelButton.IsEnabled = false;
    }

    private async void EraseAcrossLanButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;

        bool fullErase = EraseMethodRadio.SelectedIndex == 1;
        string methodLabel = fullErase ? Loc.T("Secure / Full Erase") : Loc.T("Fast Erase");

        var picked = await LanPeerPickerDialog.ShowAsync(
            XamlRoot,
            Loc.T("Erase Discs Across LAN"),
            Loc.F("Permanently erase rewritable discs on all selected LAN machines.\nMethod: {0}", methodLabel),
            primaryButtonText: Loc.T("Erase All"));
        if (picked is null) return;

        try
        {
            var spec = new LanBatchOperationSpec
            {
                OperationType = LanOperationType.EraseDisc,
                Title = fullErase ? Loc.T("Full Erase Discs (LAN)") : Loc.T("Fast Erase Discs (LAN)"),
                Targets = picked.Targets,
                FullErase = fullErase,
                EjectAfterErase = EjectAfterEraseCheckBox.IsChecked == true
            };

            var batch = AppServices.Current.Lan.StartBatchOperation(spec);
            AppServices.Current.ShowLanProgressWindow(batch);
            ShowStatus(InfoBarSeverity.Success, Loc.T("LAN Erase Started"), Loc.F("Started '{0}' across {1} machine(s).", spec.Title, picked.Targets.Count));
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
