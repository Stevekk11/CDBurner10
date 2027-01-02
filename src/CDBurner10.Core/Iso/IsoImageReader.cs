using System.Buffers.Binary;
using System.Text;
using CDBurner10.Core.Burning;
using DiscUtils;
using DiscUtils.Udf;

namespace CDBurner10.Core.Iso;

public sealed class IsoImageHandle : IDisposable
{
    private FileStream? _isoStream;
    private UdfReader? _udfReader;
    private readonly bool _isUdfBacked;
    private readonly object _syncLock = new();
    private bool _suspended;
    private bool _disposed;

    public string IsoPath { get; }
    public IsoVolumeInfo VolumeInfo { get; private set; }
    public VirtualFolder RootFolder { get; }

    internal void SetVolumeInfo(IsoVolumeInfo info) => VolumeInfo = info;

    internal IsoImageHandle(
        string isoPath,
        FileStream isoStream,
        UdfReader? udfReader,
        IsoVolumeInfo volumeInfo,
        VirtualFolder rootFolder)
    {
        IsoPath = isoPath;
        _isoStream = isoStream;
        _udfReader = udfReader;
        _isUdfBacked = udfReader is not null;
        VolumeInfo = volumeInfo;
        RootFolder = rootFolder;
    }

    internal object SyncLock => _syncLock;
    internal FileStream IsoStream
    {
        get
        {
            lock (_syncLock)
            {
                return EnsureStreamOpenLocked();
            }
        }
    }
    internal UdfReader? UdfReader
    {
        get
        {
            lock (_syncLock)
            {
                EnsureStreamOpenLocked();
                return _udfReader;
            }
        }
    }

    /// <summary>
    /// Temporarily closes the underlying OS file handle without marking this handle permanently disposed,
    /// allowing an atomic in-place file replacement to be attempted and cleanly rolled back if it fails.
    /// </summary>
    internal void SuspendStream()
    {
        lock (_syncLock)
        {
            if (_disposed || _suspended)
                return;

            _suspended = true;
            _udfReader?.Dispose();
            _udfReader = null;
            _isoStream?.Dispose();
            _isoStream = null;
        }
    }

    /// <summary>
    /// Reopens the underlying file handle after a failed in-place save rollback so existing virtual items remain readable.
    /// </summary>
    internal void ResumeStream()
    {
        lock (_syncLock)
        {
            EnsureStreamOpenLocked();
        }
    }

    private FileStream EnsureStreamOpenLocked()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_isoStream is not null)
            return _isoStream;

        if (!_suspended)
            throw new ObjectDisposedException(GetType().FullName);

        var fs = new FileStream(IsoPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        try
        {
            UdfReader? udf = _isUdfBacked ? new UdfReader(fs) : null;
            _isoStream = fs;
            _udfReader = udf;
            _suspended = false;
            return fs;
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    public Stream OpenExtentStream(IReadOnlyList<IsoFileExtent> extents)
    {
        lock (_syncLock)
        {
            var fs = EnsureStreamOpenLocked();
            return new SharedExtentReadStream(fs, _syncLock, extents);
        }
    }

    public Stream OpenExtentStream(long offset, long length)
    {
        lock (_syncLock)
        {
            var fs = EnsureStreamOpenLocked();
            return new SharedExtentReadStream(fs, _syncLock, offset, length);
        }
    }

    public Stream OpenUdfFileStream(string udfPath, long expectedLength)
    {
        lock (_syncLock)
        {
            EnsureStreamOpenLocked();
            if (_udfReader is null)
                throw new InvalidOperationException("No UDF reader is attached to this ISO handle.");

            var raw = _udfReader.OpenFile(udfPath, FileMode.Open, FileAccess.Read);
            return new SynchronizedReadStream(raw, _syncLock, expectedLength, ownsInner: true);
        }
    }

    public void Dispose()
    {
        lock (_syncLock)
        {
            if (!_disposed)
            {
                _disposed = true;
                _suspended = false;
                _udfReader?.Dispose();
                _udfReader = null;
                _isoStream?.Dispose();
                _isoStream = null;
            }
        }
    }
}

/// <summary>
/// Reads ISO9660, Joliet (UCS-2 BE), Rock Ridge indicators, multi-entry El Torito boot catalogs,
/// and UDF-only images (via DiscUtils.Udf.UdfReader).
/// Produces a standard VirtualFolder tree backed by zero-copy streams against the open ISO handle.
/// </summary>
public static class IsoImageReader
{
    public const int DefaultSectorSize = 2048;
    private const int SystemAreaSectors = 16;

    public static IsoImageHandle Open(string isoPath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(isoPath);
        if (!File.Exists(isoPath))
            throw new FileNotFoundException($"ISO image not found: '{isoPath}'", isoPath);

        var fullPath = Path.GetFullPath(isoPath);
        var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        UdfReader? udfReader = null;

        try
        {
            var scan = ScanVolumeDescriptors(fs, ct);

            // Detect UDF via DiscUtils if extended descriptors exist or no ISO9660 PVD was found.
            bool canTryUdf = scan.HasUdfDescriptors || !scan.HasPvd;
            bool isUdfOnly = false;
            if (canTryUdf)
            {
                fs.Seek(0, SeekOrigin.Begin);
                if (UdfReader.Detect(fs))
                {
                    scan.Flags |= IsoFileSystemFlags.Udf;
                    if (!scan.HasPvd)
                    {
                        isUdfOnly = true;
                    }
                }
            }

            if (!scan.HasPvd && !isUdfOnly)
            {
                throw new InvalidDataException("The selected file does not contain a recognized ISO9660 or UDF file system.");
            }

            // Parse El Torito boot catalog if referenced by a Boot Record descriptor.
            IsoBootCatalog? bootCatalog = null;
            if (scan.BootCatalogLba.HasValue)
            {
                bootCatalog = ParseElToritoCatalog(fs, scan.BootCatalogLba.Value, DefaultSectorSize);
                if (bootCatalog is not null)
                    scan.Flags |= IsoFileSystemFlags.ElTorito;
            }

            var rootFolder = new VirtualFolder(string.IsNullOrWhiteSpace(scan.VolumeLabel) ? Path.GetFileNameWithoutExtension(fullPath) : scan.VolumeLabel);
            bool usedUdfTree = false;
            UdfVersion detectedUdfVersion = UdfVersion.V1_02;

            // Create handle first so stream factories close over it cleanly.
            var placeholderInfo = new IsoVolumeInfo(
                scan.VolumeLabel,
                scan.Publisher,
                scan.Application,
                scan.SystemId,
                scan.Preparer,
                scan.BlockSize > 0 ? scan.BlockSize : DefaultSectorSize,
                scan.VolumeSpaceSize,
                scan.Flags,
                isUdfOnly,
                detectedUdfVersion,
                bootCatalog);

            IsoImageHandle? handle = null;

            if (!isUdfOnly)
            {
                // Prefer Joliet (UCS-2 BE) for full Unicode filenames; fall back to ISO9660.
                bool useJoliet = scan.HasJoliet && scan.JolietRootExtentLba > 0 && scan.JolietRootLength > 0;
                uint rootLba = useJoliet ? scan.JolietRootExtentLba : scan.PvdRootExtentLba;
                uint rootLen = useJoliet ? scan.JolietRootLength : scan.PvdRootLength;
                int blockSize = scan.BlockSize > 0 ? scan.BlockSize : DefaultSectorSize;
                bool hasRockRidge = false;

                var visited = new HashSet<uint>();
                handle = new IsoImageHandle(fullPath, fs, udfReader: null, placeholderInfo, rootFolder);
                ReadIsoDirectoryRecursive(
                    fs,
                    handle,
                    rootFolder,
                    rootLba,
                    rootLen,
                    blockSize,
                    useJoliet,
                    visited,
                    ref hasRockRidge,
                    ct);

                if (hasRockRidge)
                {
                    scan.Flags |= IsoFileSystemFlags.RockRidge;
                }

                // If ISO9660 bridge tree is completely empty (common on UDF-only DVD/BD discs with a stub descriptor),
                // fall back to DiscUtils.Udf if present.
                if (rootFolder.FileCount == 0 && rootFolder.FolderCount == 0 && (scan.Flags & IsoFileSystemFlags.Udf) != 0)
                {
                    usedUdfTree = true;
                    isUdfOnly = true;
                }
            }
            else
            {
                usedUdfTree = true;
            }

            if (usedUdfTree)
            {
                fs.Seek(0, SeekOrigin.Begin);
                udfReader = new UdfReader(fs);
                detectedUdfVersion = DetectUdfVersion(fs);
                var label = string.IsNullOrWhiteSpace(udfReader.VolumeLabel)
                    ? (string.IsNullOrWhiteSpace(scan.VolumeLabel) ? Path.GetFileNameWithoutExtension(fullPath) : scan.VolumeLabel)
                    : udfReader.VolumeLabel.Trim();

                scan.VolumeLabel = label;
                rootFolder.Name = label;
                rootFolder.Clear();

                var finalInfo = new IsoVolumeInfo(
                    scan.VolumeLabel,
                    scan.Publisher,
                    scan.Application,
                    scan.SystemId,
                    scan.Preparer,
                    scan.BlockSize > 0 ? scan.BlockSize : DefaultSectorSize,
                    scan.VolumeSpaceSize > 0 ? scan.VolumeSpaceSize : fs.Length,
                    scan.Flags | IsoFileSystemFlags.Udf,
                    IsUdfOnly: true,
                    detectedUdfVersion,
                    bootCatalog);

                handle = new IsoImageHandle(fullPath, fs, udfReader, finalInfo, rootFolder);
                ReadUdfDirectoryRecursive(udfReader.Root, handle, rootFolder, ct);
                return handle;
            }

            handle!.SetVolumeInfo(placeholderInfo with
            {
                VolumeLabel = string.IsNullOrWhiteSpace(scan.VolumeLabel) ? rootFolder.Name : scan.VolumeLabel,
                FileSystems = scan.Flags,
                IsUdfOnly = isUdfOnly,
                DetectedUdfVersion = detectedUdfVersion,
                BootCatalog = bootCatalog
            });

            return handle;
        }
        catch
        {
            udfReader?.Dispose();
            fs.Dispose();
            throw;
        }
    }

    public static IsoVolumeInfo Inspect(string isoPath, CancellationToken ct = default)
    {
        using var handle = Open(isoPath, ct);
        return handle.VolumeInfo;
    }

    public static async Task ExtractFileAsync(
        VirtualFile file,
        string destPath,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentException.ThrowIfNullOrWhiteSpace(destPath);

        var dir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        await using var input = file.OpenRead();
        await using var output = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);

        long total = Math.Max(0, file.FileSizeBytes);
        byte[] buffer = new byte[128 * 1024];
        long copied = 0;
        int read;
        int lastPct = -1;

        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            copied += read;
            if (total > 0)
            {
                int pct = (int)Math.Min(100, copied * 100 / total);
                if (pct != lastPct)
                {
                    lastPct = pct;
                    progress?.Report(pct);
                }
            }
        }

        await output.FlushAsync(ct);
        try
        {
            if (file.ModificationDate != default)
                File.SetLastWriteTime(destPath, file.ModificationDate);
        }
        catch { }
        progress?.Report(100);
    }

    public static async Task ExtractFolderAsync(
        VirtualFolder folder,
        string destFolder,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentException.ThrowIfNullOrWhiteSpace(destFolder);

        long totalBytes = Math.Max(1, folder.TotalSizeBytes);
        long copiedBytes = 0;
        await ExtractFolderRecursiveAsync(folder, destFolder, totalBytes, () => copiedBytes, v => copiedBytes = v, progress, ct);
        progress?.Report(100);
    }

    private static async Task ExtractFolderRecursiveAsync(
        VirtualFolder folder,
        string targetDir,
        long totalBytes,
        Func<long> getCopied,
        Action<long> setCopied,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(targetDir);

        foreach (var file in folder.Files)
        {
            ct.ThrowIfCancellationRequested();
            string outFile = Path.Combine(targetDir, SanitizeExtractSegment(file.Name));
            long fileStart = getCopied();
            var subProgress = new Progress<double>(pct =>
            {
                long current = fileStart + (long)(file.FileSizeBytes * (pct / 100.0));
                progress?.Report(Math.Min(100.0, current * 100.0 / totalBytes));
            });

            await ExtractFileAsync(file, outFile, subProgress, ct);
            setCopied(fileStart + file.FileSizeBytes);
        }

        foreach (var sub in folder.Folders)
        {
            ct.ThrowIfCancellationRequested();
            string subDir = Path.Combine(targetDir, SanitizeExtractSegment(sub.Name));
            await ExtractFolderRecursiveAsync(sub, subDir, totalBytes, getCopied, setCopied, progress, ct);
        }
    }

    public static async Task ExtractBootImageAsync(
        IsoImageHandle handle,
        IsoBootEntry entry,
        string destPath,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentException.ThrowIfNullOrWhiteSpace(destPath);

        long offset = (long)entry.LoadRba * DefaultSectorSize;
        long length = entry.SizeBytes;
        if (offset < 0 || offset >= handle.IsoStream.Length)
            throw new InvalidDataException($"Boot image LBA {entry.LoadRba} is outside the ISO file.");

        length = Math.Min(length, handle.IsoStream.Length - offset);
        var tempFile = new VirtualFile
        {
            Name = Path.GetFileName(destPath),
            FileSizeBytes = length,
            OpenReadStream = () => handle.OpenExtentStream(offset, length)
        };

        await ExtractFileAsync(tempFile, destPath, progress, ct);
    }

    private static string SanitizeExtractSegment(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "item" : cleaned;
    }

    private sealed class DescriptorScanResult
    {
        public bool HasPvd;
        public bool HasJoliet;
        public bool HasUdfDescriptors;
        public IsoFileSystemFlags Flags = IsoFileSystemFlags.None;
        public string VolumeLabel = string.Empty;
        public string Publisher = string.Empty;
        public string Application = string.Empty;
        public string SystemId = string.Empty;
        public string Preparer = string.Empty;
        public int BlockSize = DefaultSectorSize;
        public long VolumeSpaceSize;
        public uint PvdRootExtentLba;
        public uint PvdRootLength;
        public uint JolietRootExtentLba;
        public uint JolietRootLength;
        public uint? BootCatalogLba;
    }

    private static DescriptorScanResult ScanVolumeDescriptors(Stream fs, CancellationToken ct)
    {
        var result = new DescriptorScanResult();
        byte[] sector = new byte[DefaultSectorSize];

        long pos = (long)SystemAreaSectors * DefaultSectorSize;
        int maxDescriptors = 64;

        for (int i = 0; i < maxDescriptors && pos + DefaultSectorSize <= fs.Length; i++, pos += DefaultSectorSize)
        {
            ct.ThrowIfCancellationRequested();
            fs.Seek(pos, SeekOrigin.Begin);
            if (fs.Read(sector, 0, DefaultSectorSize) < DefaultSectorSize)
                break;

            string id = Encoding.ASCII.GetString(sector, 1, 5);
            byte type = sector[0];

            if (id is "BEA01" or "NSR02" or "NSR03")
            {
                result.HasUdfDescriptors = true;
                result.Flags |= IsoFileSystemFlags.Udf;
                continue;
            }

            if (id == "TEA01")
            {
                break;
            }

            if (id != "CD001")
                continue;

            if (type == 0xFF) // Volume Descriptor Set Terminator
                break;

            switch (type)
            {
                case 0: // Boot Record
                {
                    string bootSysId = Encoding.ASCII.GetString(sector, 7, 32).TrimEnd('\0', ' ');
                    if (bootSysId.StartsWith("EL TORITO SPECIFICATION", StringComparison.OrdinalIgnoreCase))
                    {
                        result.BootCatalogLba = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(71, 4));
                        result.Flags |= IsoFileSystemFlags.ElTorito;
                    }
                    break;
                }
                case 1: // Primary Volume Descriptor (ISO9660)
                {
                    result.HasPvd = true;
                    result.Flags |= IsoFileSystemFlags.Iso9660;
                    result.SystemId = ReadAsciiTrimmed(sector.AsSpan(8, 32));
                    if (string.IsNullOrWhiteSpace(result.VolumeLabel))
                        result.VolumeLabel = ReadAsciiTrimmed(sector.AsSpan(40, 32));
                    uint volumeSectors = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(80, 4));
                    int blockSize = BinaryPrimitives.ReadUInt16LittleEndian(sector.AsSpan(128, 2));
                    result.BlockSize = blockSize > 0 ? blockSize : DefaultSectorSize;
                    result.VolumeSpaceSize = (long)volumeSectors * result.BlockSize;
                    result.Publisher = ReadAsciiTrimmed(sector.AsSpan(318, 128));
                    result.Preparer = ReadAsciiTrimmed(sector.AsSpan(446, 128));
                    result.Application = ReadAsciiTrimmed(sector.AsSpan(574, 128));

                    // Root directory record starts at offset 156 (34 bytes)
                    result.PvdRootExtentLba = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(156 + 2, 4));
                    result.PvdRootLength = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(156 + 10, 4));
                    break;
                }
                case 2: // Supplementary Volume Descriptor (check for Joliet UCS-2 BE escape sequence)
                {
                    byte e0 = sector[88], e1 = sector[89], e2 = sector[90];
                    bool isJoliet = e0 == 0x25 && e1 == 0x2F && (e2 == 0x40 || e2 == 0x43 || e2 == 0x45);
                    if (isJoliet)
                    {
                        result.HasJoliet = true;
                        result.Flags |= IsoFileSystemFlags.Joliet;
                        var jolietLabel = ReadUcs2BeTrimmed(sector.AsSpan(40, 32));
                        if (!string.IsNullOrWhiteSpace(jolietLabel))
                            result.VolumeLabel = jolietLabel;
                        var jolietPub = ReadUcs2BeTrimmed(sector.AsSpan(318, 128));
                        if (!string.IsNullOrWhiteSpace(jolietPub))
                            result.Publisher = jolietPub;
                        var jolietApp = ReadUcs2BeTrimmed(sector.AsSpan(574, 128));
                        if (!string.IsNullOrWhiteSpace(jolietApp))
                            result.Application = jolietApp;

                        result.JolietRootExtentLba = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(156 + 2, 4));
                        result.JolietRootLength = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(156 + 10, 4));
                    }
                    break;
                }
            }
        }

        return result;
    }

    private static void ReadIsoDirectoryRecursive(
        Stream fs,
        IsoImageHandle handle,
        VirtualFolder target,
        uint dirExtentLba,
        uint dirLength,
        int blockSize,
        bool isJoliet,
        HashSet<uint> activePathLbas,
        ref bool hasRockRidge,
        CancellationToken ct)
    {
        if (dirLength == 0 || !activePathLbas.Add(dirExtentLba))
            return;

        try
        {
            long dirOffset = (long)dirExtentLba * blockSize;
            if (dirOffset < 0 || dirOffset >= fs.Length)
                return;

            int bytesToRead = (int)Math.Min(dirLength, fs.Length - dirOffset);
            if (bytesToRead <= 0)
                return;

            byte[] dirData = new byte[bytesToRead];
            fs.Seek(dirOffset, SeekOrigin.Begin);
            int actualRead = fs.Read(dirData, 0, bytesToRead);
            if (actualRead <= 0)
                return;

            // Track multi-extent files (flag 0x80) until the final record clears bit 0x80.
            var pendingExtents = new Dictionary<string, (List<IsoFileExtent> Extents, bool IsHidden, DateTime Date)>(StringComparer.OrdinalIgnoreCase);

            int pos = 0;
            while (pos < actualRead)
            {
                ct.ThrowIfCancellationRequested();
                byte recLen = dirData[pos];
                if (recLen == 0)
                {
                    // Advance to the next logical block boundary.
                    int nextBlock = ((pos / blockSize) + 1) * blockSize;
                    if (nextBlock <= pos) break;
                    pos = nextBlock;
                    continue;
                }

                if (pos + recLen > actualRead || recLen < 34)
                    break;

                var rec = dirData.AsSpan(pos, recLen);
                uint extentLba = BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(2, 4));
                uint dataLength = BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(10, 4));
                DateTime modDate = ReadIsoRecordingDate(rec.Slice(18, 7));
                byte flags = rec[25];
                byte nameLen = rec[32];

                if (33 + nameLen > recLen)
                {
                    pos += recLen;
                    continue;
                }

                var rawName = rec.Slice(33, nameLen);
                pos += recLen;

                // Skip "." (0x00) and ".." (0x01) entries.
                if (nameLen == 1 && (rawName[0] == 0x00 || rawName[0] == 0x01))
                    continue;

                // Parse SUSP / Rock Ridge system use area if present.
                string? rrName = null;
                int suStart = 33 + nameLen + ((nameLen & 1) == 0 ? 1 : 0);
                if (suStart < recLen && !isJoliet)
                {
                    rrName = ParseRockRidgeName(rec[suStart..], ref hasRockRidge);
                }

                bool isDir = (flags & 0x02) != 0;
                bool isHidden = (flags & 0x01) != 0;
                bool isMultiExtent = (flags & 0x80) != 0;

                string name;
                if (!string.IsNullOrEmpty(rrName))
                {
                    name = rrName;
                }
                else if (isJoliet)
                {
                    name = Encoding.BigEndianUnicode.GetString(rawName).TrimEnd('\0');
                }
                else
                {
                    name = Encoding.ASCII.GetString(rawName).TrimEnd('\0');
                }

                if (!isDir)
                {
                    // Strip ISO9660 file version suffix ";1"
                    int semi = name.IndexOf(';');
                    if (semi >= 0)
                        name = name[..semi];
                }

                if (name.EndsWith('.'))
                    name = name.TrimEnd('.');

                if (string.IsNullOrWhiteSpace(name))
                    continue;

                if (isDir)
                {
                    var sub = target.FindFolder(name);
                    if (sub is null)
                    {
                        sub = new VirtualFolder(name, target)
                        {
                            IsHidden = isHidden,
                            ModificationDate = modDate
                        };
                        target.Folders.Add(sub);
                    }

                    ReadIsoDirectoryRecursive(
                        fs,
                        handle,
                        sub,
                        extentLba,
                        dataLength,
                        blockSize,
                        isJoliet,
                        activePathLbas,
                        ref hasRockRidge,
                        ct);
                }
                else
                {
                    var extent = new IsoFileExtent((long)extentLba * blockSize, dataLength);
                    if (pendingExtents.TryGetValue(name, out var pending))
                    {
                        pending.Extents.Add(extent);
                        if (!isMultiExtent)
                        {
                            pendingExtents.Remove(name);
                            AddIsoFile(target, handle, name, pending.Extents, pending.IsHidden, pending.Date);
                        }
                    }
                    else if (isMultiExtent)
                    {
                        pendingExtents[name] = ([extent], isHidden, modDate);
                    }
                    else
                    {
                        AddIsoFile(target, handle, name, [extent], isHidden, modDate);
                    }
                }
            }

            // Flush any dangling multi-extent entries gracefully.
            foreach (var (name, pending) in pendingExtents)
            {
                AddIsoFile(target, handle, name, pending.Extents, pending.IsHidden, pending.Date);
            }
        }
        finally
        {
            activePathLbas.Remove(dirExtentLba);
        }
    }

    private static void AddIsoFile(
        VirtualFolder target,
        IsoImageHandle handle,
        string name,
        List<IsoFileExtent> extents,
        bool isHidden,
        DateTime modDate)
    {
        if (target.FindFile(name) is not null)
            return;

        var copy = extents.ToArray();
        long totalLen = copy.Sum(e => e.Length);
        target.Files.Add(new VirtualFile
        {
            Name = name,
            Parent = target,
            FileSizeBytes = totalLen,
            IsHidden = isHidden,
            ModificationDate = modDate,
            SourcePath = string.Empty,
            OpenReadStream = () => handle.OpenExtentStream(copy)
        });
    }

    private static string? ParseRockRidgeName(ReadOnlySpan<byte> systemUse, ref bool hasRockRidge)
    {
        var sb = new StringBuilder();
        bool sawNm = false;
        int pos = 0;

        while (pos + 4 <= systemUse.Length)
        {
            byte s0 = systemUse[pos];
            byte s1 = systemUse[pos + 1];
            byte len = systemUse[pos + 2];
            if (len < 4 || pos + len > systemUse.Length)
                break;

            if (s0 == (byte)'S' && s1 == (byte)'P' && len >= 7 && systemUse[pos + 4] == 0xBE && systemUse[pos + 5] == 0xEF)
            {
                hasRockRidge = true;
            }
            else if (s0 == (byte)'N' && s1 == (byte)'M' && len > 5)
            {
                hasRockRidge = true;
                byte nmFlags = systemUse[pos + 4];
                if ((nmFlags & 0x06) == 0) // ignore CURRENT (0x02) and PARENT (0x04)
                {
                    sawNm = true;
                    sb.Append(Encoding.UTF8.GetString(systemUse.Slice(pos + 5, len - 5)));
                }
            }

            pos += len;
        }

        return sawNm ? sb.ToString() : null;
    }

    private static void ReadUdfDirectoryRecursive(
        DiscDirectoryInfo sourceDir,
        IsoImageHandle handle,
        VirtualFolder target,
        CancellationToken ct)
    {
        foreach (var file in sourceDir.GetFiles())
        {
            ct.ThrowIfCancellationRequested();
            string filePath = file.FullName;
            long len = file.Length;
            bool isHidden = (file.Attributes & FileAttributes.Hidden) != 0;
            DateTime mod = file.LastWriteTime;

            target.Files.Add(new VirtualFile
            {
                Name = file.Name,
                Parent = target,
                FileSizeBytes = len,
                IsHidden = isHidden,
                ModificationDate = mod == default ? DateTime.Now : mod,
                SourcePath = string.Empty,
                OpenReadStream = () => handle.OpenUdfFileStream(filePath, len)
            });
        }

        foreach (var dir in sourceDir.GetDirectories())
        {
            ct.ThrowIfCancellationRequested();
            var sub = new VirtualFolder(dir.Name, target)
            {
                IsHidden = (dir.Attributes & FileAttributes.Hidden) != 0,
                ModificationDate = dir.LastWriteTime == default ? DateTime.Now : dir.LastWriteTime
            };
            target.Folders.Add(sub);
            ReadUdfDirectoryRecursive(dir, handle, sub, ct);
        }
    }

    private static UdfVersion DetectUdfVersion(Stream fs)
    {
        // Best-effort scan of NSR / Logical Volume Descriptor area for UDF revision
        byte[] sector = new byte[DefaultSectorSize];
        long pos = (long)SystemAreaSectors * DefaultSectorSize;
        for (int i = 0; i < 64 && pos + DefaultSectorSize <= fs.Length; i++, pos += DefaultSectorSize)
        {
            fs.Seek(pos, SeekOrigin.Begin);
            if (fs.Read(sector, 0, DefaultSectorSize) < DefaultSectorSize)
                break;

            string id = Encoding.ASCII.GetString(sector, 1, 5);
            if (id == "NSR03")
                return UdfVersion.V2_01;
            if (id == "NSR02")
                return UdfVersion.V1_02;
        }
        return UdfVersion.V1_02;
    }

    private static IsoBootCatalog? ParseElToritoCatalog(Stream fs, uint catalogLba, int blockSize)
    {
        long offset = (long)catalogLba * blockSize;
        if (offset < 0 || offset + 64 > fs.Length)
            return null;

        // Read up to 4 sectors (max 256 32-byte entries) for the boot catalog.
        int maxBytes = (int)Math.Min(blockSize * 4, fs.Length - offset);
        byte[] catalog = new byte[maxBytes];
        fs.Seek(offset, SeekOrigin.Begin);
        int read = fs.Read(catalog, 0, maxBytes);
        if (read < 64)
            return null;

        // Entry 0 must be Validation Entry (Header ID == 0x01, key bytes 0x55, 0xAA at offsets 30..31).
        if (catalog[0] != 0x01 || catalog[30] != 0x55 || catalog[31] != 0xAA)
            return null;

        int defaultPlatform = catalog[1];
        var entries = new List<IsoBootEntry>();

        // Entry 1: Initial / Default Entry
        int entryIndex = 0;
        var initial = ParseBootEntry(fs, catalog.AsSpan(32, 32), entryIndex++, isDefault: true, defaultPlatform, blockSize, string.Empty);
        if (initial is not null)
            entries.Add(initial);

        // Additional Section Headers (0x90 / 0x91) and Section Entries.
        int pos = 64;
        int currentSectionPlatform = defaultPlatform;
        int remainingInSection = 0;
        string currentSectionLabel = string.Empty;

        while (pos + 32 <= read)
        {
            var slot = catalog.AsSpan(pos, 32);
            pos += 32;

            if (remainingInSection > 0)
            {
                remainingInSection--;
                var secEntry = ParseBootEntry(fs, slot, entryIndex++, isDefault: false, currentSectionPlatform, blockSize, currentSectionLabel);
                if (secEntry is not null)
                    entries.Add(secEntry);
                continue;
            }

            byte indicator = slot[0];
            if (indicator is 0x90 or 0x91)
            {
                currentSectionPlatform = slot[1];
                remainingInSection = BinaryPrimitives.ReadUInt16LittleEndian(slot.Slice(2, 2));
                currentSectionLabel = ReadAsciiTrimmed(slot.Slice(4, 28));
                if (remainingInSection == 0 && indicator == 0x91)
                    break;
            }
            else
            {
                break;
            }
        }

        return entries.Count == 0 ? null : new IsoBootCatalog(catalogLba, entries);
    }

    private static IsoBootEntry? ParseBootEntry(
        Stream fs,
        ReadOnlySpan<byte> slot,
        int index,
        bool isDefault,
        int platformId,
        int blockSize,
        string sectionLabel)
    {
        byte bootIndicator = slot[0];
        if (bootIndicator is not 0x88 and not 0x00)
            return null;

        bool isBootable = bootIndicator == 0x88;
        byte mediaType = slot[1];
        int loadSegment = BinaryPrimitives.ReadUInt16LittleEndian(slot.Slice(2, 2));
        if (loadSegment == 0) loadSegment = 0x7C0;
        int sectorCount = BinaryPrimitives.ReadUInt16LittleEndian(slot.Slice(6, 2));
        uint loadRba = BinaryPrimitives.ReadUInt32LittleEndian(slot.Slice(8, 4));

        var emulation = (mediaType & 0x0F) switch
        {
            1 => BootEmulationType.Floppy120,
            2 => BootEmulationType.Floppy144,
            3 => BootEmulationType.Floppy288,
            4 => BootEmulationType.HardDisk,
            _ => BootEmulationType.NoEmulation
        };

        long sizeBytes = EstimateBootImageSize(fs, loadRba, blockSize, emulation, sectorCount, platformId);
        return new IsoBootEntry(
            index,
            isDefault,
            isBootable,
            platformId,
            emulation,
            loadSegment,
            sectorCount,
            loadRba,
            sizeBytes,
            sectionLabel);
    }

    private static long EstimateBootImageSize(
        Stream fs,
        uint loadRba,
        int blockSize,
        BootEmulationType emulation,
        int sectorCount,
        int platformId)
    {
        long startOffset = (long)loadRba * blockSize;
        long maxAvailable = Math.Max(0, fs.Length - startOffset);

        long size = emulation switch
        {
            BootEmulationType.Floppy120 => 1_228_800L,
            BootEmulationType.Floppy144 => 1_474_560L,
            BootEmulationType.Floppy288 => 2_949_120L,
            _ => sectorCount > 0 ? sectorCount * 512L : 0L
        };

        // EFI images often set sectorCount=0 and store a FAT12/16/32 filesystem with a BPB header.
        if (size == 0 && maxAvailable >= 512 && (platformId == 0xEF || emulation == BootEmulationType.NoEmulation))
        {
            byte[] bpb = new byte[512];
            long savedPos = fs.Position;
            try
            {
                fs.Seek(startOffset, SeekOrigin.Begin);
                if (fs.Read(bpb, 0, 512) == 512 && bpb[510] == 0x55 && bpb[511] == 0xAA)
                {
                    int bytesPerSec = BinaryPrimitives.ReadUInt16LittleEndian(bpb.AsSpan(11, 2));
                    uint totalSec = BinaryPrimitives.ReadUInt16LittleEndian(bpb.AsSpan(19, 2));
                    if (totalSec == 0)
                        totalSec = BinaryPrimitives.ReadUInt32LittleEndian(bpb.AsSpan(32, 4));
                    if (bytesPerSec is 512 or 1024 or 2048 or 4096 && totalSec > 0)
                        size = (long)bytesPerSec * totalSec;
                }
            }
            finally
            {
                fs.Seek(savedPos, SeekOrigin.Begin);
            }
        }

        if (size == 0)
            size = Math.Min(2048L, maxAvailable);

        return Math.Min(size, maxAvailable);
    }

    private static DateTime ReadIsoRecordingDate(ReadOnlySpan<byte> data)
    {
        try
        {
            int year = 1900 + data[0];
            int month = Math.Clamp((int)data[1], 1, 12);
            int day = Math.Clamp((int)data[2], 1, DateTime.DaysInMonth(Math.Clamp(year, 1900, 2155), month));
            int hour = Math.Clamp((int)data[3], 0, 23);
            int min = Math.Clamp((int)data[4], 0, 59);
            int sec = Math.Clamp((int)data[5], 0, 59);
            return new DateTime(Math.Clamp(year, 1900, 2155), month, day, hour, min, sec, DateTimeKind.Utc).ToLocalTime();
        }
        catch
        {
            return DateTime.Now;
        }
    }

    private static string ReadAsciiTrimmed(ReadOnlySpan<byte> bytes) =>
        Encoding.ASCII.GetString(bytes).TrimEnd(' ', '\0');

    private static string ReadUcs2BeTrimmed(ReadOnlySpan<byte> bytes) =>
        Encoding.BigEndianUnicode.GetString(bytes).TrimEnd(' ', '\0');
}
