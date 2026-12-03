using System.Collections.ObjectModel;
using System.ComponentModel;
using CDBurner10.App.Converters;
using CDBurner10.App.Services;
using CDBurner10.App.ViewModels;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Dvd;
using CDBurner10.Core.Lan;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;

namespace CDBurner10.App.Views;

public sealed partial class LanControlPage : Page
{
    public ObservableCollection<LanPeerItemViewModel> PeerItems { get; } = [];

    private bool _isLaunching;

    public LanControlPage()
    {
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Required;
        Loaded += LanControlPage_Loaded;
        Unloaded += LanControlPage_Unloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is string opTag && !string.IsNullOrWhiteSpace(opTag))
        {
            for (int i = 0; i < OperationTypeComboBox.Items.Count; i++)
            {
                if (OperationTypeComboBox.Items[i] is ComboBoxItem item &&
                    string.Equals(item.Tag as string, opTag, StringComparison.OrdinalIgnoreCase))
                {
                    OperationTypeComboBox.SelectedIndex = i;
                    UpdateOperationPanels();
                    break;
                }
            }
        }
    }

    private void LanControlPage_Loaded(object sender, RoutedEventArgs e)
    {
        var lan = AppServices.Current.Lan;
        lan.PeersChanged += OnLanPeersChanged;
        lan.ServiceStateChanged += OnLanServiceStateChanged;
        AppServices.Current.DrivesRefreshed += OnLocalDrivesRefreshed;
        LocalizationService.Current.LanguageChanged += OnLanguageChanged;

        LoadSettingsIntoUi();
        PopulateLocalDrives();
        RefreshPeerList();
        UpdateOperationPanels();
        UpdateDataCompilationSummary();
        UpdateAgentStatusUi();
    }

    private void LanControlPage_Unloaded(object sender, RoutedEventArgs e)
    {
        var lan = AppServices.Current.Lan;
        lan.PeersChanged -= OnLanPeersChanged;
        lan.ServiceStateChanged -= OnLanServiceStateChanged;
        AppServices.Current.DrivesRefreshed -= OnLocalDrivesRefreshed;
        LocalizationService.Current.LanguageChanged -= OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            UpdateAgentStatusUi();
            RefreshPeerList();
            UpdateDataCompilationSummary();
            UpdateIsoInfo();
        });
    }

    private void OnLanPeersChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(RefreshPeerList);
    }

    private void OnLanServiceStateChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(UpdateAgentStatusUi);
    }

    private void OnLocalDrivesRefreshed(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            PopulateLocalDrives();
            RefreshPeerList();
        });
    }

    private void LoadSettingsIntoUi()
    {
        var s = AppServices.Current.Settings.Current;
        var lan = AppServices.Current.Lan;

        LanEnabledToggle.IsOn = s.LanEnabled;
        AllowRemoteOpsToggle.IsOn = s.LanAllowRemoteOperations;
        RestrictPrivateSubnetsToggle.IsOn = s.LanRestrictToPrivateSubnets;
        RequireTrustedPeerToggle.IsOn = s.LanRequireTrustedPeer;
        DisplayNameBox.Text = string.IsNullOrWhiteSpace(s.LanDisplayName) ? Environment.MachineName : s.LanDisplayName;
        TcpPortBox.Value = Math.Clamp(s.LanTcpPort, 1024, 65535);
        DiscoveryPortBox.Value = Math.Clamp(s.LanDiscoveryPort, 1024, 65535);
        MaxUploadGbBox.Value = Math.Clamp(s.LanMaxUploadSizeGb, 1, 200);
        CopyOutputFolderBox.Text = s.LanCopyOutputDirectory;

        string savedPass = lan.GetSavedPassphrase();
        if (string.IsNullOrEmpty(ClusterPassphraseBox.Password) && !string.IsNullOrEmpty(savedPass))
            ClusterPassphraseBox.Password = savedPass;

        LocalFingerprintText.Text = LanSecurity.FormatFullFingerprint(lan.LocalCertFingerprint);

        if (string.IsNullOrWhiteSpace(IsoPathBox.Text) &&
            !string.IsNullOrWhiteSpace(s.LastUsedIsoPath) &&
            File.Exists(s.LastUsedIsoPath))
        {
            IsoPathBox.Text = s.LastUsedIsoPath;
            UpdateIsoInfo();
        }
    }

    private void UpdateAgentStatusUi()
    {
        var lan = AppServices.Current.Lan;
        var s = AppServices.Current.Settings.Current;

        if (!s.LanEnabled)
        {
            AgentStatusBadgeText.Text = Loc.T("LAN Disabled");
        }
        else if (!lan.HasClusterPassphrase)
        {
            AgentStatusBadgeText.Text = Loc.T("Passphrase Required");
        }
        else if (lan.IsServerRunning)
        {
            AgentStatusBadgeText.Text = s.LanAllowRemoteOperations
                ? Loc.F("Online • TLS :{0} (Accepting Ops)", lan.ListeningPort)
                : Loc.F("Online • TLS :{0} (Controller Only)", lan.ListeningPort);
        }
        else
        {
            AgentStatusBadgeText.Text = Loc.T("Discovery Active");
        }

        ScanLanButton.IsEnabled = lan.IsDiscoveryRunning;

        int activeOps = lan.Batches.Sum(b => b.ActiveCount);
        ProgressWindowButtonText.Text = activeOps > 0
            ? Loc.F("Progress Window ({0} active)", activeOps)
            : Loc.T("Progress Window");
    }

    private void PopulateLocalDrives()
    {
        var drives = AppServices.Current.Drives;
        var prev = MasterSourceDriveComboBox.SelectedItem as DriveModel ?? AppServices.Current.SelectedDrive;
        MasterSourceDriveComboBox.ItemsSource = null;
        MasterSourceDriveComboBox.ItemsSource = drives;
        MasterSourceDriveComboBox.DisplayMemberPath = nameof(DriveModel.DisplayName);
        MasterSourceDriveComboBox.SelectedItem = drives.FirstOrDefault(d => d.Letter == prev?.Letter) ?? drives.FirstOrDefault();
    }

    private void RefreshPeerList()
    {
        if (NoPeersHintText is null || PeerCountSubtitle is null || StartBatchButton is null || StartBatchButtonText is null)
            return;

        var lan = AppServices.Current.Lan;
        bool includeLocal = IncludeLocalPcCheckBox.IsChecked == true;

        var existingSelection = PeerItems.ToDictionary(p => p.PeerId, p => p.IsSelected, StringComparer.OrdinalIgnoreCase);
        var existingDriveChoice = PeerItems.ToDictionary(p => p.PeerId, p => p.SelectedDrive?.Letter, StringComparer.OrdinalIgnoreCase);

        var targetModels = new List<LanPeerInfo>();
        if (includeLocal)
        {
            var localDrives = AppServices.Current.Drives.Select(d => new LanDriveSummary(
                d.Index,
                d.Letter,
                d.DisplayName,
                d.IsWriter,
                AppServices.Current.SelectedDrive?.Letter == d.Letter && AppServices.Current.SelectedDriveDiscInfo.HasDisc,
                AppServices.Current.SelectedDrive?.Letter == d.Letter ? AppServices.Current.SelectedDriveDiscInfo.DiscTypeDescription : "",
                AppServices.Current.SelectedDrive?.Letter == d.Letter ? AppServices.Current.SelectedDriveDiscInfo.DiscLabel : "",
                AppServices.Current.SelectedDrive?.Letter == d.Letter && AppServices.Current.SelectedDriveDiscInfo.IsBlank,
                AppServices.Current.SelectedDrive?.Letter == d.Letter && AppServices.Current.SelectedDriveDiscInfo.IsErasable,
                AppServices.Current.SelectedDrive?.Letter == d.Letter ? AppServices.Current.SelectedDriveDiscInfo.FreeSizeBytes : 0,
                AppServices.Current.SelectedDrive?.Letter == d.Letter ? AppServices.Current.SelectedDriveDiscInfo.TotalSizeBytes : 0,
                d.SupportedWriteSpeeds)).ToList();

            targetModels.Add(lan.CreateLocalPeerInfo(localDrives));
        }

        targetModels.AddRange(lan.Peers);

        // Remove items no longer present
        var activeIds = targetModels.Select(m => m.PeerId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int i = PeerItems.Count - 1; i >= 0; i--)
        {
            if (!activeIds.Contains(PeerItems[i].PeerId))
            {
                PeerItems[i].PropertyChanged -= PeerItem_PropertyChanged;
                PeerItems.RemoveAt(i);
            }
        }

        // Update existing or add new items while preserving selection & drive choice
        for (int i = 0; i < targetModels.Count; i++)
        {
            var model = targetModels[i];
            var existing = PeerItems.FirstOrDefault(p => p.PeerId.Equals(model.PeerId, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.UpdateFromModel(model);
                if (existingDriveChoice.TryGetValue(model.PeerId, out var prevLetter) && !string.IsNullOrWhiteSpace(prevLetter))
                {
                    var match = existing.Drives.FirstOrDefault(d => d.Letter.Equals(prevLetter, StringComparison.OrdinalIgnoreCase));
                    if (match is not null) existing.SelectedDrive = match;
                }
            }
            else
            {
                bool selected = existingSelection.TryGetValue(model.PeerId, out bool prevSel) ? prevSel : true;
                var vm = new LanPeerItemViewModel(model, initiallySelected: selected);
                vm.PropertyChanged += PeerItem_PropertyChanged;
                if (i <= PeerItems.Count)
                    PeerItems.Insert(i, vm);
                else
                    PeerItems.Add(vm);
            }
        }

        NoPeersHintText.Visibility = PeerItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSelectedPeerSummary();
    }

    private void PeerItem_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LanPeerItemViewModel.IsSelected))
            UpdateSelectedPeerSummary();
    }

    private void UpdateSelectedPeerSummary()
    {
        int total = PeerItems.Count;
        int selected = PeerItems.Count(p => p.IsSelected);
        PeerCountSubtitle.Text = Loc.F("{0} of {1} machine(s) selected", selected, total);
        StartBatchButtonText.Text = selected > 0
            ? Loc.F("Start on {0} Selected Peer(s)", selected)
            : Loc.T("Start on Selected Peers");
        StartBatchButton.IsEnabled = !_isLaunching && selected > 0;
    }

    private void UpdateDataCompilationSummary()
    {
        var comp = AppServices.Current.ActiveDataCompilation;
        int files = comp.DataBurner.FileCount;
        int folders = comp.DataBurner.FolderCount;
        long bytes = comp.DataBurner.TotalSizeBytes;
        DataCompilationSummaryText.Text = files > 0
            ? Loc.F("Label: '{0}' • {1} file(s), {2} folder(s) • {3}", comp.Name, files, folders, FormatHelper.FormatBytes(bytes))
            : Loc.T("No files in Active Data Compilation. Add files on the Data Disc page first.");
    }

    private string GetSelectedOperationTag() =>
        (OperationTypeComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "burn-iso";

    private void UpdateOperationPanels()
    {
        if (IsoSourcePanel is null) return;

        string tag = GetSelectedOperationTag();
        IsoSourcePanel.Visibility = tag == "burn-iso" ? Visibility.Visible : Visibility.Collapsed;
        DataCompilationPanel.Visibility = tag == "burn-data" ? Visibility.Visible : Visibility.Collapsed;
        MasterCopySourcePanel.Visibility = tag == "copy-master" ? Visibility.Visible : Visibility.Collapsed;
        CopyReadOptionsPanel.Visibility = tag is "copy-master" or "copy-to-iso" or "copy-disc-to-disc"
            ? Visibility.Visible
            : Visibility.Collapsed;
        CopyPrefixBox.Visibility = tag == "copy-to-iso" ? Visibility.Visible : Visibility.Collapsed;
        BurnOptionsPanel.Visibility = tag is "burn-iso" or "burn-data" or "copy-master" or "copy-disc-to-disc"
            ? Visibility.Visible
            : Visibility.Collapsed;
        EraseOptionsPanel.Visibility = tag == "erase" ? Visibility.Visible : Visibility.Collapsed;
        DvdToMp4OptionsPanel.Visibility = tag == "dvd-to-mp4" ? Visibility.Visible : Visibility.Collapsed;

        if (tag == "burn-data")
            UpdateDataCompilationSummary();
    }

    private void OperationTypeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateOperationPanels();
    }

    private void RevealPassphraseCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        ClusterPassphraseBox.PasswordRevealMode = RevealPassphraseCheckBox.IsChecked == true
            ? PasswordRevealMode.Visible
            : PasswordRevealMode.Hidden;
    }

    private void GenerateCodeButton_Click(object sender, RoutedEventArgs e)
    {
        string code = LanSecurity.GeneratePairingCode();
        ClusterPassphraseBox.Password = code;
        RevealPassphraseCheckBox.IsChecked = true;
        ClusterPassphraseBox.PasswordRevealMode = PasswordRevealMode.Visible;
        CopyTextToClipboard(code);
        ShowStatus(InfoBarSeverity.Informational,
            Loc.T("Secure Pairing Code Generated"),
            Loc.T("A 120-bit pairing code was generated and copied to the clipboard. Paste the exact same code on your other LAN PCs and click 'Save & Apply'."));
    }

    private void CopyCodeButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ClusterPassphraseBox.Password))
        {
            ShowStatus(InfoBarSeverity.Warning,
                Loc.T("No Passphrase Entered"),
                Loc.T("Enter a cluster passphrase or click 'Generate Code' first."));
            return;
        }
        CopyTextToClipboard(ClusterPassphraseBox.Password);
        ShowStatus(InfoBarSeverity.Success, Loc.T("Copied"), Loc.T("Cluster passphrase copied to clipboard."));
    }

    private void CopyFingerprintButton_Click(object sender, RoutedEventArgs e)
    {
        CopyTextToClipboard(LocalFingerprintText.Text);
        ShowStatus(InfoBarSeverity.Success, Loc.T("Copied"), Loc.T("TLS certificate SHA-256 fingerprint copied to clipboard."));
    }

    private async void BrowseCopyOutputFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = await FilePickerHelper.PickFolderAsync();
        if (!string.IsNullOrWhiteSpace(folder))
            CopyOutputFolderBox.Text = folder;
    }

    private void ApplySettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var s = AppServices.Current.Settings.Current;
        var lan = AppServices.Current.Lan;

        bool enableLan = LanEnabledToggle.IsOn;
        string pass = ClusterPassphraseBox.Password?.Trim() ?? string.Empty;

        if (enableLan && !string.IsNullOrEmpty(pass) && pass.Length < LanSecurity.MinPassphraseLength)
        {
            ShowStatus(InfoBarSeverity.Error,
                Loc.T("Passphrase Too Short"),
                Loc.F("The LAN cluster passphrase must be at least {0} characters long.", LanSecurity.MinPassphraseLength));
            return;
        }

        if (enableLan && string.IsNullOrEmpty(pass) && !lan.HasClusterPassphrase)
        {
            ShowStatus(InfoBarSeverity.Warning,
                Loc.T("Cluster Passphrase Required"),
                Loc.T("Enter a shared passphrase or click 'Generate Code' to secure LAN connections."));
            return;
        }

        s.LanEnabled = enableLan;
        s.LanAllowRemoteOperations = AllowRemoteOpsToggle.IsOn;
        s.LanRestrictToPrivateSubnets = RestrictPrivateSubnetsToggle.IsOn;
        s.LanRequireTrustedPeer = RequireTrustedPeerToggle.IsOn;
        s.LanDisplayName = DisplayNameBox.Text?.Trim() ?? string.Empty;
        s.LanTcpPort = Math.Clamp((int)TcpPortBox.Value, 1024, 65535);
        s.LanDiscoveryPort = Math.Clamp((int)DiscoveryPortBox.Value, 1024, 65535);
        s.LanMaxUploadSizeGb = Math.Clamp((int)MaxUploadGbBox.Value, 1, 200);
        s.LanCopyOutputDirectory = CopyOutputFolderBox.Text?.Trim() ?? string.Empty;

        try
        {
            if (!string.IsNullOrEmpty(pass))
            {
                lan.SetClusterPassphrase(pass, saveSettings: false);
            }

            AppServices.Current.Settings.Save();
            lan.ApplySettingsAndRestart();
            UpdateAgentStatusUi();
            RefreshPeerList();

            if (s.LanEnabled)
            {
                ShowStatus(InfoBarSeverity.Success,
                    Loc.T("LAN Agent Active"),
                    Loc.F("Listening on TLS port {0} and discovering peers on UDP port {1}.", lan.ListeningPort, s.LanDiscoveryPort));
            }
            else
            {
                ShowStatus(InfoBarSeverity.Informational,
                    Loc.T("LAN Disabled"),
                    Loc.T("LAN discovery and remote agent have been stopped."));
            }
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, Loc.T("Failed to Apply LAN Settings"), ex.Message);
        }
    }

    private async void ScanLanButton_Click(object sender, RoutedEventArgs e)
    {
        if (!AppServices.Current.Lan.IsDiscoveryRunning)
        {
            ShowStatus(InfoBarSeverity.Warning,
                Loc.T("LAN Not Enabled"),
                Loc.T("Enable LAN networking and click 'Save & Apply' first."));
            return;
        }

        await AppServices.Current.Lan.ScanLanAsync();
        ShowStatus(InfoBarSeverity.Informational,
            Loc.T("Scanning LAN"),
            Loc.T("Sent discovery probe across local network interfaces."));
    }

    private void OpenProgressWindowButton_Click(object sender, RoutedEventArgs e)
    {
        AppServices.Current.ShowLanProgressWindow(null);
    }

    private void IncludeLocalPcCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        RefreshPeerList();
    }

    private void SelectAllPeersButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (var p in PeerItems) p.IsSelected = true;
        UpdateSelectedPeerSummary();
    }

    private void SelectNonePeersButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (var p in PeerItems) p.IsSelected = false;
        UpdateSelectedPeerSummary();
    }

    private async void RefreshAllDrivesButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshAllDrivesButton.IsEnabled = false;
        try
        {
            await AppServices.Current.RefreshDrivesAsync();
            await AppServices.Current.Lan.QueryAllPeersStatusAsync();
            RefreshPeerList();
            ShowStatus(InfoBarSeverity.Success,
                Loc.T("Drives Queried"),
                Loc.T("Updated optical drive & media status for reachable LAN peers."));
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Warning, Loc.T("Drive Query Incomplete"), ex.Message);
        }
        finally
        {
            RefreshAllDrivesButton.IsEnabled = true;
        }
    }

    private async void AddManualPeerButton_Click(object sender, RoutedEventArgs e)
    {
        var hostBox = new TextBox
        {
            Header = Loc.T("IP Address or Hostname"),
            PlaceholderText = Loc.T("e.g. 192.168.1.50")
        };
        var portBox = new NumberBox
        {
            Header = Loc.T("TLS TCP Port"),
            Minimum = 1024,
            Maximum = 65535,
            Value = LanConstants.DefaultTcpPort,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact
        };
        var labelBox = new TextBox
        {
            Header = Loc.T("Label (optional)"),
            PlaceholderText = Loc.T("e.g. Burner Station 2")
        };

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(hostBox);
        panel.Children.Add(portBox);
        panel.Children.Add(labelBox);

        var activeTheme = (App.MainWindow?.Content as FrameworkElement)?.RequestedTheme ?? ElementTheme.Default;
        var dlg = new ContentDialog
        {
            Title = Loc.T("Add LAN Peer Manually"),
            Content = panel,
            PrimaryButtonText = Loc.T("Add"),
            CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = activeTheme
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary)
            return;

        try
        {
            var peer = AppServices.Current.Lan.AddManualPeer(
                hostBox.Text,
                Math.Clamp((int)portBox.Value, 1024, 65535),
                labelBox.Text);
            RefreshPeerList();
            ShowStatus(InfoBarSeverity.Success,
                Loc.T("Peer Added"),
                Loc.F("Added manual peer '{0}' ({1}).", peer.DisplayName, peer.Endpoint));
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, Loc.T("Invalid Peer"), ex.Message);
        }
    }

    private void PeerDriveComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox combo && combo.Tag is string peerId)
        {
            var vm = PeerItems.FirstOrDefault(p => p.PeerId.Equals(peerId, StringComparison.OrdinalIgnoreCase));
            if (vm is not null && combo.SelectedItem is LanDriveSummary drive)
                vm.SelectedDrive = drive;
        }
    }

    private async void QueryPeerDrivesButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string peerId) return;
        var vm = PeerItems.FirstOrDefault(p => p.PeerId.Equals(peerId, StringComparison.OrdinalIgnoreCase));
        if (vm is null) return;

        btn.IsEnabled = false;
        try
        {
            var updated = await AppServices.Current.Lan.QueryPeerStatusAsync(vm.Model);
            vm.UpdateFromModel(updated);
            ShowStatus(InfoBarSeverity.Success,
                Loc.T("Peer Verified"),
                Loc.F("Connected securely to '{0}' • {1} drive(s) found.", updated.DisplayName, updated.Drives?.Count ?? 0));
        }
        catch (LanCertificateMismatchException ex)
        {
            ShowStatus(InfoBarSeverity.Error, Loc.T("TLS Certificate Mismatch"), ex.Message);
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, Loc.T("Peer Query Failed"), ex.Message);
        }
        finally
        {
            btn.IsEnabled = true;
        }
    }

    private async void TrustPeerButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string peerId) return;
        var vm = PeerItems.FirstOrDefault(p => p.PeerId.Equals(peerId, StringComparison.OrdinalIgnoreCase));
        if (vm is null) return;

        if (vm.TrustState == LanPeerTrustState.FingerprintMismatch)
        {
            bool confirmed = await AppServices.Current.Dialogs.ConfirmAsync(
                XamlRoot,
                Loc.T("Confirm Certificate Key Change"),
                Loc.F("Peer '{0}' presented a NEW TLS certificate fingerprint:\n\n{1}\n\nOnly re-trust if you reinstalled CDBurner10 or regenerated keys on that machine.",
                    vm.DisplayName, LanSecurity.FormatFullFingerprint(vm.CertFingerprint)),
                Loc.T("Re-Trust Peer"),
                Loc.T("Cancel"));
            if (!confirmed) return;
        }

        AppServices.Current.Lan.TrustPeer(vm.Model);
        RefreshPeerList();
        ShowStatus(InfoBarSeverity.Success,
            Loc.T("Peer Trusted"),
            Loc.F("Pinned TLS certificate for '{0}'.", vm.DisplayName));
    }

    private void RemoveManualPeerButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string peerId)
        {
            AppServices.Current.Lan.RemoveManualPeer(peerId);
            RefreshPeerList();
        }
    }

    private async void BrowseIsoButton_Click(object sender, RoutedEventArgs e)
    {
        var path = await FilePickerHelper.PickSingleFileAsync([".iso"]);
        if (!string.IsNullOrWhiteSpace(path))
        {
            IsoPathBox.Text = path;
            UpdateIsoInfo();
        }
    }

    private void IsoPathBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateIsoInfo();

    private void UpdateIsoInfo()
    {
        string path = IsoPathBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            IsoInfoText.Visibility = Visibility.Collapsed;
            return;
        }

        var fi = new FileInfo(path);
        IsoInfoText.Text = Loc.F("ISO size: {0} ({1:N0} bytes)", FormatHelper.FormatBytes(fi.Length), fi.Length);
        IsoInfoText.Visibility = Visibility.Visible;
    }

    private void OpenDataDiscPageButton_Click(object sender, RoutedEventArgs e)
    {
        AppServices.Current.NavigateTo("data");
    }

    private async void RefreshLocalDrivesButton_Click(object sender, RoutedEventArgs e)
    {
        await AppServices.Current.RefreshDrivesAsync();
        PopulateLocalDrives();
    }

    private int GetSelectedWriteSpeedKBps()
    {
        string tag = (WriteSpeedComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "0";
        return int.TryParse(tag, out int kbps) ? kbps : 0;
    }

    private WriteMode GetSelectedWriteMode()
    {
        string tag = (WriteModeComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "Auto";
        return tag switch
        {
            "TAO" => WriteMode.TAO,
            "SAO" => WriteMode.SAO,
            "DAO96" => WriteMode.DAO96,
            _ => WriteMode.Auto
        };
    }

    private async void StartBatchButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isLaunching) return;

        var selectedPeers = PeerItems.Where(p => p.IsSelected).ToList();
        if (selectedPeers.Count == 0)
        {
            ShowStatus(InfoBarSeverity.Warning,
                Loc.T("No Peers Selected"),
                Loc.T("Select at least one machine to run the operation."));
            return;
        }

        bool hasRemote = selectedPeers.Any(p => !p.IsLocal);
        if (hasRemote && !AppServices.Current.Lan.HasClusterPassphrase)
        {
            ShowStatus(InfoBarSeverity.Error,
                Loc.T("Cluster Passphrase Missing"),
                Loc.T("Configure a shared LAN Cluster Passphrase in 'LAN Security & Agent Settings' and click 'Save & Apply' first."));
            return;
        }

        string tag = GetSelectedOperationTag();
        var targets = selectedPeers
            .Select(p => new LanTargetPeerSpec(p.Model, p.SelectedDrive?.Letter))
            .ToList();

        _isLaunching = true;
        UpdateSelectedPeerSummary();

        try
        {
            LanBatchOperationSpec? spec = null;

            switch (tag)
            {
                case "burn-iso":
                {
                    string isoPath = IsoPathBox.Text?.Trim() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(isoPath) || !File.Exists(isoPath))
                    {
                        ShowStatus(InfoBarSeverity.Error,
                            Loc.T("ISO File Missing"),
                            Loc.T("Select an existing .iso image file to burn."));
                        return;
                    }

                    spec = new LanBatchOperationSpec
                    {
                        OperationType = LanOperationType.BurnIso,
                        Title = Loc.F("Burn ISO: {0}", Path.GetFileName(isoPath)),
                        Targets = targets,
                        LocalIsoFilePath = isoPath,
                        WriteSpeedKBps = GetSelectedWriteSpeedKBps(),
                        WriteMode = GetSelectedWriteMode(),
                        FinalizeDisc = FinalizeCheckBox.IsChecked == true,
                        VerifyData = VerifyCheckBox.IsChecked == true,
                        TestBurn = TestBurnCheckBox.IsChecked == true,
                        EjectAfterBurn = EjectAfterBurnCheckBox.IsChecked == true,
                        Copies = Math.Max(1, (int)CopiesBox.Value)
                    };
                    break;
                }

                case "burn-data":
                {
                    var comp = AppServices.Current.ActiveDataCompilation;
                    if (comp.DataBurner.FileCount == 0 && comp.DataBurner.FolderCount == 0)
                    {
                        ShowStatus(InfoBarSeverity.Warning,
                            Loc.T("Empty Data Compilation"),
                            Loc.T("Add files on the Data Disc page before distributing a Data Compilation over LAN."));
                        return;
                    }

                    string tempIso = AppServices.Current.Settings.GetTempFileName(".iso");
                    ShowStatus(InfoBarSeverity.Informational,
                        Loc.T("Building Compilation ISO"),
                        Loc.F("Building temporary ISO for '{0}' before distributing to {1} peer(s)...", comp.Name, targets.Count));

                    await comp.DataBurner.SaveIsoAsync(tempIso, comp.Name);

                    spec = new LanBatchOperationSpec
                    {
                        OperationType = LanOperationType.BurnIso,
                        Title = Loc.F("Burn Data Compilation: {0}", comp.Name),
                        Targets = targets,
                        LocalIsoFilePath = tempIso,
                        DeleteLocalIsoOnCompletion = true,
                        WriteSpeedKBps = GetSelectedWriteSpeedKBps(),
                        WriteMode = GetSelectedWriteMode(),
                        FinalizeDisc = FinalizeCheckBox.IsChecked == true,
                        VerifyData = VerifyCheckBox.IsChecked == true,
                        TestBurn = TestBurnCheckBox.IsChecked == true,
                        EjectAfterBurn = EjectAfterBurnCheckBox.IsChecked == true,
                        Copies = Math.Max(1, (int)CopiesBox.Value)
                    };
                    break;
                }

                case "copy-master":
                {
                    var masterDrive = MasterSourceDriveComboBox.SelectedItem as DriveModel;
                    if (masterDrive is null)
                    {
                        ShowStatus(InfoBarSeverity.Error,
                            Loc.T("No Master Source Drive"),
                            Loc.T("Select an optical drive on this PC containing the master disc to duplicate."));
                        return;
                    }

                    // Prevent burning to the exact same local drive holding the master disc
                    bool localSameDriveConflict = targets.Any(t =>
                        t.Peer.IsLocal &&
                        (string.IsNullOrWhiteSpace(t.TargetDriveLetter) ||
                         t.TargetDriveLetter.Equals(masterDrive.Letter, StringComparison.OrdinalIgnoreCase)) &&
                        AppServices.Current.Drives.Count <= 1);
                    if (localSameDriveConflict)
                    {
                        ShowStatus(InfoBarSeverity.Warning,
                            Loc.T("Master Drive Conflict"),
                            Loc.F("Uncheck 'Include This PC' (or select a second local writer) because {0} holds the master source disc.", masterDrive.DisplayName));
                        return;
                    }

                    spec = new LanBatchOperationSpec
                    {
                        OperationType = LanOperationType.BurnIso,
                        Title = Loc.F("Copy Master Disc ({0}:) to {1} Peer(s)", masterDrive.Letter, targets.Count),
                        Targets = targets,
                        LocalMasterSourceDriveLetter = masterDrive.Letter,
                        DeleteLocalIsoOnCompletion = true,
                        WriteSpeedKBps = GetSelectedWriteSpeedKBps(),
                        WriteMode = GetSelectedWriteMode(),
                        FinalizeDisc = FinalizeCheckBox.IsChecked == true,
                        VerifyData = VerifyCheckBox.IsChecked == true,
                        TestBurn = TestBurnCheckBox.IsChecked == true,
                        EjectAfterBurn = EjectAfterBurnCheckBox.IsChecked == true,
                        Copies = Math.Max(1, (int)CopiesBox.Value),
                        IgnoreBadBlocks = CopyIgnoreBadBlocksCheckBox.IsChecked == true,
                        DisableHardwareErrorCorrection = CopyDisableHwEcCheckBox.IsChecked == true,
                        ReadRetries = Math.Clamp((int)CopyReadRetriesBox.Value, 0, 20),
                        DecryptCss = CopyDecryptCssCheckBox.IsChecked == true,
                        EjectAfterCopy = CopyEjectSourceCheckBox.IsChecked == true
                    };
                    break;
                }

                case "copy-to-iso":
                {
                    spec = new LanBatchOperationSpec
                    {
                        OperationType = LanOperationType.CopyDiscToImage,
                        Title = Loc.F("Copy Disc to ISO ({0} Peer(s))", targets.Count),
                        Targets = targets,
                        CopyOutputNamePrefix = CopyPrefixBox.Text?.Trim(),
                        IgnoreBadBlocks = CopyIgnoreBadBlocksCheckBox.IsChecked == true,
                        DisableHardwareErrorCorrection = CopyDisableHwEcCheckBox.IsChecked == true,
                        ReadRetries = Math.Clamp((int)CopyReadRetriesBox.Value, 0, 20),
                        DecryptCss = CopyDecryptCssCheckBox.IsChecked == true,
                        EjectAfterCopy = CopyEjectSourceCheckBox.IsChecked == true
                    };
                    break;
                }

                case "copy-disc-to-disc":
                {
                    spec = new LanBatchOperationSpec
                    {
                        OperationType = LanOperationType.CopyDiscToDisc,
                        Title = Loc.F("Copy Disc-to-Disc ({0} Peer(s))", targets.Count),
                        Targets = targets,
                        WriteSpeedKBps = GetSelectedWriteSpeedKBps(),
                        WriteMode = GetSelectedWriteMode(),
                        FinalizeDisc = FinalizeCheckBox.IsChecked == true,
                        VerifyData = VerifyCheckBox.IsChecked == true,
                        TestBurn = TestBurnCheckBox.IsChecked == true,
                        EjectAfterBurn = EjectAfterBurnCheckBox.IsChecked == true,
                        Copies = Math.Max(1, (int)CopiesBox.Value),
                        IgnoreBadBlocks = CopyIgnoreBadBlocksCheckBox.IsChecked == true,
                        DisableHardwareErrorCorrection = CopyDisableHwEcCheckBox.IsChecked == true,
                        ReadRetries = Math.Clamp((int)CopyReadRetriesBox.Value, 0, 20),
                        DecryptCss = CopyDecryptCssCheckBox.IsChecked == true,
                        EjectAfterCopy = CopyEjectSourceCheckBox.IsChecked == true
                    };
                    break;
                }

                case "dvd-to-mp4":
                {
                    var encoderTag = (DvdEncoderComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "Auto";
                    var aspectTag = (DvdAspectComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "Auto";
                    var presetTag = (DvdPresetComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "medium";

                    spec = new LanBatchOperationSpec
                    {
                        OperationType = LanOperationType.DvdToMp4,
                        Title = Loc.F("DVD to MP4 ({0} Peer(s))", targets.Count),
                        Targets = targets,
                        CopyOutputNamePrefix = DvdOutputPrefixBox.Text?.Trim(),
                        EjectAfterCopy = DvdEjectCheckBox.IsChecked == true,
                        DvdTitleNumber = 0, // Auto-select main feature title on each DVD
                        DvdCrf = Math.Clamp((int)DvdCrfBox.Value, 14, 32),
                        DvdPreset = LanSecurity.SanitizeFfmpegPreset(presetTag),
                        DvdEncoder = encoderTag.Equals("Software", StringComparison.OrdinalIgnoreCase)
                            ? DvdVideoEncoder.Software
                            : DvdVideoEncoder.Auto,
                        DvdAspectRatio = aspectTag switch
                        {
                            "16x9" => DvdMp4AspectRatio.Widescreen16x9,
                            "4x3" => DvdMp4AspectRatio.Standard4x3,
                            _ => DvdMp4AspectRatio.Auto
                        },
                        DvdDeinterlace = DvdDeinterlaceCheckBox.IsChecked == true,
                        DvdStereoDownmix = DvdStereoDownmixCheckBox.IsChecked == true,
                        DvdIncludeFirstSubtitle = DvdIncludeSubtitleCheckBox.IsChecked == true,
                        DvdSubtitleOutputMode = DvdSubtitleOutputMode.BurnIn
                    };
                    break;
                }

                case "erase":
                {
                    bool fullErase = EraseMethodRadio.SelectedIndex == 1;
                    string methodLabel = fullErase ? Loc.T("Secure / Full Erase") : Loc.T("Fast Erase");
                    bool confirmed = await AppServices.Current.Dialogs.ConfirmAsync(
                        XamlRoot,
                        Loc.T("Confirm LAN Erase Disc"),
                        Loc.F("This will permanently erase the rewritable discs on ALL {0} selected machine(s).\n\nMethod: {1}", targets.Count, methodLabel),
                        Loc.T("Erase All"),
                        Loc.T("Cancel"));
                    if (!confirmed) return;

                    spec = new LanBatchOperationSpec
                    {
                        OperationType = LanOperationType.EraseDisc,
                        Title = fullErase ? Loc.T("Full Erase Discs (LAN)") : Loc.T("Fast Erase Discs (LAN)"),
                        Targets = targets,
                        FullErase = fullErase,
                        EjectAfterErase = EjectAfterEraseCheckBox.IsChecked == true
                    };
                    break;
                }

                case "eject":
                {
                    spec = new LanBatchOperationSpec
                    {
                        OperationType = LanOperationType.EjectTray,
                        Title = Loc.F("Eject Trays ({0} Peer(s))", targets.Count),
                        Targets = targets
                    };
                    break;
                }

                case "load":
                {
                    spec = new LanBatchOperationSpec
                    {
                        OperationType = LanOperationType.LoadTray,
                        Title = Loc.F("Load / Close Trays ({0} Peer(s))", targets.Count),
                        Targets = targets
                    };
                    break;
                }
            }

            if (spec is null) return;

            var batch = AppServices.Current.Lan.StartBatchOperation(spec);
            AppServices.Current.ShowLanProgressWindow(batch);
            UpdateAgentStatusUi();
            ShowStatus(InfoBarSeverity.Success,
                Loc.T("Batch Operation Started"),
                Loc.F("Started '{0}' across {1} machine(s). Monitor all progress bars in the LAN Progress window.", spec.Title, targets.Count));
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, Loc.T("Could Not Start LAN Operation"), ex.Message);
        }
        finally
        {
            _isLaunching = false;
            UpdateSelectedPeerSummary();
        }
    }

    private static void CopyTextToClipboard(string text)
    {
        var dp = new DataPackage();
        dp.SetText(text ?? string.Empty);
        Clipboard.SetContent(dp);
    }

    private void ShowStatus(InfoBarSeverity severity, string title, string message)
    {
        StatusInfoBar.Severity = severity;
        StatusInfoBar.Title = title;
        StatusInfoBar.Message = message;
        StatusInfoBar.IsOpen = true;
    }
}
