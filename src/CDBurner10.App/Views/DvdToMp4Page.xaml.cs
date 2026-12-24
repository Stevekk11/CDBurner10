using System.Diagnostics;
using System.Text;
using CDBurner10.App.Converters;
using CDBurner10.App.Services;
using CDBurner10.App.Views.Dialogs;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Ripping;
using CDBurner10.Core.Dvd;
using CDBurner10.Core.Lan;
using CDBurner10.Core.Telemetry;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace CDBurner10.App.Views;

public sealed record DvdSubtitleChoice(int? Ordinal, string DisplayName);
public sealed record DvdAngleChoice(int AngleNumber, string DisplayName);

public sealed partial class DvdToMp4Page : Page
{
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _probeCts;
    private CancellationTokenSource? _angleCts;
    private DvdVideoInfo? _info;
    private int _autoResolvedAngle = 1;
    private bool _autoAngleResolvedByVm;
    private bool _updatingAngleUi;
    private bool _populatingTracks;
    private bool _populatingDrives;
    private int _driveUpdateVersion;
    private bool _updatingOcrUi;
    private bool _isBusy;
    private bool _initialized;
    private bool _navigatedWithFile;
    private string? _pendingNavigatedDriveLetter;
    private string _lastOutput = string.Empty;
    private string? _autoDestination;
    private bool _sourceCssProtected;
    private bool _sourceIsFinalizedSingleLayerDvd;

    public DvdToMp4Page()
    {
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Required;
        Loaded += DvdToMp4Page_Loaded;
        Unloaded += DvdToMp4Page_Unloaded;
    }

    private bool IsOpticalMode => SourceModeRadio.SelectedIndex == 0;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (!_isBusy && e.Parameter is string source && !string.IsNullOrWhiteSpace(source))
        {
            if (DvdVideoConverter.TryExtractDriveLetter(source, out char drvLetter))
            {
                _pendingNavigatedDriveLetter = drvLetter.ToString();
                _navigatedWithFile = false;
                SourceModeRadio.SelectedIndex = 0;
                if (_initialized)
                {
                    PopulateDrives();
                    UpdateSourceModeUi();
                }
            }
            else
            {
                _pendingNavigatedDriveLetter = null;
                _navigatedWithFile = true;
                SourceModeRadio.SelectedIndex = 1;
                SourcePathBox.Text = source;
                if (_initialized)
                    UpdateSourceModeUi();
            }
        }
    }

    private async void DvdToMp4Page_Loaded(object sender, RoutedEventArgs e)
    {
        AppServices.Current.DrivesRefreshed += OnDrivesRefreshed;
        if (_isBusy) return;

        if (!_initialized)
        {
            _initialized = true;
            PopulateDrives();

            if (!_navigatedWithFile)
            {
                SourceModeRadio.SelectedIndex = AppServices.Current.Drives.Count > 0 ? 0 : 1;
            }
            UpdateSourceModeUi();
            InitializeOcrUiFromSettings();
            await RefreshFfmpegStatusAsync();
        }
        else
        {
            InitializeOcrUiFromSettings();
        }
    }

    private void DvdToMp4Page_Unloaded(object sender, RoutedEventArgs e)
    {
        AppServices.Current.DrivesRefreshed -= OnDrivesRefreshed;
        _probeCts?.Cancel();
        _probeCts = null;
    }

    private void OnDrivesRefreshed(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(PopulateDrives);
    }

    private void PopulateDrives()
    {
        var drives = AppServices.Current.Drives;
        string? desiredLetter = _pendingNavigatedDriveLetter
                                ?? (SourceDriveComboBox.SelectedItem as DriveModel)?.Letter
                                ?? AppServices.Current.SelectedDrive?.Letter;
        _pendingNavigatedDriveLetter = null;

        _populatingDrives = true;
        try
        {
            SourceDriveComboBox.ItemsSource = null;
            SourceDriveComboBox.ItemsSource = drives;
            SourceDriveComboBox.DisplayMemberPath = nameof(DriveModel.DisplayName);
            SourceDriveComboBox.SelectedItem = drives.FirstOrDefault(d =>
                string.Equals(d.Letter, desiredLetter, StringComparison.OrdinalIgnoreCase)) ?? drives.FirstOrDefault();
        }
        finally
        {
            _populatingDrives = false;
        }

        if (IsOpticalMode)
            _ = UpdateSelectedDriveAsync();
    }

    private async Task RefreshFfmpegStatusAsync()
    {
        if (!DvdVideoConverter.IsAvailable)
            DvdVideoConverter.ResetToolCache();

        if (DvdVideoConverter.IsAvailable)
        {
            FfmpegStatusText.Text = Loc.T("Checking GPU encoder...");
            string? hw = await Task.Run(DvdVideoConverter.DetectHardwareEncoder);
            string hwLabel = hw is not null ? $"GPU: {hw}" : "CPU: libx264";
            FfmpegStatusText.Text = $"{Loc.T("ffmpeg ready")} • {hwLabel}";
            ToolTipService.SetToolTip(FfmpegStatusText, DvdVideoConverter.FfmpegPath);
            if (StatusInfoBar.Title == Loc.T("ffmpeg Not Found"))
                StatusInfoBar.IsOpen = false;
        }
        else
        {
            FfmpegStatusText.Text = Loc.T("ffmpeg not found");
            ShowStatus(InfoBarSeverity.Warning, "ffmpeg Not Found", DvdVideoConverter.InstallHint);
        }
    }

    private void SourceModeRadio_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateSourceModeUi();
    }

    private void UpdateSourceModeUi()
    {
        bool optical = IsOpticalMode;
        OpticalSourcePanel.Visibility = optical ? Visibility.Visible : Visibility.Collapsed;
        FileSourcePanel.Visibility = optical ? Visibility.Collapsed : Visibility.Visible;
        UseReadBufferPipeCheckBox.Visibility = optical ? Visibility.Visible : Visibility.Collapsed;

        if (optical)
        {
            _ = UpdateSelectedDriveAsync();
        }
        else
        {
            UpdateDefaultDestination();
            string src = SourcePathBox.Text?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(src))
                _ = ProbeSourceAsync(src);
            else
                ResetInfo();
        }
    }

    private void SourceDriveComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_populatingDrives || !IsLoaded || !IsOpticalMode || _isBusy) return;
        _ = UpdateSelectedDriveAsync();
    }

    private void RefreshDriveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        _ = UpdateSelectedDriveAsync();
    }

    private async Task UpdateSelectedDriveAsync()
    {
        int version = ++_driveUpdateVersion;
        var drive = SourceDriveComboBox.SelectedItem as DriveModel;
        _sourceCssProtected = false;
        _sourceIsFinalizedSingleLayerDvd = drive?.IsFinalizedSingleLayerDvd ?? false;
        PopulateReadSpeeds(drive, OpticalDiscType.DvdRom, _sourceIsFinalizedSingleLayerDvd);
        if (drive is null)
        {
            DriveStatusText.Text = Loc.T("No optical drive detected. Switch to ISO / VIDEO_TS Folder mode to convert local files.");
            ResetInfo();
            return;
        }

        DriveStatusText.Text = Loc.T("Checking inserted disc...");
        TitleProbeProgressBar.Visibility = Visibility.Visible;
        var info = await drive.RefreshDiscInfoAsync();
        if (version != _driveUpdateVersion || !IsOpticalMode)
        {
            if (version == _driveUpdateVersion)
                TitleProbeProgressBar.Visibility = Visibility.Collapsed;
            return;
        }
        _sourceIsFinalizedSingleLayerDvd = info.HasDisc && info.IsFinalizedSingleLayerDvd;
        PopulateReadSpeeds(drive, info.HasDisc ? info.DiscType : OpticalDiscType.DvdRom, _sourceIsFinalizedSingleLayerDvd);

        if (!info.HasDisc)
        {
            TitleProbeProgressBar.Visibility = Visibility.Collapsed;
            DriveStatusText.Text = Loc.T("No disc inserted in drive. Insert a DVD-Video disc and click Refresh.");
            ResetInfo();
            return;
        }

        _sourceCssProtected = info.IsCssProtected;
        string protection = info.IsCssProtected ? $" • {Loc.T("CSS protected")}" : string.Empty;
        string baseDriveStatus = $"{Loc.T(info.DiscTypeDescription)} • {Loc.F("{0} used", FormatHelper.FormatBytes(info.UsedSizeBytes))}{protection}";
        DriveStatusText.Text = baseDriveStatus;

        if (!string.IsNullOrWhiteSpace(drive.Letter))
        {
            string driveSource = DvdVideoConverter.GetDriveSourcePath(drive.Letter);
            UpdateDefaultDestination();
            var probed = await ProbeSourceAsync(driveSource);
            if (version != _driveUpdateVersion || !IsOpticalMode) return;
            if (probed is { IsXProjectProtected: true } && IsOpticalMode)
            {
                DriveStatusText.Text = $"{baseDriveStatus} • {Loc.T("X-Project 99-title protection")}";
            }
            else if (probed is { AlternateEditionTitles.Count: > 1 } && IsOpticalMode)
            {
                DriveStatusText.Text = $"{baseDriveStatus} • {Loc.F("Multiple editions (Titles {0})", string.Join(", ", probed.AlternateEditionTitles))}";
            }
            if (probed is { IsUnfinalizedRaw: true } && IsOpticalMode)
            {
                _sourceIsFinalizedSingleLayerDvd = false;
                PopulateReadSpeeds(drive, info.DiscType, capSingleLayerDvdAt12x: false);
                long firstSec = probed.UnfinalizedScan?.FirstMpegSector ?? 0;
                DriveStatusText.Text = $"{baseDriveStatus} • {Loc.F("Unfinalized DVD (raw MPEG-2 recovery from sector {0:N0})", firstSec)}";
                ShowStatus(
                    InfoBarSeverity.Informational,
                    "Unfinalized DVD Recovery Mode",
                    Loc.F("No VIDEO_TS filesystem was found on this disc. Raw MPEG-2 video sectors (starting at LBA {0:N0}) will be recovered and converted to MP4 in a single pass.", firstSec));
            }
            else if (StatusInfoBar.Title == Loc.T("Unfinalized DVD Recovery Mode"))
            {
                StatusInfoBar.IsOpen = false;
            }
        }
        else
        {
            TitleProbeProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private void PopulateReadSpeeds(DriveModel? drive, OpticalDiscType mediaType, bool capSingleLayerDvdAt12x = false)
    {
        int prevSpeed = (ReadSpeedComboBox.SelectedItem as DriveSpeedModel)?.SpeedKBps ?? 0;
        var speeds = Loc.LocalizeSpeeds(DriveModel.BuildReadSpeedPresets(
            drive?.MaxReadSpeed ?? 0,
            mediaType,
            capSingleLayerDvdAt12x));
        ReadSpeedComboBox.ItemsSource = speeds;
        ReadSpeedComboBox.DisplayMemberPath = nameof(DriveSpeedModel.DisplayText);
        ReadSpeedComboBox.SelectedItem = speeds.FirstOrDefault(s => s.SpeedKBps == prevSpeed) ?? speeds[0];
    }

    private void Page_DragOver(object sender, DragEventArgs e)
    {
        if (_isBusy) return;
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
            e.AcceptedOperation = DataPackageOperation.Copy;
    }

    private async void Page_Drop(object sender, DragEventArgs e)
    {
        if (_isBusy || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            foreach (var item in items)
            {
                if (item is StorageFolder folder && !string.IsNullOrWhiteSpace(folder.Path))
                {
                    SourceModeRadio.SelectedIndex = 1;
                    SourcePathBox.Text = folder.Path;
                    return;
                }
                if (item is StorageFile file &&
                    !string.IsNullOrWhiteSpace(file.Path) &&
                    (file.Path.EndsWith(".iso", StringComparison.OrdinalIgnoreCase) ||
                     DvdVideoConverter.IsMpegStreamFile(file.Path)))
                {
                    SourceModeRadio.SelectedIndex = 1;
                    SourcePathBox.Text = file.Path;
                    return;
                }
            }
        }
        catch
        {
            // Ignore shell drag-drop errors.
        }
    }

    private async void TitleNumberBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_isBusy || !IsLoaded) return;
        string source = GetActiveSourcePath();
        if (string.IsNullOrWhiteSpace(source)) return;
        await ProbeSourceAsync(source);
    }

    private int GetSelectedTitleNumber()
    {
        double val = TitleNumberBox.Value;
        return double.IsNaN(val) ? 0 : Math.Clamp((int)Math.Round(val), 0, 99);
    }

    private string GetActiveSourcePath()
    {
        if (IsOpticalMode)
        {
            var drive = SourceDriveComboBox.SelectedItem as DriveModel;
            return !string.IsNullOrWhiteSpace(drive?.Letter)
                ? DvdVideoConverter.GetDriveSourcePath(drive.Letter)
                : string.Empty;
        }
        return SourcePathBox.Text?.Trim() ?? string.Empty;
    }

    private async void BrowseIsoButton_Click(object sender, RoutedEventArgs e)
    {
        var path = await FilePickerHelper.PickSingleFileAsync([".iso", ".mpg", ".mpeg"]);
        if (!string.IsNullOrWhiteSpace(path))
            SourcePathBox.Text = path;
    }

    private async void BrowseFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var path = await FilePickerHelper.PickFolderAsync();
        if (!string.IsNullOrWhiteSpace(path))
            SourcePathBox.Text = path;
    }

    private async void BrowseDestButton_Click(object sender, RoutedEventArgs e)
    {
        string suggested = BuildSuggestedOutputName(GetActiveSourcePath());
        var path = await FilePickerHelper.PickSaveFileAsync(suggested, new Dictionary<string, IList<string>>
        {
            ["MP4 Video"] = [".mp4"]
        });
        if (!string.IsNullOrWhiteSpace(path))
        {
            DestinationPathBox.Text = path;
            _autoDestination = null;
        }
    }

    private async void SourcePathBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (IsOpticalMode) return;
        UpdateDefaultDestination();

        if (_isBusy) return;

        string source = SourcePathBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(source))
        {
            ResetInfo();
            return;
        }

        await Task.Delay(350);
        if (SourcePathBox.Text?.Trim() != source) return;

        await ProbeSourceAsync(source);
    }

    private async Task<DvdVideoInfo?> ProbeSourceAsync(string source)
    {
        var cts = new CancellationTokenSource();
        var previous = _probeCts;
        _probeCts = cts;
        previous?.Cancel();

        try
        {
            int titleNumber = GetSelectedTitleNumber();
            TitleProbeProgressBar.Visibility = Visibility.Visible;
            DvdInfoText.Text = titleNumber > 0
                ? Loc.F("Reading DVD-Video title {0}...", titleNumber)
                : Loc.T("Reading DVD-Video structure...");
            var statusProgress = new Progress<string>(msg =>
            {
                if (!cts.IsCancellationRequested && ReferenceEquals(_probeCts, cts))
                    DvdInfoText.Text = Loc.TranslateDynamicStatus(msg);
            });
            bool useMenuVmProbe = AppServices.Current.Settings.Current.DvdMenuProbeTitleDetection;
            var info = await DvdVideoConverter.ProbeAsync(
                source,
                titleNumber,
                cts.Token,
                useMenuVmProbe,
                statusProgress: statusProgress);
            if (cts.IsCancellationRequested || !ReferenceEquals(_probeCts, cts)) return null;

            _info = info;
            PopulateTracks(info);
            TitleNumberBox.IsEnabled = !info.IsUnfinalizedRaw && !info.IsPreWalkedStream && !_isBusy;
            ChaptersComboBox.IsEnabled = !info.IsUnfinalizedRaw && !info.IsPreWalkedStream && !_isBusy;
            string titleLabel = info.IsUnfinalizedRaw
                ? Loc.T("Unfinalized DVD (raw MPEG-2 recovery)")
                : info.IsPreWalkedStream
                    ? Loc.T("MPEG-2 Video Stream")
                    : titleNumber > 0
                        ? Loc.F("Title {0}", info.TitleNumber)
                        : info.TotalTitles > 1
                            ? Loc.F("Main title (Title {0} of {1})", info.TitleNumber, info.TotalTitles)
                            : Loc.F("Main title (Title {0})", info.TitleNumber);
            string durPrefix = info.IsUnfinalizedRaw ? "~" : string.Empty;
            string angleBadge = info.AngleCount > 1 ? $" • {Loc.F("{0} angles", info.AngleCount)}" : string.Empty;
            string editionsBadge = titleNumber == 0 && info.AlternateEditionTitles.Count > 1
                ? $" • {Loc.F("Editions: {0}", string.Join(", ", info.AlternateEditionTitles))}"
                : string.Empty;
            DvdInfoText.Text =
                $"{titleLabel}: {durPrefix}{FormatHelper.FormatDuration(info.Duration)} • {info.Width}×{info.Height} • " +
                $"{Loc.F("{0} audio track(s)", info.AudioTracks.Count)} • {Loc.F("{0} subtitle track(s)", info.SubtitleTracks.Count)}{angleBadge}{editionsBadge}";
            if (StatusInfoBar.Title == Loc.T("Cannot Read DVD"))
                StatusInfoBar.IsOpen = false;
            return info;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_probeCts, cts))
            {
                _info = null;
                ResetTrackLists();
                DvdInfoText.Text = Loc.T("Could not read the DVD-Video source.");
                ShowStatus(InfoBarSeverity.Error, "Cannot Read DVD", ex.Message);
            }
            return null;
        }
        finally
        {
            if (ReferenceEquals(_probeCts, cts))
            {
                _probeCts = null;
                TitleProbeProgressBar.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void PopulateTracks(DvdVideoInfo info)
    {
        _angleCts?.Cancel();
        _populatingTracks = true;
        try
        {
            AudioComboBox.ItemsSource = Loc.LocalizeAudioTracks(info.AudioTracks);
            AudioComboBox.DisplayMemberPath = nameof(DvdAudioTrack.DisplayName);
            AudioComboBox.SelectedIndex = info.AudioTracks.Count > 0 ? 0 : -1;

            var subtitleChoices = new List<DvdSubtitleChoice> { new(null, Loc.T("None (no subtitles)")) };
            subtitleChoices.AddRange(Loc.LocalizeSubtitleTracks(info.SubtitleTracks).Select(s => new DvdSubtitleChoice(s.Ordinal, s.DisplayName)));
            SubtitleComboBox.ItemsSource = subtitleChoices;
            SubtitleComboBox.DisplayMemberPath = nameof(DvdSubtitleChoice.DisplayName);
            SubtitleComboBox.SelectedIndex = 0;

            var chapterChoices = Loc.LocalizeChapterChoices(DvdNavigationWalker.BuildChapterChoices(info.Chapters));
            ChaptersComboBox.ItemsSource = chapterChoices;
            ChaptersComboBox.DisplayMemberPath = nameof(DvdChapterChoice.DisplayName);
            ChaptersComboBox.SelectedIndex = 0;
        }
        finally
        {
            _populatingTracks = false;
        }

        UpdateSubtitleOcrPanelVisibility();

        _autoResolvedAngle = 1;
        _autoAngleResolvedByVm = false;
        if (info.AngleCount > 1)
        {
            AnglePanel.Visibility = Visibility.Visible;
            PopulateAngleChoices(info.AngleCount, 1, null, resolvedByVm: false, preserveManualSelection: false);
            _ = RefreshAngleForSelectedAudioAsync();
        }
        else
        {
            AnglePanel.Visibility = Visibility.Collapsed;
            AngleComboBox.ItemsSource = null;
            AngleInfoText.Text = string.Empty;
        }
    }

    private void AudioComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_populatingTracks && _info is { AngleCount: > 1 } && !_isBusy)
        {
            _ = RefreshAngleForSelectedAudioAsync();
        }
    }

    private void AngleComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingAngleUi || _info is not { AngleCount: > 1 })
            return;
        UpdateAngleInfoText();
    }

    private async Task RefreshAngleForSelectedAudioAsync()
    {
        var info = _info;
        if (info is null || info.AngleCount <= 1)
            return;

        string source = GetActiveSourcePath();
        if (string.IsNullOrWhiteSpace(source))
            return;

        var selectedAudio = AudioComboBox.SelectedItem as DvdAudioTrack;
        string? langCode = selectedAudio?.Language;
        string langLabel = Loc.LocalizeDvdLanguage(langCode);

        var cts = new CancellationTokenSource();
        var prev = _angleCts;
        _angleCts = cts;
        prev?.Cancel();

        try
        {
            var resolution = await Task.Run(
                () => DvdNavigationWalker.ResolveAngleForLanguage(source, info.TitleNumber, langCode, info.AngleCount, cts.Token),
                cts.Token);
            if (cts.IsCancellationRequested || !ReferenceEquals(_angleCts, cts) || !ReferenceEquals(_info, info))
                return;

            _autoResolvedAngle = resolution.AngleNumber;
            _autoAngleResolvedByVm = resolution.ResolvedByVm;
            PopulateAngleChoices(resolution.TotalAngles, resolution.AngleNumber, langLabel, resolution.ResolvedByVm, preserveManualSelection: true);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            if (ReferenceEquals(_angleCts, cts) && ReferenceEquals(_info, info))
            {
                _autoResolvedAngle = 1;
                _autoAngleResolvedByVm = false;
                PopulateAngleChoices(info.AngleCount, 1, langLabel, resolvedByVm: false, preserveManualSelection: true);
            }
        }
    }

    private void PopulateAngleChoices(int totalAngles, int autoAngle, string? languageLabel, bool resolvedByVm, bool preserveManualSelection)
    {
        int prevSelected = preserveManualSelection && AngleComboBox.SelectedItem is DvdAngleChoice c ? c.AngleNumber : 0;

        string langSuffix = !string.IsNullOrWhiteSpace(languageLabel) ? $" ({languageLabel})" : string.Empty;
        var choices = new List<DvdAngleChoice>
        {
            new(0, $"{Loc.F("Auto — Angle {0}", autoAngle)}{langSuffix}")
        };
        for (int a = 1; a <= totalAngles; a++)
        {
            choices.Add(new DvdAngleChoice(a, Loc.F("Angle {0}", a)));
        }

        _updatingAngleUi = true;
        try
        {
            AngleComboBox.ItemsSource = choices;
            AngleComboBox.DisplayMemberPath = nameof(DvdAngleChoice.DisplayName);
            AngleComboBox.SelectedItem = choices.FirstOrDefault(x => x.AngleNumber == prevSelected) ?? choices[0];
        }
        finally
        {
            _updatingAngleUi = false;
        }

        UpdateAngleInfoText();
    }

    private void UpdateAngleInfoText()
    {
        var info = _info;
        if (info is null || info.AngleCount <= 1)
        {
            AngleInfoText.Text = string.Empty;
            return;
        }

        var selectedAudio = AudioComboBox.SelectedItem as DvdAudioTrack;
        string langName = Loc.LocalizeDvdLanguage(selectedAudio?.Language);
        int chosen = (AngleComboBox.SelectedItem as DvdAngleChoice)?.AngleNumber ?? 0;

        if (chosen > 0)
        {
            AngleInfoText.Text = Loc.F("Manual override: Angle {0} of {1} will be used (Auto for {2} is Angle {3}).", chosen, info.AngleCount, langName, _autoResolvedAngle);
        }
        else if (_autoAngleResolvedByVm)
        {
            AngleInfoText.Text = Loc.F("Multi-angle DVD ({0} angles): Angle {1} selected automatically for {2} audio (via disc VM).", info.AngleCount, _autoResolvedAngle, langName);
        }
        else
        {
            AngleInfoText.Text = Loc.F("Multi-angle DVD ({0} angles): Angle {1} selected for {2} audio (default).", info.AngleCount, _autoResolvedAngle, langName);
        }
    }

    private int GetSelectedAngleNumber()
    {
        if (_info is not { AngleCount: > 1 })
            return 0;

        int chosen = (AngleComboBox.SelectedItem as DvdAngleChoice)?.AngleNumber ?? 0;
        return chosen > 0 ? chosen : _autoResolvedAngle;
    }

    private void ResetInfo()
    {
        _angleCts?.Cancel();
        _info = null;
        ResetTrackLists();
        DvdInfoText.Text = Loc.T("Insert a DVD-Video disc or choose an ISO / VIDEO_TS folder to detect movie length and tracks.");
    }

    private void ResetTrackLists()
    {
        AudioComboBox.ItemsSource = null;
        SubtitleComboBox.ItemsSource = null;
        ChaptersComboBox.ItemsSource = null;
        SubtitleOcrPanel.Visibility = Visibility.Collapsed;
        AnglePanel.Visibility = Visibility.Collapsed;
        AngleComboBox.ItemsSource = null;
        AngleInfoText.Text = string.Empty;
    }

    private void UpdateDefaultDestination()
    {
        string source = GetActiveSourcePath();
        if (string.IsNullOrWhiteSpace(source)) return;

        string suggested = BuildSuggestedOutputPath(source);
        if (string.IsNullOrWhiteSpace(DestinationPathBox.Text) ||
            DestinationPathBox.Text == _autoDestination)
        {
            DestinationPathBox.Text = suggested;
            _autoDestination = suggested;
        }
    }

    private static string BuildSuggestedOutputPath(string source)
    {
        try
        {
            if (DvdVideoConverter.TryExtractDriveLetter(source, out char letter))
            {
                string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
                if (string.IsNullOrWhiteSpace(videos))
                    videos = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                string label = DvdVideoConverter.GetSuggestedDriveOutputName(letter.ToString());
                return Path.Combine(videos, label + ".mp4");
            }

            string full = Path.GetFullPath(source);
            if (Directory.Exists(full))
            {
                string trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string name = Path.GetFileName(trimmed);
                if (name.Equals("VIDEO_TS", StringComparison.OrdinalIgnoreCase))
                {
                    string? parent = Path.GetDirectoryName(trimmed);
                    name = string.IsNullOrWhiteSpace(parent) ? "DVDMovie" : Path.GetFileName(parent);
                }
                return Path.Combine(Path.GetDirectoryName(trimmed) ?? full, name + ".mp4");
            }

            return Path.ChangeExtension(full, ".mp4");
        }
        catch
        {
            return "DVDMovie.mp4";
        }
    }

    private static string BuildSuggestedOutputName(string source)
    {
        if (string.IsNullOrWhiteSpace(source)) return "DVDMovie";
        try
        {
            string path = BuildSuggestedOutputPath(source);
            string name = Path.GetFileNameWithoutExtension(path);
            return string.IsNullOrWhiteSpace(name) ? "DVDMovie" : name;
        }
        catch
        {
            return "DVDMovie";
        }
    }

    private async void ConvertButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;

        await RefreshFfmpegStatusAsync();
        if (!DvdVideoConverter.IsAvailable)
        {
            ShowStatus(InfoBarSeverity.Error, "ffmpeg Not Found", DvdVideoConverter.InstallHint);
            return;
        }

        string source = GetActiveSourcePath();
        if (string.IsNullOrWhiteSpace(source))
        {
            ShowStatus(InfoBarSeverity.Warning, "Source Missing",
                IsOpticalMode
                    ? "Select an optical drive containing a DVD-Video disc first."
                    : "Select a DVD-Video ISO or VIDEO_TS folder first.");
            return;
        }

        DvdVideoInfo? info = _info;
        if (info is null)
        {
            info = await ProbeSourceAsync(source);
            if (info is null) return;
        }

        string destination = DestinationPathBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(destination))
        {
            ShowStatus(InfoBarSeverity.Warning, "Output Missing", "Choose an output MP4 file path.");
            return;
        }

        if (!destination.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
        {
            destination += ".mp4";
            DestinationPathBox.Text = destination;
        }

        var selectedAudio = AudioComboBox.SelectedItem as DvdAudioTrack;
        var selectedSubtitle = SubtitleComboBox.SelectedItem as DvdSubtitleChoice;

        int crf = 21;
        string preset = "medium";
        if (QualityComboBox.SelectedItem is ComboBoxItem quality && quality.Tag is string tag)
        {
            var parts = tag.Split(';');
            if (parts.Length == 2 && int.TryParse(parts[0], out int parsedCrf))
            {
                crf = parsedCrf;
                preset = parts[1];
            }
        }

        var encoderPref = (EncoderComboBox.SelectedItem as ComboBoxItem)?.Tag as string == "sw"
            ? DvdVideoEncoder.Software
            : DvdVideoEncoder.Auto;

        int readSpeed = IsOpticalMode
            ? (ReadSpeedComboBox.SelectedItem as DriveSpeedModel)?.SpeedKBps ?? 0
            : 0;

        var aspectRatio = ((AspectRatioComboBox.SelectedItem as ComboBoxItem)?.Tag as string) switch
        {
            "16:9" => DvdMp4AspectRatio.Widescreen16x9,
            "4:3" => DvdMp4AspectRatio.Standard4x3,
            _ => DvdMp4AspectRatio.Auto
        };

        var subtitleOutputMode = (SubtitleModeComboBox.SelectedItem as ComboBoxItem)?.Tag as string == "selectable"
            ? DvdSubtitleOutputMode.SelectableTrack
            : DvdSubtitleOutputMode.BurnIn;

        string? ocrLang = ResolveSelectedOcrLanguageCode();
        string? tessdataPath = string.IsNullOrWhiteSpace(TessdataPathBox.Text)
            ? null
            : TessdataPathBox.Text.Trim();

        var selectedChapter = ChaptersComboBox.SelectedItem as DvdChapterChoice;
        DvdChapterMode chapterMode = selectedChapter?.Mode ?? DvdChapterMode.AllChapters;
        int chapterNumber = selectedChapter?.ChapterNumber ?? 0;

        var options = new DvdMp4Options
        {
            TitleNumber = GetSelectedTitleNumber(),
            AngleNumber = GetSelectedAngleNumber(),
            ChapterMode = chapterMode,
            ChapterNumber = chapterNumber,
            AudioOrdinal = selectedAudio?.Ordinal ?? 0,
            SubtitleOrdinal = selectedSubtitle?.Ordinal,
            SubtitleOutputMode = subtitleOutputMode,
            SubtitleOcrLanguage = ocrLang,
            TessdataPath = tessdataPath,
            Crf = crf,
            Preset = preset,
            StereoDownmix = StereoDownmixCheckBox.IsChecked == true,
            Deinterlace = DeinterlaceCheckBox.IsChecked == true,
            Encoder = encoderPref,
            AspectRatio = aspectRatio,
            ReadSpeedKBps = readSpeed,
            UseReadBufferPipe = IsOpticalMode && UseReadBufferPipeCheckBox.IsChecked == true
        };

        string resolvedEncoder = await Task.Run(() => DvdVideoConverter.ResolveVideoEncoder(encoderPref));

        _isBusy = true;
        SetBusyUi(true);
        _lastOutput = destination;
        OpenMp4Button.Visibility = Visibility.Collapsed;
        ShowInFolderButton.Visibility = Visibility.Collapsed;
        ProgressCard.Visibility = Visibility.Visible;
        ConvertProgressBar.Value = 0;
        ProgressPercentText.Text = "0%";
        string sourceLabel = DvdVideoConverter.TryExtractDriveLetter(source, out char dl)
            ? $"DVD ({dl}:\\)"
            : Path.GetFileName(source);
        if (IsOpticalMode && dl != '\0')
            _ = RiplockBadge.RefreshForReadAsync(dl.ToString());
        else
            RiplockBadge.Reset();
        ProgressStatusText.Text = Loc.F("Converting {0} ({1})...", sourceLabel, resolvedEncoder);
        ProgressDetailText.Text = string.Empty;
        EventLogBox.Text = string.Empty;

        var log = new StringBuilder();
        void AppendLog(string msg)
        {
            log.AppendLine($"[{DateTime.Now:HH:mm:ss}] {msg}");
            EventLogBox.Text = log.ToString();
            CDBurner10.Core.Utilities.DiagnosticLogger.Info("DvdToMp4", msg);
        }

        AppendLog($"Source: {source} (Title {info.TitleNumber}, {FormatHelper.FormatDuration(info.Duration)}, {info.Width}×{info.Height})");
        AppendLog($"Output: {destination} • Chapters: {selectedChapter?.DisplayName ?? "All chapters"}");
        AppendLog($"Encoder: {resolvedEncoder}, CRF {crf} ({preset}), Audio: {selectedAudio?.DisplayName ?? "None"}, Subtitles: {selectedSubtitle?.DisplayName ?? "None"}, Deinterlace: {options.Deinterlace}");
        if (IsOpticalMode)
        {
            string readSpeedText = readSpeed > 0
                ? DriveModel.FormatReadSpeed(readSpeed, OpticalDiscType.DvdRom)
                : _sourceIsFinalizedSingleLayerDvd && !info.IsUnfinalizedRaw
                    ? $"Maximum ({DriveModel.FormatReadSpeed(DriveModel.SingleLayerDvdMaximumReadSpeedKBps, OpticalDiscType.DvdRom)})"
                    : "Maximum";
            AppendLog($"Read speed: {readSpeedText} • 32 MB Drive Read Buffer pipe: {(options.UseReadBufferPipe ? "On" : "Off")}");
        }
        if (IsOpticalMode && _sourceCssProtected)
            AppendLog("CSS copy protection detected. Decrypting the disc with libdvdcss...");
        if (info.IsUnfinalizedRaw)
            AppendLog($"Unfinalized DVD detected — streaming raw MPEG-2 sectors from LBA {info.UnfinalizedScan?.FirstMpegSector:N0} directly into ffmpeg...");
        else if (info.UseNavigatedWalker)
            AppendLog("Using libdvdnav navigation walker for disc reading...");

        int lastLoggedMilestone = -1;
        var convertWatch = Stopwatch.StartNew();
        _cts = new CancellationTokenSource();

        using var op = AppServices.Current.Operations.Begin(
            Loc.T("DVD to MP4"),
            Loc.F("Converting {0} to '{1}'...", sourceLabel, Path.GetFileName(destination)));

        var progress = new Progress<DvdMp4Progress>(p =>
        {
            if (!string.IsNullOrWhiteSpace(p.LogLine))
            {
                AppendLog(p.LogLine);
            }

            if (p.Percent < 0) return;

            ConvertProgressBar.Value = Math.Clamp(p.Percent, 0, 100);
            ProgressPercentText.Text = $"{p.Percent}%";
            ProgressStatusText.Text = $"{Loc.TranslateDynamicStatus(p.Message)} ({resolvedEncoder})";
            op.Report(p.Percent, BurnPhase.Converting, p.TimeRemaining);

            var details = new List<string>();
            if (p.Fps > 0) details.Add($"{p.Fps:0} fps");
            if (p.Speed > 0) details.Add($"{p.Speed:0.0}×");
            else if (p.ReadSpeedKBps > 0) details.Add($"{DriveModel.CalculateSpeedMultiplier(p.ReadSpeedKBps, OpticalDiscType.DvdRom):0.0}×");
            if (p.ReadBufferPercent >= 0) details.Add($"{Loc.T("Drive Read Buffer")}: {Math.Clamp(p.ReadBufferPercent, 0, 100)}%");
            if (p.TimeRemaining > TimeSpan.Zero) details.Add($"{Loc.T("ETA")} {FormatHelper.FormatDuration(p.TimeRemaining)}");
            ProgressDetailText.Text = string.Join(" • ", details);

            int milestone = p.Percent / 10 * 10;
            if (milestone > 0 && milestone > lastLoggedMilestone && milestone < 100)
            {
                lastLoggedMilestone = milestone;
                string extra = details.Count > 0 ? $" ({string.Join(", ", details)})" : string.Empty;
                AppendLog($"Progress: {p.Percent}%{extra}");
            }
        });

        var opticalDrive = IsOpticalMode ? SourceDriveComboBox.SelectedItem as DriveModel : null;
        var telemetryMedia = IsOpticalMode ? TelemetryMediaCategory.Dvd : TelemetryMediaCategory.ImageFile;
        var telemetryMediaType = opticalDrive is null ? TelemetryMediaType.None : AppServices.Current.GetMediaTypeForDrive(opticalDrive);
        var driveManufacturer = AppServices.GetDriveManufacturer(opticalDrive);
        var telemetryEncoder = TelemetryMappers.MapEncoder(encoderPref, resolvedEncoder);

        try
        {
            var outputs = await DvdVideoConverter.ConvertChaptersAsync(source, destination, info, options, progress, _cts.Token);
            _lastOutput = outputs.FirstOrDefault() ?? destination;
            ConvertProgressBar.Value = 100;
            ProgressPercentText.Text = "100%";
            ProgressStatusText.Text = Loc.T("Conversion complete.");
            long outSize = outputs.Where(File.Exists).Sum(f => new FileInfo(f).Length);
            if (outputs.Count > 1)
            {
                ProgressDetailText.Text = Loc.F("Saved {0} chapter files", outputs.Count);
                AppendLog(outSize > 0
                    ? $"Completed successfully in {FormatHelper.FormatDuration(convertWatch.Elapsed)}. Saved {outputs.Count} chapter MP4 files ({FormatHelper.FormatBytes(outSize)})."
                    : $"Completed successfully in {FormatHelper.FormatDuration(convertWatch.Elapsed)}. Saved {outputs.Count} chapter MP4 files.");
                ShowStatus(InfoBarSeverity.Success, "Chapter MP4s Created", Loc.F("Saved {0} chapter MP4 files.", outputs.Count));
                op.Complete(Loc.F("Saved {0} chapter MP4 files.", outputs.Count));
            }
            else
            {
                ProgressDetailText.Text = Loc.F("Saved {0}", Path.GetFileName(_lastOutput));
                AppendLog(outSize > 0
                    ? $"Completed successfully in {FormatHelper.FormatDuration(convertWatch.Elapsed)}. Saved '{Path.GetFileName(_lastOutput)}' ({FormatHelper.FormatBytes(outSize)})."
                    : $"Completed successfully in {FormatHelper.FormatDuration(convertWatch.Elapsed)}. Saved '{Path.GetFileName(_lastOutput)}'.");
                ShowStatus(InfoBarSeverity.Success, "MP4 Created", Loc.F("Saved '{0}'.", Path.GetFileName(_lastOutput)));
                op.Complete(Loc.F("Saved '{0}'.", Path.GetFileName(_lastOutput)));
            }
            OpenMp4Button.Visibility = Visibility.Visible;
            ShowInFolderButton.Visibility = Visibility.Visible;
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.DvdToMp4,
                TelemetryOutcome.Succeeded,
                telemetryMedia,
                TelemetryFileSystem.Mp4,
                telemetryEncoder,
                durationSeconds: (int)convertWatch.Elapsed.TotalSeconds,
                mediaType: telemetryMediaType,
                driveManufacturer: driveManufacturer);
        }
        catch (OperationCanceledException)
        {
            op.Cancel();
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.DvdToMp4,
                TelemetryOutcome.Cancelled,
                telemetryMedia,
                TelemetryFileSystem.Mp4,
                telemetryEncoder,
                durationSeconds: (int)convertWatch.Elapsed.TotalSeconds,
                errorCategory: TelemetryErrorCategory.Cancelled,
                mediaType: telemetryMediaType,
                driveManufacturer: driveManufacturer);
            ProgressStatusText.Text = Loc.T("Conversion cancelled.");
            AppendLog($"Conversion cancelled by user after {FormatHelper.FormatDuration(convertWatch.Elapsed)}.");
            ShowStatus(InfoBarSeverity.Warning, "Cancelled", "DVD to MP4 conversion was cancelled.");
        }
        catch (Exception ex)
        {
            op.Fail(ex.Message);
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.DvdToMp4,
                TelemetryOutcome.Failed,
                telemetryMedia,
                TelemetryFileSystem.Mp4,
                telemetryEncoder,
                durationSeconds: (int)convertWatch.Elapsed.TotalSeconds,
                errorCategory: TelemetryMappers.MapExceptionToErrorCategory(ex),
                mediaType: telemetryMediaType,
                driveManufacturer: driveManufacturer);
            ProgressStatusText.Text = Loc.T("Conversion failed.");
            AppendLog($"ERROR after {FormatHelper.FormatDuration(convertWatch.Elapsed)}: {ex.Message}");
            ShowStatus(InfoBarSeverity.Error, "Conversion Failed", ex.Message);
        }
        finally
        {
            RiplockBadge.Reset();
            _cts?.Dispose();
            _cts = null;
            _isBusy = false;
            SetBusyUi(false);
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        CancelButton.IsEnabled = false;
    }

    private void OpenMp4Button_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastOutput) || !File.Exists(_lastOutput)) return;
        try
        {
            Process.Start(new ProcessStartInfo(_lastOutput) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, "Cannot Open MP4", ex.Message);
        }
    }

    private void ShowInFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastOutput) || !File.Exists(_lastOutput)) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_lastOutput}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, "Cannot Open Folder", ex.Message);
        }
    }

    private void SetBusyUi(bool busy)
    {
        ConvertButton.IsEnabled = !busy;
        CancelButton.IsEnabled = busy;
        SourceModeRadio.IsEnabled = !busy;
        SourceDriveComboBox.IsEnabled = !busy;
        ReadSpeedComboBox.IsEnabled = !busy;
        RefreshDriveButton.IsEnabled = !busy;
        SourcePathBox.IsEnabled = !busy;
        DestinationPathBox.IsEnabled = !busy;
        BrowseIsoButton.IsEnabled = !busy;
        BrowseFolderButton.IsEnabled = !busy;
        BrowseDestButton.IsEnabled = !busy;
        AudioComboBox.IsEnabled = !busy;
        SubtitleComboBox.IsEnabled = !busy;
        SubtitleModeComboBox.IsEnabled = !busy;
        OcrLanguageComboBox.IsEnabled = !busy;
        DownloadOcrLangButton.IsEnabled = !busy;
        TessdataPathBox.IsEnabled = !busy;
        BrowseTessdataButton.IsEnabled = !busy;
        AngleComboBox.IsEnabled = !busy;
        QualityComboBox.IsEnabled = !busy;
        EncoderComboBox.IsEnabled = !busy;
        StereoDownmixCheckBox.IsEnabled = !busy;
        DeinterlaceCheckBox.IsEnabled = !busy;
        UseReadBufferPipeCheckBox.IsEnabled = !busy;
        AspectRatioComboBox.IsEnabled = !busy;
        TitleNumberBox.IsEnabled = !busy && _info is not { IsUnfinalizedRaw: true } and not { IsPreWalkedStream: true };
        ChaptersComboBox.IsEnabled = !busy && _info is not { IsUnfinalizedRaw: true } and not { IsPreWalkedStream: true };
    }

    private void InitializeOcrUiFromSettings()
    {
        _updatingOcrUi = true;
        try
        {
            var settings = AppServices.Current.Settings.Current;
            UseReadBufferPipeCheckBox.IsChecked = settings.DvdUseReadBufferPipe;
            TessdataPathBox.Text = settings.TessdataPath;
            RefreshOcrLanguageChoices(settings.SubtitleOcrLanguage);
            UpdateSubtitleOcrPanelVisibility();
        }
        finally
        {
            _updatingOcrUi = false;
        }
    }

    private void UseReadBufferPipeCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_updatingOcrUi || !_initialized) return;
        AppServices.Current.Settings.Current.DvdUseReadBufferPipe = UseReadBufferPipeCheckBox.IsChecked == true;
        AppServices.Current.Settings.Save();
    }

    private void RefreshOcrLanguageChoices(string? preferredCode = null)
    {
        string? tessPath = string.IsNullOrWhiteSpace(TessdataPathBox.Text) ? null : TessdataPathBox.Text.Trim();
        var installed = new HashSet<string>(
            DvdSubtitleOcr.GetInstalledLanguages(tessPath),
            StringComparer.OrdinalIgnoreCase);

        var items = new List<TessdataLanguageOption>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var opt in DvdSubtitleOcr.CommonLanguages)
        {
            seen.Add(opt.Code);
            string baseLabel = Loc.T(opt.DisplayName);
            string label = installed.Contains(opt.Code) ? $"{baseLabel} [{Loc.T("installed")}]" : baseLabel;
            items.Add(new TessdataLanguageOption(opt.Code, label));
        }

        foreach (string code in installed.OrderBy(c => c, StringComparer.OrdinalIgnoreCase))
        {
            if (seen.Add(code))
                items.Add(new TessdataLanguageOption(code, $"{code} [{Loc.T("installed")}]"));
        }

        OcrLanguageComboBox.ItemsSource = items;

        string target = string.IsNullOrWhiteSpace(preferredCode)
            ? AppServices.Current.Settings.Current.SubtitleOcrLanguage
            : preferredCode.Trim();
        if (string.IsNullOrWhiteSpace(target)) target = "eng";

        var match = items.FirstOrDefault(i => string.Equals(i.Code, target, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
            OcrLanguageComboBox.SelectedItem = match;
        else
            OcrLanguageComboBox.Text = target;

        UpdateOcrStatus();
    }

    private string ResolveSelectedOcrLanguageCode()
    {
        if (OcrLanguageComboBox.SelectedItem is TessdataLanguageOption opt)
            return opt.Code;

        string raw = OcrLanguageComboBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
            return "eng";

        int parenIdx = raw.IndexOf('(');
        if (parenIdx >= 0)
        {
            int closeIdx = raw.IndexOf(')', parenIdx);
            if (closeIdx > parenIdx + 1)
                return raw[(parenIdx + 1)..closeIdx].Trim();
        }

        return raw.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
    }

    private void UpdateSubtitleOcrPanelVisibility()
    {
        var choice = SubtitleComboBox.SelectedItem as DvdSubtitleChoice;
        bool hasSubtitle = choice?.Ordinal is int ord &&
                           _info is not null &&
                           ord >= 0 && ord < _info.SubtitleTracks.Count;

        bool isVobSub = hasSubtitle && string.Equals(
            _info!.SubtitleTracks[choice!.Ordinal!.Value].Codec,
            "dvd_subtitle",
            StringComparison.OrdinalIgnoreCase);

        SubtitleOcrPanel.Visibility = isVobSub ? Visibility.Visible : Visibility.Collapsed;
        UpdateOcrStatus();
    }

    private void UpdateOcrStatus()
    {
        string lang = ResolveSelectedOcrLanguageCode();
        string? tessPath = string.IsNullOrWhiteSpace(TessdataPathBox.Text) ? null : TessdataPathBox.Text.Trim();
        var installed = DvdSubtitleOcr.GetInstalledLanguages(tessPath);
        bool isInstalled = lang.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .All(l => installed.Contains(l, StringComparer.OrdinalIgnoreCase));

        if (isInstalled)
        {
            OcrLangStatusText.Text = Loc.F("OCR language '{0}' is ready.", lang);
            DownloadOcrLangButton.IsEnabled = !_isBusy;
        }
        else
        {
            OcrLangStatusText.Text = Loc.F("Language pack '{0}.traineddata' is not installed. Click 'Download language' or browse to a tessdata folder.", lang);
            DownloadOcrLangButton.IsEnabled = !_isBusy;
        }
    }

    private void SubtitleComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_populatingTracks) return;

        if (SubtitleComboBox.SelectedItem is DvdSubtitleChoice choice &&
            choice.Ordinal is int ord &&
            _info is not null &&
            ord >= 0 && ord < _info.SubtitleTracks.Count)
        {
            string mapped = DvdSubtitleOcr.MapIsoLanguageToTesseract(_info.SubtitleTracks[ord].Language);
            _updatingOcrUi = true;
            try
            {
                RefreshOcrLanguageChoices(mapped);
            }
            finally
            {
                _updatingOcrUi = false;
            }
        }

        UpdateSubtitleOcrPanelVisibility();
    }

    private void OcrLanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingOcrUi) return;
        string code = ResolveSelectedOcrLanguageCode();
        AppServices.Current.Settings.Current.SubtitleOcrLanguage = code;
        AppServices.Current.Settings.Save();
        UpdateOcrStatus();
    }

    private void TessdataPathBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_updatingOcrUi) return;
        AppServices.Current.Settings.Current.TessdataPath = TessdataPathBox.Text?.Trim() ?? string.Empty;
        AppServices.Current.Settings.Save();
        _updatingOcrUi = true;
        try
        {
            RefreshOcrLanguageChoices(ResolveSelectedOcrLanguageCode());
        }
        finally
        {
            _updatingOcrUi = false;
        }
    }

    private async void BrowseTessdataButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = await FilePickerHelper.PickFolderAsync();
        if (!string.IsNullOrWhiteSpace(folder))
        {
            TessdataPathBox.Text = folder;
        }
    }

    private async void DownloadOcrLangButton_Click(object sender, RoutedEventArgs e)
    {
        string lang = ResolveSelectedOcrLanguageCode();
        if (string.IsNullOrWhiteSpace(lang)) return;

        string? tessPath = string.IsNullOrWhiteSpace(TessdataPathBox.Text) ? null : TessdataPathBox.Text.Trim();
        DownloadOcrLangButton.IsEnabled = false;
        OcrLangStatusText.Text = Loc.F("Downloading '{0}.traineddata'...", lang);

        try
        {
            var progress = new Progress<double>(pct =>
                OcrLangStatusText.Text = Loc.F("Downloading '{0}.traineddata'... {1}%", lang, (int)pct));

            string savedPath = await DvdSubtitleOcr.DownloadLanguageAsync(lang, tessPath, progress);
            _updatingOcrUi = true;
            try
            {
                RefreshOcrLanguageChoices(lang);
            }
            finally
            {
                _updatingOcrUi = false;
            }

            OcrLangStatusText.Text = Loc.F("Downloaded '{0}.traineddata' to {1}.", lang, Path.GetDirectoryName(savedPath) ?? string.Empty);
        }
        catch (Exception ex)
        {
            OcrLangStatusText.Text = Loc.F("Download failed: {0}", ex.Message);
            ShowStatus(InfoBarSeverity.Error, "OCR Language Download Failed", ex.Message);
        }
        finally
        {
            DownloadOcrLangButton.IsEnabled = !_isBusy;
        }
    }

    private async void ConvertAcrossLanButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;

        var picked = await LanPeerPickerDialog.ShowAsync(
            XamlRoot,
            Loc.T("Convert DVD to MP4 Across LAN"),
            Loc.T("Each selected LAN machine probes its inserted DVD and converts the main title to MP4 using your current encoding settings."),
            showPullOutputOption: true);
        if (picked is null) return;

        int crf = 21;
        string preset = "medium";
        if (QualityComboBox.SelectedItem is ComboBoxItem quality && quality.Tag is string tag)
        {
            var parts = tag.Split(';');
            if (parts.Length >= 1 && int.TryParse(parts[0], out int c)) crf = c;
            if (parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[1])) preset = parts[1];
        }

        var encoderPref = (EncoderComboBox.SelectedItem as ComboBoxItem)?.Tag as string == "sw"
            ? DvdVideoEncoder.Software
            : DvdVideoEncoder.Auto;

        var aspectRatio = ((AspectRatioComboBox.SelectedItem as ComboBoxItem)?.Tag as string) switch
        {
            "16:9" => DvdMp4AspectRatio.Widescreen16x9,
            "4:3" => DvdMp4AspectRatio.Standard4x3,
            _ => DvdMp4AspectRatio.Auto
        };

        var selectedAudio = AudioComboBox.SelectedItem as DvdAudioTrack;
        var subtitleChoice = SubtitleComboBox.SelectedItem as DvdSubtitleChoice;
        string? preferredSubLang = subtitleChoice?.Ordinal is int subOrd
            ? _info?.SubtitleTracks.FirstOrDefault(t => t.Ordinal == subOrd)?.Language
            : null;

        var subtitleOutputMode = (SubtitleModeComboBox.SelectedItem as ComboBoxItem)?.Tag as string == "selectable"
            ? DvdSubtitleOutputMode.SelectableTrack
            : DvdSubtitleOutputMode.BurnIn;

        int readSpeed = IsOpticalMode
            ? (ReadSpeedComboBox.SelectedItem as DriveSpeedModel)?.SpeedKBps ?? 0
            : 0;
        string? ocrLang = ResolveSelectedOcrLanguageCode();
        var selectedChapter = ChaptersComboBox.SelectedItem as DvdChapterChoice;

        try
        {
            var spec = new LanBatchOperationSpec
            {
                OperationType = LanOperationType.DvdToMp4,
                Title = Loc.F("DVD to MP4 ({0} Peer(s))", picked.Targets.Count),
                Targets = picked.Targets,
                ReadSpeedKBps = readSpeed,
                DvdTitleNumber = GetSelectedTitleNumber(),
                DvdAngleNumber = GetSelectedAngleNumber(),
                DvdChapterMode = selectedChapter?.Mode ?? DvdChapterMode.AllChapters,
                DvdChapterNumber = selectedChapter?.ChapterNumber ?? 0,
                DvdCrf = Math.Clamp(crf, 14, 32),
                DvdPreset = LanSecurity.SanitizeFfmpegPreset(preset),
                DvdEncoder = encoderPref,
                DvdAspectRatio = aspectRatio,
                DvdDeinterlace = DeinterlaceCheckBox.IsChecked == true,
                DvdStereoDownmix = StereoDownmixCheckBox.IsChecked == true,
                DvdUseReadBufferPipe = UseReadBufferPipeCheckBox.IsChecked == true,
                DvdIncludeFirstSubtitle = subtitleChoice?.Ordinal is not null,
                DvdSubtitleOutputMode = subtitleOutputMode,
                DvdPreferredAudioLanguage = selectedAudio?.Language,
                DvdPreferredSubtitleLanguage = preferredSubLang,
                DvdSubtitleOcrLanguage = ocrLang,
                PullOutputToCoordinator = picked.PullOutputToCoordinator
            };

            var batch = AppServices.Current.Lan.StartBatchOperation(spec);
            AppServices.Current.ShowLanProgressWindow(batch);
            ShowStatus(InfoBarSeverity.Success, Loc.T("LAN Conversion Started"), Loc.F("Started '{0}' across {1} machine(s).", spec.Title, picked.Targets.Count));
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
        StatusInfoBar.Message = Loc.TranslateDynamicStatus(message);
        StatusInfoBar.IsOpen = true;
    }
}
