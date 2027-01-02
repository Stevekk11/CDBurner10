using CDBurner10.App.Controls;
using CDBurner10.App.Services;
using CDBurner10.App.ViewModels;
using CDBurner10.App.Views.Dialogs;
using CDBurner10.Core.Audio;
using CDBurner10.Core.Lan;
using CDBurner10.Core.Settings;
using CDBurner10.Core.Telemetry;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;

namespace CDBurner10.App.Views;

public sealed partial class AudioCompilationPage : Page
{
    public AudioCompilationViewModel ViewModel { get; } = new();
    private readonly DispatcherTimer _playerTimer;
    private readonly bool _isInitializing = true;

    public AudioCompilationPage()
    {
        InitializeComponent();
        ViewModel.TotalDurationChanged += (_, _) => SyncCapacityBarTracks();
        SyncCapacityBarTracks();

        var savedPath = AppServices.Current.Settings.Current.AudioExplorerPath;
        if (!string.IsNullOrWhiteSpace(savedPath) && Directory.Exists(savedPath))
            FileBrowser.NavigateTo(savedPath);
        else
        {
            var music = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
            if (Directory.Exists(music)) FileBrowser.NavigateTo(music);
        }

        FileBrowser.CurrentPathChanged += (_, path) =>
        {
            AppServices.Current.Settings.Current.AudioExplorerPath = path;
        };

        ReplayGainComboBox.SelectedIndex = (int)AppServices.Current.Settings.Current.AudioReplayGain;
        _isInitializing = false;

        _playerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _playerTimer.Tick += (_, _) =>
        {
            ViewModel.UpdatePlayerPosition();
            UpdatePlayPauseIcon();
        };
    }

    private void SyncCapacityBarTracks()
    {
        var segments = ViewModel.Compilation.Tracks
            .Select((t, i) => new AudioBarSegment(
                $"{i + 1:D2}. {(string.IsNullOrWhiteSpace(t.Title) ? Path.GetFileNameWithoutExtension(t.FileName) : t.Title)}",
                t.Duration.TotalSeconds + t.PreGap.TotalSeconds + t.PostGap.TotalSeconds))
            .ToList();
        CapacityBar.SetAudioTracks(segments);
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        AppServices.Current.ActiveCompilationMode = "Audio";
        AppServices.Current.FilesDroppedForAudio += OnExternalFilesDropped;
        ViewModel.Player.StateChanged += OnPlayerStateChanged;
        AudioPlayerBar.Visibility = AppServices.Current.Settings.Current.AudioShowPlayer
            ? Visibility.Visible
            : Visibility.Collapsed;
        ViewModel.RefreshTracks(persist: false);
        _playerTimer.Start();

        if (e.Parameter is string filePath && File.Exists(filePath))
        {
            if (filePath.EndsWith(".axp", StringComparison.OrdinalIgnoreCase))
            {
                var errors = ViewModel.LoadAxp(filePath);
                AppServices.Current.TrackFeatureAction(TelemetryFeatureAction.LegacyAxpImported);
                if (errors.Length > 0 && XamlRoot is not null)
                    await AppServices.Current.Dialogs.ShowFileAddErrorsDialogAsync(XamlRoot, errors);
            }
            else
            {
                await AddPathsAndReportErrorsAsync([filePath]);
            }
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _playerTimer.Stop();
        AppServices.Current.FilesDroppedForAudio -= OnExternalFilesDropped;
        ViewModel.Player.StateChanged -= OnPlayerStateChanged;
    }

    private void OnExternalFilesDropped(object? sender, IReadOnlyList<string> paths)
    {
        DispatcherQueue.TryEnqueue(async () => await AddPathsAndReportErrorsAsync(paths));
    }

    private void OnPlayerStateChanged(object? sender, AudioPlaybackState state)
    {
        DispatcherQueue.TryEnqueue(UpdatePlayPauseIcon);
    }

    private void UpdatePlayPauseIcon()
    {
        PlayPauseIcon.Glyph = ViewModel.Player.State == AudioPlaybackState.Playing ? "\uE769" : "\uE768";
    }

    private async Task AddPathsAndReportErrorsAsync(IReadOnlyList<string> paths)
    {
        var errors = ViewModel.AddPaths(paths);
        if (errors.Count > 0 && XamlRoot is not null)
            await AppServices.Current.Dialogs.ShowFileAddErrorsDialogAsync(XamlRoot, errors);
    }

    private async void FileBrowser_ItemsAddRequested(object? sender, IReadOnlyList<string> paths)
    {
        await AddPathsAndReportErrorsAsync(paths);
    }

    private void TracksListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ViewModel.HasSelection = TracksListView.SelectedItems.Count > 0;
    }

    private void TracksListView_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        ViewModel.SyncOrderFromUi();
    }

    private void TracksListView_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (TracksListView.SelectedItem is AudioTrackItem item)
        {
            ViewModel.PlayTrack(item);
            UpdatePlayPauseIcon();
        }
    }

    private void TrackList_DragOver(object sender, DragEventArgs e)
    {
        if (FileBrowserControl.CanAcceptDrop(e.DataView))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Add to Audio CD";
            e.DragUIOverride.IsCaptionVisible = true;
        }
    }

    private async void TrackList_Drop(object sender, DragEventArgs e)
    {
        if (!FileBrowserControl.CanAcceptDrop(e.DataView)) return;

        List<string> paths;
        var deferral = e.GetDeferral();
        try
        {
            paths = await FileBrowserControl.ExtractDroppedPathsAsync(e.DataView);
        }
        finally
        {
            deferral.Complete();
        }

        if (paths.Count > 0)
            await AddPathsAndReportErrorsAsync(paths);
    }

    private async void AddAudioFiles_Click(object sender, RoutedEventArgs e)
    {
        var exts = BassAudioEngine.GetSupportedExtensions().ToList();
        var files = await FilePickerHelper.PickFilesAsync(exts, multiple: true, startLocation: PickerLocationId.MusicLibrary);
        if (files.Count > 0)
            await AddPathsAndReportErrorsAsync(files);
    }

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var folder = await FilePickerHelper.PickFolderAsync(PickerLocationId.MusicLibrary);
        if (!string.IsNullOrEmpty(folder))
            await AddPathsAndReportErrorsAsync([folder]);
    }

    private async void ImportPlaylist_Click(object sender, RoutedEventArgs e)
    {
        var file = await FilePickerHelper.PickSingleFileAsync([".m3u", ".m3u8", ".wpl", ".nra", ".cue"], PickerLocationId.MusicLibrary);
        if (!string.IsNullOrEmpty(file))
            await AddPathsAndReportErrorsAsync([file]);
    }

    private async void SplitCue_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SplitCueDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            CornerRadius = new CornerRadius(8)
        };
        LocalizationService.Current.TranslateTree(dialog);
        dialog.Opened += (_, _) => LocalizationService.Current.TranslateTree(dialog);

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;

        if (dialog.OutputTrackMetadata.Count > 0)
        {
            bool compilationWasEmpty = ViewModel.Compilation.Tracks.Count == 0;
            var first = dialog.OutputTrackMetadata[0];
            if (!string.IsNullOrWhiteSpace(first.DiscTitle) && (compilationWasEmpty || string.IsNullOrWhiteSpace(ViewModel.Compilation.Title)))
                ViewModel.Compilation.Title = first.DiscTitle;
            if (!string.IsNullOrWhiteSpace(first.DiscPerformer) && (compilationWasEmpty || string.IsNullOrWhiteSpace(ViewModel.Compilation.Artist)))
                ViewModel.Compilation.Artist = first.DiscPerformer;

            bool autoCdText = AppServices.Current.Settings.Current.AudioAutoCDText;
            var errors = new List<CDBurner10.Core.Burning.ItemAddError>();
            foreach (var meta in dialog.OutputTrackMetadata)
            {
                try
                {
                    var item = CDBurner10.Core.Burning.AudioTrackItem.FromFile(meta.FilePath, autoCdText);
                    if (!string.IsNullOrWhiteSpace(meta.Title))
                    {
                        item.Title = meta.Title;
                        item.CDTextTitle = CDBurner10.Core.Burning.AudioTrackItem.StripToCdTextSize(meta.Title);
                    }
                    if (!string.IsNullOrWhiteSpace(meta.Performer))
                    {
                        item.Artist = meta.Performer;
                        item.CDTextArtist = CDBurner10.Core.Burning.AudioTrackItem.StripToCdTextSize(meta.Performer);
                    }
                    if (meta.PreGap > TimeSpan.Zero)
                        item.PreGap = meta.PreGap;
                    if (meta.PostGap > TimeSpan.Zero)
                        item.PostGap = meta.PostGap;
                    ViewModel.Compilation.Tracks.Add(item);
                }
                catch (Exception ex)
                {
                    errors.Add(new CDBurner10.Core.Burning.ItemAddError(meta.FilePath, ex.Message, ex));
                }
            }

            ViewModel.RefreshTracks();
            if (errors.Count > 0 && XamlRoot is not null)
                await AppServices.Current.Dialogs.ShowFileAddErrorsDialogAsync(XamlRoot, errors);
        }
        else if (dialog.OutputFiles.Count > 0)
        {
            await AddPathsAndReportErrorsAsync(dialog.OutputFiles);
        }
    }

    private async void RipCd_Click(object sender, RoutedEventArgs e)
    {
        var ripped = await AppServices.Current.Dialogs.ShowRipAudioCdDialogAsync(XamlRoot, AppServices.Current.SelectedDrive);
        if (ripped is { Count: > 0 })
            await AddPathsAndReportErrorsAsync(ripped);
    }

    private void MoveUp_Click(object sender, RoutedEventArgs e)
    {
        int idx = TracksListView.SelectedIndex;
        if (idx > 0)
        {
            ViewModel.MoveTrackUp(idx);
            TracksListView.SelectedIndex = idx - 1;
        }
    }

    private void MoveDown_Click(object sender, RoutedEventArgs e)
    {
        int idx = TracksListView.SelectedIndex;
        if (idx >= 0 && idx < ViewModel.Tracks.Count - 1)
        {
            ViewModel.MoveTrackDown(idx);
            TracksListView.SelectedIndex = idx + 1;
        }
    }

    private void Randomize_Click(object sender, RoutedEventArgs e) => ViewModel.RandomizeOrder();

    private void RemoveSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = TracksListView.SelectedItems.OfType<AudioTrackItem>().ToList();
        if (selected.Count > 0)
            ViewModel.RemoveTracks(selected);
    }

    private async void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Tracks.Count == 0) return;
        if (await AppServices.Current.Dialogs.ConfirmAsync(XamlRoot, Loc.T("Clear Audio Compilation"), Loc.T("Remove all audio tracks?"), Loc.T("Clear")))
            ViewModel.ClearAll();
    }

    private async void TrackProperties_Click(object sender, RoutedEventArgs e)
    {
        var selected = (TracksListView.SelectedItem as AudioTrackItem)?.Model;
        if (await AppServices.Current.Dialogs.ShowCdTextAndGapsDialogAsync(XamlRoot, ViewModel.Compilation, selected))
            ViewModel.RefreshTracks();
    }

    private void ReplayGainComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || ReplayGainComboBox.SelectedIndex < 0)
            return;

        var mode = (ReplayGainMode)ReplayGainComboBox.SelectedIndex;
        if (AppServices.Current.Settings.Current.AudioReplayGain == mode)
            return;

        AppServices.Current.Settings.Current.AudioReplayGain = mode;
        AppServices.Current.Settings.Save();
    }

    private async void OpenAxp_Click(object sender, RoutedEventArgs e)
    {
        var path = await FilePickerHelper.PickSingleFileAsync([".axp"], PickerLocationId.MusicLibrary);
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            var errors = ViewModel.LoadAxp(path);
            AppServices.Current.TrackFeatureAction(TelemetryFeatureAction.LegacyAxpImported);
            if (errors.Length > 0)
                await AppServices.Current.Dialogs.ShowFileAddErrorsDialogAsync(XamlRoot, errors);
        }
        catch (Exception ex)
        {
            await AppServices.Current.Dialogs.ShowMessageAsync(XamlRoot, Loc.T("Open Audio Compilation Failed"), ex.Message);
        }
    }

    private string GetSafeSuggestedFileName()
    {
        var sanitized = CDBurner10.Core.Utilities.PathHelper.ReplaceInvalidFileNameChars(ViewModel.Compilation.Title)
            .Trim()
            .TrimEnd('.', ' ');
        return string.IsNullOrWhiteSpace(sanitized) ? "AudioCD" : sanitized;
    }

    private async void SaveAxp_Click(object sender, RoutedEventArgs e)
    {
        var path = await FilePickerHelper.PickSaveFileAsync(
            GetSafeSuggestedFileName(),
            new Dictionary<string, IList<string>> { [Loc.T("CDBurnerXP Audio Compilation")] = [".axp"] },
            PickerLocationId.MusicLibrary);
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            ViewModel.SaveAxp(path);
        }
        catch (Exception ex)
        {
            await AppServices.Current.Dialogs.ShowMessageAsync(XamlRoot, Loc.T("Save Failed"), ex.Message);
        }
    }

    private async void ExportPlaylist_Click(object sender, RoutedEventArgs e)
    {
        var path = await FilePickerHelper.PickSaveFileAsync(
            GetSafeSuggestedFileName(),
            new Dictionary<string, IList<string>>
            {
                [Loc.T("CUE Sheet")] = [".cue"],
                [Loc.T("M3U8 Playlist")] = [".m3u8"],
                [Loc.T("M3U Playlist")] = [".m3u"]
            },
            PickerLocationId.MusicLibrary);
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (path.EndsWith(".cue", StringComparison.OrdinalIgnoreCase))
                ViewModel.Compilation.SaveAsCue(path);
            else
                ViewModel.Compilation.SaveAsM3u(path);
        }
        catch (Exception ex)
        {
            await AppServices.Current.Dialogs.ShowMessageAsync(XamlRoot, Loc.T("Export Failed"), ex.Message);
        }
    }

    private async void ExportTracks_Click(object sender, RoutedEventArgs e)
    {
        var tracks = TracksListView.SelectedItems.OfType<AudioTrackItem>().ToList();
        if (tracks.Count == 0)
            tracks = ViewModel.Tracks.ToList();
        if (tracks.Count == 0)
        {
            await AppServices.Current.Dialogs.ShowMessageAsync(XamlRoot, Loc.T("No Tracks"), Loc.T("Add or rip audio tracks first."));
            return;
        }

        var folder = await FilePickerHelper.PickFolderAsync(PickerLocationId.MusicLibrary);
        if (string.IsNullOrWhiteSpace(folder)) return;

        int exported = 0;
        var errors = new List<string>();
        foreach (var item in tracks)
        {
            var src = item.Model.FileName;
            if (!File.Exists(src))
            {
                errors.Add($"{Path.GetFileName(src)}: {Loc.T("file not found.")}");
                continue;
            }

            try
            {
                string ext = Path.GetExtension(src);
                string title = string.IsNullOrWhiteSpace(item.Title)
                    ? Path.GetFileNameWithoutExtension(src)
                    : item.Title;
                string baseName = CDBurner10.Core.Utilities.PathHelper.ReplaceInvalidFileNameChars($"{item.TrackNumber:D2} - {title}");
                string dest = Path.Combine(folder, baseName + ext);
                int suffix = 1;
                while (File.Exists(dest))
                {
                    dest = Path.Combine(folder, $"{baseName}_{suffix}{ext}");
                    suffix++;
                }

                await Task.Run(() => File.Copy(src, dest));
                exported++;
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(src)}: {ex.Message}");
            }
        }

        string summary = Loc.F("Exported {0} track(s) to '{1}'.", exported, folder);
        if (errors.Count > 0)
            summary += $"\n\n{Loc.F("{0} failed:", errors.Count)}\n" + string.Join("\n", errors.Take(5));

        await AppServices.Current.Dialogs.ShowMessageAsync(XamlRoot, Loc.T("Export Tracks"), summary);
    }

    private async void BurnAudioCd_Click(object sender, RoutedEventArgs e)
    {
        await AppServices.Current.Dialogs.ShowBurnAudioDialogAsync(XamlRoot, ViewModel.Compilation, AppServices.Current.SelectedDrive);
    }

    private async void RipCdAcrossLan_Click(object sender, RoutedEventArgs e)
    {
        var picked = await LanPeerPickerDialog.ShowAsync(
            XamlRoot,
            Loc.T("Rip Audio CD Across LAN"),
            Loc.T("Each selected LAN machine rips all audio tracks from its inserted Audio CD to WAV files in its configured LAN output folder."));
        if (picked is null) return;

        try
        {
            var spec = new LanBatchOperationSpec
            {
                OperationType = LanOperationType.RipAudioCd,
                Title = Loc.F("Rip Audio CD ({0} Peer(s))", picked.Targets.Count),
                Targets = picked.Targets
            };

            var batch = AppServices.Current.Lan.StartBatchOperation(spec);
            AppServices.Current.ShowLanProgressWindow(batch);
        }
        catch (Exception ex)
        {
            await AppServices.Current.Dialogs.ShowMessageAsync(
                XamlRoot,
                Loc.T("Could Not Start LAN Operation"),
                ex.Message);
        }
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Player.State == AudioPlaybackState.Stopped)
        {
            var target = TracksListView.SelectedItem as AudioTrackItem ?? ViewModel.Tracks.FirstOrDefault();
            if (target is not null)
                ViewModel.PlayTrack(target);
        }
        else
        {
            ViewModel.Player.TogglePlayPause();
        }
        UpdatePlayPauseIcon();
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.Player.Stop();
        ViewModel.UpdatePlayerPosition();
        UpdatePlayPauseIcon();
    }

    private void SeekSlider_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        ViewModel.Player.Seek(TimeSpan.FromSeconds(SeekSlider.Value));
    }
}
