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

namespace CDBurner10.App.Views;

public sealed partial class DataCompilationPage : Page
{
    public DataCompilationViewModel ViewModel { get; } = new();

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

        if (e.Parameter is string filePath && File.Exists(filePath))
        {
            if (filePath.EndsWith(".dxp", StringComparison.OrdinalIgnoreCase))
            {
                var errors = ViewModel.LoadDxp(filePath);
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
        if (errors.Count > 0 && XamlRoot is not null)
            await AppServices.Current.Dialogs.ShowFileAddErrorsDialogAsync(XamlRoot, errors);
    }

    private async void FileBrowser_ItemsAddRequested(object? sender, IReadOnlyList<string> paths)
    {
        await AddPathsAndReportErrorsAsync(paths);
    }

    private void DiscFolderTree_ItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        if (args.InvokedItem is DiscFolderNode node)
            ViewModel.SelectFolder(node.Folder);
    }

    private void DiscItemsListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ViewModel.HasSelection = DiscItemsListView.SelectedItems.Count > 0;
        ViewModel.HasSingleSelection = DiscItemsListView.SelectedItems.Count == 1;
    }

    private void DiscItemsListView_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (DiscItemsListView.SelectedItem is DiscListItem listItem && listItem.Item is VirtualFolder folder)
            ViewModel.SelectFolder(folder);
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

    private async void NewFolder_Click(object sender, RoutedEventArgs e)
    {
        var name = await AppServices.Current.Dialogs.PromptTextAsync(XamlRoot, Loc.T("New Folder"), Loc.T("Folder name"), Loc.T("New Folder"));
        if (!string.IsNullOrWhiteSpace(name))
            ViewModel.CreateNewFolder(name);
    }

    private void RemoveSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = DiscItemsListView.SelectedItems.OfType<DiscListItem>().Select(i => i.Item).ToList();
        if (selected.Count > 0)
            ViewModel.RemoveItems(selected);
    }

    private async void RenameSelected_Click(object sender, RoutedEventArgs e)
    {
        if (DiscItemsListView.SelectedItem is not DiscListItem selected) return;
        var newName = await AppServices.Current.Dialogs.PromptTextAsync(XamlRoot, Loc.T("Rename Item"), Loc.T("New name"), selected.Name);
        if (!string.IsNullOrWhiteSpace(newName))
            ViewModel.RenameItem(selected.Item, newName);
    }

    private async void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Burner.FileCount == 0 && ViewModel.Burner.FolderCount == 0) return;
        if (await AppServices.Current.Dialogs.ConfirmAsync(XamlRoot, Loc.T("Clear Compilation"), Loc.T("Remove all files and folders from this compilation?"), Loc.T("Clear")))
            ViewModel.ClearCompilation();
    }

    private async void OpenDxp_Click(object sender, RoutedEventArgs e)
    {
        var path = await FilePickerHelper.PickSingleFileAsync([".dxp"]);
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            var errors = ViewModel.LoadDxp(path);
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
        }
        catch (Exception ex)
        {
            await AppServices.Current.Dialogs.ShowMessageAsync(XamlRoot, Loc.T("Import Session Failed"), ex.Message);
        }
    }

    private async void FileSystem_Click(object sender, RoutedEventArgs e)
    {
        if (await AppServices.Current.Dialogs.ShowFileSystemDialogAsync(XamlRoot, ViewModel.Burner))
            ViewModel.RefreshAll();
    }

    private async void BootOptions_Click(object sender, RoutedEventArgs e)
    {
        if (await AppServices.Current.Dialogs.ShowBootOptionsDialogAsync(XamlRoot, ViewModel.Burner))
            ViewModel.RefreshAll();
    }

    private async void DiscLabel_Click(object sender, RoutedEventArgs e)
    {
        if (await AppServices.Current.Dialogs.ShowDiscLabelDialogAsync(XamlRoot, ViewModel.Burner))
            ViewModel.RefreshAll();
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
            ViewModel.RefreshAll();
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
