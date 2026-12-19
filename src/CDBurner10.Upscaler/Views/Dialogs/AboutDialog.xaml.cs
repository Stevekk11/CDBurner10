using CDBurner10.Core.Utilities;
using CDBurner10.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CDBurner10.Upscaler.Views.Dialogs;

public sealed partial class AboutDialog : ContentDialog
{
    public AboutDialog()
    {
        InitializeComponent();
        string ver = UpdateCheckService.FormatShortVersion(UpdateCheckService.GetCurrentVersion());
        VersionSubtitleText.Text = Loc.F("Version {0} (64-bit) • Open-Source AI & Shader Video Upscaler", ver);
    }

    private void GitHubButton_Click(object sender, RoutedEventArgs e)
    {
        SettingsPage.OpenExternalUrl(SettingsPage.GitHubUrl);
    }
}