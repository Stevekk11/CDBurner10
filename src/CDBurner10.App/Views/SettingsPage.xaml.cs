using System.Diagnostics;
using CDBurner10.App.Services;
using CDBurner10.App.Views.Dialogs;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Settings;
using CDBurner10.Core.Telemetry;
using CDBurner10.Core.Utilities;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CDBurner10.App.Views;

public sealed partial class SettingsPage : Page
{
    public const string GitHubUrl = "https://github.com/Stevekk11/CDBurner10";

    private bool _loading = true;

    public SettingsPage()
    {
        InitializeComponent();
#if !ENABLE_TELEMETRY
        TelemetryExpander.Visibility = Visibility.Collapsed;
#endif
        Loaded += SettingsPage_Loaded;
    }

    private void SettingsPage_Loaded(object sender, RoutedEventArgs e)
    {
        LoadSettingsToUi();
    }

    private void LoadSettingsToUi()
    {
        _loading = true;
        var svc = AppServices.Current.Settings;
        var s = svc.Current;

        SettingsPathSubtitle.Text = svc.IsPortableMode
            ? Loc.F("Portable Mode • Settings stored at: {0}", svc.SettingsFilePath)
            : Loc.F("Settings stored at: {0}", svc.SettingsFilePath);

        // Current window theme
        string savedTheme = string.IsNullOrWhiteSpace(s.Theme) ? "Default" : s.Theme;
        SelectComboByTag(ThemeComboBox, savedTheme);
        App.MainWindow?.ApplyTheme(savedTheme);

        // Notifications
        ShowNotificationsToggle.IsOn = s.ShowNotifications;
        ShowProgressNotificationsToggle.IsOn = s.ShowProgressNotifications;

        // General
        SelectComboByTag(LanguageComboBox, s.AppLanguage);
        RememberLastProjectToggle.IsOn = s.StartLastUsedProjectType;
        AskHowToBurnDataToggle.IsOn = s.DataAskForSettings;
        ExitToTrayToggle.IsOn = s.ExitToNotify;
        CheckUpdatesToggle.IsOn = s.CheckForUpdates;
        DvdMenuProbeToggle.IsOn = s.DvdMenuProbeTitleDetection;
        UnlockDvdRiplockToggle.IsOn = s.UnlockDvdRiplock;
        UseCustomTempToggle.IsOn = s.UseCustomTempFolder;
        CustomTempFolderBox.Text = s.CustomTempFolder;
        CustomTempFolderBox.IsEnabled = s.UseCustomTempFolder;
        TessdataPathBox.Text = s.TessdataPath;
        LoggingEnabledToggle.IsOn = s.LoggingEnabled;
        SelectComboByTag(LoggingLevelComboBox, s.LoggingLevel.ToString());

        // Data
        DefaultDiscLabelBox.Text = s.DataLabel;
        UpdateDiscLabelPreview();
        AutoCacheRemovableToggle.IsOn = s.DataCacheFilesAutomatically;
        AutoCacheNetworkToggle.IsOn = s.DataCacheNetworkFilesAutomatically;
        AutoUpdateCompilationsToggle.IsOn = s.DataUpdateAutomatically;
        IgnoreFileRenameToggle.IsOn = s.IgnoreFileRenameRequirements;
        SingleSizeUnitToggle.IsOn = s.OnlyUseSingleUnit;
        SelectComboByTag(DefaultFileSystemComboBox, s.DataFileSystemType.ToString());
        SelectComboByTag(DefaultUdfVersionComboBox, s.DataUdfVersion.ToString());

        // Audio
        AutoCdTextToggle.IsOn = s.AudioAutoCDText;
        ShowAudioPlayerToggle.IsOn = s.AudioShowPlayer;
        SelectComboByTag(ReplayGainComboBox, ((int)s.AudioReplayGain).ToString());
        DefaultPauseBox.Value = Math.Clamp(s.AudioPauseLength, 0, 10);
        CrossfadeDurationBox.Value = Math.Clamp(s.AudioCrossfadingDuration, 0, 15);

#if ENABLE_TELEMETRY
        TelemetryEnabledToggle.IsOn = s.TelemetryEnabled;
        ResetAnonymousIdButton.IsEnabled = s.TelemetryEnabled;
        UpdateTelemetryStatusCaption();
#endif

        _loading = false;
    }

    private void SaveUiToSettings()
    {
        if (_loading) return;
        var s = AppServices.Current.Settings.Current;

        var selectedTheme = GetSelectedTag(ThemeComboBox);
        s.Theme = string.IsNullOrWhiteSpace(selectedTheme) ? "Default" : selectedTheme;

        s.ShowNotifications = ShowNotificationsToggle.IsOn;
        s.ShowProgressNotifications = ShowProgressNotificationsToggle.IsOn;

        string prevLang = s.AppLanguage;
        s.AppLanguage = GetSelectedTag(LanguageComboBox);
        if (!string.Equals(prevLang, s.AppLanguage, StringComparison.OrdinalIgnoreCase))
        {
            LocalizationService.Current.SetLanguage(s.AppLanguage);
        }
        s.StartLastUsedProjectType = RememberLastProjectToggle.IsOn;
        s.DataAskForSettings = AskHowToBurnDataToggle.IsOn;
        s.ExitToNotify = ExitToTrayToggle.IsOn;
        s.CheckForUpdates = CheckUpdatesToggle.IsOn;
        s.DvdMenuProbeTitleDetection = DvdMenuProbeToggle.IsOn;
        bool prevRiplock = s.UnlockDvdRiplock;
        s.UnlockDvdRiplock = UnlockDvdRiplockToggle.IsOn;
        s.UseCustomTempFolder = UseCustomTempToggle.IsOn;
        s.CustomTempFolder = CustomTempFolderBox.Text?.Trim() ?? string.Empty;
        CustomTempFolderBox.IsEnabled = s.UseCustomTempFolder;
        s.TessdataPath = TessdataPathBox.Text?.Trim() ?? string.Empty;
        s.LoggingEnabled = LoggingEnabledToggle.IsOn;
        if (int.TryParse(GetSelectedTag(LoggingLevelComboBox), out int logLvl)) s.LoggingLevel = logLvl;
        BurningEngine.UpdateLastLogPath();

        s.DataLabel = string.IsNullOrWhiteSpace(DefaultDiscLabelBox.Text) ? "Disc" : DefaultDiscLabelBox.Text.Trim();
        s.DataCacheFilesAutomatically = AutoCacheRemovableToggle.IsOn;
        s.DataCacheNetworkFilesAutomatically = AutoCacheNetworkToggle.IsOn;
        s.DataUpdateAutomatically = AutoUpdateCompilationsToggle.IsOn;
        s.IgnoreFileRenameRequirements = IgnoreFileRenameToggle.IsOn;
        s.OnlyUseSingleUnit = SingleSizeUnitToggle.IsOn;
        if (int.TryParse(GetSelectedTag(DefaultFileSystemComboBox), out int fs)) s.DataFileSystemType = fs;
        if (int.TryParse(GetSelectedTag(DefaultUdfVersionComboBox), out int udf)) s.DataUdfVersion = udf;

        s.AudioAutoCDText = AutoCdTextToggle.IsOn;
        s.AudioShowPlayer = ShowAudioPlayerToggle.IsOn;
        if (int.TryParse(GetSelectedTag(ReplayGainComboBox), out int rg)) s.AudioReplayGain = (ReplayGainMode)rg;
        s.AudioPauseLength = Math.Clamp((int)DefaultPauseBox.Value, 0, 10);
        s.AudioCrossfadingDuration = Math.Clamp(CrossfadeDurationBox.Value, 0, 15);

        AppServices.Current.Settings.Save();
        AppServices.Current.ApplyDefaultDataBurnerSettings();

        if (prevRiplock != s.UnlockDvdRiplock)
        {
            bool unlock = s.UnlockDvdRiplock;
            var drives = AppServices.Current.Drives.ToList();
            _ = Task.Run(() =>
            {
                foreach (var drive in drives)
                {
                    drive.TrySetRiplockUnlock(unlock);
                }
            });
        }
    }

    private void ThemeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        var tag = GetSelectedTag(ThemeComboBox);
        if (string.IsNullOrWhiteSpace(tag)) tag = "Default";

        App.MainWindow?.ApplyTheme(tag);
        SaveUiToSettings();
    }

    private void SettingControl_Changed(object sender, RoutedEventArgs e) => SaveUiToSettings();
    private void SettingText_Changed(object sender, TextChangedEventArgs e) => SaveUiToSettings();
    private void SettingNumber_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args) => SaveUiToSettings();

    private void DefaultDiscLabelBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateDiscLabelPreview();
        SaveUiToSettings();
    }

    private void UpdateDiscLabelPreview()
    {
        var preview = DataCompilation.ReplaceDiscLabelVariables(DefaultDiscLabelBox.Text);
        DiscLabelHintText.Text = Loc.F("Variables: $date, $time, $year, $yr, $month, $day, $user  •  Preview: \"{0}\"", preview);
    }

    private async void BrowseTempFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = await FilePickerHelper.PickFolderAsync();
        if (!string.IsNullOrWhiteSpace(folder))
        {
            CustomTempFolderBox.Text = folder;
            UseCustomTempToggle.IsOn = true;
            SaveUiToSettings();
        }
    }

    private async void BrowseTessdataFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = await FilePickerHelper.PickFolderAsync();
        if (!string.IsNullOrWhiteSpace(folder))
        {
            TessdataPathBox.Text = folder;
            SaveUiToSettings();
        }
    }

    private void OpenLogsFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string dir = DiagnosticLogger.LogDirectory;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = Loc.T("Cannot Open Logs Folder");
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
    }

    private async void ImportLegacyIniButton_Click(object sender, RoutedEventArgs e)
    {
        var iniPath = await FilePickerHelper.PickSingleFileAsync([".ini"]);
        if (string.IsNullOrWhiteSpace(iniPath)) return;

        try
        {
            var imported = SettingsService.ImportLegacyIni(iniPath);
            var target = AppServices.Current.Settings.Current;
            bool prevTelemetryEnabled = target.TelemetryEnabled;
            bool prevTelemetryPromptShown = target.TelemetryPromptShown;
            string prevTelemetryId = target.TelemetryAnonymousId;

            foreach (var prop in typeof(AppSettings).GetProperties().Where(p => p.CanRead && p.CanWrite))
            {
                prop.SetValue(target, prop.GetValue(imported));
            }

            target.TelemetryEnabled = prevTelemetryEnabled;
            target.TelemetryPromptShown = prevTelemetryPromptShown;
            target.TelemetryAnonymousId = prevTelemetryId;

            AppServices.Current.Settings.Save();
            AppServices.Current.Telemetry.SyncFromSettings();
            AppServices.Current.TrackFeatureAction(TelemetryFeatureAction.LegacyIniImported);
            LoadSettingsToUi();

            StatusInfoBar.Severity = InfoBarSeverity.Success;
            StatusInfoBar.Title = Loc.T("Settings Imported");
            StatusInfoBar.Message = Loc.F("Imported legacy settings from '{0}'.", Path.GetFileName(iniPath));
            StatusInfoBar.IsOpen = true;
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = Loc.T("Import Failed");
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
    }

    private async void ResetDefaultsButton_Click(object sender, RoutedEventArgs e)
    {
        bool confirmed = await AppServices.Current.Dialogs.ConfirmAsync(
            XamlRoot,
            Loc.T("Reset Settings"),
            Loc.T("Reset all CDBurner10 preferences back to factory defaults?"),
            "Reset",
            "Cancel");
        if (!confirmed) return;

        AppServices.Current.Settings.ResetToDefaults();
        AppServices.Current.Telemetry.SetEnabled(false);
        LoadSettingsToUi();

        StatusInfoBar.Severity = InfoBarSeverity.Informational;
        StatusInfoBar.Title = Loc.T("Defaults Restored");
        StatusInfoBar.Message = Loc.T("All settings have been reset to their default values.");
        StatusInfoBar.IsOpen = true;
    }

    private void GitHubButton_Click(object sender, RoutedEventArgs e)
    {
        OpenExternalUrl(GitHubUrl);
    }

    private async void AboutButton_Click(object sender, RoutedEventArgs e)
    {
        var activeTheme = (App.MainWindow?.Content as FrameworkElement)?.RequestedTheme ?? ElementTheme.Default;
        var dialog = new AboutDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = activeTheme,
            CornerRadius = new CornerRadius(8)
        };
        LocalizationService.Current.TranslateTree(dialog);
        await dialog.ShowAsync();
    }

    private async void CheckUpdatesButton_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdatesButton.IsEnabled = false;
        try
        {
            var result = await CDBurner10.Core.Utilities.UpdateCheckService.CheckForUpdatesAsync();
            var activeTheme = (App.MainWindow?.Content as FrameworkElement)?.RequestedTheme ?? ElementTheme.Default;

            if (result is null)
            {
                var errDialog = new ContentDialog
                {
                    Title = Loc.T("Update Check"),
                    Content = Loc.T("Could not reach GitHub Releases. Please check your internet connection and try again."),
                    CloseButtonText = Loc.T("Close"),
                    XamlRoot = XamlRoot,
                    RequestedTheme = activeTheme
                };
                await errDialog.ShowAsync();
                return;
            }

            if (result.IsUpdateAvailable)
            {
                AppServices.Current.TrackFeatureAction(TelemetryFeatureAction.UpdateCheckAvailable);
                App.MainWindow?.ShowUpdateBanner(result);

                bool isPortable = AppServices.Current.Settings.IsPortableMode;
                bool canDownloadPortable = isPortable && !string.IsNullOrWhiteSpace(result.PortableDownloadUrl);
                bool canAutoUpdateMsi = !isPortable && !string.IsNullOrWhiteSpace(result.InstallerDownloadUrl);
                string primaryText = canDownloadPortable
                    ? Loc.T("Download ZIP")
                    : canAutoUpdateMsi
                        ? Loc.T("Update Now")
                        : Loc.T("Download");

                var updateDialog = new ContentDialog
                {
                    Title = Loc.T("Update Available"),
                    Content = Loc.F("A new version of CDBurner10 is available: v{0} (installed: v{1}).", result.LatestVersion, result.CurrentVersion),
                    PrimaryButtonText = primaryText,
                    CloseButtonText = Loc.T("Later"),
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = XamlRoot,
                    RequestedTheme = activeTheme
                };
                if (await updateDialog.ShowAsync() == ContentDialogResult.Primary)
                {
                    if (canDownloadPortable && App.MainWindow is not null)
                    {
                        _ = App.MainWindow.StartPortableUpdateDownloadAsync(result);
                    }
                    else if (canAutoUpdateMsi && App.MainWindow is not null)
                    {
                        App.MainWindow.ShowUpdateBanner(result);
                    }
                    else
                    {
                        OpenExternalUrl(result.ReleaseUrl);
                    }
                }
            }
            else
            {
                var okDialog = new ContentDialog
                {
                    Title = Loc.T("Up to Date"),
                    Content = Loc.F("You are running the latest version of CDBurner10 (v{0}).", result.CurrentVersion),
                    CloseButtonText = Loc.T("Close"),
                    XamlRoot = XamlRoot,
                    RequestedTheme = activeTheme
                };
                await okDialog.ShowAsync();
            }
        }
        finally
        {
            CheckUpdatesButton.IsEnabled = true;
        }
    }

    private void TelemetryEnabledToggle_Toggled(object sender, RoutedEventArgs e)
    {
#if ENABLE_TELEMETRY
        if (_loading) return;
        bool enabled = TelemetryEnabledToggle.IsOn;
        AppServices.Current.Telemetry.SetEnabled(enabled);
        ResetAnonymousIdButton.IsEnabled = enabled;
        UpdateTelemetryStatusCaption();
#endif
    }

    private void ResetAnonymousIdButton_Click(object sender, RoutedEventArgs e)
    {
#if ENABLE_TELEMETRY
        if (!AppServices.Current.Settings.Current.TelemetryEnabled)
            return;

        AppServices.Current.Telemetry.ResetAnonymousId();
        UpdateTelemetryStatusCaption();

        StatusInfoBar.Severity = InfoBarSeverity.Success;
        StatusInfoBar.Title = Loc.T("Anonymous ID Reset");
        StatusInfoBar.Message = Loc.T("A new random anonymous telemetry ID has been generated.");
        StatusInfoBar.IsOpen = true;
#endif
    }

#if ENABLE_TELEMETRY
    private void UpdateTelemetryStatusCaption()
    {
        bool enabled = AppServices.Current.Settings.Current.TelemetryEnabled;
        TelemetryStatusCaption.Text = enabled
            ? Loc.T("Opted in (random anonymous ID active)")
            : Loc.T("Disabled (no telemetry sent or ID stored)");
    }
#endif

    internal static void OpenExternalUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private static string GetSelectedTag(ComboBox combo) =>
        (combo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? string.Empty;
}
