using System.Diagnostics;
using CDBurner10.App.Controls;
using CDBurner10.App.Services;
using CDBurner10.App.ViewModels;
using CDBurner10.App.Views.Dialogs;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Lan;
using CDBurner10.Core.Telemetry;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using Windows.System;

namespace CDBurner10.App.Views;

public sealed partial class DataCompilationPage : Page
{
    public DataCompilationViewModel ViewModel { get; } = new();

    private DiscFolderNode? _editingTreeNode;
    private DiscListItem? _editingListItem;
    private DiscFolderNode? _pendingClickRenameTreeNode;
    private DiscListItem? _pendingClickRenameListItem;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _clickRenameTimer;
    private Action? _scheduledRenameAction;
    private bool _isFinishingRename;

    public DataCompilationPage()
    {
        InitializeComponent();
        ViewModel.TotalSizeChanged += (_, bytes) => CapacityBar.UsedBytes = bytes;
        CapacityBar.UsedBytes = ViewModel.Burner.TotalSizeBytes;

        var savedPath = AppServices.Current.Settings.Current.DataExplorerPath;
        if (!string.IsNullOrWhiteSpace(savedPath) && Directory.Exists(savedPath))
            FileBrowser.NavigateTo(savedPath);

        FileBrowser.CurrentPathChanged += (_, path) =>
        {
            AppServices.Current.Settings.Current.DataExplorerPath = path;
        };

        ApplyBrowserFilter();
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        AppServices.Current.ActiveCompilationMode = "Data";
        AppServices.Current.FilesDroppedForData += OnExternalFilesDropped;
        ViewModel.RefreshAll();
        SyncTreeSelection();

        if (e.Parameter is string filePath && File.Exists(filePath))
        {
            if (filePath.EndsWith(".dxp", StringComparison.OrdinalIgnoreCase))
            {
                var errors = ViewModel.LoadDxp(filePath);
                SyncTreeSelection();
                AppServices.Current.TrackFeatureAction(TelemetryFeatureAction.LegacyDxpImported);
                if (errors.Length > 0 && XamlRoot is not null)
                    await AppServices.Current.Dialogs.ShowFileAddErrorsDialogAsync(XamlRoot, errors);
            }
            else
            {
                await AddPathsAndReportErrorsAsync([filePath]);
            }
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        AppServices.Current.FilesDroppedForData -= OnExternalFilesDropped;
    }

    private void OnExternalFilesDropped(object? sender, IReadOnlyList<string> paths)
    {
        DispatcherQueue.TryEnqueue(async () => await AddPathsAndReportErrorsAsync(paths));
    }

    private void ApplyBrowserFilter()
    {
        if (ViewModel.FilterApplyToBrowser && !string.IsNullOrWhiteSpace(ViewModel.FilterPattern))
        {
            FileBrowser.FilterPattern = ViewModel.FilterPattern;
            FileBrowser.FilterInclude = ViewModel.FilterInclude;
        }
        else
        {
            FileBrowser.FilterPattern = string.Empty;
        }
    }

    private async Task AddPathsAndReportErrorsAsync(IReadOnlyList<string> paths)
    {
        var errors = ViewModel.AddPaths(paths);
        SyncTreeSelection();
        if (errors.Count > 0 && XamlRoot is not null)
            await AppServices.Current.Dialogs.ShowFileAddErrorsDialogAsync(XamlRoot, errors);
    }

    private async void FileBrowser_ItemsAddRequested(object? sender, IReadOnlyList<string> paths)
    {
        await AddPathsAndReportErrorsAsync(paths);
    }

    private void SyncTreeSelection()
    {
        var node = ViewModel.FindFolderNode(ViewModel.CurrentFolder)
                   ?? ViewModel.FolderTreeRoots.FirstOrDefault();
        if (node is not null && !ReferenceEquals(DiscFolderTree.SelectedItem, node))
            DiscFolderTree.SelectedItem = node;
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
        var rootNode = ViewModel.FolderTreeRoots.FirstOrDefault();
        if (rootNode is null) return;

        if (!ReferenceEquals(ViewModel.CurrentFolder, rootNode.Folder))
            ViewModel.SelectFolder(rootNode.Folder);
        SyncTreeSelection();
        BeginTreeNodeRename(rootNode);
    }

    private void BeginTreeNodeRename(DiscFolderNode node)
    {
        CancelScheduledClickRename();
        CancelActiveInlineRename();

        node.EditingName = node.IsRoot ? ViewModel.DiscLabel : node.Name;
        node.IsEditing = true;
        _editingTreeNode = node;

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!ReferenceEquals(_editingTreeNode, node) || !node.IsEditing)
                return;
            DiscFolderTree.UpdateLayout();
            var tb = InlineRenameHelper.FindRenameTextBox(DiscFolderTree, node);
            if (tb is not null)
                InlineRenameHelper.FocusAndSelect(tb, selectFileStemOnly: false);
        });
    }

    private void BeginListItemRename(DiscListItem item)
    {
        CancelScheduledClickRename();
        CancelActiveInlineRename();

        item.EditingName = item.Name;
        item.IsEditing = true;
        _editingListItem = item;

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!ReferenceEquals(_editingListItem, item) || !item.IsEditing)
                return;
            DiscItemsListView.UpdateLayout();
            var tb = InlineRenameHelper.FindRenameTextBox(DiscItemsListView, item);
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
                DiscItemsListView.SelectedItem = refreshed;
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

        bool alreadySoleSelection = DiscItemsListView.SelectedItems.Count == 1 &&
                                    ReferenceEquals(DiscItemsListView.SelectedItem, item);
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

    private void DiscFolderTree_ItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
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

    private void DiscFolderTree_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        CancelScheduledClickRename();
    }

    private void DiscFolderTree_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_editingTreeNode is not null || _editingListItem is not null)
            return;

        if (e.Key == VirtualKey.F2)
        {
            var node = DiscFolderTree.SelectedItem as DiscFolderNode
                       ?? ViewModel.FindFolderNode(ViewModel.CurrentFolder)
                       ?? ViewModel.FolderTreeRoots.FirstOrDefault();
            if (node is not null)
            {
                e.Handled = true;
                BeginTreeNodeRename(node);
            }
        }
    }

    private void DiscFolderTreeItem_RightTapped(object sender, RightTappedRoutedEventArgs e)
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
                    ViewModel.RefreshAll();
                    SyncTreeSelection();
                }
            };
            flyout.Items.Add(propsItem);
        }

        flyout.ShowAt(element, e.GetPosition(element));
    }

    private void DiscItemsListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DiscItemsListView.SelectedItems.Count != 1 ||
            !ReferenceEquals(DiscItemsListView.SelectedItem, _pendingClickRenameListItem))
        {
            _pendingClickRenameListItem = null;
        }

        ViewModel.HasSelection = DiscItemsListView.SelectedItems.Count > 0;
        ViewModel.HasSingleSelection = DiscItemsListView.SelectedItems.Count == 1;
    }

    private void DiscItemsListView_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        CancelScheduledClickRename();
        if (DiscItemsListView.SelectedItem is DiscListItem listItem && !listItem.IsEditing && listItem.Item is VirtualFolder folder)
        {
            CancelActiveInlineRename();
            ViewModel.SelectFolder(folder);
            SyncTreeSelection();
        }
    }

    private void DiscItemsListView_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_editingListItem is not null || _editingTreeNode is not null)
            return;

        if (e.Key == VirtualKey.F2 && DiscItemsListView.SelectedItems.Count == 1 && DiscItemsListView.SelectedItem is DiscListItem item)
        {
            e.Handled = true;
            BeginListItemRename(item);
        }
        else if (e.Key == VirtualKey.Delete && DiscItemsListView.SelectedItems.Count > 0)
        {
            e.Handled = true;
            RemoveSelected_Click(sender, e);
        }
    }

    private void DiscLayout_DragOver(object sender, DragEventArgs e)
    {
        if (FileBrowserControl.CanAcceptDrop(e.DataView))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Add to Data Disc";
            e.DragUIOverride.IsCaptionVisible = true;
        }
    }

    private async void DiscLayout_Drop(object sender, DragEventArgs e)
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
        var name = await AppServices.Current.Dialogs.PromptTextAsync(XamlRoot, Loc.T("New Folder"), Loc.T("Folder name"), Loc.T("New Folder"));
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
        var selected = DiscItemsListView.SelectedItems.OfType<DiscListItem>().Select(i => i.Item).ToList();
        if (selected.Count > 0)
        {
            ViewModel.RemoveItems(selected);
            SyncTreeSelection();
        }
    }

    private void RenameSelected_Click(object sender, RoutedEventArgs e)
    {
        if (DiscItemsListView.SelectedItems.Count == 1 && DiscItemsListView.SelectedItem is DiscListItem selected)
        {
            BeginListItemRename(selected);
            return;
        }

        if (DiscItemsListView.SelectedItems.Count == 0)
        {
            var treeNode = DiscFolderTree.SelectedItem as DiscFolderNode
                           ?? ViewModel.FindFolderNode(ViewModel.CurrentFolder)
                           ?? ViewModel.FolderTreeRoots.FirstOrDefault();
            if (treeNode is not null)
                BeginTreeNodeRename(treeNode);
        }
    }

    private async void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Burner.FileCount == 0 && ViewModel.Burner.FolderCount == 0) return;
        if (await AppServices.Current.Dialogs.ConfirmAsync(XamlRoot, Loc.T("Clear Compilation"), Loc.T("Remove all files and folders from this compilation?"), Loc.T("Clear")))
        {
            ViewModel.ClearCompilation();
            SyncTreeSelection();
        }
    }

    private async void OpenDxp_Click(object sender, RoutedEventArgs e)
    {
        var path = await FilePickerHelper.PickSingleFileAsync([".dxp"]);
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            var errors = ViewModel.LoadDxp(path);
            SyncTreeSelection();
            AppServices.Current.TrackFeatureAction(TelemetryFeatureAction.LegacyDxpImported);
            if (errors.Length > 0)
                await AppServices.Current.Dialogs.ShowFileAddErrorsDialogAsync(XamlRoot, errors);
        }
        catch (Exception ex)
        {
            await AppServices.Current.Dialogs.ShowMessageAsync(XamlRoot, Loc.T("Open Compilation Failed"), ex.Message);
        }
    }

    private async void SaveDxp_Click(object sender, RoutedEventArgs e)
    {
        var path = await FilePickerHelper.PickSaveFileAsync(
            ViewModel.DiscLabel,
            new Dictionary<string, IList<string>> { [Loc.T("CDBurnerXP Data Compilation")] = [".dxp"] });
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            ViewModel.SaveDxp(path);
        }
        catch (Exception ex)
        {
            await AppServices.Current.Dialogs.ShowMessageAsync(XamlRoot, Loc.T("Save Failed"), ex.Message);
        }
    }

    private async void SaveIso_Click(object sender, RoutedEventArgs e)
    {
        var path = await FilePickerHelper.PickSaveFileAsync(
            ViewModel.DiscLabel,
            new Dictionary<string, IList<string>> { [Loc.T("ISO Disc Image")] = [".iso"] });
        if (string.IsNullOrEmpty(path)) return;

        using var op = AppServices.Current.Operations.Begin(
            Loc.T("Save Data ISO"),
            Loc.F("Saving ISO image to '{0}'...", Path.GetFileName(path)));
        var progress = new Progress<BurnProgress>(p => op.Report(p));
        var fileSystem = TelemetryMappers.MapFileSystem(ViewModel.Burner.FileSystemType);
        var sw = Stopwatch.StartNew();

        try
        {
            await ViewModel.Burner.SaveIsoAsync(path, progress: progress);
            op.Complete(Loc.F("Created '{0}'.", Path.GetFileName(path)));
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.SaveDataIso,
                TelemetryOutcome.Succeeded,
                TelemetryMediaCategory.ImageFile,
                fileSystem,
                durationSeconds: (int)sw.Elapsed.TotalSeconds);
            await AppServices.Current.Dialogs.ShowMessageAsync(XamlRoot, Loc.T("ISO Saved"), Loc.F("ISO image created successfully:\n{0}", path));
        }
        catch (OperationCanceledException)
        {
            op.Cancel();
            AppServices.Current.TrackOperationCompleted(
                TelemetryOperation.SaveDataIso,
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
                TelemetryOperation.SaveDataIso,
                TelemetryOutcome.Failed,
                TelemetryMediaCategory.ImageFile,
                fileSystem,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                errorCategory: TelemetryMappers.MapExceptionToErrorCategory(ex));
            await AppServices.Current.Dialogs.ShowMessageAsync(XamlRoot, Loc.T("Save ISO Failed"), ex.Message);
        }
    }

    private async void ImportSession_Click(object sender, RoutedEventArgs e)
    {
        var trackNum = await AppServices.Current.Dialogs.ShowImportSessionDialogAsync(XamlRoot, AppServices.Current.SelectedDrive);
        if (trackNum is null || AppServices.Current.SelectedDrive is null) return;
        try
        {
            await Task.Run(() => ViewModel.Burner.ImportTrack(AppServices.Current.SelectedDrive, trackNum.Value));
            ViewModel.RefreshAll();
            SyncTreeSelection();
        }
        catch (Exception ex)
        {
            await AppServices.Current.Dialogs.ShowMessageAsync(XamlRoot, Loc.T("Import Session Failed"), ex.Message);
        }
    }

    private async void FileSystem_Click(object sender, RoutedEventArgs e)
    {
        if (await AppServices.Current.Dialogs.ShowFileSystemDialogAsync(XamlRoot, ViewModel.Burner))
        {
            ViewModel.RefreshAll();
            SyncTreeSelection();
        }
    }

    private async void BootOptions_Click(object sender, RoutedEventArgs e)
    {
        if (await AppServices.Current.Dialogs.ShowBootOptionsDialogAsync(XamlRoot, ViewModel.Burner))
        {
            ViewModel.RefreshAll();
            SyncTreeSelection();
        }
    }

    private async void DiscLabel_Click(object sender, RoutedEventArgs e)
    {
        if (await AppServices.Current.Dialogs.ShowDiscLabelDialogAsync(XamlRoot, ViewModel.Burner))
        {
            ViewModel.RefreshAll();
            SyncTreeSelection();
        }
    }

    private async void FileFilter_Click(object sender, RoutedEventArgs e)
    {
        var res = await AppServices.Current.Dialogs.ShowFileFilterDialogAsync(
            XamlRoot, ViewModel.FilterPattern, ViewModel.FilterInclude, ViewModel.FilterApplyToBrowser);
        if (res is null) return;

        ViewModel.FilterPattern = res.Pattern;
        ViewModel.FilterInclude = res.Include;
        ViewModel.FilterApplyToBrowser = res.ApplyToBrowser;

        var s = AppServices.Current.Settings.Current;
        s.DataFilePattern = res.Pattern;
        s.DataFilePatternInclude = res.Include;
        s.DataFilePatternShowInBrowser = res.ApplyToBrowser;
        AppServices.Current.Settings.Save();

        ApplyBrowserFilter();
    }

    private async void DiscSpanning_Click(object sender, RoutedEventArgs e)
    {
        await AppServices.Current.Dialogs.ShowDiscSpanningDialogAsync(XamlRoot, ViewModel.Compilation, AppServices.Current.SelectedDrive);
    }

    private async void ItemProperties_Click(object sender, RoutedEventArgs e)
    {
        if (DiscItemsListView.SelectedItem is not DiscListItem selected) return;
        if (await AppServices.Current.Dialogs.ShowItemPropertiesDialogAsync(XamlRoot, selected.Item))
        {
            ViewModel.RefreshAll();
            SyncTreeSelection();
        }
    }

    private async void BurnDisc_Click(object sender, RoutedEventArgs e)
    {
        bool askForSettings = AppServices.Current.Settings.Current.DataAskForSettings;
        bool autoStart = !askForSettings && AppServices.Current.SelectedDrive is not null;
        await AppServices.Current.Dialogs.ShowBurnDataDialogAsync(
            XamlRoot,
            ViewModel.Compilation,
            AppServices.Current.SelectedDrive,
            autoStart);
    }

    private async void BurnAcrossLan_Click(object sender, RoutedEventArgs e)
    {
        var comp = ViewModel.Compilation;
        if (comp.DataBurner.FileCount == 0 && comp.DataBurner.FolderCount == 0)
        {
            await AppServices.Current.Dialogs.ShowMessageAsync(
                XamlRoot,
                Loc.T("Empty Data Compilation"),
                Loc.T("Add files on the Data Disc page before distributing a Data Compilation over LAN."));
            return;
        }

        var picked = await LanPeerPickerDialog.ShowAsync(
            XamlRoot,
            Loc.T("Burn Data Compilation Across LAN"),
            Loc.F("Builds a temporary ISO from '{0}' ({1} file(s)) and distributes it to all selected LAN machines.", comp.Name, comp.DataBurner.FileCount));
        if (picked is null) return;

        try
        {
            var s = AppServices.Current.Settings.Current;
            var spec = new LanBatchOperationSpec
            {
                OperationType = LanOperationType.BurnIso,
                Title = Loc.F("Burn Data Compilation: {0}", comp.Name),
                Targets = picked.Targets,
                LocalIsoBuilder = (isoPath, progress, ct) =>
                    comp.DataBurner.SaveIsoAsync(isoPath, comp.Name, progress, ct),
                DeleteLocalIsoOnCompletion = true,
                WriteSpeedKBps = s.LastDataBurnSpeed,
                FinalizeDisc = s.DataBurnFinalize,
                VerifyData = s.DataBurnVerify,
                EjectAfterBurn = s.DataBurnEject,
                Copies = 1
            };

            var batch = AppServices.Current.Lan.StartBatchOperation(spec);
            AppServices.Current.ShowLanProgressWindow(batch);
        }
        catch (Exception ex)
        {
            await AppServices.Current.Dialogs.ShowMessageAsync(
                XamlRoot,
                Loc.T("Could Not Start LAN Operation"),
                ex.Message);
        }
    }
}
