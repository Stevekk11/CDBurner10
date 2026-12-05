using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using CDBurner10.App.Converters;
using CDBurner10.App.Services;
using CDBurner10.App.Views.Dialogs;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Lan;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace CDBurner10.App.Views;

public sealed class MovieListRow : INotifyPropertyChanged
{
    private bool _isSelected = true;

    public MovieListRow(DiscMovieItem item)
    {
        Item = item;
        string folder = string.IsNullOrEmpty(item.Subfolder) ? "(root)" : item.Subfolder;
        string subBadge = item.SidecarSubtitles.Count > 0
            ? $" • +{item.SidecarSubtitles.Count} subtitle(s)"
            : string.Empty;
        LocationSummary = $"{folder}{subBadge}";
        SizeText = FormatHelper.FormatBytes(item.SizeBytes);
    }

    public DiscMovieItem Item { get; }
    public string FileName => Item.FileName;
    public string LocationSummary { get; }
    public string SizeText { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed partial class CopyMoviesPage : Page
{
    private readonly ObservableCollection<MovieListRow> _rows = [];
    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _copyCts;
    private bool _isBusy;
    private string? _lastDestinationFolder;

    public CopyMoviesPage()
    {
        InitializeComponent();
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        MoviesListView.ItemsSource = _rows;
        Loaded += CopyMoviesPage_Loaded;
        Unloaded += CopyMoviesPage_Unloaded;
    }

    private void CopyMoviesPage_Loaded(object sender, RoutedEventArgs e)
    {
        AppServices.Current.DrivesRefreshed += OnDrivesRefreshed;
        if (string.IsNullOrWhiteSpace(DestinationFolderBox.Text))
        {
            string defaultDir = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            if (string.IsNullOrWhiteSpace(defaultDir))
                defaultDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            DestinationFolderBox.Text = defaultDir;
        }

        if (!_isBusy)
            PopulateDrives();
    }

    private void CopyMoviesPage_Unloaded(object sender, RoutedEventArgs e)
    {
        AppServices.Current.DrivesRefreshed -= OnDrivesRefreshed;
    }

    private void OnDrivesRefreshed(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isBusy) PopulateDrives();
        });
    }

    private void PopulateDrives()
    {
        var drives = AppServices.Current.Drives;
        var prev = SourceDriveComboBox.SelectedItem as DriveModel ?? AppServices.Current.SelectedDrive;

        SourceDriveComboBox.ItemsSource = null;
        SourceDriveComboBox.ItemsSource = drives;
        SourceDriveComboBox.DisplayMemberPath = nameof(DriveModel.DisplayName);
        SourceDriveComboBox.SelectedItem = drives.FirstOrDefault(d => d.Letter == prev?.Letter) ?? drives.FirstOrDefault();

        if (drives.Count == 0)
        {
            _rows.Clear();
            ScanStatusText.Text = Loc.T("No optical drive detected.");
            UpdateSelectionSummary();
        }
    }

    private async void SourceDriveComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isBusy)
            await ScanSelectedDriveAsync();
    }

    private async void ScanButton_Click(object sender, RoutedEventArgs e)
    {
        await ScanSelectedDriveAsync();
    }

    private async Task ScanSelectedDriveAsync()
    {
        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _scanCts = new CancellationTokenSource();
        var ct = _scanCts.Token;

        _rows.Clear();
        UpdateSelectionSummary();

        var drive = SourceDriveComboBox.SelectedItem as DriveModel;
        if (drive is null || string.IsNullOrWhiteSpace(drive.Letter))
        {
            ScanStatusText.Text = Loc.T("Select an optical drive with a data disc to scan for movies.");
            return;
        }

        string rootPath = $"{drive.Letter}:\\";
        if (!Directory.Exists(rootPath))
        {
            ScanStatusText.Text = Loc.F("No readable data disc found in {0}:.", drive.Letter);
            return;
        }

        ScanButton.IsEnabled = false;
        ScanStatusText.Text = Loc.F("Scanning {0} and all subfolders for movie files...", rootPath);

        try
        {
            var found = await Task.Run(() => DiscMovieCopier.ScanDirectory(rootPath, ct), ct);
            if (ct.IsCancellationRequested) return;

            foreach (var item in found)
            {
                var row = new MovieListRow(item);
                row.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(MovieListRow.IsSelected))
                        UpdateSelectionSummary();
                };
                _rows.Add(row);
            }

            if (found.Count == 0)
            {
                ScanStatusText.Text = Loc.F("No movie files were found on {0}.", rootPath);
            }
            else
            {
                int folderCount = found.Select(f => f.Subfolder).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                long totalBytes = found.Sum(f => f.SizeBytes);
                ScanStatusText.Text =
                    Loc.F("Found {0} movie(s) across {1} folder(s) • {2} total. Review the list below and click Start Copy.", found.Count, folderCount, FormatHelper.FormatBytes(totalBytes));
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer scan
        }
        catch (Exception ex)
        {
            ScanStatusText.Text = Loc.F("Failed to scan {0}: {1}", rootPath, ex.Message);
        }
        finally
        {
            ScanButton.IsEnabled = !_isBusy;
            UpdateSelectionSummary();
        }
    }

    private void SelectAllButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _rows) row.IsSelected = true;
        UpdateSelectionSummary();
    }

    private void SelectNoneButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _rows) row.IsSelected = false;
        UpdateSelectionSummary();
    }

    private void DestinationFolderBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateSelectionSummary();

    private void UpdateSelectionSummary()
    {
        bool hasRows = _rows.Count > 0;
        SelectAllButton.IsEnabled = hasRows && !_isBusy;
        SelectNoneButton.IsEnabled = hasRows && !_isBusy;

        int selectedCount = _rows.Count(r => r.IsSelected);
        long selectedBytes = _rows.Where(r => r.IsSelected).Sum(r => r.Item.SizeBytes);

        SelectionSummaryText.Text = hasRows
            ? Loc.F("{0} of {1} movie(s) selected • {2}", selectedCount, _rows.Count, FormatHelper.FormatBytes(selectedBytes))
            : Loc.T("No movies found yet.");

        StartCopyButton.IsEnabled = !_isBusy &&
                                    selectedCount > 0 &&
                                    !string.IsNullOrWhiteSpace(DestinationFolderBox.Text);
    }

    private async void BrowseFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        if (App.MainWindow is not null)
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainWindow));

        var folder = await picker.PickSingleFolderAsync();
        if (folder is not null)
            DestinationFolderBox.Text = folder.Path;
    }

    private async void StartCopyButton_Click(object sender, RoutedEventArgs e)
    {
        var selectedItems = _rows.Where(r => r.IsSelected).Select(r => r.Item).ToList();
        string destFolder = DestinationFolderBox.Text.Trim();
        if (selectedItems.Count == 0 || string.IsNullOrWhiteSpace(destFolder))
            return;

        _isBusy = true;
        _copyCts = new CancellationTokenSource();
        SetControlsEnabled(false);
        UpdateSelectionSummary();
        OpenFolderButton.Visibility = Visibility.Collapsed;
        StatusInfoBar.IsOpen = false;
        CopyProgressBar.Value = 0;
        CopyProgressBar.Visibility = Visibility.Visible;
        ProgressText.Text = Loc.F("Starting copy of {0} movie(s)...", selectedItems.Count);
        ProgressText.Visibility = Visibility.Visible;
        if (Path.GetPathRoot(selectedItems[0].FullPath) is { Length: >= 2 } root && char.IsLetter(root[0]))
            _ = RiplockBadge.RefreshForReadAsync(root[0].ToString());
        else
            RiplockBadge.Reset();

        bool preserveSubfolders = PreserveSubfoldersCheckBox.IsChecked == true;
        bool includeSubtitles = IncludeSubtitlesCheckBox.IsChecked == true;
        bool overwriteExisting = OverwriteExistingCheckBox.IsChecked == true;
        bool convertLegacyToMp4 = ConvertLegacyToMp4CheckBox.IsChecked == true;

        int legacyCount = convertLegacyToMp4 ? selectedItems.Count(i => DiscMovieCopier.IsLegacyFormat(i.FileName)) : 0;
        if (legacyCount > 0)
        {
            ConvertProgressBar.Value = 0;
            ConvertProgressBar.Visibility = Visibility.Visible;
            ConvertProgressText.Text = Loc.F("MP4 conversion (0/{0}): Waiting for first copied file...", legacyCount);
            ConvertProgressText.Visibility = Visibility.Visible;
        }
        else
        {
            ConvertProgressBar.Visibility = Visibility.Collapsed;
            ConvertProgressText.Visibility = Visibility.Collapsed;
        }

        using var op = AppServices.Current.Operations.Begin(
            Loc.T("Copy Movies"),
            Loc.F("Copying {0} movie(s) to {1}...", selectedItems.Count, destFolder));

        var progress = new Progress<MovieCopyProgress>(p =>
        {
            if (_copyCts?.IsCancellationRequested == true) return;
            CopyProgressBar.Value = p.Percent;
            string spd = p.ReadSpeedKBps > 0
                ? $" • {DriveModel.CalculateSpeedMultiplier(p.ReadSpeedKBps, OpticalDiscType.None):0.0}×"
                : string.Empty;
            ProgressText.Text = p.ReadBufferPercent >= 0 && !string.IsNullOrEmpty(p.CurrentFileName)
                ? $"{Loc.TranslateDynamicStatus(p.Message)}{spd} • {Loc.T("Drive Read Buffer")}: {Math.Clamp(p.ReadBufferPercent, 0, 100)}%"
                : Loc.TranslateDynamicStatus(p.Message);

            if (p.TotalToConvert > 0)
            {
                ConvertProgressBar.Value = p.ConversionPercent;
                ConvertProgressText.Text = !string.IsNullOrEmpty(p.ConvertingFileName)
                    ? Loc.F("MP4 conversion ({0}/{1}): {2} ({3}%)", Math.Min(p.ConvertedCount + 1, p.TotalToConvert), p.TotalToConvert, p.ConvertingFileName, p.ConversionPercent)
                    : p.ConvertedCount >= p.TotalToConvert
                        ? Loc.F("MP4 conversion complete ({0}/{1}).", p.ConvertedCount, p.TotalToConvert)
                        : Loc.F("MP4 conversion ({0}/{1}): Waiting for next copied file...", p.ConvertedCount, p.TotalToConvert);
            }

            double overallPct = p.TotalToConvert > 0
                ? (p.Percent + p.ConversionPercent) / 2.0
                : p.Percent;
            op.Report(overallPct, BurnPhase.Grabbing);
        });

        try
        {
            var result = await DiscMovieCopier.CopyMoviesAsync(
                selectedItems,
                destFolder,
                preserveSubfolders,
                includeSubtitles,
                overwriteExisting,
                progress,
                _copyCts.Token,
                convertLegacyToMp4);

            _lastDestinationFolder = result.DestinationFolder;
            OpenFolderButton.Visibility = Visibility.Visible;

            string subNote = result.SubtitlesCopied > 0 ? Loc.F(" and {0} subtitle file(s)", result.SubtitlesCopied) : string.Empty;
            string convNote = result.FilesConverted > 0 ? $" ({Loc.F("{0} converted to MP4", result.FilesConverted)})" : string.Empty;
            if (result.FailedFiles.Count == 0)
            {
                string summary = Loc.F("Copied {0} movie(s){1}{2} ({3}) to {4}.", result.FilesCopied, subNote, convNote, FormatHelper.FormatBytes(result.TotalBytesCopied), result.DestinationFolder);
                ShowStatus(InfoBarSeverity.Success, "Movies Copied", summary);
                op.Complete(summary);
            }
            else
            {
                string summary = Loc.F("Copied {0} movie(s){1}, but {2} file(s) failed: {3}", result.FilesCopied, subNote, result.FailedFiles.Count, string.Join("; ", result.FailedFiles.Take(3)));
                ShowStatus(InfoBarSeverity.Warning, "Completed with Some Errors", summary);
                op.Complete(summary);
            }
        }
        catch (OperationCanceledException)
        {
            CopyProgressBar.Visibility = Visibility.Collapsed;
            ProgressText.Visibility = Visibility.Collapsed;
            ConvertProgressBar.Visibility = Visibility.Collapsed;
            ConvertProgressText.Visibility = Visibility.Collapsed;
            ShowStatus(InfoBarSeverity.Informational, "Copy Cancelled", "Movie copy was cancelled.");
            op.Cancel();
        }
        catch (Exception ex)
        {
            CopyProgressBar.Visibility = Visibility.Collapsed;
            ProgressText.Visibility = Visibility.Collapsed;
            ConvertProgressBar.Visibility = Visibility.Collapsed;
            ConvertProgressText.Visibility = Visibility.Collapsed;
            ShowStatus(InfoBarSeverity.Error, "Copy Failed", ex.Message);
            op.Fail(ex.Message);
        }
        finally
        {
            RiplockBadge.Reset();
            _copyCts.Dispose();
            _copyCts = null;
            _isBusy = false;
            SetControlsEnabled(true);
            UpdateSelectionSummary();
        }
    }

    private void CancelCopyButton_Click(object sender, RoutedEventArgs e)
    {
        CancelCopyButton.IsEnabled = false;
        ProgressText.Text = Loc.T("Cancelling...");
        _copyCts?.Cancel();
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_lastDestinationFolder) && Directory.Exists(_lastDestinationFolder))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", _lastDestinationFolder) { UseShellExecute = true });
        }
    }

    private void SetControlsEnabled(bool enabled)
    {
        SourceDriveComboBox.IsEnabled = enabled;
        ScanButton.IsEnabled = enabled;
        DestinationFolderBox.IsEnabled = enabled;
        BrowseFolderButton.IsEnabled = enabled;
        PreserveSubfoldersCheckBox.IsEnabled = enabled;
        IncludeSubtitlesCheckBox.IsEnabled = enabled;
        OverwriteExistingCheckBox.IsEnabled = enabled;
        ConvertLegacyToMp4CheckBox.IsEnabled = enabled;
        CopyAcrossLanButton.IsEnabled = enabled;
        CancelCopyButton.IsEnabled = !enabled;
    }

    private async void CopyAcrossLanButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;

        var picked = await LanPeerPickerDialog.ShowAsync(
            XamlRoot,
            Loc.T("Copy Movies Across LAN"),
            Loc.T("Each selected LAN machine scans its inserted disc for movie files and copies them to its configured LAN output folder using your current options."));
        if (picked is null) return;

        try
        {
            var spec = new LanBatchOperationSpec
            {
                OperationType = LanOperationType.CopyMovies,
                Title = Loc.F("Copy Movies ({0} Peer(s))", picked.Targets.Count),
                Targets = picked.Targets,
                CopyMoviesPreserveSubfolders = PreserveSubfoldersCheckBox.IsChecked == true,
                CopyMoviesIncludeSubtitles = IncludeSubtitlesCheckBox.IsChecked == true,
                CopyMoviesConvertLegacyToMp4 = ConvertLegacyToMp4CheckBox.IsChecked == true
            };

            var batch = AppServices.Current.Lan.StartBatchOperation(spec);
            AppServices.Current.ShowLanProgressWindow(batch);
            ShowStatus(InfoBarSeverity.Success, Loc.T("LAN Copy Started"), Loc.F("Started '{0}' across {1} machine(s).", spec.Title, picked.Targets.Count));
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
