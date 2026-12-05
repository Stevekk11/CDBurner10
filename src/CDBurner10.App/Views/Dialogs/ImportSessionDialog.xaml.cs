using CDBurner10.App.Converters;
using CDBurner10.App.Services;
using CDBurner10.Core.Burning;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CDBurner10.App.Views.Dialogs;

public sealed record ImportTrackRow(int GlobalTrackNumber, string SessionLabel, string TrackLabel, string TypeLabel, string SizeLabel, bool IsAudio);

public sealed partial class ImportSessionDialog : ContentDialog
{
    public int? SelectedTrackNumber => (TracksListView.SelectedItem as ImportTrackRow)?.GlobalTrackNumber;

    public ImportSessionDialog(DriveModel? preferredDrive)
    {
        InitializeComponent();

        var drives = AppServices.Current.Drives;
        DriveComboBox.ItemsSource = drives;
        DriveComboBox.DisplayMemberPath = nameof(DriveModel.DisplayName);
        DriveComboBox.SelectedItem = drives.FirstOrDefault(d => d.Letter == preferredDrive?.Letter)
                                     ?? drives.FirstOrDefault();

        IsPrimaryButtonEnabled = false;
        _ = LoadSessionsAsync();
    }

    private async Task LoadSessionsAsync()
    {
        var drive = DriveComboBox.SelectedItem as DriveModel;
        if (drive is null)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Informational;
            StatusInfoBar.Title = Loc.T("No Optical Drive");
            StatusInfoBar.Message = Loc.T("Connect an optical drive containing a multi-session disc.");
            StatusInfoBar.IsOpen = true;
            MediaSummaryText.Text = Loc.T("No drive available.");
            TracksListView.ItemsSource = null;
            IsPrimaryButtonEnabled = false;
            return;
        }

        MediaSummaryText.Text = Loc.T("Reading disc sessions...");
        var info = await drive.RefreshDiscInfoAsync();

        if (!info.HasDisc || info.IsBlank)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Title = info.HasDisc ? Loc.T("Blank Disc") : Loc.T("No Disc Inserted");
            StatusInfoBar.Message = Loc.T("Insert a disc with at least one existing data session to import.");
            StatusInfoBar.IsOpen = true;
            MediaSummaryText.Text = Loc.T(info.DiscTypeDescription);
            TracksListView.ItemsSource = null;
            IsPrimaryButtonEnabled = false;
            return;
        }

        StatusInfoBar.IsOpen = false;
        MediaSummaryText.Text = Loc.F("{0} • {1} • {2} session(s)",
            Loc.T(info.DiscTypeDescription),
            info.IsNextSessionAllowed ? Loc.T("Open (Appendable)") : Loc.T("Finalized"),
            info.Sessions.Count);

        var rows = new List<ImportTrackRow>();
        int globalNum = 1;
        foreach (var s in info.Sessions)
        {
            foreach (var t in s.Tracks)
            {
                rows.Add(new ImportTrackRow(
                    globalNum++,
                    Loc.F("Session {0}", s.SessionNumber),
                    Loc.F("Track {0:D2}", t.TrackNumber),
                    t.IsAudio ? Loc.T("Audio") : Loc.T("Data"),
                    FormatHelper.FormatBytes(t.SizeBytes),
                    t.IsAudio));
            }
        }

        TracksListView.ItemsSource = rows;
        var lastData = rows.LastOrDefault(r => !r.IsAudio);
        if (lastData is not null)
        {
            TracksListView.SelectedItem = lastData;
        }
    }

    private void DriveComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => _ = LoadSessionsAsync();
    private void RefreshButton_Click(object sender, RoutedEventArgs e) => _ = LoadSessionsAsync();

    private void TracksListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var row = TracksListView.SelectedItem as ImportTrackRow;
        IsPrimaryButtonEnabled = row is not null && !row.IsAudio;
    }
}
