using System.Text;
using CDBurner10.App.Converters;
using CDBurner10.App.Services;
using CDBurner10.Core.Burning;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace CDBurner10.App.Views;

public sealed record DiscTrackRow(string SessionText, string TrackText, string TypeText, string SizeText);
public sealed record MediaCapabilityRow(string FormatName, string ReadText, string WriteText);

public sealed partial class DriveDiscInfoPage : Page
{
    private DiscInfoModel _lastDiscInfo = DiscInfoModel.Empty;

    private static readonly (string Name, OpticalDiscType Flag)[] MediaFormats =
    [
        ("CD-ROM", OpticalDiscType.CdRom),
        ("CD-R", OpticalDiscType.CdR),
        ("CD-RW", OpticalDiscType.CdRw),
        ("DVD-ROM", OpticalDiscType.DvdRom),
        ("DVD-R", OpticalDiscType.DvdR),
        ("DVD-RW", OpticalDiscType.DvdRw),
        ("DVD-R Dual Layer", OpticalDiscType.DvdRDl),
        ("DVD+R", OpticalDiscType.DvdPlusR),
        ("DVD+RW", OpticalDiscType.DvdPlusRw),
        ("DVD+R Dual Layer", OpticalDiscType.DvdPlusRDl),
        ("DVD-RAM", OpticalDiscType.DvdRam),
        ("BD-ROM (Blu-Ray)", OpticalDiscType.BdRom),
        ("BD-R (Blu-Ray)", OpticalDiscType.BdR),
        ("BD-R Dual Layer", OpticalDiscType.BdRDl),
        ("BD-RE (Blu-Ray)", OpticalDiscType.BdRe),
        ("HD-DVD-ROM", OpticalDiscType.HdDvdRom),
        ("HD-DVD-R", OpticalDiscType.HdDvdR),
        ("HD-DVD-RW", OpticalDiscType.HdDvdRw)
    ];

    public DriveDiscInfoPage()
    {
        InitializeComponent();
        Loaded += DriveDiscInfoPage_Loaded;
        Unloaded += DriveDiscInfoPage_Unloaded;
    }

    private void DriveDiscInfoPage_Loaded(object sender, RoutedEventArgs e)
    {
        AppServices.Current.DrivesRefreshed += OnDrivesRefreshed;
        PopulateDrives();
    }

    private void DriveDiscInfoPage_Unloaded(object sender, RoutedEventArgs e)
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
            StatusInfoBar.Severity = InfoBarSeverity.Informational;
            StatusInfoBar.Title = Loc.T("No Optical Drive Detected");
            StatusInfoBar.Message = Loc.T("Connect an optical drive to inspect hardware capabilities and inserted discs.");
            StatusInfoBar.IsOpen = true;
        }
        else
        {
            StatusInfoBar.IsOpen = false;
        }

        _ = RefreshAllInfoAsync();
    }

    private async Task RefreshAllInfoAsync()
    {
        var drive = DriveComboBox.SelectedItem as DriveModel;
        if (drive is null)
        {
            _lastDiscInfo = DiscInfoModel.Empty;
            ClearUi();
            return;
        }

        // Drive capabilities
        DriveVendorText.Text = string.IsNullOrWhiteSpace(drive.Vendor) ? Loc.T("Unknown") : drive.Vendor;
        DriveProductText.Text = string.IsNullOrWhiteSpace(drive.Product) ? Loc.T("Unknown") : drive.Product;
        DriveFirmwareText.Text = $"{(string.IsNullOrWhiteSpace(drive.Revision) ? "—" : drive.Revision)} ({drive.Letter}:\\)";
        DriveMaxReadText.Text = drive.MaxReadSpeed > 0 ? DriveModel.FormatReadSpeed(drive.MaxReadSpeed) : "—";
        DriveMaxWriteText.Text = drive.MaxWriteSpeed > 0 ? $"{drive.MaxWriteSpeed:N0} KB/s" : Loc.T("Read-only");

        var features = new List<string>();
        if (drive.SupportBufferUnderrunProtection) features.Add("BURN-Proof");
        if (drive.SupportTestWrite) features.Add(Loc.T("Test Write"));
        DriveFeaturesText.Text = features.Count > 0 ? string.Join(", ", features) : Loc.T("Standard");

        var matrix = MediaFormats.Select(m =>
        {
            bool canRead = (drive.SupportedMediaRead & m.Flag) != 0;
            bool canWrite = (drive.SupportedMediaWrite & m.Flag) != 0;
            string supportedText = Loc.T("✓ Supported");
            return new MediaCapabilityRow(m.Name, canRead ? supportedText : "—", canWrite ? supportedText : "—");
        }).ToList();
        MediaMatrixListView.ItemsSource = matrix;

        // Disc info
        _lastDiscInfo = await drive.RefreshDiscInfoAsync();
        if (!_lastDiscInfo.HasDisc)
        {
            DiscMediaTypeText.Text = Loc.T("No Disc Inserted");
            DiscLabelText.Text = "—";
            DiscStatusText.Text = Loc.T("Empty Tray");
            DiscErasableText.Text = "—";
            CapacitySummaryText.Text = $"{Loc.T("Capacity")}: —";
            CapacityFreeText.Text = $"{Loc.T("Free")}: —";
            CapacityProgressBar.Value = 0;
            UpdateMediaIdUi(null);
            TracksListView.ItemsSource = null;
            NoTracksText.Visibility = Visibility.Visible;
            RegionInfoText.Text = Loc.T("No disc inserted.");
            return;
        }

        DiscMediaTypeText.Text = Loc.T(_lastDiscInfo.DiscTypeDescription);
        DiscLabelText.Text = string.IsNullOrWhiteSpace(_lastDiscInfo.DiscLabel) ? Loc.T("(Untitled)") : _lastDiscInfo.DiscLabel;
        DiscStatusText.Text = _lastDiscInfo.IsBlank ? Loc.T("Blank") : (_lastDiscInfo.IsNextSessionAllowed ? Loc.T("Open (Multi-session)") : Loc.T("Finalized"));
        DiscErasableText.Text = _lastDiscInfo.IsErasable ? Loc.T("Yes") : Loc.T("No");

        CapacitySummaryText.Text = $"{Loc.T("Used")}: {FormatHelper.FormatBytes(_lastDiscInfo.UsedSizeBytes)} / {Loc.T("Total")}: {FormatHelper.FormatBytes(_lastDiscInfo.TotalSizeBytes)}";
        CapacityFreeText.Text = $"{Loc.T("Free")}: {FormatHelper.FormatBytes(_lastDiscInfo.FreeSizeBytes)}";
        CapacityProgressBar.Value = _lastDiscInfo.TotalSizeBytes > 0
            ? Math.Clamp(_lastDiscInfo.UsedSizeBytes * 100.0 / _lastDiscInfo.TotalSizeBytes, 0, 100)
            : 0;
        UpdateMediaIdUi(_lastDiscInfo.MediaIdInfo);

        var rows = new List<DiscTrackRow>();
        foreach (var session in _lastDiscInfo.Sessions)
        {
            foreach (var track in session.Tracks)
            {
                string typeText = track.IsAudio ? $"{Loc.T("Audio")} ({FormatHelper.FormatDuration(track.AudioDuration)})" : Loc.T("Data");
                rows.Add(new DiscTrackRow(
                    Loc.F("Session {0}", session.SessionNumber),
                    Loc.F("Track {0:D2}", track.TrackNumber),
                    typeText,
                    Loc.F("{0} ({1:N0} blocks)", FormatHelper.FormatBytes(track.SizeBytes), track.SizeBlocks)));
            }
        }

        TracksListView.ItemsSource = rows;
        NoTracksText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var allowedRegions = _lastDiscInfo.RegionInfo.Where(kv => kv.Value).Select(kv => kv.Key).ToList();
        RegionInfoText.Text = allowedRegions.Count > 0
            ? string.Join("\n", allowedRegions)
            : Loc.T("Region-free or not applicable to this media.");
    }

    private void ClearUi()
    {
        DiscMediaTypeText.Text = Loc.T("No Drive");
        DiscLabelText.Text = "—";
        DiscStatusText.Text = "—";
        DiscErasableText.Text = "—";
        CapacityProgressBar.Value = 0;
        UpdateMediaIdUi(null);
        TracksListView.ItemsSource = null;
        NoTracksText.Visibility = Visibility.Visible;
        DriveVendorText.Text = "—";
        DriveProductText.Text = "—";
        DriveFirmwareText.Text = "—";
        DriveMaxReadText.Text = "—";
        DriveMaxWriteText.Text = "—";
        DriveFeaturesText.Text = "—";
        MediaMatrixListView.ItemsSource = null;
        RegionInfoText.Text = Loc.T("No optical drive connected.");
    }

    private void DriveComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => _ = RefreshAllInfoAsync();
    private void RefreshButton_Click(object sender, RoutedEventArgs e) => _ = RefreshAllInfoAsync();

    private void CopyInfoButton_Click(object sender, RoutedEventArgs e)
    {
        var drive = DriveComboBox.SelectedItem as DriveModel;
        var sb = new StringBuilder();
        sb.AppendLine("=== CDBurner10 Drive & Disc Report ===");
        if (drive is not null)
        {
            sb.AppendLine($"Drive: {drive.DisplayName} (Firmware {drive.Revision})");
            sb.AppendLine($"Max Read: {(drive.MaxReadSpeed > 0 ? DriveModel.FormatReadSpeed(drive.MaxReadSpeed) : "—")} | Max Write: {drive.MaxWriteSpeed} KB/s");
        }
        sb.AppendLine($"Disc: {_lastDiscInfo.DiscTypeDescription} | Label: {_lastDiscInfo.DiscLabel}");
        if (_lastDiscInfo.MediaIdInfo is { } mid)
        {
            sb.AppendLine($"Media ID ({mid.Format}): {mid.DiscId} | Manufacturer: {mid.Manufacturer ?? Loc.T("Unknown")}");
            if (!string.IsNullOrWhiteSpace(mid.StartTimeOfLeadIn))
                sb.AppendLine($"  Start Time of Lead-In: {mid.StartTimeOfLeadIn}");
            if (!string.IsNullOrWhiteSpace(mid.LastPossibleStartTimeOfLeadOut))
                sb.AppendLine($"  Last Possible Start Time of Lead-Out: {mid.LastPossibleStartTimeOfLeadOut}");
        }
        sb.AppendLine($"Total: {FormatHelper.FormatBytes(_lastDiscInfo.TotalSizeBytes)} | Used: {FormatHelper.FormatBytes(_lastDiscInfo.UsedSizeBytes)} | Free: {FormatHelper.FormatBytes(_lastDiscInfo.FreeSizeBytes)}");
        foreach (var s in _lastDiscInfo.Sessions)
        {
            sb.AppendLine($"  Session {s.SessionNumber}: {s.Tracks.Count} track(s)");
            foreach (var t in s.Tracks)
                sb.AppendLine($"    Track {t.TrackNumber:D2}: {(t.IsAudio ? "Audio" : "Data")} - {FormatHelper.FormatBytes(t.SizeBytes)}");
        }

        var pkg = new DataPackage();
        pkg.SetText(sb.ToString());
        Clipboard.SetContent(pkg);

        StatusInfoBar.Severity = InfoBarSeverity.Success;
        StatusInfoBar.Title = Loc.T("Copied");
        StatusInfoBar.Message = Loc.T("Drive and disc information copied to clipboard.");
        StatusInfoBar.IsOpen = true;
    }

    private void UpdateMediaIdUi(DiscMediaIdInfo? mediaId)
    {
        if (mediaId is null)
        {
            MediaIdDetailsGrid.Visibility = Visibility.Collapsed;
            MediaIdEmptyText.Visibility = Visibility.Visible;
            MediaIdFormatText.Text = "—";
            MediaDiscIdText.Text = "—";
            MediaManufacturerText.Text = "—";
            MediaLeadInPanel.Visibility = Visibility.Collapsed;
            MediaLeadOutPanel.Visibility = Visibility.Collapsed;
            return;
        }

        MediaIdEmptyText.Visibility = Visibility.Collapsed;
        MediaIdDetailsGrid.Visibility = Visibility.Visible;
        MediaIdFormatText.Text = mediaId.Format;
        MediaDiscIdText.Text = mediaId.DiscId;
        MediaManufacturerText.Text = string.IsNullOrWhiteSpace(mediaId.Manufacturer) ? Loc.T("Unknown") : mediaId.Manufacturer;

        bool hasLeadIn = !string.IsNullOrWhiteSpace(mediaId.StartTimeOfLeadIn);
        MediaLeadInPanel.Visibility = hasLeadIn ? Visibility.Visible : Visibility.Collapsed;
        MediaLeadInText.Text = mediaId.StartTimeOfLeadIn ?? "—";

        bool hasLeadOut = !string.IsNullOrWhiteSpace(mediaId.LastPossibleStartTimeOfLeadOut);
        MediaLeadOutPanel.Visibility = hasLeadOut ? Visibility.Visible : Visibility.Collapsed;
        MediaLeadOutText.Text = mediaId.LastPossibleStartTimeOfLeadOut ?? "—";
    }

    private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool stackHeader = e.NewSize.Width < 780;
        Grid.SetRow(HeaderActionsPanel, stackHeader ? 1 : 0);
        Grid.SetColumn(HeaderActionsPanel, stackHeader ? 0 : 1);
        HeaderActionsPanel.HorizontalAlignment = stackHeader ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        HeaderActionsPanel.Margin = stackHeader ? new Thickness(0, 12, 0, 0) : new Thickness(0);
    }
}
