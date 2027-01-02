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

    private readonly SemaphoreSlim _ioGate = new(1, 1);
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
        _ioGate.Wait();
        try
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
        finally
        {
            _ioGate.Release();
        }
    }

    public async Task OpenAsync(string isoPath, CancellationToken ct = default)
    {
        await _ioGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(() => OpenCore(isoPath, ct), ct).ConfigureAwait(false);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public void Open(string isoPath, CancellationToken ct = default)
    {
        _ioGate.Wait(ct);
        try
        {
            OpenCore(isoPath, ct);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    private void OpenCore(string isoPath, CancellationToken ct = default)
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

    public static bool IsValidVolumeLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
            return false;
        var trimmed = label.Trim();
        return trimmed.IndexOfAny(InvalidEntryNameChars) < 0 && trimmed.All(c => c >= 0x20);
    }

    public bool RenameVolumeLabel(string newLabel)
    {
        var trimmed = (newLabel ?? string.Empty).Trim();
        if (!IsValidVolumeLabel(trimmed))
            throw new ArgumentException($"Invalid volume label '{newLabel}'.", nameof(newLabel));

        if (string.Equals(Burner.VolumeName, trimmed, StringComparison.Ordinal))
            return false;

        Burner.VolumeName = trimmed;
        IsDirty = true;
        return true;
    }

    public void RenameItem(VirtualItem item, string newName)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Parent is null)
            throw new InvalidOperationException("Cannot rename the root folder.");

        var trimmed = (newName ?? string.Empty).Trim();
        if (!IsValidEntryName(trimmed))
            throw new ArgumentException($"Invalid item name '{newName}'.", nameof(newName));

        if (string.Equals(item.Name, trimmed, StringComparison.Ordinal))
            return;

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

        await _ioGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            bool isInPlace = !string.IsNullOrWhiteSpace(SourceIsoPath) &&
                             string.Equals(Path.GetFullPath(SourceIsoPath), fullOutput, StringComparison.OrdinalIgnoreCase);

            string writePath = isInPlace ? fullOutput + ".cdb10.tmp" : fullOutput;
            bool suspendedForReplace = false;
            bool replaced = false;
            try
            {
                await Burner.SaveIsoAsync(writePath, Burner.VolumeName, progress, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                if (isInPlace)
                {
                    // Temporarily release the open OS file stream before atomically replacing the source file.
                    // If File.Move fails (e.g. locked by AV/Explorer), we resume the stream in the catch block
                    // so existing virtual items never hit ObjectDisposedException on subsequent Save As / Extract.
                    _handle?.SuspendStream();
                    suspendedForReplace = true;
                    await MoveFileWithRetryAsync(writePath, fullOutput, ct).ConfigureAwait(false);
                    replaced = true;
                }

                // Re-open the newly saved ISO so all stream offsets and metadata stay valid.
                // OpenCore disposes the previous handle only after the new handle opens cleanly.
                await OpenCoreWithRetryAsync(fullOutput, ct).ConfigureAwait(false);
            }
            catch
            {
                if (isInPlace && !replaced && File.Exists(writePath))
                {
                    try { File.Delete(writePath); } catch { }
                }

                if (suspendedForReplace && !replaced)
                {
                    try { _handle?.ResumeStream(); } catch { }
                }
                else if (replaced)
                {
                    // The source file on disk was already replaced, so previous extent offsets are stale.
                    ReleaseHandle();
                }

                throw;
            }
        }
        finally
        {
            _ioGate.Release();
        }
    }

    private static async Task MoveFileWithRetryAsync(string sourcePath, string destinationPath, CancellationToken ct)
    {
        int[] delaysMs = [50, 100, 200, 400, 600];
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(sourcePath, destinationPath, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < delaysMs.Length)
            {
                await Task.Delay(delaysMs[attempt], ct).ConfigureAwait(false);
            }
        }
    }

    private async Task OpenCoreWithRetryAsync(string isoPath, CancellationToken ct)
    {
        int[] delaysMs = [50, 100, 200, 400, 600];
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await Task.Run(() => OpenCore(isoPath, ct), ct).ConfigureAwait(false);
                return;
            }
            catch (IOException) when (attempt < delaysMs.Length)
            {
                await Task.Delay(delaysMs[attempt], ct).ConfigureAwait(false);
            }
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
