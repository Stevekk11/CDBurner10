using CDBurner10.Core.Utilities;
using CDBurner10.Upscaler.Engine;
using CDBurner10.Upscaler.Services;
using CDBurner10.Upscaler.Views;
using CDBurner10.WinUI.Services;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;
using WinRT.Interop;

namespace CDBurner10.Upscaler;

public sealed partial class MainWindow : Window
{
    private TrayIconService? _trayService;
    private AppWindow? _appWindow;
    private bool _allowClose;
    private UpdateCheckResult? _pendingUpdate;
    private bool _isDownloadingUpdate;

    private static readonly Dictionary<string, Type> PageRoutes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["upscale"] = typeof(UpscalePage),
        ["settings"] = typeof(SettingsPage)
    };

    public MainWindow()
    {
        InitializeComponent();
        ConfigureWindowChrome();
        ApplySavedTheme();

        LocalizationService.Current.SetLanguage(UpscalerAppServices.Current.Settings.Current.AppLanguage);
        LocalizationService.Current.LanguageChanged += (_, _) =>
            DispatcherQueue.TryEnqueue(() =>
            {
                LocalizationService.Current.TranslateTree(Content as DependencyObject);
                UpdateStatusBar();
            });
        ContentFrame.Navigated += (_, _) =>
            DispatcherQueue.TryEnqueue(() =>
                LocalizationService.Current.TranslateTree(ContentFrame.Content as DependencyObject));
        LocalizationService.Current.TranslateTree(Content as DependencyObject);

        UpscalerAppServices.Current.NavigationHandler = NavigateTo;
        UpscalerAppServices.Current.PropertyChanged += (_, _) =>
            DispatcherQueue.TryEnqueue(UpdateStatusBar);

        Activated += MainWindow_Activated;
        Closed += MainWindow_Closed;

        _ = InitializeAsync();
        _ = CheckForUpdatesOnStartupAsync();
    }

    private void ConfigureWindowChrome()
    {
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        _appWindow.Resize(new SizeInt32(1180, 820));
        _appWindow.Closing += MainWindow_AppWindowClosing;

        FilePickerHelper.RegisterWindowHandleProvider(() =>
            App.MainWindow is null ? nint.Zero : WindowNative.GetWindowHandle(App.MainWindow));

        _trayService = new TrayIconService(hwnd, "CDBurner10 Upscaler", Loc.T);
        _trayService.RestoreRequested += (_, _) => DispatcherQueue.TryEnqueue(() => _trayService.RestoreFromTray());
        _trayService.ExitRequested += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            _allowClose = true;
            _trayService.RemoveTrayIcon();
            Close();
        });

        UpscalerAppServices.Current.Operations.AttachWindow(hwnd, DispatcherQueue, _trayService);
    }

    private void ApplySavedTheme()
    {
        if (Content is FrameworkElement root)
        {
            root.RequestedTheme = UpscalerAppServices.Current.Settings.Current.Theme switch
            {
                "Light" => ElementTheme.Light,
                "Dark" => ElementTheme.Dark,
                _ => ElementTheme.Default
            };
        }
    }

    private async Task InitializeAsync()
    {
        await Task.Run(() => UpscalerAppServices.Current.RefreshEngineStatus());
        UpdateStatusBar();

        string? initialFile = null;
        if (App.LaunchArgs.Length > 0 && File.Exists(App.LaunchArgs[0]))
            initialFile = App.LaunchArgs[0];

        NavigateTo("upscale", initialFile);
    }

    public void NavigateTo(string tag, object? parameter = null)
    {
        if (!PageRoutes.TryGetValue(tag, out var pageType))
            return;

        foreach (var item in NavView.MenuItems.Concat(NavView.FooterMenuItems))
        {
            if (item is NavigationViewItem nvi &&
                nvi.Tag is string t &&
                t.Equals(tag, StringComparison.OrdinalIgnoreCase))
            {
                if (!ReferenceEquals(NavView.SelectedItem, nvi))
                    NavView.SelectedItem = nvi;
                break;
            }
        }

        if (ContentFrame.CurrentSourcePageType != pageType || parameter is not null)
            ContentFrame.Navigate(pageType, parameter);
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem item &&
            item.Tag is string tag &&
            PageRoutes.TryGetValue(tag, out var pageType) &&
            ContentFrame.CurrentSourcePageType != pageType)
        {
            ContentFrame.Navigate(pageType);
        }
    }

    private void UpdateStatusBar()
    {
        var svc = UpscalerAppServices.Current;
        LibMpvBadgeText.Text = svc.IsLibMpvAvailable ? Loc.T("libmpv ready") : Loc.T("libmpv missing");
        ToolTipService.SetToolTip(LibMpvBadgeText, svc.LibMpvStatusText);
        EngineStatusText.Text = svc.EngineStatusSummary;
    }

    private async Task CheckForUpdatesOnStartupAsync()
    {
        if (!UpscalerAppServices.Current.Settings.Current.CheckForUpdates)
            return;

        var result = await UpdateCheckService.CheckForTagPrefixUpdatesAsync("upscaler-v");
        if (result is not { IsUpdateAvailable: true })
            return;

        DispatcherQueue.TryEnqueue(() => ShowUpdateBanner(result));
    }

    internal void ShowUpdateBanner(UpdateCheckResult result)
    {
        if (UpscalerAppServices.Current.Settings.IsPortableMode)
        {
            result = result with { InstallerDownloadUrl = null };
        }

        _pendingUpdate = result;
        UpdateDownloadButton.IsEnabled = true;
        UpdateInfoBar.IsClosable = true;
        UpdateInfoBar.Severity = InfoBarSeverity.Informational;
        UpdateInfoBar.Title = Loc.F("CDBurner10 Upscaler v{0} is available", result.LatestVersion);
        UpdateInfoBar.Message = result.InstallerDownloadUrl is not null
            ? Loc.F("You are running v{0}. Click Update Now to download and install automatically.", result.CurrentVersion)
            : Loc.F("You are running v{0}. Download the latest release from GitHub.", result.CurrentVersion);
        UpdateDownloadButton.Content = result.InstallerDownloadUrl is not null ? Loc.T("Update Now") : Loc.T("Download");
        UpdateInfoBar.IsOpen = true;
    }

    private async void UpdateDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isDownloadingUpdate)
            return;

        if (_pendingUpdate?.InstallerDownloadUrl is not { Length: > 0 } downloadUrl)
        {
            Views.SettingsPage.OpenExternalUrl(_pendingUpdate?.ReleaseUrl ?? UpdateCheckService.AllReleasesPageUrl);
            return;
        }

        if (UpscalerAppServices.Current.Operations.HasActiveOperation)
        {
            UpdateInfoBar.Severity = InfoBarSeverity.Warning;
            UpdateInfoBar.Message = Loc.T("Finish or cancel the active upscaling operation before installing the update.");
            return;
        }

        _isDownloadingUpdate = true;
        UpdateDownloadButton.IsEnabled = false;
        UpdateDownloadButton.Content = Loc.T("Downloading...");
        UpdateInfoBar.IsClosable = false;
        UpdateInfoBar.Severity = InfoBarSeverity.Informational;
        UpdateInfoBar.Message = Loc.F("Downloading CDBurner10 Upscaler v{0}...", _pendingUpdate.LatestVersion);

        try
        {
            var progress = new Progress<double>(pct =>
                UpdateInfoBar.Message = Loc.F("Downloading CDBurner10 Upscaler v{0}... {1}%", _pendingUpdate.LatestVersion, (int)pct));

            string msiPath = await UpdateCheckService.DownloadInstallerAsync(
                downloadUrl,
                _pendingUpdate.InstallerFileName,
                _pendingUpdate.InstallerSizeBytes,
                progress);

            UpdateInfoBar.Message = Loc.T("Launching installer and restarting CDBurner10 Upscaler...");
            UpdateCheckService.LaunchInstallerAndScheduleRelaunch(msiPath, Environment.ProcessPath);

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

    private async void RefreshEnginesButton_Click(object sender, RoutedEventArgs e)
    {
        await Task.Run(() => UpscalerAppServices.Current.RefreshEngineStatus());
        UpdateStatusBar();
    }

    private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated)
            UpscalerAppServices.Current.Operations.OnWindowActivated();
    }

    private void MainWindow_AppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!_allowClose && UpscalerAppServices.Current.Settings.Current.ExitToNotify)
        {
            args.Cancel = true;
            _trayService?.HideToTray("CDBurner10 Upscaler");
        }
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        UpscalerAppServices.Current.Operations.DetachWindow();
        _trayService?.Dispose();
        UpscalerAppServices.Current.Dispose();
    }
}