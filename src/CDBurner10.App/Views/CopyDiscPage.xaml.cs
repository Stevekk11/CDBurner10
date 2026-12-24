using System.Diagnostics;
using System.Text;
using CDBurner10.App.Converters;
using CDBurner10.App.Services;
using CDBurner10.App.Views.Dialogs;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Ripping;
using CDBurner10.Core.Lan;
using CDBurner10.Core.Telemetry;
using CDBurner10.Core.Utilities;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CDBurner10.App.Views;

public sealed record DvdTitleChoice(int TitleNumber, string DisplayName);

public sealed partial class CopyDiscPage : Page
{
    private readonly DiscGrabber _grabber = new();
    private readonly ImageBurner _imageBurner = new();
    private readonly BurnCancelCoordinator _cancelGuard = new();
    private CancellationTokenSource? _cts;
    private bool _isBusy;
    private int _sourceScanVersion;
    private DiscInfoModel _sourceDiscInfo = DiscInfoModel.Empty;
    private bool _sourceIsDvdVideo;
    private bool _sourceIsUnfinalizedDvd;
    private UnfinalizedDvdScanResult? _unfinalizedScan;
    private string? _lastGrabbedVideoFile;
    private IReadOnlyList<DvdTitleInfo> _enumeratedTitles = [];
    private int _resolvedMainTitleNumber;
    private bool _populatingDvdTitles;

    public CopyDiscPage()
    {
        InitializeComponent();
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        Loaded += CopyDiscPage_Loaded;
        Unloaded += CopyDiscPage_Unloaded;
    }

    private bool IsNavigatedMpgMode =>
        _sourceIsDvdVideo && DvdGrabModeComboBox?.SelectedIndex == 1;

    private bool WantsMpgOutput =>
        _sourceIsUnfinalizedDvd || IsNavigatedMpgMode;

    private void CopyDiscPage_Loaded(object sender, RoutedEventArgs e)
    {
        AppServices.Current.DrivesRefreshed += OnDrivesRefreshed;
        if (_isBusy) return;

        var s = AppServices.Current.Settings.Current;
        IgnoreBadBlocksCheckBox.IsChecked = s.CopyIgnoreUnreadableData;
        DisableHwEcCheckBox.IsChecked = s.CopyDisableHardwareEC;
        ReadRetriesBox.Value = Math.Clamp(s.CopyReadRetries, 0, 20);
        FinalizeCheckBox.IsChecked = s.CopyFinaliseDisc;
        EjectCheckBox.IsChecked = s.CopyEjectDisc;
        if (!string.IsNullOrWhiteSpace(s.DataCopyImagePath) && string.IsNullOrWhiteSpace(TargetImagePathBox.Text))
            TargetImagePathBox.Text = s.DataCopyImagePath;

        PopulateDrives();
    }

    private void CopyDiscPage_Unloaded(object sender, RoutedEventArgs e)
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
        var prevSource = SourceDriveComboBox.SelectedItem as DriveModel ?? AppServices.Current.SelectedDrive;
        var prevTarget = TargetDriveComboBox.SelectedItem as DriveModel ?? AppServices.Current.SelectedDrive;

        SourceDriveComboBox.ItemsSource = null;
        SourceDriveComboBox.ItemsSource = drives;
        SourceDriveComboBox.DisplayMemberPath = nameof(DriveModel.DisplayName);
        SourceDriveComboBox.SelectedItem = drives.FirstOrDefault(d => d.Letter == prevSource?.Letter) ?? drives.FirstOrDefault();

        TargetDriveComboBox.ItemsSource = null;
        TargetDriveComboBox.ItemsSource = drives;
        TargetDriveComboBox.DisplayMemberPath = nameof(DriveModel.DisplayName);
        TargetDriveComboBox.SelectedItem = drives.FirstOrDefault(d => d.Letter == prevTarget?.Letter) ?? drives.FirstOrDefault();

        if (drives.Count == 0)
        {
            ShowStatus(InfoBarSeverity.Informational, "No Optical Drive Detected",
                "Connect an optical drive to copy or grab a disc.");
        }
        else if (StatusInfoBar.Title == Loc.T("No Optical Drive Detected"))
        {
            StatusInfoBar.IsOpen = false;
        }

        UpdateSourceInfo();
        PopulateTargetSpeeds();
    }

    private async void UpdateSourceInfo()
    {
        int scanVersion = ++_sourceScanVersion;
        var drive = SourceDriveComboBox.SelectedItem as DriveModel;
        PopulateReadSpeeds(drive);

        _sourceIsDvdVideo = false;
        _sourceIsUnfinalizedDvd = false;
        _unfinalizedScan = null;

        if (drive is null)
        {
            _sourceDiscInfo = DiscInfoModel.Empty;
            TitleProbeProgressBar.Visibility = Visibility.Collapsed;
            SourceDiscStatusText.Text = Loc.T("No optical drive selected.");
            UpdateDvdAndTargetUi([]);
            return;
        }

        TitleProbeProgressBar.Visibility = Visibility.Visible;
        SourceDiscStatusText.Text = Loc.T("Checking inserted disc...");
        var info = await drive.RefreshDiscInfoAsync();
        if (scanVersion != _sourceScanVersion) return;

        PopulateReadSpeeds(drive);
        _sourceDiscInfo = info;

        if (!info.HasDisc)
        {
            TitleProbeProgressBar.Visibility = Visibility.Collapsed;
            SourceDiscStatusText.Text = Loc.T("No disc inserted in source drive.");
            if (StatusInfoBar.Title == Loc.T("Unfinalized DVD Detected"))
                StatusInfoBar.IsOpen = false;
            UpdateDvdAndTargetUi([]);
            return;
        }

        var statusProgress = new Progress<string>(msg =>
        {
            if (scanVersion == _sourceScanVersion)
                SourceDiscStatusText.Text = Loc.TranslateDynamicStatus(msg);
        });

        bool useMenuVmProbe = AppServices.Current.Settings.Current.DvdMenuProbeTitleDetection;
        var probe = await Task.Run(() =>
        {
            bool isDvdVideo = DvdNavigationWalker.IsDvdVideoDrive(drive);
            IReadOnlyList<DvdTitleInfo> titles = [];
            int? vmVerifiedTitle = null;
            UnfinalizedDvdScanResult? unfinalized = null;

            if (isDvdVideo && DvdNavigationWalker.IsAvailable && !string.IsNullOrWhiteSpace(drive.Letter))
            {
                try
                {
                    ((IProgress<string>)statusProgress).Report("Scanning DVD IFO title table...");
                    titles = DvdNavigationWalker.EnumerateTitles(drive.Letter);
                    if (useMenuVmProbe && titles.Count > 0)
                        vmVerifiedTitle = DvdNavigationWalker.ProbeMainTitleViaMenuVm(
                            drive.Letter,
                            titles,
                            statusProgress: statusProgress);
                }
                catch
                {
                    titles = [];
                }
            }
            else if (!isDvdVideo && !info.IsBlank && !info.IsCd && !string.IsNullOrWhiteSpace(drive.Letter))
            {
                try
                {
                    ((IProgress<string>)statusProgress).Report("Scanning disc for raw MPEG-2 video...");
                    UnfinalizedDvdReader.TryScanDrive(drive.Letter, out unfinalized);
                }
                catch
                {
                    unfinalized = null;
                }
            }

            return (isDvdVideo, titles, vmVerifiedTitle, unfinalized);
        });

        if (scanVersion != _sourceScanVersion) return;
        TitleProbeProgressBar.Visibility = Visibility.Collapsed;

        _sourceIsDvdVideo = probe.isDvdVideo;
        _sourceIsUnfinalizedDvd = probe.unfinalized is not null;
        _unfinalizedScan = probe.unfinalized;

        int trackCount = info.Sessions.Sum(s => s.Tracks.Count);
        string protection = info.IsCssProtected ? $" • {Loc.T("CSS protected")}" : string.Empty;
        if (_sourceIsDvdVideo && DvdNavigationWalker.IsXProject99TitleProtected(probe.titles))
            protection += $" • {Loc.T("X-Project 99-title protection")}";
        else if (_sourceIsDvdVideo && DvdNavigationWalker.HasMultipleSameDurationFeatureTitles(probe.titles))
            protection += $" • {Loc.T("Multiple language editions")}";
        string dvdBadge = _sourceIsDvdVideo
            ? (probe.titles.Count > 0 ? $" • {Loc.F("DVD-Video ({0} title(s))", probe.titles.Count)}" : $" • {Loc.T("DVD-Video")}")
            : _sourceIsUnfinalizedDvd
                ? $" • {Loc.F("Unfinalized DVD (raw MPEG-2 from sector {0:N0})", probe.unfinalized!.FirstMpegSector)}"
                : string.Empty;

        SourceDiscStatusText.Text =
            $"{Loc.T(info.DiscTypeDescription)} • {Loc.F("{0} used", FormatHelper.FormatBytes(info.UsedSizeBytes))} • " +
            $"{Loc.F("{0} session(s), {1} track(s)", info.Sessions.Count, trackCount)}{protection}{dvdBadge}";

        UpdateDvdAndTargetUi(probe.titles, probe.vmVerifiedTitle);

        if (_sourceIsUnfinalizedDvd)
        {
            PopulateReadSpeeds(drive, excludeSingleLayerDvdCap: true);
            ShowStatus(
                InfoBarSeverity.Informational,
                "Unfinalized DVD Detected",
                Loc.F("This disc was not finalized and has no ISO/UDF filesystem. Switch to Hard Disc to recover raw MPEG-2 video (.mpg) from sector {0:N0}, or click 'Open in DVD to MP4...' to convert directly.", probe.unfinalized!.FirstMpegSector));
        }
        else if (StatusInfoBar.Title == Loc.T("Unfinalized DVD Detected"))
        {
            StatusInfoBar.IsOpen = false;
        }
    }

    private void UpdateDvdAndTargetUi(IReadOnlyList<DvdTitleInfo> titles, int? vmVerifiedTitle = null)
    {
        if (DvdReadModePanel is null || DvdTitleComboBox is null || DvdChapterComboBox is null || TargetImagePathBox is null || HardDiscHintText is null)
            return;

        _enumeratedTitles = titles;
        DvdReadModePanel.Visibility = _sourceIsDvdVideo ? Visibility.Visible : Visibility.Collapsed;

        var mainTitle = titles.Count > 0
            ? (vmVerifiedTitle.HasValue
                ? titles.FirstOrDefault(t => t.TitleNumber == vmVerifiedTitle.Value) ?? DvdNavigationWalker.SelectMainTitle(titles)
                : DvdNavigationWalker.SelectMainTitle(titles))
            : null;
        _resolvedMainTitleNumber = mainTitle?.TitleNumber ?? 0;
        var titleChoices = new List<DvdTitleChoice>
        {
            new(0, mainTitle is not null
                ? (vmVerifiedTitle.HasValue && mainTitle.TitleNumber == vmVerifiedTitle.Value
                    ? Loc.F("Auto — Menu VM Verified (Title {0})", mainTitle.TitleNumber)
                    : Loc.F("Auto — Main Feature (Title {0})", mainTitle.TitleNumber))
                : Loc.T("Auto (Main Feature)"))
        };
        var sameLengthEditions = DvdNavigationWalker.HasMultipleSameDurationFeatureTitles(titles)
            ? DvdNavigationWalker.GetSameDurationFeatureTitles(titles).Select(x => x.TitleNumber).ToHashSet()
            : [];
        foreach (var t in titles)
        {
            string tag = mainTitle is not null && t.TitleNumber == mainTitle.TitleNumber
                ? " ★"
                : sameLengthEditions.Contains(t.TitleNumber)
                    ? $" [{Loc.T("edition")}]"
                    : DvdNavigationWalker.IsLikelyDecoyTitle(t)
                        ? $" [{Loc.T("suspected decoy")}]"
                        : string.Empty;
            titleChoices.Add(new DvdTitleChoice(
                t.TitleNumber,
                Loc.F("Title {0} — {1} ({2} ch){3}", t.TitleNumber, FormatHelper.FormatDuration(t.Duration), t.Parts, tag)));
        }

        _populatingDvdTitles = true;
        try
        {
            int prevTitle = (DvdTitleComboBox.SelectedItem as DvdTitleChoice)?.TitleNumber ?? 0;
            DvdTitleComboBox.ItemsSource = titleChoices;
            DvdTitleComboBox.SelectedItem = titleChoices.FirstOrDefault(c => c.TitleNumber == prevTitle) ?? titleChoices[0];
            DvdTitleComboBox.Visibility = IsNavigatedMpgMode ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _populatingDvdTitles = false;
        }

        PopulateDvdChaptersForSelectedTitle();

        OpenInDvdToMp4Button.Visibility = (_sourceIsDvdVideo || _sourceIsUnfinalizedDvd) && !_isBusy
            ? Visibility.Visible
            : Visibility.Collapsed;

        SyncTargetFormatUi();
    }

    private void PopulateDvdChaptersForSelectedTitle()
    {
        if (DvdChapterComboBox is null) return;

        int chosenTitle = (DvdTitleComboBox?.SelectedItem as DvdTitleChoice)?.TitleNumber ?? 0;
        int effectiveTitle = chosenTitle > 0 ? chosenTitle : _resolvedMainTitleNumber;
        var titleInfo = _enumeratedTitles.FirstOrDefault(t => t.TitleNumber == effectiveTitle);

        var chapterChoices = Loc.LocalizeChapterChoices(DvdNavigationWalker.BuildChapterChoices(titleInfo?.Chapters));
        DvdChapterComboBox.ItemsSource = chapterChoices;
        DvdChapterComboBox.SelectedIndex = 0;
    }

    private void SyncTargetFormatUi()
    {
        if (TargetImagePathBox is null || HardDiscHintText is null || StartCopyButtonText is null || TargetModeRadio is null)
            return;

        bool wantsMpg = WantsMpgOutput;
        bool toHardDisc = TargetModeRadio.SelectedIndex == 1;

        TargetImagePathBox.Header = wantsMpg
            ? Loc.T("Output Video Stream (.mpg)")
            : Loc.T("Output Image File (.iso)");
        TargetImagePathBox.PlaceholderText = wantsMpg
            ? Loc.T("Choose destination path for MPEG-2 video (.mpg)...")
            : Loc.T("Choose destination path for disc image (.iso)...");

        string currentPath = TargetImagePathBox.Text?.Trim() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(currentPath))
        {
            string ext = Path.GetExtension(currentPath);
            if (wantsMpg && ext.Equals(".iso", StringComparison.OrdinalIgnoreCase))
            {
                TargetImagePathBox.Text = Path.ChangeExtension(currentPath, ".mpg");
            }
            else if (!wantsMpg && (ext.Equals(".mpg", StringComparison.OrdinalIgnoreCase) || ext.Equals(".mpeg", StringComparison.OrdinalIgnoreCase)))
            {
                TargetImagePathBox.Text = Path.ChangeExtension(currentPath, ".iso");
            }
        }

        if (DvdTitleComboBox is not null)
            DvdTitleComboBox.Visibility = IsNavigatedMpgMode ? Visibility.Visible : Visibility.Collapsed;
        if (DvdChapterComboBox is not null)
            DvdChapterComboBox.Visibility = IsNavigatedMpgMode ? Visibility.Visible : Visibility.Collapsed;

        if (_sourceIsUnfinalizedDvd)
        {
            HardDiscHintText.Text = Loc.T(
                "Unfinalized DVD recovery mode: raw MPEG-2 video sectors will be extracted into a playable .mpg file (unfinalized discs lack a mountable ISO/UDF filesystem).");
        }
        else if (IsNavigatedMpgMode)
        {
            HardDiscHintText.Text = Loc.T(
                "Main Movie (.mpg) mode walks DVD-Video playback cells via libdvdnav, skipping structural/ARccOS dummy bad sectors to extract a clean MPEG-2 stream.");
        }
        else if (_sourceIsDvdVideo)
        {
            HardDiscHintText.Text = Loc.T(
                "Full Disc Image (.iso) performs a linear 1:1 sector copy (decrypted with libdvdcss if CSS-protected). Switch to Main Movie (.mpg) if the disc uses ARccOS structural bad sectors.");
        }
        else
        {
            HardDiscHintText.Text = Loc.T(
                "Creates a standard 1:1 sector-exact ISO image on your hard disc. CSS-protected DVDs are decrypted automatically via libdvdcss.");
        }

        StartCopyButtonText.Text = !toHardDisc
            ? Loc.T("Copy Disc")
            : wantsMpg
                ? Loc.T("Extract Video (.mpg)")
                : Loc.T("Grab Disc to Image");
    }

    private void PopulateTargetSpeeds()
    {
        var drive = TargetDriveComboBox.SelectedItem as DriveModel;
        WriteSpeedComboBox.ItemsSource = Loc.LocalizeSpeeds(drive?.SupportedWriteSpeeds ?? [new DriveSpeedModel(0, 0)]);
        WriteSpeedComboBox.DisplayMemberPath = nameof(DriveSpeedModel.DisplayText);
        WriteSpeedComboBox.SelectedIndex = 0;
    }

    private void PopulateReadSpeeds(DriveModel? drive, bool excludeSingleLayerDvdCap = false)
    {
        int prevSpeed = (ReadSpeedComboBox.SelectedItem as DriveSpeedModel)?.SpeedKBps ?? 0;
        IReadOnlyList<DriveSpeedModel> rawSpeeds = excludeSingleLayerDvdCap && drive is not null
            ? DriveModel.BuildReadSpeedPresets(
                drive.MaxReadSpeed,
                _sourceDiscInfo.HasDisc ? _sourceDiscInfo.DiscType : OpticalDiscType.DvdRom,
                capSingleLayerDvdAt12x: false)
            : drive?.SupportedReadSpeeds is { Count: > 0 }
                ? drive.SupportedReadSpeeds
                : [new DriveSpeedModel(0, 0)];
        var speeds = Loc.LocalizeSpeeds(rawSpeeds);
        ReadSpeedComboBox.ItemsSource = speeds;
        ReadSpeedComboBox.DisplayMemberPath = nameof(DriveSpeedModel.DisplayText);
        ReadSpeedComboBox.SelectedItem = speeds.FirstOrDefault(s => s.SpeedKBps == prevSpeed) ?? speeds[0];
    }

    private void SourceDriveComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isBusy) UpdateSourceInfo();
    }

    private void TargetDriveComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => PopulateTargetSpeeds();

    private void RefreshSourceButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_isBusy) UpdateSourceInfo();
    }

    private void DvdGrabModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SyncTargetFormatUi();
    }

    private void DvdTitleComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_populatingDvdTitles)
            PopulateDvdChaptersForSelectedTitle();
    }

    private void TargetModeRadio_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OpticalTargetPanel is null || HardDiscTargetPanel is null) return;

        bool toHardDisc = TargetModeRadio.SelectedIndex == 1;
        OpticalTargetPanel.Visibility = toHardDisc ? Visibility.Collapsed : Visibility.Visible;
        HardDiscTargetPanel.Visibility = toHardDisc ? Visibility.Visible : Visibility.Collapsed;
        SyncTargetFormatUi();
    }

    private async void BrowseTargetImageButton_Click(object sender, RoutedEventArgs e)
    {
        bool wantsMpg = WantsMpgOutput;
        string defaultName = wantsMpg ? "DiscVideo" : "DiscImage";
        var fileTypes = wantsMpg
            ? new Dictionary<string, IList<string>> { ["MPEG-2 Video Stream"] = [".mpg"] }
            : new Dictionary<string, IList<string>> { ["ISO Disc Image"] = [".iso"] };

        var path = await FilePickerHelper.PickSaveFileAsync(defaultName, fileTypes);
        if (!string.IsNullOrWhiteSpace(path))
        {
            TargetImagePathBox.Text = path;
        }
    }

    private void OpenInDvdToMp4Button_Click(object sender, RoutedEventArgs e)
    {
        var sourceDrive = SourceDriveComboBox.SelectedItem as DriveModel;
        if (!string.IsNullOrWhiteSpace(sourceDrive?.Letter))
        {
            AppServices.Current.NavigateTo("mp4", $"{sourceDrive.Letter}:");
        }
    }

    private async void StartCopyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var sourceDrive = SourceDriveComboBox.SelectedItem as DriveModel;
        if (sourceDrive is null)
        {
            ShowStatus(InfoBarSeverity.Warning, "No Source Drive", "Select a source optical drive first.");
            return;
        }

        bool toHardDisc = TargetModeRadio.SelectedIndex == 1;
        bool navigatedMpg = toHardDisc && IsNavigatedMpgMode;
        bool unfinalizedMpg = toHardDisc && _sourceIsUnfinalizedDvd;
        bool wantsMpg = navigatedMpg || unfinalizedMpg;

        if (!toHardDisc && _sourceIsUnfinalizedDvd)
        {
            ShowStatus(
                InfoBarSeverity.Warning,
                "Unfinalized DVD Source",
                "This DVD was not finalized in the recorder and lacks an ISO/UDF filesystem for direct disc-to-disc imaging. Switch Target Destination to Hard Disc (.mpg) or click 'Open in DVD to MP4...'.");
            return;
        }

        bool cssProtected = _sourceDiscInfo.IsCssProtected;
        if (!navigatedMpg && !unfinalizedMpg && cssProtected && !DvdCssReader.IsAvailable)
        {
            ShowStatus(InfoBarSeverity.Error, "libdvdcss Missing",
                Loc.F("CSS-protected DVD detected, but '{0}' was not found next to the application.", DvdCssReader.DllName));
            return;
        }

        if (navigatedMpg && !DvdNavigationWalker.IsAvailable)
        {
            ShowStatus(InfoBarSeverity.Error, "libdvdnav Missing",
                "Main Movie (.mpg) navigation requires the bundled libdvdnav library, which was not found.");
            return;
        }

        DriveModel? targetDrive = null;
        string targetPath = string.Empty;

        if (toHardDisc)
        {
            targetPath = TargetImagePathBox.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(targetPath))
            {
                ShowStatus(
                    InfoBarSeverity.Warning,
                    "Output Path Required",
                    wantsMpg ? "Choose a destination .mpg file path." : "Choose a destination .iso file path.");
                return;
            }

            string requiredExt = wantsMpg ? ".mpg" : ".iso";
            if (!Path.GetExtension(targetPath).Equals(requiredExt, StringComparison.OrdinalIgnoreCase))
            {
                targetPath = Path.ChangeExtension(targetPath, requiredExt);
                TargetImagePathBox.Text = targetPath;
            }
        }
        else
        {
            targetDrive = TargetDriveComboBox.SelectedItem as DriveModel;
            if (targetDrive is null)
            {
                ShowStatus(InfoBarSeverity.Warning, "No Target Drive", "Select a target optical writer.");
                return;
            }
        }

        bool sourceWasVideoCapable = _sourceIsDvdVideo || _sourceIsUnfinalizedDvd;

        var s = AppServices.Current.Settings.Current;
        s.CopyIgnoreUnreadableData = IgnoreBadBlocksCheckBox.IsChecked == true;
        s.CopyDisableHardwareEC = DisableHwEcCheckBox.IsChecked == true;
        s.CopyReadRetries = Math.Max(0, (int)ReadRetriesBox.Value);
        s.CopyFinaliseDisc = FinalizeCheckBox.IsChecked == true;
        s.CopyEjectDisc = EjectCheckBox.IsChecked == true;
        if (toHardDisc && !wantsMpg) s.DataCopyImagePath = targetPath;
        AppServices.Current.Settings.Save();

        _isBusy = true;
        SetBusyUi(true);
        _lastGrabbedVideoFile = null;
        ConvertToMp4Button.Visibility = Visibility.Collapsed;
        ProgressCard.Visibility = Visibility.Visible;
        CopyProgressBar.Value = 0;

        var log = new StringBuilder();
        void AppendLog(string msg)
        {
            log.AppendLine($"[{DateTime.Now:HH:mm:ss}] {msg}");
            EventLogBox.Text = log.ToString();
            DiagnosticLogger.Info("CopyDisc", msg);
        }

        var sw = Stopwatch.StartNew();
        _cts = new CancellationTokenSource();
        string lastLogged = string.Empty;
        int lastMilestone = -1;
        BurnPhase lastPhase = BurnPhase.Preparing;
        string? tempIso = null;

        string opTitle = toHardDisc
            ? (wantsMpg ? Loc.T("Extract Video Stream") : Loc.T("Grab Disc to Image"))
            : Loc.T("Copy Disc");
        string opStart = toHardDisc
            ? $"Reading {sourceDrive.DisplayName} to '{Path.GetFileName(targetPath)}'..."
            : $"Copying {sourceDrive.DisplayName} to {targetDrive!.DisplayName}...";

        using var op = AppServices.Current.Operations.Begin(opTitle, opStart);
        _ = RiplockBadge.RefreshForReadAsync(sourceDrive.Letter);

        var sourceMediaType = _sourceDiscInfo?.DiscType ?? OpticalDiscType.None;
        var progress = new Progress<BurnProgress>(p =>
        {
            _cancelGuard.ReportProgress(p);
            CopyProgressBar.Value = Math.Clamp(p.Percent, 0, 100);
            ProgressPhaseText.Text = string.IsNullOrWhiteSpace(p.Message) ? $"{Loc.T(p.Phase.ToString())} ({p.Percent}%)" : Loc.TranslateDynamicStatus(p.Message);
            var rem = p.TimeRemaining > TimeSpan.Zero ? $" • {Loc.T("Remaining")}: {FormatHelper.FormatDuration(p.TimeRemaining)}" : string.Empty;
            var spd = p.ReadSpeedKBps > 0 ? $" • {DriveModel.CalculateSpeedMultiplier(p.ReadSpeedKBps, sourceMediaType):0.0}×" : string.Empty;
            var buf = p.Phase == BurnPhase.Grabbing ? $" • {Loc.T("Drive Read Buffer")}: {Math.Clamp(p.BufferPercent, 0, 100)}%" : string.Empty;
            var errs = p.ReadErrors > 0 ? $" • {Loc.T("Read errors")}: {p.ReadErrors}" : string.Empty;
            ProgressTimeText.Text = $"{Loc.T("Elapsed")}: {FormatHelper.FormatDuration(sw.Elapsed)}{rem}{spd}{buf}{errs}";
            op.Report(p);
            if (!string.IsNullOrWhiteSpace(p.Message) && p.Message != lastLogged && p.Phase is not (BurnPhase.Burning or BurnPhase.Grabbing))
            {
                lastLogged = p.Message;
                AppendLog(p.Message);
            }

            if (p.Phase != lastPhase)
            {
                lastPhase = p.Phase;
                lastMilestone = -1;
            }
            if (p.Phase is BurnPhase.Burning or BurnPhase.Grabbing or BurnPhase.Verifying)
            {
                int milestone = p.Percent / 10 * 10;
                if (milestone > 0 && milestone > lastMilestone && milestone < 100)
                {
                    lastMilestone = milestone;
                    var extra = new List<string> { $"elapsed {FormatHelper.FormatDuration(sw.Elapsed)}" };
                    if (p.TimeRemaining > TimeSpan.Zero) extra.Add($"ETA {FormatHelper.FormatDuration(p.TimeRemaining)}");
                    if (p.ReadSpeedKBps > 0) extra.Add($"{DriveModel.CalculateSpeedMultiplier(p.ReadSpeedKBps, sourceMediaType):0.0}×");
                    if (p.Phase is BurnPhase.Burning or BurnPhase.Grabbing && p.BufferPercent > 0) extra.Add($"buffer {p.BufferPercent}%");
                    if (p.TotalTracks > 0) extra.Add($"track {p.CurrentTrack}/{p.TotalTracks}");
                    if (p.ReadErrors > 0) extra.Add($"read errors {p.ReadErrors}");
                    AppendLog($"{p.Phase}: {p.Percent}% ({string.Join(", ", extra)})");
                }
            }
        });

        var telemetryOp = toHardDisc ? TelemetryOperation.GrabDiscImage : TelemetryOperation.CopyDisc;
        var telemetryMedia = TelemetryMappers.MapMediaCategory(sourceMediaType);
        var telemetryMediaType = TelemetryMappers.MapMediaType(sourceMediaType);
        var driveManufacturer = AppServices.GetDriveManufacturer(sourceDrive);

        try
        {
            int readSpeed = (ReadSpeedComboBox.SelectedItem as DriveSpeedModel)?.SpeedKBps ?? 0;
            int selectedTitle = (DvdTitleComboBox.SelectedItem as DvdTitleChoice)?.TitleNumber ?? 0;
            var selectedChapter = DvdChapterComboBox.SelectedItem as DvdChapterChoice;
            DvdChapterMode chapterMode = navigatedMpg ? (selectedChapter?.Mode ?? DvdChapterMode.AllChapters) : DvdChapterMode.AllChapters;
            int targetChapter = navigatedMpg ? (selectedChapter?.ChapterNumber ?? 0) : 0;

            AppendLog($"Source: {sourceDrive.DisplayName}");
            AppendLog(toHardDisc
                ? $"Target: file '{targetPath}'"
                : $"Target: {targetDrive!.DisplayName}");
            string readSpeedDesc = readSpeed > 0
                ? $"{readSpeed} KB/s"
                : _sourceDiscInfo?.IsFinalizedSingleLayerDvd == true && !_sourceIsUnfinalizedDvd
                    ? $"max ({DriveModel.FormatReadSpeed(DriveModel.SingleLayerDvdMaximumReadSpeedKBps, OpticalDiscType.DvdRom)})"
                    : "max";
            AppendLog($"Options: read speed {readSpeedDesc}, ignore bad blocks: {s.CopyIgnoreUnreadableData}, disable hardware EC: {s.CopyDisableHardwareEC}, read retries: {s.CopyReadRetries}");
            if (!toHardDisc)
                AppendLog($"Write options: write speed {((WriteSpeedComboBox.SelectedItem as DriveSpeedModel)?.SpeedKBps is int ws and > 0 ? ws + " KB/s" : "max")}, finalize: {s.CopyFinaliseDisc}, eject: {s.CopyEjectDisc}, copies: {Math.Max(1, (int)CopiesBox.Value)}");
            if (cssProtected && !navigatedMpg && !unfinalizedMpg)
                AppendLog("CSS copy protection detected. Decrypting sectors linearly with libdvdcss...");

            if (toHardDisc)
            {
                string chapterLabel = navigatedMpg && selectedChapter is not null ? $", {selectedChapter.DisplayName}" : string.Empty;
                string modeDesc = unfinalizedMpg
                    ? $"unfinalized raw MPEG-2 recovery (sector {_unfinalizedScan?.FirstMpegSector ?? 0:N0})"
                    : navigatedMpg
                        ? $"libdvdnav title stream ({(selectedTitle > 0 ? $"Title {selectedTitle}" : "Auto longest title")}{chapterLabel})"
                        : "linear 1:1 sector image (.iso)";
                AppendLog($"Grabbing disc ({modeDesc}) from {sourceDrive.DisplayName} to '{targetPath}'...");

                var grabOpts = new GrabOptions
                {
                    Drive = sourceDrive,
                    TargetPath = targetPath,
                    ReadSpeedKBps = readSpeed,
                    IgnoreBadBlocks = s.CopyIgnoreUnreadableData,
                    DisableHardwareErrorCorrection = s.CopyDisableHardwareEC,
                    NumberOfReadRetries = s.CopyReadRetries,
                    IsDvdVideo = _sourceIsDvdVideo,
                    DecryptCss = true,
                    ReadMode = unfinalizedMpg
                        ? null
                        : navigatedMpg
                            ? DiscReadMode.Navigated
                            : DiscReadMode.Linear,
                    TargetTitle = selectedTitle,
                    TargetChapter = targetChapter,
                    ChapterMode = chapterMode,
                    EnableMenuVmTitleProbe = s.DvdMenuProbeTitleDetection,
                    AllowUnfinalizedRecovery = unfinalizedMpg,
                    ForceUnfinalizedRecovery = unfinalizedMpg
                };

                var (grabResult, outputFiles) = await _grabber.GrabDiscChaptersAsync(grabOpts, progress, _cts.Token);
                long imgSize = outputFiles.Where(File.Exists).Sum(f => new FileInfo(f).Length);
                if (imgSize <= 0) imgSize = grabResult.BytesWritten;
                string primaryOut = outputFiles.FirstOrDefault() ?? targetPath;

                if (grabResult.BadSectorCount > 0)
                {
                    string actionVerb = grabResult.ModeUsed == DiscReadMode.Navigated ? "skipped" : "zero-filled";
                    AppendLog(
                        $"WARNING: {grabResult.BadSectorCount} unreadable sector(s) were {actionVerb} across " +
                        $"{grabResult.BadRanges.Count} LBA range(s): {grabResult.FormatRangesSummary(12)}");
                }

                if (outputFiles.Count > 1)
                {
                    AppendLog($"Saved {outputFiles.Count} chapter MPEG-2 files ({FormatHelper.FormatBytes(imgSize)}) in {FormatHelper.FormatDuration(sw.Elapsed)}.");
                }
                else
                {
                    AppendLog(imgSize > 0
                        ? $"Saved '{Path.GetFileName(primaryOut)}' ({FormatHelper.FormatBytes(imgSize)}) in {FormatHelper.FormatDuration(sw.Elapsed)}."
                        : $"Grab completed in {FormatHelper.FormatDuration(sw.Elapsed)}.");
                }

                bool canConvertToMp4 =
                    (sourceWasVideoCapable || grabResult.WasUnfinalizedRecovery || grabResult.ModeUsed == DiscReadMode.Navigated) &&
                    File.Exists(primaryOut);

                if (canConvertToMp4)
                {
                    _lastGrabbedVideoFile = primaryOut;
                    ConvertToMp4Button.Visibility = Visibility.Visible;
                }

                string savedSummary = outputFiles.Count > 1
                    ? Loc.F("{0} chapter files", outputFiles.Count)
                    : $"'{Path.GetFileName(primaryOut)}'";

                if (grabResult.BadSectorCount > 0)
                {
                    string actionVerb = Loc.T(grabResult.ModeUsed == DiscReadMode.Navigated ? "skipped" : "zero-filled");
                    string shortVerb = Loc.T(grabResult.ModeUsed == DiscReadMode.Navigated ? "skipped" : "padded");
                    ShowStatus(
                        InfoBarSeverity.Warning,
                        "Grab Completed with Read Errors",
                        Loc.F("Saved {0} with {1} unreadable sector(s) {2}. Check the Event Log for affected LBA ranges.", savedSummary, grabResult.BadSectorCount, actionVerb));
                    op.Complete(Loc.F("Saved {0} ({1} sector(s) {2}).", savedSummary, grabResult.BadSectorCount, shortVerb));
                }
                else
                {
                    ShowStatus(
                        InfoBarSeverity.Success,
                        wantsMpg ? "Video Stream Extracted" : "Grab Completed",
                        Loc.F("Saved {0}.", savedSummary));
                    op.Complete(Loc.F("Saved {0}.", savedSummary));
                }

                AppServices.Current.TrackOperationCompleted(
                    telemetryOp,
                    TelemetryOutcome.Succeeded,
                    telemetryMedia,
                    wantsMpg ? TelemetryFileSystem.VideoDvd : TelemetryFileSystem.None,
                    durationSeconds: (int)sw.Elapsed.TotalSeconds,
                    mediaType: telemetryMediaType,
                    driveManufacturer: driveManufacturer);
            }
            else
            {
                tempIso = AppServices.Current.Settings.GetTempFileName(".iso");
                AppendLog($"Phase 1/2: Reading source disc linearly from {sourceDrive.DisplayName} to temporary ISO...");
                var grabOpts = new GrabOptions
                {
                    Drive = sourceDrive,
                    TargetPath = tempIso,
                    ReadSpeedKBps = readSpeed,
                    IgnoreBadBlocks = s.CopyIgnoreUnreadableData,
                    DisableHardwareErrorCorrection = s.CopyDisableHardwareEC,
                    NumberOfReadRetries = s.CopyReadRetries,
                    IsDvdVideo = false,
                    DecryptCss = true,
                    ReadMode = DiscReadMode.Linear,
                    AllowUnfinalizedRecovery = false,
                    ForceUnfinalizedRecovery = false
                };
                var grabResult = await _grabber.GrabDiscAsync(grabOpts, progress, _cts.Token);
                if (grabResult.BadSectorCount > 0)
                {
                    AppendLog(
                        $"WARNING (Phase 1/2): {grabResult.BadSectorCount} unreadable sector(s) were zero-filled across " +
                        $"{grabResult.BadRanges.Count} LBA range(s): {grabResult.FormatRangesSummary(12)}");
                }
                AppendLog($"Phase 1/2 complete: source disc read in {FormatHelper.FormatDuration(sw.Elapsed)}.");

                if (sourceDrive.Letter.Equals(targetDrive!.Letter, StringComparison.OrdinalIgnoreCase))
                {
                    op.SetPaused(true);
                    await sourceDrive.EjectAsync();
                    bool cont = await AppServices.Current.Dialogs.ConfirmAsync(
                        XamlRoot,
                        Loc.T("Insert Blank Disc"),
                        Loc.F("Source disc has been read and ejected from {0}.\nPlease insert a blank writable disc and click Continue.", sourceDrive.DisplayName),
                        "Continue",
                        "Cancel");
                    if (!cont)
                    {
                        throw new OperationCanceledException();
                    }
                    await targetDrive.LoadAsync();
                    op.SetPaused(false);
                }

                AppendLog($"Phase 2/2: Burning image to {targetDrive.DisplayName}...");
                var burnOpts = new ImageBurnOptions
                {
                    Drive = targetDrive,
                    ImageFileName = tempIso,
                    WriteSpeedKBps = (WriteSpeedComboBox.SelectedItem as DriveSpeedModel)?.SpeedKBps ?? 0,
                    FinalizeDisc = FinalizeCheckBox.IsChecked == true,
                    EjectAfterBurn = EjectCheckBox.IsChecked == true,
                    Copies = Math.Max(1, (int)CopiesBox.Value)
                };
                _cancelGuard.BeginSession(
                    targetDrive,
                    burnOpts.TestBurn,
                    CancelButton,
                    () => XamlRoot,
                    () =>
                    {
                        _cts?.Cancel();
                        _grabber.Cancel();
                        _imageBurner.Cancel();
                    });
                await _imageBurner.BurnAsync(burnOpts, progress, _cts.Token);
                AppendLog($"Disc copy completed in {FormatHelper.FormatDuration(sw.Elapsed)}.");

                if (grabResult.BadSectorCount > 0)
                {
                    ShowStatus(
                        InfoBarSeverity.Warning,
                        "Copy Completed with Read Errors",
                        Loc.F("Disc copied, but {0} unreadable source sector(s) were zero-filled. Check the Event Log for affected LBAs.", grabResult.BadSectorCount));
                    op.Complete(Loc.F("Disc copied ({0} sector(s) padded).", grabResult.BadSectorCount));
                }
                else
                {
                    ShowStatus(InfoBarSeverity.Success, "Copy Completed", "Optical disc copied successfully.");
                    op.Complete(Loc.T("Optical disc copied successfully."));
                }

                AppServices.Current.TrackOperationCompleted(
                    telemetryOp,
                    TelemetryOutcome.Succeeded,
                    telemetryMedia,
                    durationSeconds: (int)sw.Elapsed.TotalSeconds,
                    mediaType: telemetryMediaType,
                    driveManufacturer: driveManufacturer);
            }
        }
        catch (OperationCanceledException)
        {
            op.Cancel();
            AppServices.Current.TrackOperationCompleted(
                telemetryOp,
                TelemetryOutcome.Cancelled,
                telemetryMedia,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                errorCategory: TelemetryErrorCategory.Cancelled,
                mediaType: telemetryMediaType,
                driveManufacturer: driveManufacturer);
            AppendLog($"Operation cancelled by user after {FormatHelper.FormatDuration(sw.Elapsed)}.");
            ShowStatus(InfoBarSeverity.Warning, "Cancelled", "Disc copy operation was cancelled.");
        }
        catch (Exception ex)
        {
            op.Fail(ex.Message);
            AppServices.Current.TrackOperationCompleted(
                telemetryOp,
                TelemetryOutcome.Failed,
                telemetryMedia,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                errorCategory: TelemetryMappers.MapExceptionToErrorCategory(ex),
                mediaType: telemetryMediaType,
                driveManufacturer: driveManufacturer);
            AppendLog($"ERROR after {FormatHelper.FormatDuration(sw.Elapsed)}: {ex.Message}");
            ShowStatus(InfoBarSeverity.Error, "Copy Failed", ex.Message);
        }
        finally
        {
            RiplockBadge.Reset();
            _cancelGuard.EndSession();
            if (!string.IsNullOrEmpty(tempIso))
                PathHelper.TryDeleteFile(tempIso);
            _cts?.Dispose();
            _cts = null;
            _isBusy = false;
            SetBusyUi(false);
        }
    }

    private void ConvertToMp4Button_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_lastGrabbedVideoFile) && File.Exists(_lastGrabbedVideoFile))
            AppServices.Current.NavigateTo("mp4", _lastGrabbedVideoFile);
    }

    private async void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_cancelGuard.IsBurning)
        {
            await _cancelGuard.RequestCancelAsync();
            return;
        }

        _cts?.Cancel();
        _grabber.Cancel();
        _imageBurner.Cancel();
        CancelButton.IsEnabled = false;
    }

    private void SetBusyUi(bool busy)
    {
        StartCopyButton.IsEnabled = !busy;
        SourceDriveComboBox.IsEnabled = !busy;
        ReadSpeedComboBox.IsEnabled = !busy;
        RefreshSourceButton.IsEnabled = !busy;

        TargetModeRadio.IsEnabled = !busy;
        TargetDriveComboBox.IsEnabled = !busy;
        WriteSpeedComboBox.IsEnabled = !busy;
        CopiesBox.IsEnabled = !busy;
        FinalizeCheckBox.IsEnabled = !busy;
        EjectCheckBox.IsEnabled = !busy;

        TargetImagePathBox.IsEnabled = !busy;
        BrowseTargetImageButton.IsEnabled = !busy;
        DvdGrabModeComboBox.IsEnabled = !busy;
        DvdTitleComboBox.IsEnabled = !busy;
        DvdChapterComboBox.IsEnabled = !busy;

        IgnoreBadBlocksCheckBox.IsEnabled = !busy;
        DisableHwEcCheckBox.IsEnabled = !busy;
        ReadRetriesBox.IsEnabled = !busy;

        OpenInDvdToMp4Button.IsEnabled = !busy;
        OpenInDvdToMp4Button.Visibility = (_sourceIsDvdVideo || _sourceIsUnfinalizedDvd) && !busy
            ? Visibility.Visible
            : Visibility.Collapsed;
        ConvertToMp4Button.IsEnabled = !busy;
        CancelButton.IsEnabled = busy;
    }

    private async void CopyAcrossLanButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;

        var modeChoices = new[]
        {
            Loc.T("Duplicate master disc on this PC to all selected LAN peers"),
            IsNavigatedMpgMode
                ? Loc.T("Extract main movie (.mpg, ARccOS safe) on every selected LAN peer")
                : Loc.T("Grab inserted disc to ISO on every selected LAN peer"),
            Loc.T("Copy disc-to-disc on every selected LAN peer (2 drives per peer)")
        };

        int defaultMode = TargetModeRadio.SelectedIndex == 1 ? 1 : 0;
        var sourceDrive = SourceDriveComboBox.SelectedItem as DriveModel;
        bool defaultIncludeLocal = defaultMode != 0 || AppServices.Current.Drives.Count > 1;

        var picked = await LanPeerPickerDialog.ShowAsync(
            XamlRoot,
            Loc.T("Copy Disc Across LAN"),
            Loc.T("Uses your current Copy Disc read/write settings across all selected LAN machines."),
            defaultIncludeLocal: defaultIncludeLocal,
            modeChoices: modeChoices,
            defaultModeIndex: defaultMode,
            showPullOutputOption: true);
        if (picked is null) return;

        int readSpeed = (ReadSpeedComboBox.SelectedItem as DriveSpeedModel)?.SpeedKBps ?? 0;
        int writeSpeed = (WriteSpeedComboBox.SelectedItem as DriveSpeedModel)?.SpeedKBps ?? 0;
        int selectedTitle = (DvdTitleComboBox.SelectedItem as DvdTitleChoice)?.TitleNumber ?? 0;
        var selectedChapter = DvdChapterComboBox.SelectedItem as DvdChapterChoice;
        int copies = Math.Clamp((int)CopiesBox.Value, 1, 99);
        bool copyMainTitleMpg = IsNavigatedMpgMode;

        try
        {
            LanBatchOperationSpec spec;
            switch (picked.SelectedModeIndex)
            {
                case 0:
                    if (sourceDrive is null)
                    {
                        ShowStatus(InfoBarSeverity.Warning, Loc.T("No Source Drive"), Loc.T("Select a source optical drive containing the master disc."));
                        return;
                    }
                    bool localSameDriveConflict = picked.Targets.Any(t =>
                        t.Peer.IsLocal &&
                        (string.IsNullOrWhiteSpace(t.TargetDriveLetter) ||
                         t.TargetDriveLetter.Equals(sourceDrive.Letter, StringComparison.OrdinalIgnoreCase)) &&
                        AppServices.Current.Drives.Count <= 1);
                    if (localSameDriveConflict)
                    {
                        ShowStatus(InfoBarSeverity.Warning,
                            Loc.T("Master Drive Conflict"),
                            Loc.F("Uncheck 'Include This PC' (or select a second local writer) because {0} holds the master source disc.", sourceDrive.DisplayName));
                        return;
                    }
                    spec = new LanBatchOperationSpec
                    {
                        OperationType = LanOperationType.BurnIso,
                        Title = Loc.F("Copy Master Disc ({0}:) to {1} Peer(s)", sourceDrive.Letter, picked.Targets.Count),
                        Targets = picked.Targets,
                        LocalMasterSourceDriveLetter = sourceDrive.Letter,
                        DeleteLocalIsoOnCompletion = true,
                        ReadSpeedKBps = readSpeed,
                        WriteSpeedKBps = writeSpeed,
                        Copies = copies,
                        FinalizeDisc = FinalizeCheckBox.IsChecked == true,
                        VerifyData = false,
                        EjectAfterBurn = EjectCheckBox.IsChecked == true,
                        IgnoreBadBlocks = IgnoreBadBlocksCheckBox.IsChecked == true,
                        DisableHardwareErrorCorrection = DisableHwEcCheckBox.IsChecked == true,
                        ReadRetries = Math.Clamp((int)ReadRetriesBox.Value, 0, 20),
                        DecryptCss = true,
                        EjectAfterCopy = EjectCheckBox.IsChecked == true
                    };
                    break;

                case 1:
                    spec = new LanBatchOperationSpec
                    {
                        OperationType = LanOperationType.CopyDiscToImage,
                        Title = copyMainTitleMpg
                            ? Loc.F("Extract Main Movie (.mpg) ({0} Peer(s))", picked.Targets.Count)
                            : Loc.F("Copy Disc to ISO ({0} Peer(s))", picked.Targets.Count),
                        Targets = picked.Targets,
                        ReadSpeedKBps = readSpeed,
                        IgnoreBadBlocks = IgnoreBadBlocksCheckBox.IsChecked == true,
                        DisableHardwareErrorCorrection = DisableHwEcCheckBox.IsChecked == true,
                        ReadRetries = Math.Clamp((int)ReadRetriesBox.Value, 0, 20),
                        DecryptCss = true,
                        CopyMainTitleMpg = copyMainTitleMpg,
                        DvdTitleNumber = selectedTitle,
                        DvdChapterMode = copyMainTitleMpg ? (selectedChapter?.Mode ?? DvdChapterMode.AllChapters) : DvdChapterMode.AllChapters,
                        DvdChapterNumber = copyMainTitleMpg ? (selectedChapter?.ChapterNumber ?? 0) : 0,
                        AllowUnfinalizedRecovery = _sourceIsUnfinalizedDvd || copyMainTitleMpg,
                        PullOutputToCoordinator = picked.PullOutputToCoordinator,
                        EjectAfterCopy = EjectCheckBox.IsChecked == true
                    };
                    break;

                default:
                    spec = new LanBatchOperationSpec
                    {
                        OperationType = LanOperationType.CopyDiscToDisc,
                        Title = Loc.F("Copy Disc-to-Disc ({0} Peer(s))", picked.Targets.Count),
                        Targets = picked.Targets,
                        ReadSpeedKBps = readSpeed,
                        WriteSpeedKBps = writeSpeed,
                        Copies = copies,
                        FinalizeDisc = FinalizeCheckBox.IsChecked == true,
                        VerifyData = false,
                        EjectAfterBurn = EjectCheckBox.IsChecked == true,
                        IgnoreBadBlocks = IgnoreBadBlocksCheckBox.IsChecked == true,
                        DisableHardwareErrorCorrection = DisableHwEcCheckBox.IsChecked == true,
                        ReadRetries = Math.Clamp((int)ReadRetriesBox.Value, 0, 20),
                        DecryptCss = true,
                        EjectAfterCopy = EjectCheckBox.IsChecked == true
                    };
                    break;
            }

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
