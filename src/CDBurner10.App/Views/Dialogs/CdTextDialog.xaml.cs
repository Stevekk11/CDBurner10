using CDBurner10.App.Services;
using CDBurner10.Core.Burning;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CDBurner10.App.Views.Dialogs;

public sealed partial class CdTextDialog : ContentDialog
{
    private readonly AudioCompilation _compilation;
    private readonly AudioTrackItem? _selectedTrack;

    public CdTextDialog(AudioCompilation compilation, AudioTrackItem? selectedTrack)
    {
        InitializeComponent();
        _compilation = compilation;
        _selectedTrack = selectedTrack;

        DiscArtistBox.Text = compilation.Artist;
        DiscTitleBox.Text = compilation.Title;

        if (selectedTrack is null)
        {
            TrackPanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            TrackHeaderText.Text = Loc.F("Selected Track: {0}", Path.GetFileName(selectedTrack.FileName));
            TrackArtistBox.Text = string.IsNullOrWhiteSpace(selectedTrack.CDTextArtist) ? selectedTrack.Artist : selectedTrack.CDTextArtist;
            TrackTitleBox.Text = string.IsNullOrWhiteSpace(selectedTrack.CDTextTitle) ? selectedTrack.Title : selectedTrack.CDTextTitle;
            double existingPre = double.IsFinite(selectedTrack.PreGap.TotalSeconds) ? Math.Max(0, selectedTrack.PreGap.TotalSeconds) : 0;
            double existingPost = double.IsFinite(selectedTrack.PostGap.TotalSeconds) ? Math.Max(0, selectedTrack.PostGap.TotalSeconds) : 0;
            PreGapBox.Maximum = Math.Max(30, Math.Ceiling(existingPre));
            PostGapBox.Maximum = Math.Max(30, Math.Ceiling(existingPost));
            PreGapBox.Value = existingPre;
            PostGapBox.Value = existingPost;
        }

        UpdateLatin1Warning();
    }

    private void CdTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateLatin1Warning();
    }

    private void UpdateLatin1Warning()
    {
        bool hasNonLatin1 = HasNonLatin1(DiscArtistBox.Text) ||
                            HasNonLatin1(DiscTitleBox.Text) ||
                            (_selectedTrack is not null &&
                             (HasNonLatin1(TrackArtistBox.Text) || HasNonLatin1(TrackTitleBox.Text)));
        Latin1WarningBar.IsOpen = hasNonLatin1;
    }

    private static bool HasNonLatin1(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (char c in text)
        {
            if (c > 0xFF) return true;
        }
        return false;
    }

    private void ContentDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        _compilation.Artist = AudioTrackItem.StripToCdTextSize(DiscArtistBox.Text);
        _compilation.Title = AudioTrackItem.StripToCdTextSize(DiscTitleBox.Text);

        if (_selectedTrack is not null)
        {
            _selectedTrack.CDTextArtist = AudioTrackItem.StripToCdTextSize(TrackArtistBox.Text);
            _selectedTrack.CDTextTitle = AudioTrackItem.StripToCdTextSize(TrackTitleBox.Text);
            double preGap = double.IsFinite(PreGapBox.Value) ? Math.Clamp(PreGapBox.Value, 0, PreGapBox.Maximum) : 0;
            double postGap = double.IsFinite(PostGapBox.Value) ? Math.Clamp(PostGapBox.Value, 0, PostGapBox.Maximum) : 0;
            _selectedTrack.PreGap = TimeSpan.FromSeconds(preGap);
            _selectedTrack.PostGap = TimeSpan.FromSeconds(postGap);
        }
    }
}
