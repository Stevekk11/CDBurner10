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

namespace CDBurner10.App.Views;

public sealed partial class IsoEditorPage : Page
{
    public IsoEditorViewModel ViewModel { get; } = new();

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
        MultiBootWarningBar.IsOpen = ViewModel.Session.HasMultipleBootEntries;

        if (e.Parameter is string isoPath && File.Exists(isoPath))
        {
            await OpenIsoPathAsync(isoPath);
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
        if (!await ConfirmDiscardIfDirtyAsync())
            return;

        try
        {
            WorkProgressBar.IsIndeterminate = true;
            WorkProgressBar.Visibility = Visibility.Visible;
            await ViewModel.OpenIsoAsync(isoPath);
            MultiBootWarningBar.IsOpen = ViewModel.Session.HasMultipleBootEntries;
            ShowStatus(InfoBarSeverity.Success, Loc.T("ISO Opened"), Loc.F("Opened '{0}'.", Path.GetFileName(isoPath)));
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, Loc.T("Open ISO Failed"), ex.Message);
        }
        finally
        {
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
        if (errors.Count > 0 && XamlRoot is not null)
            await AppServices.Current.Dialogs.ShowFileAddErrorsDialogAsync(XamlRoot, errors);
    }

    private async void FileBrowser_ItemsAddRequested(object? sender, IReadOnlyList<string> paths) =>
        await AddPathsAndReportErrorsAsync(paths);

    private void IsoFolderTree_ItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        if (args.InvokedItem is DiscFolderNode node)
            ViewModel.SelectFolder(node.Folder);
    }

    private void IsoItemsListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ViewModel.HasSelection = IsoItemsListView.SelectedItems.Count > 0;
        ViewModel.HasSingleSelection = IsoItemsListView.SelectedItems.Count == 1;
    }

    private void IsoItemsListView_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (IsoItemsListView.SelectedItem is DiscListItem listItem && listItem.Item is VirtualFolder folder)
            ViewModel.SelectFolder(folder);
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
        if (!await ConfirmDiscardIfDirtyAsync())
            return;

        ViewModel.NewBlank();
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

    private async void NewFolder_Click(object sender, RoutedEventArgs e)
    {
        var name = await AppServices.Current.Dialogs.PromptTextAsync(
            XamlRoot, Loc.T("New Folder"), Loc.T("Folder name"), Loc.T("New Folder"));
        if (string.IsNullOrWhiteSpace(name)) return;

        try
        {
            ViewModel.CreateNewFolder(name);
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
            ViewModel.RemoveItems(selected);
    }

    private async void RenameSelected_Click(object sender, RoutedEventArgs e)
    {
        if (IsoItemsListView.SelectedItem is not DiscListItem selected) return;
        var newName = await AppServices.Current.Dialogs.PromptTextAsync(
            XamlRoot, Loc.T("Rename Item"), Loc.T("New name"), selected.Name);
        if (string.IsNullOrWhiteSpace(newName)) return;

        try
        {
            ViewModel.RenameItem(selected.Item, newName);
        }
        catch (Exception ex)
        {
            await AppServices.Current.Dialogs.ShowMessageAsync(XamlRoot, Loc.T("Rename Failed"), ex.Message);
        }
    }

    private async void ExtractSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = IsoItemsListView.SelectedItems.OfType<DiscListItem>().Select(i => i.Item).ToList();
        if (selected.Count == 0) return;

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

        SaveButton.IsEnabled = false;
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
            SaveButton.IsEnabled = true;
            WorkProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private async void FileSystem_Click(object sender, RoutedEventArgs e)
    {
        if (await AppServices.Current.Dialogs.ShowFileSystemDialogAsync(XamlRoot, ViewModel.Burner))
        {
            ViewModel.Session.MarkDirty();
            ViewModel.RefreshAll();
        }
    }

    private async void BootRecord_Click(object sender, RoutedEventArgs e)
    {
        if (await AppServices.Current.Dialogs.ShowIsoBootRecordDialogAsync(XamlRoot, ViewModel.Session))
            ViewModel.RefreshAll();
    }

    private async void DiscLabel_Click(object sender, RoutedEventArgs e)
    {
        if (await AppServices.Current.Dialogs.ShowDiscLabelDialogAsync(XamlRoot, ViewModel.Burner))
        {
            ViewModel.Session.MarkDirty();
            ViewModel.RefreshAll();
        }
    }

    private async void ItemProperties_Click(object sender, RoutedEventArgs e)
    {
        if (IsoItemsListView.SelectedItem is not DiscListItem selected) return;
        if (await AppServices.Current.Dialogs.ShowItemPropertiesDialogAsync(XamlRoot, selected.Item))
        {
            ViewModel.Session.MarkDirty();
            ViewModel.RefreshAll();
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
