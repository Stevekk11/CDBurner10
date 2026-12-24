using System.Diagnostics;
using CDBurner10.App.Converters;
using CDBurner10.App.Services;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Telemetry;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CDBurner10.App.Views.Dialogs;

public sealed record SplitDiscRow(int Index, string Label, string FileCountText, string SizeText);

public sealed partial class DiscSpanningDialog : ContentDialog
{
    private readonly DataCompilation _compilation;
    private readonly DriveModel? _preferredDrive;
    private readonly DiscSplitter _splitter = new();
    private IReadOnlyList<GenericDataBurner> _discs = [];

    public DiscSpanningDialog(DataCompilation compilation, DriveModel? preferredDrive)
    {
        InitializeComponent();
        _compilation = compilation;
        _preferredDrive = preferredDrive;
        SourceSummaryText.Text =
            Loc.F("Current compilation: {0} file(s), {1} total.", compilation.DataBurner.FileCount, FormatHelper.FormatBytes(compilation.DataBurner.TotalSizeBytes));
    }

    private async void SplitButton_Click(object sender, RoutedEventArgs e)
    {
        if (_compilation.DataBurner.FileCount == 0)
        {
            ShowStatus(InfoBarSeverity.Warning, "Empty Compilation", "Add files to your data compilation before splitting.");
            return;
        }

        long maxBytes = 4_700_000_000L;
        if (DiscSizeComboBox.SelectedItem is ComboBoxItem item &&
            long.TryParse(item.Tag?.ToString(), out long parsed))
        {
            maxBytes = parsed;
        }

        var algo = AlgorithmRadio.SelectedIndex == 1
            ? DiscSplitAlgorithm.OptimiseFolderStructure
            : DiscSplitAlgorithm.OptimiseDiscCount;

        SplitButton.IsEnabled = false;
        SplitProgressRing.IsActive = true;
        StatusInfoBar.IsOpen = false;

        try
        {
            var result = await _splitter.SplitAsync(
                _compilation,
                maxBytes,
                algo,
                IncludeTocCheckBox.IsChecked == true);

            if (result.FileTooBig is not null)
            {
                ShowStatus(InfoBarSeverity.Error, "File Too Large",
                    Loc.F("'{0}' ({1}) exceeds the selected disc capacity.", result.FileTooBig.Name, FormatHelper.FormatBytes(result.FileTooBig.FileSizeBytes)));
                ResultsPanel.Visibility = Visibility.Collapsed;
                return;
            }

            _discs = result.Discs;
            var rows = _discs.Select((d, i) => new SplitDiscRow(
                i,
                d.VolumeName,
                Loc.F("{0} file(s)", d.FileCount),
                FormatHelper.FormatBytes(d.TotalSizeBytes))).ToList();

            SplitDiscsListView.ItemsSource = rows;
            if (rows.Count > 0) SplitDiscsListView.SelectedIndex = 0;

            ResultSummaryText.Text = Loc.F("Split into {0} disc(s):", _discs.Count);
            ResultsPanel.Visibility = Visibility.Visible;
            BurnSelectedButton.IsEnabled = _preferredDrive is not null || AppServices.Current.Drives.Count > 0;
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, "Split Failed", ex.Message);
        }
        finally
        {
            SplitButton.IsEnabled = true;
            SplitProgressRing.IsActive = false;
        }
    }

    private async void BurnSelectedButton_Click(object sender, RoutedEventArgs e)
    {
        if (SplitDiscsListView.SelectedItem is not SplitDiscRow row || row.Index >= _discs.Count) return;
        var drive = _preferredDrive ?? AppServices.Current.SelectedDrive ?? AppServices.Current.Drives.FirstOrDefault();
        if (drive is null)
        {
            ShowStatus(InfoBarSeverity.Warning, "No Optical Drive", "Connect an optical writer or use 'Save All as ISOs...'.");
            return;
        }

        var disc = _discs[row.Index];
        BurnSelectedButton.IsEnabled = false;
        SaveIsosButton.IsEnabled = false;
        ActionProgressBar.Visibility = Visibility.Visible;
        ActionProgressBar.Value = 0;

        using var op = AppServices.Current.Operations.Begin(
            Loc.T("Disc Spanning — Burn"),
            Loc.F("Burning '{0}' to {1}...", disc.VolumeName, drive.DisplayName));
        var mediaCategory = AppServices.Current.GetMediaCategoryForDrive(drive);
        var mediaType = AppServices.Current.GetMediaTypeForDrive(drive);
        var driveManufacturer = AppServices.GetDriveManufacturer(drive);
        var fileSystem = TelemetryMappers.MapFileSystem(disc.FileSystemType);
        var sw = Stopwatch.StartNew();

        try
        {
            var opts = new DataBurnOptions
            {
                Drive = drive,
                FinalizeDisc = true,
                EjectAfterBurn = true,
                VolumeName = disc.VolumeName
            };
            var prog = new Progress<BurnProgress>(p =>
            {
                ActionProgressBar.Value = Math.Clamp(p.Percent, 0, 100);
                op.Report(p);
            });
            await disc.BurnAsync(opts, prog);
            var okMsg = Loc.F("Successfully burned '{0}' to {1}.", disc.VolumeName, drive.DisplayName);
            ShowStatus(InfoBarSeverity.Success, "Disc Burned", okMsg);
            op.Complete(okMsg);
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.DiscSpanning,
                TelemetryOutcome.Succeeded,
                mediaCategory,
                fileSystem,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                mediaType: mediaType,
                driveManufacturer: driveManufacturer);
        }
        catch (OperationCanceledException)
        {
            op.Cancel();
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.DiscSpanning,
                TelemetryOutcome.Cancelled,
                mediaCategory,
                fileSystem,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                errorCategory: TelemetryErrorCategory.Cancelled,
                mediaType: mediaType,
                driveManufacturer: driveManufacturer);
        }
        catch (Exception ex)
        {
            op.Fail(ex.Message);
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.DiscSpanning,
                TelemetryOutcome.Failed,
                mediaCategory,
                fileSystem,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                errorCategory: TelemetryMappers.MapExceptionToErrorCategory(ex),
                mediaType: mediaType,
                driveManufacturer: driveManufacturer);
            ShowStatus(InfoBarSeverity.Error, "Burn Failed", ex.Message);
        }
        finally
        {
            BurnSelectedButton.IsEnabled = true;
            SaveIsosButton.IsEnabled = true;
            ActionProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private async void SaveIsosButton_Click(object sender, RoutedEventArgs e)
    {
        if (_discs.Count == 0) return;
        var folder = await FilePickerHelper.PickFolderAsync();
        if (string.IsNullOrWhiteSpace(folder)) return;

        BurnSelectedButton.IsEnabled = false;
        SaveIsosButton.IsEnabled = false;
        ActionProgressBar.Visibility = Visibility.Visible;

        using var op = AppServices.Current.Operations.Begin(
            Loc.T("Disc Spanning — Save ISOs"),
            Loc.F("Saving {0} ISO image(s) to '{1}'...", _discs.Count, folder));
        var fileSystem = TelemetryMappers.MapFileSystem(_discs[0].FileSystemType);
        var sw = Stopwatch.StartNew();

        try
        {
            for (int i = 0; i < _discs.Count; i++)
            {
                var disc = _discs[i];
                var isoPath = Path.Combine(folder, $"{disc.VolumeName}_Disc{i + 1}.iso");
                int idx = i;
                var prog = new Progress<BurnProgress>(p =>
                {
                    double combined = Math.Clamp((idx * 100.0 + p.Percent) / _discs.Count, 0, 100);
                    ActionProgressBar.Value = combined;
                    op.Report(combined, BurnPhase.Converting, p.TimeRemaining);
                });
                await disc.SaveIsoAsync(isoPath, disc.VolumeName, prog);
            }
            ShowStatus(InfoBarSeverity.Success, "ISOs Saved", Loc.F("Saved {0} ISO image(s) to '{1}'.", _discs.Count, folder));
            op.Complete(Loc.F("Saved {0} ISO image(s).", _discs.Count));
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.DiscSpanning,
                TelemetryOutcome.Succeeded,
                TelemetryMediaCategory.ImageFile,
                fileSystem,
                durationSeconds: (int)sw.Elapsed.TotalSeconds);
        }
        catch (OperationCanceledException)
        {
            op.Cancel();
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.DiscSpanning,
                TelemetryOutcome.Cancelled,
                TelemetryMediaCategory.ImageFile,
                fileSystem,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                errorCategory: TelemetryErrorCategory.Cancelled);
        }
        catch (Exception ex)
        {
            op.Fail(ex.Message);
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.DiscSpanning,
                TelemetryOutcome.Failed,
                TelemetryMediaCategory.ImageFile,
                fileSystem,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                errorCategory: TelemetryMappers.MapExceptionToErrorCategory(ex));
            ShowStatus(InfoBarSeverity.Error, "Save Failed", ex.Message);
        }
        finally
        {
            BurnSelectedButton.IsEnabled = true;
            SaveIsosButton.IsEnabled = true;
            ActionProgressBar.Visibility = Visibility.Collapsed;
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
