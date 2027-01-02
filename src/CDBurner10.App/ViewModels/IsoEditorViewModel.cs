using System.Collections.ObjectModel;
using CDBurner10.App.Converters;
using CDBurner10.App.Services;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Iso;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;

namespace CDBurner10.App.ViewModels;

/// <summary>
/// ViewModel for IsoEditorPage. Reuses DiscFolderNode and DiscListItem from DataCompilationViewModel.
/// </summary>
public sealed partial class IsoEditorViewModel : ObservableObject, IDisposable
{
    public IsoEditorSession Session { get; } = new();
    public GenericDataBurner Burner => Session.Burner;

    public ObservableCollection<DiscFolderNode> FolderTreeRoots { get; } = [];
    public ObservableCollection<DiscListItem> CurrentFolderItems { get; } = [];

    [ObservableProperty]
    private VirtualFolder _currentFolder;

    [ObservableProperty]
    private string _discLabel = "NewISO";

    [ObservableProperty]
    private string _currentVirtualPath = "\\";

    [ObservableProperty]
    private string _subtitle = string.Empty;

    [ObservableProperty]
    private string _fileSystemBadge = "ISO9660 / Joliet";

    [ObservableProperty]
    private string _itemCountSummary = string.Empty;

    [ObservableProperty]
    private Visibility _isBootableVisibility = Visibility.Collapsed;

    [ObservableProperty]
    private Visibility _multiBootWarningVisibility = Visibility.Collapsed;

    [ObservableProperty]
    private string _multiBootWarningMessage = string.Empty;

    [ObservableProperty]
    private Visibility _isDirtyVisibility = Visibility.Collapsed;

    [ObservableProperty]
    private Visibility _emptyLayoutVisibility = Visibility.Visible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRename))]
    private bool _hasSelection;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRename))]
    private bool _hasSingleSelection;

    public bool CanRename => !HasSelection || HasSingleSelection;

    [ObservableProperty]
    private bool _hasSourceImage;

    [ObservableProperty]
    private bool _canSaveInPlace;

    public IsoEditorViewModel()
    {
        _currentFolder = Session.RootFolder;
        LocalizationService.Current.LanguageChanged += OnLanguageChanged;
        RefreshAll();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        RebuildCurrentFolderItems();
        UpdateMetadata();
    }

    public void RefreshAll()
    {
        if (!IsFolderInTree(Session.RootFolder, CurrentFolder))
            CurrentFolder = Session.RootFolder;

        RebuildFolderTree();
        RebuildCurrentFolderItems();
        UpdateMetadata();
    }

    private static bool IsFolderInTree(VirtualFolder root, VirtualFolder target)
    {
        if (ReferenceEquals(root, target)) return true;
        foreach (var child in root.Folders)
            if (IsFolderInTree(child, target)) return true;
        return false;
    }

    private void RebuildFolderTree()
    {
        FolderTreeRoots.Clear();
        FolderTreeRoots.Add(BuildFolderNode(Session.RootFolder, isRoot: true));
    }

    private static DiscFolderNode BuildFolderNode(VirtualFolder folder, bool isRoot = false)
    {
        var node = new DiscFolderNode
        {
            Name = isRoot ? (string.IsNullOrWhiteSpace(folder.Name) ? "NewISO" : folder.Name) : folder.Name,
            IconGlyph = isRoot ? "\uE958" : "\uE8B7",
            IsRoot = isRoot,
            Folder = folder
        };
        foreach (var sub in folder.Folders.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
            node.Children.Add(BuildFolderNode(sub));
        return node;
    }

    public DiscFolderNode? FindFolderNode(VirtualFolder target) =>
        FindFolderNodeRecursive(FolderTreeRoots, target);

    private static DiscFolderNode? FindFolderNodeRecursive(IEnumerable<DiscFolderNode> nodes, VirtualFolder target)
    {
        foreach (var node in nodes)
        {
            if (ReferenceEquals(node.Folder, target))
                return node;
            var found = FindFolderNodeRecursive(node.Children, target);
            if (found is not null)
                return found;
        }
        return null;
    }

    private void RebuildCurrentFolderItems()
    {
        CurrentFolderItems.Clear();

        foreach (var sub in CurrentFolder.Folders.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
            CurrentFolderItems.Add(new DiscListItem { Item = sub });

        foreach (var file in CurrentFolder.Files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
            CurrentFolderItems.Add(new DiscListItem { Item = file });

        CurrentVirtualPath = CurrentFolder.FullVirtualPath;
        EmptyLayoutVisibility = CurrentFolderItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateMetadata()
    {
        DiscLabel = string.IsNullOrWhiteSpace(Burner.VolumeName) ? "NewISO" : Burner.VolumeName;
        FileSystemBadge = Session.VolumeInfo is not null && !Session.IsDirty
            ? Session.VolumeInfo.FileSystemsDisplay
            : (Burner.FileSystemType == DataFileSystem.Udf
                ? $"UDF {Burner.UdfVersion.ToString().TrimStart('V').Replace('_', '.')}"
                : "ISO9660 / Joliet");

        IsBootableVisibility = Burner.BootImage.Enabled ? Visibility.Visible : Visibility.Collapsed;
        IsDirtyVisibility = Session.IsDirty ? Visibility.Visible : Visibility.Collapsed;
        HasSourceImage = Session.HasSourceImage;
        CanSaveInPlace = !string.IsNullOrWhiteSpace(Session.SourceIsoPath);

        if (Session.HasMultipleBootEntries)
        {
            MultiBootWarningVisibility = Visibility.Visible;
            MultiBootWarningMessage = Loc.F(
                "This ISO has {0} El Torito boot entries (e.g., dual BIOS + UEFI). Saving will preserve only the primary boot entry.",
                Session.BootCatalog!.BootableCount);
        }
        else
        {
            MultiBootWarningVisibility = Visibility.Collapsed;
            MultiBootWarningMessage = string.Empty;
        }

        ItemCountSummary = Loc.F("{0} file(s), {1} folder(s)", Burner.FileCount, Burner.FolderCount);

        string sourceLabel = string.IsNullOrWhiteSpace(Session.SourceIsoPath)
            ? Loc.T("New ISO image")
            : Path.GetFileName(Session.SourceIsoPath);
        string dirtySuffix = Session.IsDirty ? $" • {Loc.T("Unsaved")}" : string.Empty;
        Subtitle = $"{sourceLabel} • {FormatHelper.FormatBytes(Burner.TotalSizeBytes)} • {FileSystemBadge}{dirtySuffix}";
    }

    public void SelectFolder(VirtualFolder folder)
    {
        CurrentFolder = folder;
        RebuildCurrentFolderItems();
    }

    public async Task OpenIsoAsync(string isoPath, CancellationToken ct = default)
    {
        await Session.OpenAsync(isoPath, ct);
        CurrentFolder = Session.RootFolder;
        RefreshAll();
    }

    public void NewBlank()
    {
        Session.NewBlank();
        CurrentFolder = Session.RootFolder;
        RefreshAll();
    }

    public List<ItemAddError> AddPaths(IEnumerable<string> paths)
    {
        var errors = new List<ItemAddError>();
        foreach (var path in paths)
        {
            try
            {
                if (Directory.Exists(path))
                    errors.AddRange(Session.AddDirectory(path, CurrentFolder));
                else if (File.Exists(path))
                    Session.AddFile(path, CurrentFolder);
            }
            catch (Exception ex)
            {
                errors.Add(new ItemAddError(path, ex.Message, ex, Burner.FileNameMaxLength));
            }
        }
        RefreshAll();
        return errors;
    }

    public void CreateNewFolder(string name) => CreateNewFolder(CurrentFolder, name);

    public void CreateNewFolder(VirtualFolder parent, string name)
    {
        Session.CreateFolder(parent, name);
        RefreshAll();
    }

    public bool RenameVolumeLabel(string newLabel)
    {
        bool changed = Session.RenameVolumeLabel(newLabel);
        if (changed)
            RefreshAll();
        return changed;
    }

    public void RenameItem(VirtualItem item, string newName)
    {
        Session.RenameItem(item, newName);
        RefreshAll();
    }

    public void RemoveItems(IEnumerable<VirtualItem> items)
    {
        Session.RemoveItems(items);
        RefreshAll();
    }

    public async Task SaveAsync(string outputPath, IProgress<BurnProgress>? progress = null, CancellationToken ct = default)
    {
        await Session.SaveAsync(outputPath, progress, ct);
        CurrentFolder = Session.RootFolder;
        RefreshAll();
    }

    public void Dispose()
    {
        LocalizationService.Current.LanguageChanged -= OnLanguageChanged;
        Session.Dispose();
    }
}
