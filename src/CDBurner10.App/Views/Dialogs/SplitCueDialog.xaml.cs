using System.Diagnostics;
using CDBurner10.App.Services;
using CDBurner10.Core.Audio;
using CDBurner10.Core.Audio.Cue;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Telemetry;
using CDBurner10.Core.Utilities;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CDBurner10.App.Views.Dialogs;

public sealed record CueTrackRow(string NumberText, string DisplayText, string StartTimeText);

public sealed record SplitTrackMetadata(
    string FilePath,
    string Title,
    string Performer,
    TimeSpan PreGap,
    TimeSpan PostGap,
    string DiscTitle,
    string DiscPerformer);

public sealed partial class SplitCueDialog : ContentDialog
{
    private CueSheet? _cueSheet;
    private string _cueFilePath = string.Empty;
    private bool _outputFolderManuallyEdited;
    private bool _isSettingOutputFolderProgrammatically;
    private bool _isSplitting;
    private CancellationTokenSource? _splitCts;

    public IReadOnlyList<string> OutputFiles { get; private set; } = [];
    public IReadOnlyList<SplitTrackMetadata> OutputTrackMetadata { get; private set; } = [];

    public SplitCueDialog()
    {
        InitializeComponent();
        IsPrimaryButtonEnabled = false;
    }

    private async void BrowseCueButton_Click(object sender, RoutedEventArgs e)
    {
        var path = await FilePickerHelper.PickSingleFileAsync([".cue"]);
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            _cueFilePath = path;
            _cueSheet = CueSheet.LoadFromFile(path);
            CuePathBox.Text = path;
            if (!_outputFolderManuallyEdited || string.IsNullOrWhiteSpace(OutputFolderBox.Text))
            {
                SetOutputFolderProgrammatically(Path.Combine(
                    Path.GetDirectoryName(path) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
                    Path.GetFileNameWithoutExtension(path) + "_Split"));
            }

            var rows = _cueSheet.Tracks.Select(t =>
            {
                var idx = t.GetIndex(1) ?? t.Indices.FirstOrDefault();
                var title = string.IsNullOrWhiteSpace(t.Title) ? $"Track {t.TrackNumber:D2}" : t.Title;
                var display = string.IsNullOrWhiteSpace(t.Performer) ? title : $"{t.Performer} - {title}";
                return new CueTrackRow($"{t.TrackNumber:D2}", display, idx.FormatMsf());
            }).ToList();

            CueTracksListView.ItemsSource = rows;
            TrackPreviewHeader.Text = Loc.F("Tracks Preview ({0} track(s))", rows.Count);
            IsPrimaryButtonEnabled = rows.Count > 0;
            StatusInfoBar.IsOpen = false;
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = Loc.T("Invalid CUE Sheet");
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
            IsPrimaryButtonEnabled = false;
        }
    }

    private void SetOutputFolderProgrammatically(string path)
    {
        _isSettingOutputFolderProgrammatically = true;
        try
        {
            OutputFolderBox.Text = path;
        }
        finally
        {
            _isSettingOutputFolderProgrammatically = false;
        }
    }

    private void OutputFolderBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isSettingOutputFolderProgrammatically)
        {
            _outputFolderManuallyEdited = !string.IsNullOrWhiteSpace(OutputFolderBox.Text);
        }
    }

    private async void BrowseOutputButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = await FilePickerHelper.PickFolderAsync();
        if (!string.IsNullOrWhiteSpace(folder))
        {
            SetOutputFolderProgrammatically(folder);
            _outputFolderManuallyEdited = true;
        }
    }

    private void CancelSplitButton_Click(object sender, RoutedEventArgs e)
    {
        CancelSplitButton.IsEnabled = false;
        StatusInfoBar.Severity = InfoBarSeverity.Informational;
        StatusInfoBar.Title = Loc.T("Cancelling...");
        StatusInfoBar.Message = string.Empty;
        StatusInfoBar.IsOpen = true;
        _splitCts?.Cancel();
    }

    private void ContentDialog_Closing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (_isSplitting && args.Result == ContentDialogResult.None)
        {
            args.Cancel = true;
            CancelSplitButton.IsEnabled = false;
            _splitCts?.Cancel();
        }
    }

    private void SetSplitBusyUi(bool busy)
    {
        _isSplitting = busy;
        IsPrimaryButtonEnabled = !busy && _cueSheet is { Tracks.Count: > 0 };
        BrowseCueButton.IsEnabled = !busy;
        BrowseOutputButton.IsEnabled = !busy;
        OutputFolderBox.IsEnabled = !busy;
        SplitProgressBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CancelSplitButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CancelSplitButton.IsEnabled = busy;
    }

    private async void ContentDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_cueSheet is null || _cueSheet.Tracks.Count == 0) return;

        var deferral = args.GetDeferral();
        _splitCts = new CancellationTokenSource();
        var ct = _splitCts.Token;
        StatusInfoBar.IsOpen = false;
        SplitProgressBar.Value = 0;
        SetSplitBusyUi(true);

        var discTitle = _cueSheet.Title ?? string.Empty;
        var discPerformer = _cueSheet.Performer ?? string.Empty;

        using var op = AppServices.Current.Operations.Begin(
            Loc.T("Split CUE Sheet"),
            Loc.F("Splitting '{0}' ({1} track(s))...", Path.GetFileName(_cueFilePath), _cueSheet.Tracks.Count));
        var sw = Stopwatch.StartNew();

        try
        {
            var outDir = OutputFolderBox.Text?.Trim();
            if (string.IsNullOrWhiteSpace(outDir))
                outDir = AppServices.Current.Settings.GetTempRipDirectory();
            Directory.CreateDirectory(outDir);

            var cueDir = Path.GetDirectoryName(_cueFilePath) ?? string.Empty;
            var trackEntries = new List<(int OriginalIndex, CueTrack Track, string AudioPath, double StartSeconds)>(_cueSheet.Tracks.Count);
            for (int i = 0; i < _cueSheet.Tracks.Count; i++)
            {
                var track = _cueSheet.Tracks[i];
                if (string.IsNullOrWhiteSpace(track.DataFileName))
                    throw new FileNotFoundException($"Track {track.TrackNumber:D2} has no referenced audio file.");

                string audioPath = Path.IsPathRooted(track.DataFileName)
                    ? track.DataFileName
                    : Path.Combine(cueDir, track.DataFileName);
                audioPath = Path.GetFullPath(audioPath);
                if (!File.Exists(audioPath))
                    throw new FileNotFoundException($"Referenced audio file not found: '{audioPath}'", audioPath);

                double startSeconds = (track.GetIndex(1) ?? track.Indices.FirstOrDefault()).TotalSeconds;
                trackEntries.Add((i, track, audioPath, startSeconds));
            }

            // Group consecutive tracks referencing the same file; start a new group if INDEX 01 resets to 0
            // or moves backward so separate references to the same file never create 0-second slices.
            var groups = new List<List<(int OriginalIndex, CueTrack Track, string AudioPath, double StartSeconds)>>();
            foreach (var entry in trackEntries)
            {
                if (groups.Count > 0)
                {
                    var currentGroup = groups[^1];
                    var prev = currentGroup[^1];
                    bool sameFile = string.Equals(prev.AudioPath, entry.AudioPath, StringComparison.OrdinalIgnoreCase);
                    bool continuesFile = entry.StartSeconds > 0.0 && entry.StartSeconds >= prev.StartSeconds;
                    if (sameFile && continuesFile)
                    {
                        currentGroup.Add(entry);
                        continue;
                    }
                }
                groups.Add([entry]);
            }

            var progress = new Progress<double>(p =>
            {
                double clamped = Math.Clamp(p, 0, 100);
                SplitProgressBar.Value = clamped;
                op.Report(clamped, BurnPhase.Converting);
            });
            IProgress<double> progressReporter = progress;

            string splitTempDir = Path.Combine(
                AppServices.Current.Settings.GetTempDirectory(),
                "SplitCue",
                Guid.NewGuid().ToString("N"));

            var created = await Task.Run(() =>
            {
                var outputByIndex = new List<(int OriginalIndex, SplitTrackMetadata Metadata)>(trackEntries.Count);
                var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var pendingTempWavs = new List<string>();
                try
                {
                    using var converter = new CrossfadingAudioConverter
                    {
                        TargetSampleRate = 44100,
                        TempDirectory = splitTempDir
                    };
                    for (int g = 0; g < groups.Count; g++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var group = groups[g];
                        var audioPath = group[0].AudioPath;
                        var orderedTracks = group
                            .OrderBy(t => t.StartSeconds)
                            .ThenBy(t => t.OriginalIndex)
                            .ToList();

                        int groupIndex = g;
                        var groupProgress = new Progress<double>(p =>
                        {
                            double overall = (groupIndex * 100.0 + Math.Clamp(p, 0, 100)) / groups.Count;
                            progressReporter.Report(overall);
                        });

                        double[]? splitPositions = orderedTracks.Count == 1 && orderedTracks[0].StartSeconds <= 0.0
                            ? null
                            : orderedTracks.Select(t => t.StartSeconds).ToArray();

                        var tempWavs = converter.ToWav(audioPath, splitPositions, 0f, 0f, groupProgress, ct);
                        pendingTempWavs.AddRange(tempWavs);

                        for (int i = 0; i < tempWavs.Length; i++)
                        {
                            ct.ThrowIfCancellationRequested();
                            var tempWav = tempWavs[i];
                            var entry = i < orderedTracks.Count ? orderedTracks[i] : orderedTracks[^1];
                            var track = entry.Track;
                            string baseName = !string.IsNullOrWhiteSpace(track.Title)
                                ? $"{track.TrackNumber:D2} - {PathHelper.ReplaceInvalidFileNameChars(track.Title)}"
                                : $"Track_{track.TrackNumber:D2}";
                            string dest = Path.Combine(outDir, baseName + ".wav");
                            int suffix = 1;
                            while (usedPaths.Contains(dest) || File.Exists(dest))
                            {
                                dest = Path.Combine(outDir, $"{baseName} ({suffix}).wav");
                                suffix++;
                            }
                            usedPaths.Add(dest);
                            File.Move(tempWav, dest, overwrite: false);
                            pendingTempWavs.Remove(tempWav);

                            string performer = !string.IsNullOrWhiteSpace(track.Performer)
                                ? track.Performer
                                : discPerformer;
                            var metadata = new SplitTrackMetadata(
                                dest,
                                track.Title ?? string.Empty,
                                performer,
                                track.PreGap?.ToTimeSpan() ?? TimeSpan.Zero,
                                track.PostGap?.ToTimeSpan() ?? TimeSpan.Zero,
                                discTitle,
                                discPerformer);
                            outputByIndex.Add((entry.OriginalIndex, metadata));
                        }
                    }

                    return outputByIndex
                        .OrderBy(x => x.OriginalIndex)
                        .Select(x => x.Metadata)
                        .ToList();
                }
                finally
                {
                    foreach (var temp in pendingTempWavs)
                    {
                        try
                        {
                            if (File.Exists(temp))
                                File.Delete(temp);
                        }
                        catch
                        {
                            // Best-effort cleanup of leftover temporary WAV files
                        }
                    }

                    try
                    {
                        if (Directory.Exists(splitTempDir))
                            Directory.Delete(splitTempDir, recursive: true);
                    }
                    catch
                    {
                        // Best-effort cleanup of per-split temporary folder
                    }
                }
            }, ct);

            OutputTrackMetadata = created;
            OutputFiles = created.Select(m => m.FilePath).ToList();
            op.Complete(Loc.F("Created {0} WAV track(s).", created.Count));
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.SplitCue,
                TelemetryOutcome.Succeeded,
                TelemetryMediaCategory.ImageFile,
                TelemetryFileSystem.AudioCd,
                durationSeconds: (int)sw.Elapsed.TotalSeconds);
        }
        catch (OperationCanceledException)
        {
            op.Cancel();
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.SplitCue,
                TelemetryOutcome.Cancelled,
                TelemetryMediaCategory.ImageFile,
                TelemetryFileSystem.AudioCd,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                errorCategory: TelemetryErrorCategory.Cancelled);
            args.Cancel = true;
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Title = Loc.T("CUE Split Cancelled");
            StatusInfoBar.Message = Loc.T("CUE splitting was cancelled.");
            StatusInfoBar.IsOpen = true;
        }
        catch (Exception ex)
        {
            op.Fail(ex.Message);
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.SplitCue,
                TelemetryOutcome.Failed,
                TelemetryMediaCategory.ImageFile,
                TelemetryFileSystem.AudioCd,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                errorCategory: TelemetryMappers.MapExceptionToErrorCategory(ex));
            args.Cancel = true;
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = Loc.T("CUE Split Failed");
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
        finally
        {
            _splitCts?.Dispose();
            _splitCts = null;
            SetSplitBusyUi(false);
            deferral.Complete();
        }
    }
}
