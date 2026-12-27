using CDBurner10.Core.Burning;

namespace CDBurner10.Core.Iso;

/// <summary>
/// Manages an open or newly created editable ISO image.
/// Reuses GenericDataBurner, VirtualFolder, VirtualFile, and IMAPI2FS directly
/// so untouched ISO contents stream zero-copy without extracting to %TEMP%.
/// </summary>
public sealed class IsoEditorSession : IDisposable
{
    private static readonly char[] InvalidEntryNameChars = ['\\', '/', ':', '*', '?', '"', '<', '>', '|', ';'];

    private IsoImageHandle? _handle;

    public GenericDataBurner Burner { get; } = new();
    public string? SourceIsoPath { get; private set; }
    public IsoVolumeInfo? VolumeInfo { get; private set; }
    public IsoBootCatalog? BootCatalog => VolumeInfo?.BootCatalog;
    public bool IsDirty { get; private set; }
    public bool HasSourceImage => _handle is not null;
    public bool HasMultipleBootEntries => BootCatalog?.HasMultipleBootEntries == true;
    public bool IsUdfOnly => VolumeInfo?.IsUdfOnly == true;
    public bool BootImagePreservedFromSource { get; private set; }

    public VirtualFolder RootFolder => Burner.RootFolder;

    internal IsoImageHandle? Handle => _handle;

    public IsoEditorSession()
    {
        NewBlank();
    }

    public void NewBlank(string volumeLabel = "NewISO")
    {
        ReleaseHandle();
        Burner.Clear();
        Burner.SetFileSystemType(DataFileSystem.IsoJoliet);
        Burner.VolumeName = string.IsNullOrWhiteSpace(volumeLabel) ? "NewISO" : volumeLabel.Trim();
        Burner.PublisherName = string.Empty;
        Burner.ApplicationName = "CDBurner10";
        Burner.BootImage = new BootImageOptions();
        SourceIsoPath = null;
        VolumeInfo = null;
        BootImagePreservedFromSource = false;
        IsDirty = false;
    }

    public Task OpenAsync(string isoPath, CancellationToken ct = default)
    {
        return Task.Run(() => Open(isoPath, ct), ct);
    }

    public void Open(string isoPath, CancellationToken ct = default)
    {
        var newHandle = IsoImageReader.Open(isoPath, ct);
        ReleaseHandle();
        _handle = newHandle;
        SourceIsoPath = newHandle.IsoPath;
        VolumeInfo = newHandle.VolumeInfo;

        Burner.Clear();
        if (newHandle.VolumeInfo.IsUdfOnly)
        {
            Burner.SetFileSystemType(DataFileSystem.Udf);
            Burner.UdfVersion = newHandle.VolumeInfo.DetectedUdfVersion;
        }
        else
        {
            Burner.SetFileSystemType(DataFileSystem.IsoJoliet);
        }

        Burner.VolumeName = string.IsNullOrWhiteSpace(newHandle.VolumeInfo.VolumeLabel)
            ? Path.GetFileNameWithoutExtension(isoPath)
            : newHandle.VolumeInfo.VolumeLabel;
        Burner.PublisherName = newHandle.VolumeInfo.Publisher;
        Burner.ApplicationName = string.IsNullOrWhiteSpace(newHandle.VolumeInfo.Application)
            ? "CDBurner10"
            : newHandle.VolumeInfo.Application;

        CopyTree(newHandle.RootFolder, Burner.RootFolder);

        // Preserve primary El Torito boot image directly from the source ISO stream.
        var primaryBoot = newHandle.VolumeInfo.BootCatalog?.PrimaryEntry;
        if (primaryBoot is not null && primaryBoot.SizeBytes > 0)
        {
            long bootOffset = (long)primaryBoot.LoadRba * IsoImageReader.DefaultSectorSize;
            long bootLength = primaryBoot.SizeBytes;
            Burner.BootImage = new BootImageOptions
            {
                Enabled = true,
                FileName = $"[ISO Boot Image #{primaryBoot.Index + 1}]",
                Platform = primaryBoot.PlatformId == 0xEF ? 0xEF : Math.Clamp(primaryBoot.PlatformId, 0, 2),
                EmulationType = primaryBoot.EmulationType,
                LoadSegment = primaryBoot.LoadSegment,
                SectorsToLoad = Math.Max(1, primaryBoot.SectorCount),
                OpenReadStream = () => newHandle.OpenExtentStream(bootOffset, bootLength)
            };
            BootImagePreservedFromSource = true;
        }
        else
        {
            Burner.BootImage = new BootImageOptions();
            BootImagePreservedFromSource = false;
        }

        IsDirty = false;
    }

    private static void CopyTree(VirtualFolder source, VirtualFolder target)
    {
        foreach (var file in source.Files)
        {
            target.Files.Add(new VirtualFile
            {
                Name = file.Name,
                Parent = target,
                FileSizeBytes = file.FileSizeBytes,
                IsHidden = file.IsHidden,
                ModificationDate = file.ModificationDate,
                SourcePath = file.SourcePath,
                OpenReadStream = file.OpenReadStream
            });
        }

        foreach (var dir in source.Folders)
        {
            var copyDir = new VirtualFolder(dir.Name, target)
            {
                IsHidden = dir.IsHidden,
                ModificationDate = dir.ModificationDate
            };
            target.Folders.Add(copyDir);
            CopyTree(dir, copyDir);
        }
    }

    public static bool IsValidEntryName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        var trimmed = name.Trim();
        if (trimmed is "." or "..")
            return false;
        return trimmed.IndexOfAny(InvalidEntryNameChars) < 0;
    }

    public VirtualFile AddFile(string localPath, VirtualFolder? targetFolder = null, string? nameOnDisc = null)
    {
        var folder = targetFolder ?? RootFolder;
        string targetVirtual = folder.FullVirtualPath;
        if (!string.IsNullOrWhiteSpace(nameOnDisc) && !IsValidEntryName(nameOnDisc))
            throw new ArgumentException($"Invalid name '{nameOnDisc}'.", nameof(nameOnDisc));

        var file = Burner.AddFile(localPath, targetVirtual, nameOnDisc);
        IsDirty = true;
        return file;
    }

    public List<ItemAddError> AddDirectory(string localDir, VirtualFolder? targetFolder = null)
    {
        var folder = targetFolder ?? RootFolder;
        var errors = Burner.AddDirectory(localDir, folder.FullVirtualPath);
        IsDirty = true;
        return errors;
    }

    public VirtualFolder CreateFolder(VirtualFolder parent, string name)
    {
        ArgumentNullException.ThrowIfNull(parent);
        var trimmed = (name ?? string.Empty).Trim();
        if (!IsValidEntryName(trimmed))
            throw new ArgumentException($"Invalid folder name '{name}'.", nameof(name));
        if (parent.FindFolder(trimmed) is not null || parent.FindFile(trimmed) is not null)
            throw new InvalidOperationException($"An item named '{trimmed}' already exists in this folder.");

        var basePath = parent.FullVirtualPath.TrimEnd('\\');
        var created = Burner.NewFolder($"{basePath}\\{trimmed}");
        IsDirty = true;
        return created;
    }

    public void RenameItem(VirtualItem item, string newName)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Parent is null)
            throw new InvalidOperationException("Cannot rename the root folder.");

        var trimmed = (newName ?? string.Empty).Trim();
        if (!IsValidEntryName(trimmed))
            throw new ArgumentException($"Invalid item name '{newName}'.", nameof(newName));

        var existingFile = item.Parent.FindFile(trimmed);
        if (existingFile is not null && !ReferenceEquals(existingFile, item))
            throw new InvalidOperationException($"A file named '{trimmed}' already exists in this folder.");

        var existingDir = item.Parent.FindFolder(trimmed);
        if (existingDir is not null && !ReferenceEquals(existingDir, item))
            throw new InvalidOperationException($"A folder named '{trimmed}' already exists in this folder.");

        Burner.RenameItem(item, trimmed);
        IsDirty = true;
    }

    public int RemoveItems(IEnumerable<VirtualItem> items)
    {
        int removed = 0;
        foreach (var item in items.ToList())
        {
            if (Burner.RemoveItem(item))
                removed++;
        }
        if (removed > 0)
            IsDirty = true;
        return removed;
    }

    public void SetBootImageFromFile(
        string bootImagePath,
        int platform = 0,
        BootEmulationType emulation = BootEmulationType.NoEmulation,
        int loadSegment = 0x7C0,
        int sectorsToLoad = 1)
    {
        if (!File.Exists(bootImagePath))
            throw new FileNotFoundException($"Boot image not found: '{bootImagePath}'", bootImagePath);

        Burner.BootImage = new BootImageOptions
        {
            Enabled = true,
            FileName = bootImagePath,
            Platform = platform == 0xEF ? 0xEF : Math.Clamp(platform, 0, 2),
            EmulationType = emulation,
            LoadSegment = loadSegment,
            SectorsToLoad = Math.Max(1, sectorsToLoad),
            OpenReadStream = null
        };
        BootImagePreservedFromSource = false;
        IsDirty = true;
    }

    public void ClearBootImage()
    {
        Burner.BootImage = new BootImageOptions();
        BootImagePreservedFromSource = false;
        IsDirty = true;
    }

    public void MarkDirty() => IsDirty = true;

    public VirtualItem? FindItemByVirtualPath(string virtualPath)
    {
        if (string.IsNullOrWhiteSpace(virtualPath) || virtualPath is "\\" or "/")
            return RootFolder;

        var segments = virtualPath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        VirtualFolder current = RootFolder;
        for (int i = 0; i < segments.Length; i++)
        {
            bool isLast = i == segments.Length - 1;
            var sub = current.FindFolder(segments[i]);
            if (sub is not null)
            {
                if (isLast) return sub;
                current = sub;
                continue;
            }
            if (isLast)
                return current.FindFile(segments[i]);
            return null;
        }
        return current;
    }

    public Task ExtractFileAsync(VirtualFile file, string destPath, IProgress<double>? progress = null, CancellationToken ct = default) =>
        IsoImageReader.ExtractFileAsync(file, destPath, progress, ct);

    public Task ExtractFolderAsync(VirtualFolder folder, string destFolder, IProgress<double>? progress = null, CancellationToken ct = default) =>
        IsoImageReader.ExtractFolderAsync(folder, destFolder, progress, ct);

    public Task ExtractBootImageAsync(IsoBootEntry entry, string destPath, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (_handle is null)
            throw new InvalidOperationException("No source ISO image is currently open.");
        return IsoImageReader.ExtractBootImageAsync(_handle, entry, destPath, progress, ct);
    }

    /// <summary>
    /// Saves the edited ISO image. Supports safe atomic in-place overwriting via a temporary sibling file
    /// when outputIsoPath matches the currently open SourceIsoPath.
    /// </summary>
    public async Task SaveAsync(
        string outputIsoPath,
        IProgress<BurnProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputIsoPath);
        string fullOutput = Path.GetFullPath(outputIsoPath);
        bool isInPlace = !string.IsNullOrWhiteSpace(SourceIsoPath) &&
                         string.Equals(Path.GetFullPath(SourceIsoPath), fullOutput, StringComparison.OrdinalIgnoreCase);

        string writePath = isInPlace ? fullOutput + ".cdb10.tmp" : fullOutput;
        try
        {
            await Burner.SaveIsoAsync(writePath, Burner.VolumeName, progress, ct);
            ct.ThrowIfCancellationRequested();

            if (isInPlace)
            {
                // Release the open read handle before atomically replacing the source file.
                ReleaseHandle();
                File.Move(writePath, fullOutput, overwrite: true);
            }
            else
            {
                ReleaseHandle();
            }

            // Re-open the newly saved ISO so all stream offsets and metadata stay valid.
            await OpenAsync(fullOutput, ct);
        }
        catch
        {
            if (isInPlace && File.Exists(writePath))
            {
                try { File.Delete(writePath); } catch { }
            }
            throw;
        }
    }

    private void ReleaseHandle()
    {
        if (_handle is not null)
        {
            _handle.Dispose();
            _handle = null;
        }
    }

    public void Dispose()
    {
        ReleaseHandle();
    }
}
