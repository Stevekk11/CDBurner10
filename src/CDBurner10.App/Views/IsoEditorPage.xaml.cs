using System.Diagnostics;
using CDBurner10.App.Controls;
using CDBurner10.App.Services;
using CDBurner10.App.ViewModels;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Telemetry;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace CDBurner10.App.Views;

public sealed partial class IsoEditorPage : Page
{
    public IsoEditorViewModel ViewModel { get; } = new();

    private DiscFolderNode? _editingTreeNode;
    private DiscListItem? _editingListItem;
    private DiscFolderNode? _pendingClickRenameTreeNode;
    private DiscListItem? _pendingClickRenameListItem;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _clickRenameTimer;
    private Action? _scheduledRenameAction;
    private bool _isFinishingRename;
    private bool _isBusy;

    public IsoEditorPage()
    {
        InitializeComponent();
        var savedPath = AppServices.Current.Settings.Current.DataExplorerPath;
        if (!string.IsNullOrWhiteSpace(savedPath) && Directory.Exists(savedPath))
            FileBrowser.NavigateTo(savedPath);
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ViewModel.RefreshAll();
        SyncTreeSelection();
        MultiBootWarningBar.IsOpen = ViewModel.Session.HasMultipleBootEntries;

        if (e.Parameter is string isoPath && File.Exists(isoPath))
        {
            await OpenIsoPathAsync(isoPath);
        }
    }

    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        SaveButton.IsEnabled = !busy;
        SaveAsButton.IsEnabled = !busy;
        SaveAsMenuButton.IsEnabled = !busy;
        OpenIsoButton.IsEnabled = !busy;
        NewIsoButton.IsEnabled = !busy;
        ExtractButton.IsEnabled = !busy && ViewModel.HasSelection;
    }

    private void SyncTreeSelection()
    {
        var node = ViewModel.FindFolderNode(ViewModel.CurrentFolder)
                   ?? ViewModel.FolderTreeRoots.FirstOrDefault();
        if (node is not null && !ReferenceEquals(IsoFolderTree.SelectedItem, node))
            IsoFolderTree.SelectedItem = node;
    }

    private void CancelScheduledClickRename()
    {
        _clickRenameTimer?.Stop();
        _scheduledRenameAction = null;
        _pendingClickRenameTreeNode = null;
        _pendingClickRenameListItem = null;
    }

    private void ScheduleClickRename(Action action)
    {
        CancelScheduledClickRename();
        if (_clickRenameTimer is null)
        {
            _clickRenameTimer = DispatcherQueue.CreateTimer();
            _clickRenameTimer.Interval = InlineRenameHelper.ClickRenameDelay;
            _clickRenameTimer.IsRepeating = false;
            _clickRenameTimer.Tick += (_, _) =>
            {
                var pending = _scheduledRenameAction;
                _scheduledRenameAction = null;
                pending?.Invoke();
            };
        }

        _scheduledRenameAction = action;
        _clickRenameTimer.Start();
    }

    private void CancelActiveInlineRename()
    {
        if (_editingTreeNode is not null)
        {
            _editingTreeNode.IsEditing = false;
            _editingTreeNode = null;
        }
        if (_editingListItem is not null)
        {
            _editingListItem.IsEditing = false;
            _editingListItem = null;
        }
    }

    private void BeginRootVolumeRename()
    {
        if (_isBusy) return;
        var rootNode = ViewModel.FolderTreeRoots.FirstOrDefault();
        if (rootNode is null) return;

        if (!ReferenceEquals(ViewModel.CurrentFolder, rootNode.Folder))
            ViewModel.SelectFolder(rootNode.Folder);
        SyncTreeSelection();
        BeginTreeNodeRename(rootNode);
    }

    private void BeginTreeNodeRename(DiscFolderNode node)
    {
        if (_isBusy) return;
        CancelScheduledClickRename();
        CancelActiveInlineRename();

        node.EditingName = node.IsRoot ? ViewModel.DiscLabel : node.Name;
        node.IsEditing = true;
        _editingTreeNode = node;

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!ReferenceEquals(_editingTreeNode, node) || !node.IsEditing)
                return;
            IsoFolderTree.UpdateLayout();
            var tb = InlineRenameHelper.FindRenameTextBox(IsoFolderTree, node);
            if (tb is not null)
                InlineRenameHelper.FocusAndSelect(tb, selectFileStemOnly: false);
        });
    }

    private void BeginListItemRename(DiscListItem item)
    {
        if (_isBusy) return;
        CancelScheduledClickRename();
        CancelActiveInlineRename();

        item.EditingName = item.Name;
        item.IsEditing = true;
        _editingListItem = item;

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!ReferenceEquals(_editingListItem, item) || !item.IsEditing)
                return;
            IsoItemsListView.UpdateLayout();
            var tb = InlineRenameHelper.FindRenameTextBox(IsoItemsListView, item);
            if (tb is not null)
                InlineRenameHelper.FocusAndSelect(tb, selectFileStemOnly: !item.IsFolder);
        });
    }

    private async void CommitTreeNodeRename(DiscFolderNode node)
    {
        if (_isFinishingRename || !node.IsEditing)
            return;

        _isFinishingRename = true;
        string newName = node.EditingName;
        node.IsEditing = false;
        if (ReferenceEquals(_editingTreeNode, node))
            _editingTreeNode = null;

        try
        {
            if (string.IsNullOrWhiteSpace(newName))
                return;

            if (node.IsRoot)
                ViewModel.RenameVolumeLabel(newName);
            else
                ViewModel.RenameItem(node.Folder, newName);

            SyncTreeSelection();
        }
        catch (Exception ex)
        {
            if (XamlRoot is not null)
                await AppServices.Current.Dialogs.ShowMessageAsync(XamlRoot, Loc.T("Rename Failed"), ex.Message);
        }
        finally
        {
            _isFinishingRename = false;
        }
    }

    private async void CommitListItemRename(DiscListItem item)
    {
        if (_isFinishingRename || !item.IsEditing)
            return;

        _isFinishingRename = true;
        string newName = item.EditingName;
        var targetVirtualItem = item.Item;
        item.IsEditing = false;
        if (ReferenceEquals(_editingListItem, item))
            _editingListItem = null;

        try
        {
            if (string.IsNullOrWhiteSpace(newName))
                return;

            ViewModel.RenameItem(targetVirtualItem, newName);
            SyncTreeSelection();
            var refreshed = ViewModel.CurrentFolderItems.FirstOrDefault(i => ReferenceEquals(i.Item, targetVirtualItem));
            if (refreshed is not null)
                IsoItemsListView.SelectedItem = refreshed;
        }
        catch (Exception ex)
        {
            if (XamlRoot is not null)
                await AppServices.Current.Dialogs.ShowMessageAsync(XamlRoot, Loc.T("Rename Failed"), ex.Message);
        }
        finally
        {
            _isFinishingRename = false;
        }
    }

    private async Task<bool> ConfirmDiscardIfDirtyAsync()
    {
        if (!ViewModel.Session.IsDirty)
            return true;

        return await AppServices.Current.Dialogs.ConfirmAsync(
            XamlRoot,
            Loc.T("Unsaved Changes"),
            Loc.T("Discard unsaved changes to the current ISO image?"),
            Loc.T("Discard"));
    }

    private async Task OpenIsoPathAsync(string isoPath)
    {
        if (_isBusy)
            return;
        if (!await ConfirmDiscardIfDirtyAsync())
            return;

        CancelScheduledClickRename();
        CancelActiveInlineRename();
        SetBusy(true);
        try
        {
            WorkProgressBar.IsIndeterminate = true;
            WorkProgressBar.Visibility = Visibility.Visible;
            await ViewModel.OpenIsoAsync(isoPath);
            SyncTreeSelection();
            MultiBootWarningBar.IsOpen = ViewModel.Session.HasMultipleBootEntries;
            ShowStatus(InfoBarSeverity.Success, Loc.T("ISO Opened"), Loc.F("Opened '{0}'.", Path.GetFileName(isoPath)));
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, Loc.T("Open ISO Failed"), ex.Message);
        }
        finally
        {
            SetBusy(false);
            WorkProgressBar.IsIndeterminate = false;
            WorkProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowStatus(InfoBarSeverity severity, string title, string message)
    {
        StatusInfoBar.Severity = severity;
        StatusInfoBar.Title = title;
        StatusInfoBar.Message = message;
        StatusInfoBar.IsOpen = true;
    }

    private async Task AddPathsAndReportErrorsAsync(IReadOnlyList<string> paths)
    {
        var errors = ViewModel.AddPaths(paths);
        SyncTreeSelection();
        if (errors.Count > 0 && XamlRoot is not null)
            await AppServices.Current.Dialogs.ShowFileAddErrorsDialogAsync(XamlRoot, errors);
    }

    private async void FileBrowser_ItemsAddRequested(object? sender, IReadOnlyList<string> paths) =>
        await AddPathsAndReportErrorsAsync(paths);

    private void HeaderDiscLabel_Tapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
        BeginRootVolumeRename();
    }

    private void TreeNodeName_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed)
            return;

        if ((sender as FrameworkElement)?.DataContext is not DiscFolderNode node || node.IsEditing)
            return;

        if (ReferenceEquals(node.Folder, ViewModel.CurrentFolder))
        {
            _pendingClickRenameTreeNode = node;
        }
        else
        {
            _pendingClickRenameTreeNode = null;
            CancelScheduledClickRename();
        }
    }

    private void TreeNodeName_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is DiscFolderNode node &&
            ReferenceEquals(_pendingClickRenameTreeNode, node))
        {
            _pendingClickRenameTreeNode = null;
            ScheduleClickRename(() => BeginTreeNodeRename(node));
        }
    }

    private void TreeNodeRenameBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is not TextBox { Tag: DiscFolderNode node })
            return;

        InlineRenameHelper.HandleInlineTextBoxKeyDown(
            e,
            () => CommitTreeNodeRename(node),
            CancelActiveInlineRename);
    }

    private void TreeNodeRenameBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox { Tag: DiscFolderNode node })
            CommitTreeNodeRename(node);
    }

    private void ListItemName_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed)
            return;

        if ((sender as FrameworkElement)?.DataContext is not DiscListItem item || item.IsEditing)
            return;

        bool alreadySoleSelection = IsoItemsListView.SelectedItems.Count == 1 &&
                                    ReferenceEquals(IsoItemsListView.SelectedItem, item);
        if (alreadySoleSelection)
        {
            _pendingClickRenameListItem = item;
        }
        else
        {
            _pendingClickRenameListItem = null;
            CancelScheduledClickRename();
        }
    }

    private void ListItemName_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is DiscListItem item &&
            ReferenceEquals(_pendingClickRenameListItem, item))
        {
            _pendingClickRenameListItem = null;
            ScheduleClickRename(() => BeginListItemRename(item));
        }
    }

    private void ListItemRenameBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is not TextBox { Tag: DiscListItem item })
            return;

        InlineRenameHelper.HandleInlineTextBoxKeyDown(
            e,
            () => CommitListItemRename(item),
            CancelActiveInlineRename);
    }

    private void ListItemRenameBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox { Tag: DiscListItem item })
            CommitListItemRename(item);
    }

    private void InlineRenameBox_Tapped(object sender, TappedRoutedEventArgs e) => e.Handled = true;
    private void InlineRenameBox_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => e.Handled = true;
    private void InlineRenameBox_PointerPressed(object sender, PointerRoutedEventArgs e) => e.Handled = true;

    private void IsoFolderTree_ItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        if (args.InvokedItem is not DiscFolderNode node || node.IsEditing)
            return;

        if (!ReferenceEquals(node.Folder, ViewModel.CurrentFolder))
        {
            CancelScheduledClickRename();
            CancelActiveInlineRename();
            ViewModel.SelectFolder(node.Folder);
        }
    }

    private void IsoFolderTree_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        CancelScheduledClickRename();
    }

    private void IsoFolderTree_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_editingTreeNode is not null || _editingListItem is not null)
            return;

        if (e.Key == VirtualKey.F2)
        {
            var node = IsoFolderTree.SelectedItem as DiscFolderNode
                       ?? ViewModel.FindFolderNode(ViewModel.CurrentFolder)
                       ?? ViewModel.FolderTreeRoots.FirstOrDefault();
            if (node is not null)
            {
                e.Handled = true;
                BeginTreeNodeRename(node);
            }
        }
    }

    private void IsoFolderTreeItem_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not DiscFolderNode node || node.IsEditing)
            return;

        e.Handled = true;
        CancelScheduledClickRename();
        CancelActiveInlineRename();
        ViewModel.SelectFolder(node.Folder);
        SyncTreeSelection();

        var flyout = new MenuFlyout();
        if (node.IsRoot)
        {
            var renameVolItem = new MenuFlyoutItem
            {
                Text = Loc.T("Rename Volume Label"),
                Icon = new FontIcon { Glyph = "\uE8AC" }
            };
            renameVolItem.Click += (_, _) => BeginTreeNodeRename(node);
            flyout.Items.Add(renameVolItem);

            var metadataItem = new MenuFlyoutItem
            {
                Text = Loc.T("Disc Label & Metadata..."),
                Icon = new FontIcon { Glyph = "\uE8EC" }
            };
            metadataItem.Click += DiscLabel_Click;
            flyout.Items.Add(metadataItem);

            flyout.Items.Add(new MenuFlyoutSeparator());

            var newFolderItem = new MenuFlyoutItem
            {
                Text = Loc.T("New Folder"),
                Icon = new FontIcon { Glyph = "\uE8B7" }
            };
            newFolderItem.Click += async (_, _) => await CreateFolderInAsync(node.Folder);
            flyout.Items.Add(newFolderItem);
        }
        else
        {
            var renameItem = new MenuFlyoutItem
            {
                Text = Loc.T("Rename"),
                Icon = new FontIcon { Glyph = "\uE8AC" }
            };
            renameItem.Click += (_, _) => BeginTreeNodeRename(node);
            flyout.Items.Add(renameItem);

            var newFolderItem = new MenuFlyoutItem
            {
                Text = Loc.T("New Folder"),
                Icon = new FontIcon { Glyph = "\uE8B7" }
            };
            newFolderItem.Click += async (_, _) => await CreateFolderInAsync(node.Folder);
            flyout.Items.Add(newFolderItem);

            var removeItem = new MenuFlyoutItem
            {
                Text = Loc.T("Remove"),
                Icon = new FontIcon { Glyph = "\uE74D" }
            };
            removeItem.Click += (_, _) =>
            {
                ViewModel.RemoveItems([node.Folder]);
                SyncTreeSelection();
            };
            flyout.Items.Add(removeItem);

            flyout.Items.Add(new MenuFlyoutSeparator());

            var propsItem = new MenuFlyoutItem
            {
                Text = Loc.T("Item Properties..."),
                Icon = new FontIcon { Glyph = "\uE946" }
            };
            propsItem.Click += async (_, _) =>
            {
                if (await AppServices.Current.Dialogs.ShowItemPropertiesDialogAsync(XamlRoot, node.Folder))
                {
                    ViewModel.Session.MarkDirty();
                    ViewModel.RefreshAll();
                    SyncTreeSelection();
                }
            };
            flyout.Items.Add(propsItem);
        }

        flyout.ShowAt(element, e.GetPosition(element));
    }

    private void IsoItemsListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsoItemsListView.SelectedItems.Count != 1 ||
            !ReferenceEquals(IsoItemsListView.SelectedItem, _pendingClickRenameListItem))
        {
            _pendingClickRenameListItem = null;
        }

        ViewModel.HasSelection = IsoItemsListView.SelectedItems.Count > 0;
        ViewModel.HasSingleSelection = IsoItemsListView.SelectedItems.Count == 1;
        ExtractButton.IsEnabled = !_isBusy && ViewModel.HasSelection;
    }

    private void IsoItemsListView_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        CancelScheduledClickRename();
        if (IsoItemsListView.SelectedItem is DiscListItem listItem && !listItem.IsEditing && listItem.Item is VirtualFolder folder)
        {
            CancelActiveInlineRename();
            ViewModel.SelectFolder(folder);
            SyncTreeSelection();
        }
    }

    private void IsoItemsListView_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_editingListItem is not null || _editingTreeNode is not null)
            return;

        if (e.Key == VirtualKey.F2 && IsoItemsListView.SelectedItems.Count == 1 && IsoItemsListView.SelectedItem is DiscListItem item)
        {
            e.Handled = true;
            BeginListItemRename(item);
        }
        else if (e.Key == VirtualKey.Delete && IsoItemsListView.SelectedItems.Count > 0)
        {
            e.Handled = true;
            RemoveSelected_Click(sender, e);
        }
    }

    private void IsoLayout_DragOver(object sender, DragEventArgs e)
    {
        if (FileBrowserControl.CanAcceptDrop(e.DataView))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = Loc.T("Add to ISO Image");
            e.DragUIOverride.IsCaptionVisible = true;
        }
    }

    private async void IsoLayout_Drop(object sender, DragEventArgs e)
    {
        if (!FileBrowserControl.CanAcceptDrop(e.DataView)) return;

        List<string> paths;
        var deferral = e.GetDeferral();
        try
        {
            paths = await FileBrowserControl.ExtractDroppedPathsAsync(e.DataView);
        }
        finally
        {
            deferral.Complete();
        }

        if (paths.Count > 0)
            await AddPathsAndReportErrorsAsync(paths);
    }

    private async void OpenIso_Click(object sender, RoutedEventArgs e)
    {
        var path = await FilePickerHelper.PickSingleFileAsync([".iso"]);
        if (!string.IsNullOrEmpty(path))
            await OpenIsoPathAsync(path);
    }

    private async void NewIso_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
            return;
        if (!await ConfirmDiscardIfDirtyAsync())
            return;

        CancelScheduledClickRename();
        CancelActiveInlineRename();
        ViewModel.NewBlank();
        SyncTreeSelection();
        MultiBootWarningBar.IsOpen = false;
        StatusInfoBar.IsOpen = false;
    }

    private async void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var files = await FilePickerHelper.PickFilesAsync(["*"]);
        if (files.Count > 0)
            await AddPathsAndReportErrorsAsync(files);
    }

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var folder = await FilePickerHelper.PickFolderAsync();
        if (!string.IsNullOrEmpty(folder))
            await AddPathsAndReportErrorsAsync([folder]);
    }

    private async void NewFolder_Click(object sender, RoutedEventArgs e) =>
        await CreateFolderInAsync(ViewModel.CurrentFolder);

    private async Task CreateFolderInAsync(VirtualFolder parent)
    {
        var name = await AppServices.Current.Dialogs.PromptTextAsync(
            XamlRoot, Loc.T("New Folder"), Loc.T("Folder name"), Loc.T("New Folder"));
        if (string.IsNullOrWhiteSpace(name)) return;

        try
        {
            ViewModel.CreateNewFolder(parent, name);
            SyncTreeSelection();
        }
        catch (Exception ex)
        {
            await AppServices.Current.Dialogs.ShowMessageAsync(XamlRoot, Loc.T("New Folder Failed"), ex.Message);
        }
    }

    private void RemoveSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = IsoItemsListView.SelectedItems.OfType<DiscListItem>().Select(i => i.Item).ToList();
        if (selected.Count > 0)
        {
            ViewModel.RemoveItems(selected);
            SyncTreeSelection();
        }
    }

    private void RenameSelected_Click(object sender, RoutedEventArgs e)
    {
        if (IsoItemsListView.SelectedItems.Count == 1 && IsoItemsListView.SelectedItem is DiscListItem selected)
        {
            BeginListItemRename(selected);
            return;
        }

        if (IsoItemsListView.SelectedItems.Count == 0)
        {
            var treeNode = IsoFolderTree.SelectedItem as DiscFolderNode
                           ?? ViewModel.FindFolderNode(ViewModel.CurrentFolder)
                           ?? ViewModel.FolderTreeRoots.FirstOrDefault();
            if (treeNode is not null)
                BeginTreeNodeRename(treeNode);
        }
    }

    private async void ExtractSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var selected = IsoItemsListView.SelectedItems.OfType<DiscListItem>().Select(i => i.Item).ToList();
        if (selected.Count == 0) return;

        SetBusy(true);
        try
        {
            if (selected.Count == 1 && selected[0] is VirtualFile singleFile)
            {
                var ext = Path.GetExtension(singleFile.Name);
                var filters = new Dictionary<string, IList<string>>
                {
                    [Loc.T("All Files")] = string.IsNullOrEmpty(ext) ? ["*"] : [ext, "*"]
                };
                var dest = await FilePickerHelper.PickSaveFileAsync(Path.GetFileNameWithoutExtension(singleFile.Name), filters);
                if (string.IsNullOrWhiteSpace(dest)) return;

                WorkProgressBar.Visibility = Visibility.Visible;
                WorkProgressBar.Value = 0;
                var progress = new Progress<double>(pct => WorkProgressBar.Value = pct);
                await ViewModel.Session.ExtractFileAsync(singleFile, dest, progress);
                ShowStatus(InfoBarSeverity.Success, Loc.T("Extract Complete"), Loc.F("Extracted '{0}'.", singleFile.Name));
            }
            else
            {
                var destFolder = await FilePickerHelper.PickFolderAsync();
                if (string.IsNullOrWhiteSpace(destFolder)) return;

                WorkProgressBar.Visibility = Visibility.Visible;
                WorkProgressBar.Value = 0;
                foreach (var item in selected)
                {
                    var progress = new Progress<double>(pct => WorkProgressBar.Value = pct);
                    if (item is VirtualFile vf)
                        await ViewModel.Session.ExtractFileAsync(vf, Path.Combine(destFolder, vf.Name), progress);
                    else if (item is VirtualFolder vd)
                        await ViewModel.Session.ExtractFolderAsync(vd, Path.Combine(destFolder, vd.Name), progress);
                }
                ShowStatus(InfoBarSeverity.Success, Loc.T("Extract Complete"), Loc.F("Extracted {0} item(s) to '{1}'.", selected.Count, destFolder));
            }
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, Loc.T("Extract Failed"), ex.Message);
        }
        finally
        {
            SetBusy(false);
            WorkProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private async void SaveIso_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(ViewModel.Session.SourceIsoPath))
            await SaveToPathAsync(ViewModel.Session.SourceIsoPath);
        else
            await SaveAsAsync();
    }

    private async void SaveAsIso_Click(object sender, RoutedEventArgs e) =>
        await SaveAsAsync();

    private async Task SaveAsAsync()
    {
        var path = await FilePickerHelper.PickSaveFileAsync(
            ViewModel.DiscLabel,
            new Dictionary<string, IList<string>> { [Loc.T("ISO Disc Image")] = [".iso"] });
        if (string.IsNullOrWhiteSpace(path)) return;
        await SaveToPathAsync(path);
    }

    private async Task SaveToPathAsync(string outputPath)
    {
        if (_isBusy)
            return;

        CancelScheduledClickRename();
        CancelActiveInlineRename();

        if (ViewModel.Session.HasMultipleBootEntries)
        {
            bool proceed = await AppServices.Current.Dialogs.ConfirmAsync(
                XamlRoot,
                Loc.T("Multiple Boot Entries Detected"),
                Loc.F(
                    "This ISO has {0} El Torito boot entries. Saving will preserve only the primary boot entry. Continue saving?",
                    ViewModel.Session.BootCatalog!.BootableCount),
                Loc.T("Save Anyway"));
            if (!proceed) return;
        }

        SetBusy(true);
        WorkProgressBar.Visibility = Visibility.Visible;
        WorkProgressBar.Value = 0;

        using var op = AppServices.Current.Operations.Begin(
            Loc.T("ISO Editor"),
            Loc.F("Saving ISO image to '{0}'...", Path.GetFileName(outputPath)));
        var progress = new Progress<BurnProgress>(p =>
        {
            WorkProgressBar.Value = p.Percent;
            op.Report(p);
        });
        var fileSystem = TelemetryMappers.MapFileSystem(ViewModel.Burner.FileSystemType);
        var sw = Stopwatch.StartNew();

        try
        {
            await ViewModel.SaveAsync(outputPath, progress);
            SyncTreeSelection();
            MultiBootWarningBar.IsOpen = ViewModel.Session.HasMultipleBootEntries;
            op.Complete(Loc.F("Saved '{0}'.", Path.GetFileName(outputPath)));
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.EditIso,
                TelemetryOutcome.Succeeded,
                TelemetryMediaCategory.ImageFile,
                fileSystem,
                durationSeconds: (int)sw.Elapsed.TotalSeconds);
            ShowStatus(InfoBarSeverity.Success, Loc.T("ISO Saved"), Loc.F("Saved ISO image to '{0}'.", outputPath));
        }
        catch (OperationCanceledException)
        {
            op.Cancel();
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.EditIso,
                TelemetryOutcome.Cancelled,
                TelemetryMediaCategory.ImageFile,
                fileSystem,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                errorCategory: TelemetryErrorCategory.Cancelled);
        }
        catch (Exception ex)
        {
            op.Fail(ex.Message);
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.EditIso,
                TelemetryOutcome.Failed,
                TelemetryMediaCategory.ImageFile,
                fileSystem,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                errorCategory: TelemetryMappers.MapExceptionToErrorCategory(ex));
            ShowStatus(InfoBarSeverity.Error, Loc.T("Save ISO Failed"), ex.Message);
        }
        finally
        {
            SetBusy(false);
            WorkProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private async void FileSystem_Click(object sender, RoutedEventArgs e)
    {
        if (await AppServices.Current.Dialogs.ShowFileSystemDialogAsync(XamlRoot, ViewModel.Burner))
        {
            ViewModel.Session.MarkDirty();
            ViewModel.RefreshAll();
            SyncTreeSelection();
        }
    }

    private async void BootRecord_Click(object sender, RoutedEventArgs e)
    {
        if (await AppServices.Current.Dialogs.ShowIsoBootRecordDialogAsync(XamlRoot, ViewModel.Session))
        {
            ViewModel.RefreshAll();
            SyncTreeSelection();
        }
    }

    private async void DiscLabel_Click(object sender, RoutedEventArgs e)
    {
        if (await AppServices.Current.Dialogs.ShowDiscLabelDialogAsync(XamlRoot, ViewModel.Burner))
        {
            ViewModel.Session.MarkDirty();
            ViewModel.RefreshAll();
            SyncTreeSelection();
        }
    }

    private async void ItemProperties_Click(object sender, RoutedEventArgs e)
    {
        if (IsoItemsListView.SelectedItem is not DiscListItem selected) return;
        if (await AppServices.Current.Dialogs.ShowItemPropertiesDialogAsync(XamlRoot, selected.Item))
        {
            ViewModel.Session.MarkDirty();
            ViewModel.RefreshAll();
            SyncTreeSelection();
        }
    }

    private void BurnIso_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(ViewModel.Session.SourceIsoPath))
            AppServices.Current.NavigateTo("iso", ViewModel.Session.SourceIsoPath);
    }

    private void CreateDesktopShortcut_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string path = CDBurner10.Core.Utilities.DesktopShortcutHelper.CreateDesktopShortcutForTool("isoeditor", "ISO Editor");
            ShowStatus(InfoBarSeverity.Success, Loc.T("Desktop Shortcut Created"), Loc.F("Created '{0}' on your Desktop.", Path.GetFileName(path)));
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, Loc.T("Shortcut Failed"), ex.Message);
        }
    }
}
