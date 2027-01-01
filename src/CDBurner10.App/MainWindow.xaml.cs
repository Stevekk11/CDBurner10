using CDBurner10.App.Converters;
using CDBurner10.App.Services;
using CDBurner10.App.Views;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Lan;
using CDBurner10.Core.Telemetry;
using CDBurner10.WinUI.Services;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;
using WinRT.Interop;

namespace CDBurner10.App;

public sealed partial class MainWindow : Window
{
    private DeviceChangeMonitor? _deviceMonitor;
    private TrayIconService? _trayService;
    private AppWindow? _appWindow;
    private bool _allowClose;
    private CDBurner10.Core.Utilities.UpdateCheckResult? _pendingUpdate;
    private bool _isDownloadingUpdate;
    private string? _downloadedPortableZipPath;
    private DropBoxWindow? _dropBoxWindow;
    private LanOperationsWindow? _lanOperationsWindow;
    private bool _suppressDriveSelectionChanged;
    private CancellationTokenSource? _mediaChangeDebounceCts;

    private static readonly Dictionary<string, Type> PageRoutes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["home"] = typeof(HomePage),
        ["data"] = typeof(DataCompilationPage),
        ["audio"] = typeof(AudioCompilationPage),
        ["video"] = typeof(VideoDvdPage),
        ["bluray"] = typeof(BluRayVideoPage),
        ["dvdfile"] = typeof(DvdFromFilePage),
        ["bdfile"] = typeof(BluRayFromFilePage),
        ["iso"] = typeof(BurnIsoPage),
        ["copy"] = typeof(CopyDiscPage),
        ["erase"] = typeof(EraseDiscPage),
        ["convert"] = typeof(ConvertIsoPage),
        ["isoeditor"] = typeof(IsoEditorPage),
        ["mp4"] = typeof(DvdToMp4Page),
        ["movies"] = typeof(CopyMoviesPage),
        ["finalize"] = typeof(FinalizeDiscPage),
        ["info"] = typeof(DriveDiscInfoPage),
        ["cover"] = typeof(CoverPrintPage),
        ["lan"] = typeof(LanControlPage),
        ["settings"] = typeof(SettingsPage)
    };

    public MainWindow()
    {
        InitializeComponent();
        ConfigureWindowChrome();
        ApplyTheme(AppServices.Current.Settings.Current.Theme);

        // Initialize localization from saved AppLanguage (or Windows UI culture)
        LocalizationService.Current.SetLanguage(AppServices.Current.Settings.Current.AppLanguage);
        LocalizationService.Current.LanguageChanged += (_, _) =>
            DispatcherQueue.TryEnqueue(() =>
            {
                LocalizationService.Current.TranslateTree(Content as DependencyObject);
                UpdateNavigationPaneWidth();
            });
        ContentFrame.Navigated += (_, _) =>
            DispatcherQueue.TryEnqueue(() =>
                LocalizationService.Current.TranslateTree(ContentFrame.Content as DependencyObject));
        LocalizationService.Current.TranslateTree(Content as DependencyObject);
        UpdateNavigationPaneWidth();
        AttachToolShortcutMenus();

        AppServices.Current.NavigationHandler = NavigateTo;
        AppServices.Current.ShowLanProgressWindowHandler = batch =>
            DispatcherQueue.TryEnqueue(() => ShowLanOperationsWindow(batch));
        AppServices.Current.DrivesRefreshed += (_, _) => DispatcherQueue.TryEnqueue(UpdateDriveBar);
        AppServices.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AppServices.SelectedDrive) or nameof(AppServices.SelectedDriveDiscInfo)
                or nameof(AppServices.EngineStatusMessage))
                DispatcherQueue.TryEnqueue(UpdateDriveBar);
        };

        HookDeviceChangeMonitor();
        Activated += MainWindow_Activated;
        Closed += MainWindow_Closed;

        _ = InitializeAndNavigateAsync();
        _ = CheckForUpdatesOnStartupAsync();
    }

    private void ConfigureWindowChrome()
    {
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        WindowSizingHelper.ResizeForDpi(_appWindow, hwnd, windowId, 1280, 820);
        _appWindow.Closing += MainWindow_AppWindowClosing;

        FilePickerHelper.RegisterWindowHandleProvider(() =>
            App.MainWindow is null ? nint.Zero : WindowNative.GetWindowHandle(App.MainWindow));

        _trayService = new TrayIconService(hwnd, "CDBurner10", Loc.T);
        _trayService.RestoreRequested += (_, _) => DispatcherQueue.TryEnqueue(() => _trayService.RestoreFromTray());
        _trayService.ExitRequested += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            _allowClose = true;
            _trayService.RemoveTrayIcon();
            Close();
        });

        AppServices.Current.Operations.AttachWindow(hwnd, DispatcherQueue, _trayService);
    }

    public void ApplyTheme(string? themeTag)
    {
        var theme = themeTag?.Trim().ToLowerInvariant() switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        };

        if (Content is FrameworkElement root)
        {
            root.RequestedTheme = theme;
        }

        if (_appWindow is not null && AppWindowTitleBar.IsCustomizationSupported())
        {
            _appWindow.TitleBar.PreferredTheme = theme switch
            {
                ElementTheme.Light => TitleBarTheme.Light,
                ElementTheme.Dark => TitleBarTheme.Dark,
                _ => TitleBarTheme.UseDefaultAppMode
            };
        }

        if (_dropBoxWindow?.Content is FrameworkElement dropBoxRoot)
        {
            dropBoxRoot.RequestedTheme = theme;
        }

        if (_lanOperationsWindow?.Content is FrameworkElement lanOpsRoot)
        {
            lanOpsRoot.RequestedTheme = theme;
        }
    }

    private void UpdateNavigationPaneWidth()
    {
        const double minWidth = 230;
        const double maxWidth = 360;
        const double itemChromeWidth = 88;
        const double headerChromeWidth = 40;

        var measurer = new TextBlock { FontSize = 14 };
        var unconstrained = new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity);
        double requiredWidth = minWidth;

        foreach (var item in NavView.MenuItems.Concat(NavView.FooterMenuItems))
        {
            if (item is NavigationViewItem navItem && navItem.Content is string itemText && itemText.Length > 0)
            {
                measurer.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
                measurer.Text = itemText;
                measurer.Measure(unconstrained);
                requiredWidth = Math.Max(requiredWidth, measurer.DesiredSize.Width + itemChromeWidth);
            }
            else if (item is NavigationViewItemHeader header && header.Content is string headerText && headerText.Length > 0)
            {
                measurer.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                measurer.Text = headerText;
                measurer.Measure(unconstrained);
                requiredWidth = Math.Max(requiredWidth, measurer.DesiredSize.Width + headerChromeWidth);
            }
        }

        NavView.OpenPaneLength = Math.Clamp(Math.Ceiling(requiredWidth), minWidth, maxWidth);
    }

    private async Task CheckForUpdatesOnStartupAsync()
    {
        if (!AppServices.Current.Settings.Current.CheckForUpdates)
            return;

        var result = await CDBurner10.Core.Utilities.UpdateCheckService.CheckForUpdatesAsync();
        if (result is not { IsUpdateAvailable: true })
            return;

        AppServices.Current.TrackFeatureAction(TelemetryFeatureAction.UpdateCheckAvailable);

        DispatcherQueue.TryEnqueue(() => ShowUpdateBanner(result));
    }

    internal void ShowUpdateBanner(CDBurner10.Core.Utilities.UpdateCheckResult result)
    {
        bool isPortable = AppServices.Current.Settings.IsPortableMode;
        if (isPortable)
        {
            result = result with { InstallerDownloadUrl = null };
        }

        _pendingUpdate = result;
        _downloadedPortableZipPath = null;
        UpdateDownloadButton.IsEnabled = true;
        UpdateInfoBar.IsClosable = true;
        UpdateInfoBar.Severity = InfoBarSeverity.Informational;
        UpdateInfoBar.Title = Loc.F("CDBurner10 v{0} is available", result.LatestVersion);

        if (isPortable && !string.IsNullOrWhiteSpace(result.PortableDownloadUrl))
        {
            UpdateInfoBar.Message = Loc.F("You are running v{0}. Click Download ZIP to save the portable update to your Downloads folder.", result.CurrentVersion);
            UpdateDownloadButton.Content = Loc.T("Download ZIP");
        }
        else if (result.InstallerDownloadUrl is not null)
        {
            UpdateInfoBar.Message = Loc.F("You are running v{0}. Click Update Now to download and install automatically.", result.CurrentVersion);
            UpdateDownloadButton.Content = Loc.T("Update Now");
        }
        else
        {
            UpdateInfoBar.Message = Loc.F("You are running v{0}. Download the latest release from GitHub.", result.CurrentVersion);
            UpdateDownloadButton.Content = Loc.T("Download");
        }

        UpdateInfoBar.IsOpen = true;
    }

    public async Task StartPortableUpdateDownloadAsync(CDBurner10.Core.Utilities.UpdateCheckResult result)
    {
        ShowUpdateBanner(result);
        if (_isDownloadingUpdate || string.IsNullOrWhiteSpace(_pendingUpdate?.PortableDownloadUrl))
            return;

        await DownloadPortableUpdateAsync();
    }

    private async Task DownloadPortableUpdateAsync()
    {
        if (_pendingUpdate?.PortableDownloadUrl is not { Length: > 0 } portableUrl)
            return;

        _isDownloadingUpdate = true;
        _downloadedPortableZipPath = null;
        UpdateDownloadButton.IsEnabled = false;
        UpdateDownloadButton.Content = Loc.T("Downloading...");
        UpdateInfoBar.IsClosable = false;
        UpdateInfoBar.Severity = InfoBarSeverity.Informational;
        UpdateInfoBar.Title = Loc.F("CDBurner10 v{0} is available", _pendingUpdate.LatestVersion);
        UpdateInfoBar.Message = Loc.F("Downloading CDBurner10 v{0} (portable)...", _pendingUpdate.LatestVersion);

        try
        {
            var progress = new Progress<double>(pct =>
                UpdateInfoBar.Message = Loc.F("Downloading CDBurner10 v{0} (portable)... {1}%", _pendingUpdate.LatestVersion, (int)pct));

            string zipPath = await CDBurner10.Core.Utilities.UpdateCheckService.DownloadPortableZipAsync(
                portableUrl,
                _pendingUpdate.PortableFileName,
                _pendingUpdate.PortableSizeBytes,
                progress);

            _isDownloadingUpdate = false;
            _downloadedPortableZipPath = zipPath;
            UpdateDownloadButton.IsEnabled = true;
            UpdateDownloadButton.Content = Loc.T("Show in Folder");
            UpdateInfoBar.IsClosable = true;
            UpdateInfoBar.Severity = InfoBarSeverity.Success;
            UpdateInfoBar.Title = Loc.T("Portable Update Downloaded");
            UpdateInfoBar.Message = Loc.F("Saved to {0}. Extract the ZIP to replace your current portable folder (keep settings.json to preserve preferences).", zipPath);
        }
        catch (Exception ex)
        {
            _isDownloadingUpdate = false;
            UpdateDownloadButton.IsEnabled = true;
            UpdateDownloadButton.Content = Loc.T("Retry Download");
            UpdateInfoBar.IsClosable = true;
            UpdateInfoBar.Severity = InfoBarSeverity.Error;
            UpdateInfoBar.Message = Loc.F("Download failed: {0}", ex.Message);
        }
    }

    private async void UpdateDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isDownloadingUpdate)
            return;

        if (!string.IsNullOrWhiteSpace(_downloadedPortableZipPath))
        {
            try
            {
                if (File.Exists(_downloadedPortableZipPath))
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{_downloadedPortableZipPath}\"")
                    {
                        UseShellExecute = true
                    });
                }
                else
                {
                    string folder = Path.GetDirectoryName(_downloadedPortableZipPath) ?? CDBurner10.Core.Utilities.UpdateCheckService.GetDownloadsDirectory();
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{folder}\"")
                    {
                        UseShellExecute = true
                    });
                }
            }
            catch
            {
            }
            return;
        }

        if (AppServices.Current.Settings.IsPortableMode && _pendingUpdate?.PortableDownloadUrl is { Length: > 0 })
        {
            await DownloadPortableUpdateAsync();
            return;
        }

        if (_pendingUpdate?.InstallerDownloadUrl is not { Length: > 0 } downloadUrl)
        {
            Views.SettingsPage.OpenExternalUrl(_pendingUpdate?.ReleaseUrl ?? CDBurner10.Core.Utilities.UpdateCheckService.ReleasesPageUrl);
            return;
        }

        if (AppServices.Current.Operations.HasActiveOperation)
        {
            UpdateInfoBar.Severity = InfoBarSeverity.Warning;
            UpdateInfoBar.Message = Loc.T("Finish or cancel the active burning/copying operation before installing the update.");
            return;
        }

        _isDownloadingUpdate = true;
        UpdateDownloadButton.IsEnabled = false;
        UpdateDownloadButton.Content = Loc.T("Downloading...");
        UpdateInfoBar.IsClosable = false;
        UpdateInfoBar.Severity = InfoBarSeverity.Informational;
        UpdateInfoBar.Message = Loc.F("Downloading CDBurner10 v{0}...", _pendingUpdate.LatestVersion);

        try
        {
            var progress = new Progress<double>(pct =>
                UpdateInfoBar.Message = Loc.F("Downloading CDBurner10 v{0}... {1}%", _pendingUpdate.LatestVersion, (int)pct));

            string msiPath = await CDBurner10.Core.Utilities.UpdateCheckService.DownloadInstallerAsync(
                downloadUrl,
                _pendingUpdate.InstallerFileName,
                _pendingUpdate.InstallerSizeBytes,
                progress);

            UpdateInfoBar.Message = Loc.T("Launching installer and restarting CDBurner10...");
            AppServices.Current.TrackFeatureAction(TelemetryFeatureAction.UpdateInstallStarted);
            CDBurner10.Core.Utilities.UpdateCheckService.LaunchInstallerAndScheduleRelaunch(
                msiPath,
                Environment.ProcessPath);

            _allowClose = true;
            _trayService?.RemoveTrayIcon();
            Close();
        }
        catch (Exception ex)
        {
            _isDownloadingUpdate = false;
            UpdateDownloadButton.IsEnabled = true;
            UpdateDownloadButton.Content = Loc.T("Retry Update");
            UpdateInfoBar.IsClosable = true;
            UpdateInfoBar.Severity = InfoBarSeverity.Error;
            UpdateInfoBar.Message = Loc.F("Auto-update failed: {0}", ex.Message);
        }
    }

    private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated)
        {
            AppServices.Current.Operations.OnWindowActivated();
        }
    }

    private void HookDeviceChangeMonitor()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        _deviceMonitor = new DeviceChangeMonitor(hwnd);
        _deviceMonitor.MediaChanged += (_, args) =>
        {
            DispatcherQueue.TryEnqueue(async () =>
            {
                _mediaChangeDebounceCts?.Cancel();
                var cts = new CancellationTokenSource();
                _mediaChangeDebounceCts = cts;
                try
                {
                    // Coalesce burst WM_DEVICECHANGE events and let optical drive / UDF mount settle.
                    await Task.Delay(args.IsArrival ? 600 : 200, cts.Token);
                    await AppServices.Current.RefreshDrivesAsync();
                }
                catch (OperationCanceledException)
                {
                }
            });
        };
    }

    private async Task InitializeAndNavigateAsync()
    {
        await Task.Run(() => AppServices.Current.InitializeEngines());
        await AppServices.Current.RefreshDrivesAsync();
        UpdateDriveBar();
        HandleLaunchArguments(App.LaunchArgs);
        await EnsureTelemetryConsentAndTrackLaunchAsync();
    }

    private async Task EnsureTelemetryConsentAndTrackLaunchAsync()
    {
#if ENABLE_TELEMETRY
        var settings = AppServices.Current.Settings;
        if (!settings.Current.TelemetryPromptShown)
        {
            var xamlRoot = await WaitForXamlRootAsync();
            if (xamlRoot is not null)
            {
                bool allowed = await AppServices.Current.Dialogs.ShowTelemetryConsentDialogAsync(xamlRoot);
                settings.Current.TelemetryPromptShown = true;
                AppServices.Current.Telemetry.SetEnabled(allowed);
            }
        }
#endif

        AppServices.Current.TrackAppLaunched();
    }

    private Task<XamlRoot?> WaitForXamlRootAsync()
    {
        if (Content is not FrameworkElement root)
            return Task.FromResult<XamlRoot?>(null);

        if (root.XamlRoot is not null)
            return Task.FromResult<XamlRoot?>(root.XamlRoot);

        var tcs = new TaskCompletionSource<XamlRoot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        RoutedEventHandler? handler = null;
        handler = (_, _) =>
        {
            root.Loaded -= handler;
            tcs.TrySetResult(root.XamlRoot);
        };
        root.Loaded += handler;
        return tcs.Task;
    }

    private void AttachToolShortcutMenus()
    {
        foreach (var obj in NavView.MenuItems)
        {
            if (obj is not NavigationViewItem navItem) continue;
            if (navItem.Tag is not string tag ||
                string.Equals(tag, "home", StringComparison.OrdinalIgnoreCase) ||
                !PageRoutes.ContainsKey(tag))
            {
                continue;
            }

            string toolTitle = navItem.Content as string ?? tag;
            var flyout = new MenuFlyout();
            var createItem = new MenuFlyoutItem
            {
                Text = Loc.T("Create Desktop Shortcut"),
                Icon = new FontIcon { Glyph = "\uE71B" }
            };
            createItem.Click += async (_, _) =>
            {
                if (Content?.XamlRoot is null) return;
                try
                {
                    string shortcutPath = CDBurner10.Core.Utilities.DesktopShortcutHelper.CreateDesktopShortcutForTool(tag, toolTitle);
                    await AppServices.Current.Dialogs.ShowMessageAsync(
                        Content.XamlRoot,
                        Loc.T("Desktop Shortcut Created"),
                        Loc.F("Created '{0}' on your Desktop.", Path.GetFileName(shortcutPath)));
                }
                catch (Exception ex)
                {
                    await AppServices.Current.Dialogs.ShowMessageAsync(
                        Content.XamlRoot,
                        Loc.T("Shortcut Failed"),
                        ex.Message);
                }
            };
            flyout.Items.Add(createItem);
            navItem.ContextFlyout = flyout;
        }
    }

    private void HandleLaunchArguments(string[] args)
    {
        if (args.Length > 0)
        {
            string first = args[0].Trim();
            string? second = args.Length > 1 ? args[1].Trim() : null;

            if (CDBurner10.Core.Utilities.DesktopShortcutHelper.TryResolveRouteFromLaunchArg(first, out var route) &&
                PageRoutes.ContainsKey(route))
            {
                NavigateTo(route, second);
                return;
            }

            if (File.Exists(first))
            {
                if (first.EndsWith(".dxp", StringComparison.OrdinalIgnoreCase))
                {
                    NavigateTo("data", first);
                    return;
                }

                if (first.EndsWith(".axp", StringComparison.OrdinalIgnoreCase))
                {
                    NavigateTo("audio", first);
                    return;
                }

                if (first.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
                {
                    NavigateTo("iso", first);
                    return;
                }
            }
        }

        var settings = AppServices.Current.Settings.Current;
        if (settings.StartLastUsedProjectType &&
            !string.IsNullOrWhiteSpace(settings.LastUsedProjectType) &&
            PageRoutes.ContainsKey(settings.LastUsedProjectType))
        {
            NavigateTo(settings.LastUsedProjectType);
        }
        else
        {
            NavigateTo("home");
        }
    }

    public void NavigateTo(string tag, object? parameter = null)
    {
        if (tag.Equals("dropbox", StringComparison.OrdinalIgnoreCase))
        {
            ToggleDropBox();
            return;
        }

        if (tag.Equals("lan-progress", StringComparison.OrdinalIgnoreCase))
        {
            ShowLanOperationsWindow(parameter as LanBatchExecution);
            return;
        }

        if (!PageRoutes.TryGetValue(tag, out var pageType))
            return;

        if (tag is "data" or "audio" or "video" or "iso" or "copy" or "erase")
        {
            AppServices.Current.Settings.Current.LastUsedProjectType = tag;
        }

        // Sync NavigationView selection
        var targetItem = FindNavItemByTag(tag);
        if (targetItem is not null && !ReferenceEquals(NavView.SelectedItem, targetItem))
            NavView.SelectedItem = targetItem;

        if (ContentFrame.CurrentSourcePageType != pageType || parameter is not null)
            ContentFrame.Navigate(pageType, parameter);

        UpdateDropBoxTarget();
    }

    private NavigationViewItem? FindNavItemByTag(string tag)
    {
        return FindNavItemByTag(NavView.MenuItems.Concat(NavView.FooterMenuItems), tag);
    }

    private static NavigationViewItem? FindNavItemByTag(IEnumerable<object> items, string tag)
    {
        foreach (var item in items)
        {
            if (item is not NavigationViewItem nvi) continue;
            if (nvi.Tag is string t && t.Equals(tag, StringComparison.OrdinalIgnoreCase))
                return nvi;
            var child = FindNavItemByTag(nvi.MenuItems, tag);
            if (child is not null) return child;
        }

        return null;
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag)
        {
            if (PageRoutes.TryGetValue(tag, out var pageType) && ContentFrame.CurrentSourcePageType != pageType)
            {
                if (tag is "data" or "audio" or "video" or "iso" or "copy" or "erase")
                    AppServices.Current.Settings.Current.LastUsedProjectType = tag;

                ContentFrame.Navigate(pageType);
                UpdateDropBoxTarget();
            }
        }
    }

    private void NavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer is NavigationViewItem item && item.Tag is string tag)
        {
            if (tag.Equals("dropbox", StringComparison.OrdinalIgnoreCase))
            {
                ToggleDropBox();
            }
            else if (tag.Equals("lan-progress", StringComparison.OrdinalIgnoreCase))
            {
                ShowLanOperationsWindow(null);
            }
        }
    }

    public void ShowLanOperationsWindow(LanBatchExecution? batch = null)
    {
        if (_lanOperationsWindow is null)
        {
            _lanOperationsWindow = new LanOperationsWindow(batch);
            _lanOperationsWindow.Closed += (_, _) => _lanOperationsWindow = null;
        }
        else if (batch is not null)
        {
            _lanOperationsWindow.AttachBatch(batch);
        }

        _lanOperationsWindow.Activate();
    }

    public void ToggleDropBox()
    {
        if (_dropBoxWindow is not null)
        {
            _dropBoxWindow.Close();
            _dropBoxWindow = null;
            return;
        }

        _dropBoxWindow = new DropBoxWindow();
        _dropBoxWindow.FilesDropped += (_, paths) =>
        {
            AppServices.Current.TrackFeatureAction(TelemetryFeatureAction.DropBoxUsed);
            DispatcherQueue.TryEnqueue(() => AppServices.Current.RouteDroppedFiles(paths));
        };
        _dropBoxWindow.Closed += (_, _) => _dropBoxWindow = null;
        UpdateDropBoxTarget();
        _dropBoxWindow.Activate();
    }

    private void UpdateDropBoxTarget()
    {
        if (_dropBoxWindow is null) return;
        bool isAudio = AppServices.Current.ActiveCompilationMode.Equals("Audio", StringComparison.OrdinalIgnoreCase);
        _dropBoxWindow.UpdateTarget(
            isAudio ? "Audio CD" : "Data Disc",
            isAudio
                ? $"{AppServices.Current.ActiveAudioCompilation.Tracks.Count} track(s) in compilation"
                : $"{AppServices.Current.ActiveDataCompilation.DataBurner.FileCount} file(s) in compilation");
    }

    private void UpdateDriveBar()
    {
        var services = AppServices.Current;
        _suppressDriveSelectionChanged = true;

        DriveSelectorComboBox.ItemsSource = null;
        DriveSelectorComboBox.ItemsSource = services.Drives;
        DriveSelectorComboBox.DisplayMemberPath = nameof(DriveModel.DisplayName);
        DriveSelectorComboBox.SelectedItem = services.SelectedDrive;

        bool hasDrive = services.SelectedDrive is not null;
        EjectTrayButton.IsEnabled = hasDrive;
        LoadTrayButton.IsEnabled = hasDrive;

        if (!hasDrive)
        {
            MediaStatusText.Text = Loc.T("No optical drive detected");
        }
        else
        {
            var disc = services.SelectedDriveDiscInfo;
            if (!disc.HasDisc)
            {
                MediaStatusText.Text = Loc.T("No disc inserted");
            }
            else if (disc.IsBlank)
            {
                MediaStatusText.Text =
                    $"{Loc.T(disc.DiscTypeDescription)} • {Loc.F("{0} free", FormatHelper.FormatBytes(disc.FreeSizeBytes))}";
            }
            else
            {
                MediaStatusText.Text =
                    $"{Loc.T(disc.DiscTypeDescription)} • {Loc.F("{0} used / {1} free", FormatHelper.FormatBytes(disc.UsedSizeBytes), FormatHelper.FormatBytes(disc.FreeSizeBytes))}";
            }
        }

        EngineStatusText.Text = Loc.T(services.EngineStatusMessage);
        _suppressDriveSelectionChanged = false;
    }

    private async void DriveSelectorComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressDriveSelectionChanged) return;
        if (DriveSelectorComboBox.SelectedItem is DriveModel drive)
        {
            AppServices.Current.SelectedDrive = drive;
            await AppServices.Current.RefreshSelectedDiscInfoAsync();
            UpdateDriveBar();
        }
    }

    private async void EjectTrayButton_Click(object sender, RoutedEventArgs e) =>
        await AppServices.Current.EjectSelectedDriveAsync();

    private async void LoadTrayButton_Click(object sender, RoutedEventArgs e) =>
        await AppServices.Current.LoadSelectedDriveAsync();

    private async void RefreshDrivesButton_Click(object sender, RoutedEventArgs e) =>
        await AppServices.Current.RefreshDrivesAsync();

    private void MainWindow_AppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (BurnCancelCoordinator.TryInterceptWindowClose(args))
            return;

        if (!_allowClose && AppServices.Current.Settings.Current.ExitToNotify)
        {
            args.Cancel = true;
            _trayService?.HideToTray("CDBurner10");
        }
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        _lanOperationsWindow?.Close();
        _dropBoxWindow?.Close();
        AppServices.Current.Operations.DetachWindow();
        _trayService?.Dispose();
        _deviceMonitor?.Dispose();
        AppServices.Current.Dispose();
    }
}