using CDBurner10.App.Services;
using CDBurner10.Core.Lan;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CDBurner10.App.Views.Dialogs;

public sealed record LanPeerPickerResult(
    IReadOnlyList<LanTargetPeerSpec> Targets,
    int SelectedModeIndex,
    bool PullOutputToCoordinator = false);

/// <summary>
/// Reusable dialog for selecting target LAN machines directly from any sidebar tool
/// (Burn ISO, Data Disc, Copy Disc, Erase Disc, DVD to MP4).
/// </summary>
public static class LanPeerPickerDialog
{
    public static LanPeerInfo BuildLocalPeerInfo()
    {
        var services = AppServices.Current;
        var localDrives = services.Drives.Select(d => new LanDriveSummary(
            d.Index,
            d.Letter,
            d.DisplayName,
            d.IsWriter,
            services.SelectedDrive?.Letter == d.Letter && services.SelectedDriveDiscInfo.HasDisc,
            services.SelectedDrive?.Letter == d.Letter ? services.SelectedDriveDiscInfo.DiscTypeDescription : string.Empty,
            services.SelectedDrive?.Letter == d.Letter ? services.SelectedDriveDiscInfo.DiscLabel : string.Empty,
            services.SelectedDrive?.Letter == d.Letter && services.SelectedDriveDiscInfo.IsBlank,
            services.SelectedDrive?.Letter == d.Letter && services.SelectedDriveDiscInfo.IsErasable,
            services.SelectedDrive?.Letter == d.Letter ? services.SelectedDriveDiscInfo.FreeSizeBytes : 0,
            services.SelectedDrive?.Letter == d.Letter ? services.SelectedDriveDiscInfo.TotalSizeBytes : 0,
            d.SupportedWriteSpeeds)).ToList();

        return services.Lan.CreateLocalPeerInfo(localDrives);
    }

    public static async Task<LanPeerPickerResult?> ShowAsync(
        XamlRoot xamlRoot,
        string title,
        string summaryText,
        string? primaryButtonText = null,
        bool defaultIncludeLocal = true,
        IReadOnlyList<string>? modeChoices = null,
        int defaultModeIndex = 0,
        bool showPullOutputOption = false,
        bool defaultPullOutput = false)
    {
        var lan = AppServices.Current.Lan;
        var settings = AppServices.Current.Settings.Current;

        if (!settings.LanEnabled || !lan.HasClusterPassphrase)
        {
            var setupDialog = new ContentDialog
            {
                XamlRoot = xamlRoot,
                Title = Loc.T("LAN Control Not Configured"),
                Content = new TextBlock
                {
                    Text = Loc.T("Enable LAN networking and set a shared Cluster Passphrase in LAN Control before running operations across LAN machines."),
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = Loc.T("Open LAN Control"),
                CloseButtonText = Loc.T("Cancel"),
                DefaultButton = ContentDialogButton.Primary
            };

            if (await setupDialog.ShowAsync() == ContentDialogResult.Primary)
                AppServices.Current.NavigateTo("lan");

            return null;
        }

        var rootPanel = new StackPanel { Spacing = 12, MinWidth = 440 };

        if (!string.IsNullOrWhiteSpace(summaryText))
        {
            rootPanel.Children.Add(new TextBlock
            {
                Text = summaryText,
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.85
            });
        }

        RadioButtons? modeRadio = null;
        if (modeChoices is { Count: > 0 })
        {
            modeRadio = new RadioButtons
            {
                Header = Loc.T("LAN Operation Mode")
            };
            foreach (var choice in modeChoices)
                modeRadio.Items.Add(new RadioButton { Content = choice });
            modeRadio.SelectedIndex = Math.Clamp(defaultModeIndex, 0, modeChoices.Count - 1);
            rootPanel.Children.Add(modeRadio);
        }

        var includeLocalCheck = new CheckBox
        {
            Content = Loc.T("Include This PC"),
            IsChecked = defaultIncludeLocal
        };

        var scanButton = new Button
        {
            Content = Loc.T("Scan LAN")
        };

        var openLanButton = new Button
        {
            Content = Loc.T("LAN Settings...")
        };

        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10
        };
        toolbar.Children.Add(includeLocalCheck);
        toolbar.Children.Add(scanButton);
        toolbar.Children.Add(openLanButton);
        rootPanel.Children.Add(toolbar);

        var peersListPanel = new StackPanel { Spacing = 8 };
        var peerScroll = new ScrollViewer
        {
            MaxHeight = 240,
            Content = peersListPanel
        };
        rootPanel.Children.Add(peerScroll);

        var hintText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.75,
            Visibility = Visibility.Collapsed
        };
        rootPanel.Children.Add(hintText);

        CheckBox? pullOutputCheck = null;
        if (showPullOutputOption)
        {
            pullOutputCheck = new CheckBox
            {
                Content = Loc.T("Transfer output files back to this PC's LAN output folder (TLS + SHA-256)"),
                IsChecked = defaultPullOutput
            };
            rootPanel.Children.Add(pullOutputCheck);
        }

        var peerRows = new List<(LanPeerInfo Peer, CheckBox Check, ComboBox? DriveCombo)>();

        void RebuildPeerRows()
        {
            var prevChecked = peerRows.ToDictionary(r => r.Peer.PeerId, r => r.Check.IsChecked == true, StringComparer.OrdinalIgnoreCase);
            peerRows.Clear();
            peersListPanel.Children.Clear();

            var models = new List<LanPeerInfo>();
            if (includeLocalCheck.IsChecked == true)
                models.Add(BuildLocalPeerInfo());
            models.AddRange(lan.Peers);

            if (models.Count == 0)
            {
                hintText.Text = Loc.T("No LAN peers discovered yet. Click 'Scan LAN' or add peers in LAN Control.");
                hintText.Visibility = Visibility.Visible;
                return;
            }

            hintText.Visibility = Visibility.Collapsed;

            foreach (var peer in models)
            {
                var row = new Grid { ColumnSpacing = 10 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var cb = new CheckBox
                {
                    Content = peer.IsLocal
                        ? $"{peer.DisplayName} ({Loc.T("This PC")})"
                        : $"{peer.DisplayName} ({peer.Address}:{peer.TcpPort})",
                    IsChecked = prevChecked.TryGetValue(peer.PeerId, out bool wasChecked) ? wasChecked : true,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(cb, 0);
                row.Children.Add(cb);

                ComboBox? driveCombo = null;
                if (peer.Drives is { Count: > 0 })
                {
                    driveCombo = new ComboBox
                    {
                        Width = 170,
                        ItemsSource = peer.Drives,
                        DisplayMemberPath = nameof(LanDriveSummary.DisplayName),
                        SelectedIndex = 0
                    };
                    Grid.SetColumn(driveCombo, 1);
                    row.Children.Add(driveCombo);
                }

                peerRows.Add((peer, cb, driveCombo));
                peersListPanel.Children.Add(row);
            }
        }

        includeLocalCheck.Checked += (_, _) => RebuildPeerRows();
        includeLocalCheck.Unchecked += (_, _) => RebuildPeerRows();

        RebuildPeerRows();

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = title,
            Content = rootPanel,
            PrimaryButtonText = primaryButtonText ?? Loc.T("Start on Selected Peers"),
            CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };

        scanButton.Click += async (_, _) =>
        {
            scanButton.IsEnabled = false;
            try
            {
                await lan.ScanLanAsync();
                await lan.QueryAllPeersStatusAsync();
                RebuildPeerRows();
            }
            catch
            {
                // Ignore transient scan errors
            }
            finally
            {
                scanButton.IsEnabled = true;
            }
        };

        openLanButton.Click += (_, _) =>
        {
            dialog.Hide();
            AppServices.Current.NavigateTo("lan");
        };

        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary)
            return null;

        var selectedTargets = new List<LanTargetPeerSpec>();
        foreach (var (peer, check, driveCombo) in peerRows)
        {
            if (check.IsChecked != true) continue;
            var selectedDrive = driveCombo?.SelectedItem as LanDriveSummary;
            selectedTargets.Add(new LanTargetPeerSpec(peer, selectedDrive?.Letter));
        }

        if (selectedTargets.Count == 0)
            return null;

        return new LanPeerPickerResult(
            selectedTargets,
            modeRadio?.SelectedIndex ?? 0,
            pullOutputCheck?.IsChecked == true);
    }
}
