using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using CDBurner10.App.Converters;
using CDBurner10.App.Services;
using CDBurner10.App.Views.Dialogs;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Ripping;
using CDBurner10.Core.Lan;
using CDBurner10.Core.Telemetry;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using WinRT.Interop;

namespace CDBurner10.App.Views;

public sealed class MovieListRow : INotifyPropertyChanged
{
    private bool _isSelected = true;
    private BitmapImage? _thumbnail;

    public MovieListRow(DiscMovieItem item)
    {
        Item = item;
        string folder = string.IsNullOrEmpty(item.Subfolder) ? "(root)" : item.Subfolder;
        string subBadge = item.Kind == DiscMediaKind.Movie && item.SidecarSubtitles.Count > 0
            ? $" • +{item.SidecarSubtitles.Count} subtitle(s)"
            : string.Empty;
        LocationSummary = $"{folder}{subBadge}";
        SizeText = FormatHelper.FormatBytes(item.SizeBytes);
    }

    public DiscMovieItem Item { get; }
    public string FileName => Item.FileName;
    public string LocationSummary { get; }
    public string SizeText { get; }
    public bool IsPicture => Item.Kind == DiscMediaKind.Picture;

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

    public BitmapImage? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (ReferenceEquals(_thumbnail, value)) return;
            _thumbnail = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed partial class CopyMoviesPage : Page
{
    private readonly List<MovieListRow> _allMovieRows = [];
    private readonly List<MovieListRow> _allPictureRows = [];
    private readonly ObservableCollection<MovieListRow> _movieRows = [];
    private readonly ObservableCollection<MovieListRow> _pictureRows = [];
    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _thumbCts;
    private CancellationTokenSource? _copyCts;
    private bool _isBusy;
    private bool _isInitialized;
    private string? _lastDestinationFolder;

    public CopyMoviesPage()
    {
        InitializeComponent();
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        MoviesListView.ItemsSource = _movieRows;
        PicturesGridView.ItemsSource = _pictureRows;
        Loaded += CopyMoviesPage_Loaded;
        Unloaded += CopyMoviesPage_Unloaded;
        _isInitialized = true;
    }

    private DiscMediaFilter CurrentMediaFilter => MediaFilterRadioButtons?.SelectedIndex switch
    {
        1 => DiscMediaFilter.MoviesOnly,
        2 => DiscMediaFilter.PicturesOnly,
        _ => DiscMediaFilter.MoviesAndPictures
    };

    private IEnumerable<MovieListRow> VisibleRows
    {
        get
        {
            var filter = CurrentMediaFilter;
            if (filter is DiscMediaFilter.MoviesOnly or DiscMediaFilter.MoviesAndPictures)
            {
                foreach (var r in _movieRows)
                    yield return r;
            }
            if (filter is DiscMediaFilter.PicturesOnly or DiscMediaFilter.MoviesAndPictures)
            {
                foreach (var r in _pictureRows)
                    yield return r;
            }
        }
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

        ApplyFilterPresentation();
        if (!_isBusy)
            PopulateDrives();
    }

    private void CopyMoviesPage_Unloaded(object sender, RoutedEventArgs e)
    {
        AppServices.Current.DrivesRefreshed -= OnDrivesRefreshed;
        CancelThumbnails();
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
            ClearRows();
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

    private void MediaFilterRadioButtons_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized) return;
        ApplyFilterPresentation();
        RebuildVisibleCollections();
        UpdateSelectionSummary();
    }

    private void ClearRows()
    {
        CancelThumbnails();
        _allMovieRows.Clear();
        _allPictureRows.Clear();
        _movieRows.Clear();
        _pictureRows.Clear();
    }

    private void CancelThumbnails()
    {
        _thumbCts?.Cancel();
        _thumbCts?.Dispose();
        _thumbCts = null;
    }

    private async Task ScanSelectedDriveAsync()
    {
        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _scanCts = new CancellationTokenSource();
        var ct = _scanCts.Token;

        ClearRows();
        ApplyFilterPresentation();
        UpdateSelectionSummary();

        var drive = SourceDriveComboBox.SelectedItem as DriveModel;
        if (drive is null || string.IsNullOrWhiteSpace(drive.Letter))
        {
            ScanStatusText.Text = Loc.T("Select an optical drive with a data disc to scan for movies and pictures.");
            return;
        }

        string rootPath = $"{drive.Letter}:\\";
        if (!Directory.Exists(rootPath))
        {
            ScanStatusText.Text = Loc.F("No readable data disc found in {0}:.", drive.Letter);
            return;
        }

        ScanButton.IsEnabled = false;
        ScanStatusText.Text = Loc.F("Scanning {0} and all subfolders for movies and pictures...", rootPath);

        try
        {
            // Scan both movies and pictures in a single pass so switching filters is instantaneous
            var found = await Task.Run(
                () => DiscMovieCopier.ScanDirectory(rootPath, ct, DiscMediaFilter.MoviesAndPictures),
                ct);
            if (ct.IsCancellationRequested) return;

            foreach (var item in found)
            {
                var row = new MovieListRow(item);
                row.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(MovieListRow.IsSelected))
                        UpdateSelectionSummary();
                };
                if (item.Kind == DiscMediaKind.Picture)
                    _allPictureRows.Add(row);
                else
                    _allMovieRows.Add(row);
            }

            RebuildVisibleCollections();

            if (found.Count == 0)
            {
                ScanStatusText.Text = Loc.F("No movie or picture files were found on {0}.", rootPath);
            }
            else
            {
                int folderCount = found.Select(f => f.Subfolder).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                long totalBytes = found.Sum(f => f.SizeBytes);
                ScanStatusText.Text = Loc.F(
                    "Found {0} movie(s) and {1} picture(s) across {2} folder(s) • {3} total.",
                    _allMovieRows.Count,
                    _allPictureRows.Count,
                    folderCount,
                    FormatHelper.FormatBytes(totalBytes));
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
            ApplyFilterPresentation();
            UpdateSelectionSummary();
        }
    }

    private void RebuildVisibleCollections()
    {
        var filter = CurrentMediaFilter;

        _movieRows.Clear();
        if (filter is DiscMediaFilter.MoviesOnly or DiscMediaFilter.MoviesAndPictures)
        {
            foreach (var row in _allMovieRows)
                _movieRows.Add(row);
        }

        _pictureRows.Clear();
        if (filter is DiscMediaFilter.PicturesOnly or DiscMediaFilter.MoviesAndPictures)
        {
            foreach (var row in _allPictureRows)
                _pictureRows.Add(row);

            if (_pictureRows.Count > 0)
                StartLoadingThumbnails(_pictureRows.ToList());
        }
        else
        {
            CancelThumbnails();
        }

        ApplyFilterPresentation();
    }

    private void ApplyFilterPresentation()
    {
        if (!_isInitialized) return;

        var filter = CurrentMediaFilter;
        bool showMovies = filter == DiscMediaFilter.MoviesOnly ||
                          (filter == DiscMediaFilter.MoviesAndPictures && (_movieRows.Count > 0 || _pictureRows.Count == 0));
        bool showPictures = filter == DiscMediaFilter.PicturesOnly ||
                            (filter == DiscMediaFilter.MoviesAndPictures && _pictureRows.Count > 0);

        MoviesSectionPanel.Visibility = showMovies ? Visibility.Visible : Visibility.Collapsed;
        PicturesSectionPanel.Visibility = showPictures ? Visibility.Visible : Visibility.Collapsed;
        PicturesGridView.MaxHeight = filter == DiscMediaFilter.PicturesOnly ? 440 : 320;

        MoviesSectionTitle.Text = Loc.F("Movies ({0})", _movieRows.Count);
        PicturesSectionTitle.Text = Loc.F("Pictures ({0})", _pictureRows.Count);

        FoundMediaHeaderText.Text = filter switch
        {
            DiscMediaFilter.MoviesOnly => Loc.T("2. Found Movies"),
            DiscMediaFilter.PicturesOnly => Loc.T("2. Found Pictures"),
            _ => Loc.T("2. Found Movies & Pictures")
        };

        DestinationFolderBox.Header = filter switch
        {
            DiscMediaFilter.MoviesOnly => Loc.T("Save Movies To"),
            DiscMediaFilter.PicturesOnly => Loc.T("Save Pictures To"),
            _ => Loc.T("Save Movies & Pictures To")
        };

        bool movieOptionsActive = filter != DiscMediaFilter.PicturesOnly;
        IncludeSubtitlesCheckBox.IsEnabled = !_isBusy && movieOptionsActive;
        ConvertLegacyToMp4CheckBox.IsEnabled = !_isBusy && movieOptionsActive;
    }

    private void StartLoadingThumbnails(List<MovieListRow> pictureRows)
    {
        CancelThumbnails();
        var pending = pictureRows.Where(r => r.Thumbnail is null).ToList();
        if (pending.Count == 0) return;

        _thumbCts = new CancellationTokenSource();
        var ct = _thumbCts.Token;

        _ = Task.Run(async () =>
        {
            using var gate = new SemaphoreSlim(2);
            var tasks = pending.Select(async row =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (ct.IsCancellationRequested || row.Thumbnail is not null) return;
                    byte[] bytes = await File.ReadAllBytesAsync(row.Item.FullPath, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested || bytes.Length == 0) return;

                    var tcs = new TaskCompletionSource();
                    DispatcherQueue.TryEnqueue(async () =>
                    {
                        try
                        {
                            if (!ct.IsCancellationRequested)
                            {
                                var bmp = new BitmapImage
                                {
                                    DecodePixelWidth = 240,
                                    DecodePixelType = DecodePixelType.Logical
                                };
                                using var ms = new InMemoryRandomAccessStream();
                                await ms.WriteAsync(bytes.AsBuffer());
                                ms.Seek(0);
                                await bmp.SetSourceAsync(ms);
                                row.Thumbnail = bmp;
                            }
                        }
                        catch
                        {
                            // Unsupported/RAW image formats gracefully keep the placeholder icon
                        }
                        finally
                        {
                            tcs.TrySetResult();
                        }
                    });
                    await tcs.Task.ConfigureAwait(false);
                }
                catch
                {
                    // Ignore transient optical read errors during background thumbnailing
                }
                finally
                {
                    gate.Release();
                }
            });

            try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { }
        }, ct);
    }

    private async void PicturesGridView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is MovieListRow row)
            await ShowPicturePreviewDialogAsync(row);
    }

    private async void PreviewPictureButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MovieListRow row })
            await ShowPicturePreviewDialogAsync(row);
    }

    private async Task ShowPicturePreviewDialogAsync(MovieListRow initialRow)
    {
        int currentIndex = _pictureRows.IndexOf(initialRow);
        if (currentIndex < 0 || XamlRoot is null) return;

        var previewImage = new Image
        {
            Stretch = Stretch.Uniform,
            MaxWidth = 760,
            MaxHeight = 460,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var loadingRing = new ProgressRing
        {
            IsActive = true,
            Width = 36,
            Height = 36,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var fallbackText = new TextBlock
        {
            Text = Loc.T("Preview not available for this image format."),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };

        var imageContainer = new Grid
        {
            MinWidth = 420,
            MinHeight = 300,
            MaxHeight = 480,
            CornerRadius = new CornerRadius(8),
            Background = Application.Current.Resources["ControlAltFillColorSecondaryBrush"] as Brush
        };
        imageContainer.Children.Add(previewImage);
        imageContainer.Children.Add(loadingRing);
        imageContainer.Children.Add(fallbackText);

        var titleText = new TextBlock
        {
            Style = Application.Current.Resources["BodyStrongTextBlockStyle"] as Style,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var metaText = new TextBlock
        {
            Style = Application.Current.Resources["CaptionTextBlockStyle"] as Style,
            Foreground = Application.Current.Resources["TextFillColorSecondaryBrush"] as Brush,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var selectCheckBox = new CheckBox
        {
            Content = Loc.T("Include in copy"),
            VerticalAlignment = VerticalAlignment.Center
        };

        var prevBtn = new Button { Content = Loc.T("← Previous") };
        var nextBtn = new Button { Content = Loc.T("Next →") };
        var counterText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            Style = Application.Current.Resources["CaptionTextBlockStyle"] as Style,
            Foreground = Application.Current.Resources["TextFillColorSecondaryBrush"] as Brush
        };

        var navGrid = new Grid { ColumnSpacing = 12 };
        navGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        navGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        navGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(selectCheckBox, 0);
        navGrid.Children.Add(selectCheckBox);

        var pagerPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        pagerPanel.Children.Add(counterText);
        pagerPanel.Children.Add(prevBtn);
        pagerPanel.Children.Add(nextBtn);
        Grid.SetColumn(pagerPanel, 2);
        navGrid.Children.Add(pagerPanel);

        var rootPanel = new StackPanel { Spacing = 12 };
        rootPanel.Children.Add(titleText);
        rootPanel.Children.Add(metaText);
        rootPanel.Children.Add(imageContainer);
        rootPanel.Children.Add(navGrid);

        CancellationTokenSource? loadCts = null;
        bool updatingCheck = false;

        async Task LoadIndexAsync(int index)
        {
            currentIndex = index;
            var row = _pictureRows[currentIndex];

            loadCts?.Cancel();
            loadCts?.Dispose();
            loadCts = new CancellationTokenSource();
            var ct = loadCts.Token;

            updatingCheck = true;
            selectCheckBox.IsChecked = row.IsSelected;
            updatingCheck = false;

            titleText.Text = row.FileName;
            metaText.Text = $"{row.LocationSummary} • {row.SizeText}";
            counterText.Text = $"{currentIndex + 1} / {_pictureRows.Count}";
            prevBtn.IsEnabled = currentIndex > 0;
            nextBtn.IsEnabled = currentIndex < _pictureRows.Count - 1;

            previewImage.Source = row.Thumbnail;
            loadingRing.IsActive = true;
            loadingRing.Visibility = Visibility.Visible;
            fallbackText.Visibility = Visibility.Collapsed;

            try
            {
                byte[] bytes = await Task.Run(() => File.ReadAllBytes(row.Item.FullPath), ct);
                if (ct.IsCancellationRequested) return;

                var bmp = new BitmapImage();
                using var ms = new InMemoryRandomAccessStream();
                await ms.WriteAsync(bytes.AsBuffer());
                ms.Seek(0);
                await bmp.SetSourceAsync(ms);
                if (ct.IsCancellationRequested) return;

                previewImage.Source = bmp;
                if (bmp.PixelWidth > 0 && bmp.PixelHeight > 0)
                    metaText.Text = $"{row.LocationSummary} • {bmp.PixelWidth} × {bmp.PixelHeight} • {row.SizeText}";
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                if (previewImage.Source is null)
                    fallbackText.Visibility = Visibility.Visible;
            }
            finally
            {
                if (!ct.IsCancellationRequested)
                {
                    loadingRing.IsActive = false;
                    loadingRing.Visibility = Visibility.Collapsed;
                }
            }
        }

        selectCheckBox.Checked += (_, _) =>
        {
            if (!updatingCheck) _pictureRows[currentIndex].IsSelected = true;
        };
        selectCheckBox.Unchecked += (_, _) =>
        {
            if (!updatingCheck) _pictureRows[currentIndex].IsSelected = false;
        };
        prevBtn.Click += async (_, _) =>
        {
            if (currentIndex > 0) await LoadIndexAsync(currentIndex - 1);
        };
        nextBtn.Click += async (_, _) =>
        {
            if (currentIndex < _pictureRows.Count - 1) await LoadIndexAsync(currentIndex + 1);
        };

        var dialog = new ContentDialog
        {
            Title = Loc.T("Picture Preview"),
            Content = rootPanel,
            CloseButtonText = Loc.T("Close"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        dialog.Resources["ContentDialogMaxWidth"] = 860.0;

        _ = LoadIndexAsync(currentIndex);
        await dialog.ShowAsync();
        loadCts?.Cancel();
        loadCts?.Dispose();
    }

    private void SelectAllButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in VisibleRows) row.IsSelected = true;
        UpdateSelectionSummary();
    }

    private void SelectNoneButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in VisibleRows) row.IsSelected = false;
        UpdateSelectionSummary();
    }

    private void DestinationFolderBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateSelectionSummary();

    private void UpdateSelectionSummary()
    {
        var visible = VisibleRows.ToList();
        bool hasRows = visible.Count > 0;
        SelectAllButton.IsEnabled = hasRows && !_isBusy;
        SelectNoneButton.IsEnabled = hasRows && !_isBusy;

        int selectedMovies = visible.Count(r => r.IsSelected && !r.IsPicture);
        int selectedPictures = visible.Count(r => r.IsSelected && r.IsPicture);
        int selectedCount = selectedMovies + selectedPictures;
        long selectedBytes = visible.Where(r => r.IsSelected).Sum(r => r.Item.SizeBytes);

        if (!hasRows)
        {
            SelectionSummaryText.Text = CurrentMediaFilter switch
            {
                DiscMediaFilter.MoviesOnly => Loc.T("No movies found yet."),
                DiscMediaFilter.PicturesOnly => Loc.T("No pictures found yet."),
                _ => Loc.T("No movies or pictures found yet.")
            };
        }
        else
        {
            SelectionSummaryText.Text = CurrentMediaFilter switch
            {
                DiscMediaFilter.MoviesOnly => Loc.F("{0} of {1} movie(s) selected • {2}", selectedMovies, _movieRows.Count, FormatHelper.FormatBytes(selectedBytes)),
                DiscMediaFilter.PicturesOnly => Loc.F("{0} of {1} picture(s) selected • {2}", selectedPictures, _pictureRows.Count, FormatHelper.FormatBytes(selectedBytes)),
                _ => Loc.F("{0} movie(s), {1} picture(s) selected ({2} of {3}) • {4}", selectedMovies, selectedPictures, selectedCount, visible.Count, FormatHelper.FormatBytes(selectedBytes))
            };
        }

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
        var selectedItems = VisibleRows.Where(r => r.IsSelected).Select(r => r.Item).ToList();
        string destFolder = DestinationFolderBox.Text.Trim();
        if (selectedItems.Count == 0 || string.IsNullOrWhiteSpace(destFolder))
            return;

        // Pause background thumbnail reads so the optical drive dedicates full bandwidth to copying
        CancelThumbnails();

        _isBusy = true;
        _copyCts = new CancellationTokenSource();
        SetControlsEnabled(false);
        UpdateSelectionSummary();
        OpenFolderButton.Visibility = Visibility.Collapsed;
        StatusInfoBar.IsOpen = false;
        CopyProgressBar.Value = 0;
        CopyProgressBar.Visibility = Visibility.Visible;
        ProgressText.Text = Loc.F("Starting copy of {0} file(s)...", selectedItems.Count);
        ProgressText.Visibility = Visibility.Visible;
        if (Path.GetPathRoot(selectedItems[0].FullPath) is { Length: >= 2 } root && char.IsLetter(root[0]))
            _ = RiplockBadge.RefreshForReadAsync(root[0].ToString());
        else
            RiplockBadge.Reset();

        bool preserveSubfolders = PreserveSubfoldersCheckBox.IsChecked == true;
        bool includeSubtitles = IncludeSubtitlesCheckBox.IsChecked == true;
        bool overwriteExisting = OverwriteExistingCheckBox.IsChecked == true;
        bool convertLegacyToMp4 = ConvertLegacyToMp4CheckBox.IsChecked == true && CurrentMediaFilter != DiscMediaFilter.PicturesOnly;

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
            Loc.T("Copy Movies & Pictures"),
            Loc.F("Copying {0} file(s) to {1}...", selectedItems.Count, destFolder));
        var sourceDrive = SourceDriveComboBox.SelectedItem as DriveModel;
        var telemetryMedia = AppServices.Current.GetMediaCategoryForDrive(sourceDrive);
        var telemetryMediaType = AppServices.Current.GetMediaTypeForDrive(sourceDrive);
        var driveManufacturer = AppServices.GetDriveManufacturer(sourceDrive);
        var telemetryFs = convertLegacyToMp4 ? TelemetryFileSystem.Mp4 : TelemetryFileSystem.None;
        var sw = Stopwatch.StartNew();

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
                string summary = Loc.F("Copied {0} file(s){1}{2} ({3}) to {4}.", result.FilesCopied, subNote, convNote, FormatHelper.FormatBytes(result.TotalBytesCopied), result.DestinationFolder);
                ShowStatus(InfoBarSeverity.Success, "Media Copied", summary);
                op.Complete(summary);
                AppServices.Current.TrackOperationCompleted(
                    TelemetryOperation.CopyMovies,
                    TelemetryOutcome.Succeeded,
                    telemetryMedia,
                    telemetryFs,
                    durationSeconds: (int)sw.Elapsed.TotalSeconds,
                    mediaType: telemetryMediaType,
                    driveManufacturer: driveManufacturer);
            }
            else
            {
                string summary = Loc.F("Copied {0} file(s){1}, but {2} file(s) failed: {3}", result.FilesCopied, subNote, result.FailedFiles.Count, string.Join("; ", result.FailedFiles.Take(3)));
                ShowStatus(InfoBarSeverity.Warning, "Completed with Some Errors", summary);
                op.Complete(summary);
                bool allFailed = result.FilesCopied == 0;
                AppServices.Current.TrackOperationCompleted(
                    TelemetryOperation.CopyMovies,
                    allFailed ? TelemetryOutcome.Failed : TelemetryOutcome.Succeeded,
                    telemetryMedia,
                    telemetryFs,
                    durationSeconds: (int)sw.Elapsed.TotalSeconds,
                    errorCategory: allFailed ? TelemetryErrorCategory.IoOrMedia : TelemetryErrorCategory.None,
                    mediaType: telemetryMediaType,
                    driveManufacturer: driveManufacturer);
            }
        }
        catch (OperationCanceledException)
        {
            CopyProgressBar.Visibility = Visibility.Collapsed;
            ProgressText.Visibility = Visibility.Collapsed;
            ConvertProgressBar.Visibility = Visibility.Collapsed;
            ConvertProgressText.Visibility = Visibility.Collapsed;
            ShowStatus(InfoBarSeverity.Informational, "Copy Cancelled", "Media copy was cancelled.");
            op.Cancel();
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.CopyMovies,
                TelemetryOutcome.Cancelled,
                telemetryMedia,
                telemetryFs,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                errorCategory: TelemetryErrorCategory.Cancelled,
                mediaType: telemetryMediaType,
                driveManufacturer: driveManufacturer);
        }
        catch (Exception ex)
        {
            CopyProgressBar.Visibility = Visibility.Collapsed;
            ProgressText.Visibility = Visibility.Collapsed;
            ConvertProgressBar.Visibility = Visibility.Collapsed;
            ConvertProgressText.Visibility = Visibility.Collapsed;
            ShowStatus(InfoBarSeverity.Error, "Copy Failed", ex.Message);
            op.Fail(ex.Message);
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.CopyMovies,
                TelemetryOutcome.Failed,
                telemetryMedia,
                telemetryFs,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                errorCategory: TelemetryMappers.MapExceptionToErrorCategory(ex),
                mediaType: telemetryMediaType,
                driveManufacturer: driveManufacturer);
        }
        finally
        {
            RiplockBadge.Reset();
            _copyCts.Dispose();
            _copyCts = null;
            _isBusy = false;
            SetControlsEnabled(true);
            ApplyFilterPresentation();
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
        MediaFilterRadioButtons.IsEnabled = enabled;
        DestinationFolderBox.IsEnabled = enabled;
        BrowseFolderButton.IsEnabled = enabled;
        PreserveSubfoldersCheckBox.IsEnabled = enabled;
        IncludeSubtitlesCheckBox.IsEnabled = enabled && CurrentMediaFilter != DiscMediaFilter.PicturesOnly;
        OverwriteExistingCheckBox.IsEnabled = enabled;
        ConvertLegacyToMp4CheckBox.IsEnabled = enabled && CurrentMediaFilter != DiscMediaFilter.PicturesOnly;
        CopyAcrossLanButton.IsEnabled = enabled;
        CancelCopyButton.IsEnabled = !enabled;
    }

    private async void CopyAcrossLanButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;

        var picked = await LanPeerPickerDialog.ShowAsync(
            XamlRoot,
            Loc.T("Copy Movies & Pictures Across LAN"),
            Loc.T("Each selected LAN machine scans its inserted disc for the selected media types and copies them to its configured LAN output folder using your current options."));
        if (picked is null) return;

        try
        {
            var spec = new LanBatchOperationSpec
            {
                OperationType = LanOperationType.CopyMovies,
                Title = Loc.F("Copy Movies & Pictures ({0} Peer(s))", picked.Targets.Count),
                Targets = picked.Targets,
                CopyMoviesPreserveSubfolders = PreserveSubfoldersCheckBox.IsChecked == true,
                CopyMoviesIncludeSubtitles = IncludeSubtitlesCheckBox.IsChecked == true,
                CopyMoviesConvertLegacyToMp4 = ConvertLegacyToMp4CheckBox.IsChecked == true,
                CopyMoviesMediaFilter = CurrentMediaFilter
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
