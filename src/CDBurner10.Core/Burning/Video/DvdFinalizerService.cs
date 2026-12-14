using CDBurner10.Core.Ripping;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using CDBurner10.Core.Native;
using CDBurner10.Core.Utilities;

namespace CDBurner10.Core.Burning;

public sealed record DiscoveredVtsTitle(
    int TitleNumber,
    int IfoTrackNumber,
    int VobTrackNumber,
    int IfoStartLba,
    int IfoSectorCount,
    int VobStartLba,
    int VobSectorCount,
    int? BupStartLba,
    int ChapterCount,
    int CellCount,
    TimeSpan Duration,
    string VideoFormat,
    string AudioFormat,
    byte[] RawIfoBytes)
{
    public long TotalVobBytes => (long)VobSectorCount * DvdFinalizerService.SectorSize;

    public int VobFileCount =>
        Math.Max(1, (int)((VobSectorCount + DvdFinalizerService.MaxVobSectors - 1L) / DvdFinalizerService.MaxVobSectors));

    public string DurationText =>
        Duration.TotalHours >= 1
            ? Duration.ToString(@"hh\:mm\:ss")
            : Duration.ToString(@"mm\:ss");

    public string SizeText => FileSizeFormatter.Format(TotalVobBytes);

    public string SummaryLine =>
        $"Title {TitleNumber}  •  {DurationText}  •  {ChapterCount} ch.  •  {SizeText}  •  {VideoFormat}, {AudioFormat}";
}

public sealed record UnfinalizedDiscAnalysis(
    string DriveLetter,
    bool HasDisc,
    ushort MediaProfile,
    string MediaProfileName,
    int DiscStatus,
    int LastSessionStatus,
    string DiscStatusText,
    bool IsLgRecorderDisc,
    string SuggestedVolumeLabel,
    int Track1StartLba,
    int Track1FreeSectors,
    bool Track1IsBlankReserved,
    int TrailingTrackNumber,
    int TrailingTrackStartLba,
    int TrailingTrackFreeSectors,
    IReadOnlyList<DiscoveredVtsTitle> Titles,
    long TotalWrittenBytes,
    long FreeBytes,
    bool CanFinalize,
    string BlockingReason)
{
    public static UnfinalizedDiscAnalysis Empty(string driveLetter, string reason = "No disc inserted.") =>
        new(
            driveLetter,
            HasDisc: false,
            MediaProfile: 0,
            MediaProfileName: "No Disc",
            DiscStatus: 0,
            LastSessionStatus: 0,
            DiscStatusText: "No Disc",
            IsLgRecorderDisc: false,
            SuggestedVolumeLabel: "DVD_VIDEO",
            Track1StartLba: 0,
            Track1FreeSectors: 0,
            Track1IsBlankReserved: false,
            TrailingTrackNumber: 0,
            TrailingTrackStartLba: 0,
            TrailingTrackFreeSectors: 0,
            Titles: [],
            TotalWrittenBytes: 0,
            FreeBytes: 0,
            CanFinalize: false,
            BlockingReason: reason);
}

public sealed record FinalizedFileEntry(
    string FileName,
    int StartLba,
    long SizeBytes,
    IReadOnlyList<(int StartLba, long SizeBytes)>? Extents = null);

public sealed record FinalizationImages(
    byte[] Track1Image,
    byte[]? TrailingAvdpImage,
    int TrailingStartLba,
    int TotalDiscSectors,
    int PartitionStartLba,
    int PartitionLengthSectors,
    int VideoTsIfoLba,
    int VideoTsBupLba,
    IReadOnlyList<FinalizedFileEntry> Files);

public sealed class DvdFinalizationOptions
{
    public required DriveModel Drive { get; init; }
    public string? VolumeLabel { get; init; }
    public bool EjectAfterFinalize { get; init; }
    public bool IncludePlayAllTitle { get; init; }
}

public sealed record DvdFinalizationResult(
    string DriveLetter,
    string VolumeLabel,
    int TitlesFinalized,
    int FilesMapped,
    int DiscStatusAfter,
    TimeSpan Elapsed);

/// <summary>
/// Inspects and finalizes unfinalized DVD-R / DVD-RW discs created by standalone DVD recorders
/// (such as LG DVD recorders that leave Track 1 / RZone 1 as an open blank reserved track
/// awaiting finalization). Synthesizes a valid ISO9660 + UDF 1.02 bridge filesystem and
/// VIDEO_TS.IFO / VIDEO_TS.BUP Video Manager pointing directly to the existing VTS tracks on disc,
/// writes Track 1 (and optional trailing UDF Anchor), and closes/finalizes the disc via SCSI MMC-5.
/// </summary>
public sealed class DvdFinalizerService
{
    public const int SectorSize = 2048;
    public const int EccBlockSectors = 16;
    public const int MaxVobSectors = 524272; // 1,073,709,056 bytes (< 1 GiB, 16-sector ECC-aligned)
    public const int PartitionStartLba = 262;
    public const int TrailingAvdpSectors = 16;
    private const int MinTrack1Sectors = 368;

    private static readonly ushort[] UdfCrcTable = BuildUdfCrcTable();

    public Task<UnfinalizedDiscAnalysis> InspectDiscAsync(DriveModel drive, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(drive);
        return Task.Run(() => InspectDisc(drive.Letter, ct), ct);
    }

    public UnfinalizedDiscAnalysis InspectDisc(string driveLetter, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(driveLetter))
            return UnfinalizedDiscAnalysis.Empty(string.Empty, "No optical drive selected.");

        string letter = char.ToUpperInvariant(driveLetter.Trim().TrimEnd(':', '\\')[0]).ToString();
        using var handle = ScsiOpticalDevice.OpenDrive(letter, writeAccess: true);
        if (handle.IsInvalid)
            return UnfinalizedDiscAnalysis.Empty(letter, $"Could not open drive {letter}:.");

        var header = ScsiOpticalDevice.QueryRawDiscHeaderInfo(handle);
        if (header is null)
            return UnfinalizedDiscAnalysis.Empty(letter, "No disc inserted or drive did not respond to READ DISC INFORMATION.");

        string profileName = FormatProfileName(header.CurrentProfile);
        string discStatusText = header.DiscStatus switch
        {
            0 => "Blank / Empty",
            1 => "Unfinalized (Incomplete / Appendable)",
            2 => "Finalized (Complete)",
            _ => "Random / Other"
        };

        var track1 = header.Tracks.FirstOrDefault(t => t.TrackNumber == 1);
        bool t1BlankReserved = track1 is not null
            && track1.IsBlank
            && track1.IsReservedTrack
            && track1.StartLba == 0
            && track1.NextWritableAddressValid
            && track1.NextWritableAddress == 0
            && track1.FreeBlocks >= MinTrack1Sectors
            && track1.FreeBlocks % EccBlockSectors == 0;

        var trailingTrack = header.Tracks.LastOrDefault(t =>
            t.TrackNumber > 1
            && t.IsBlank
            && t.NextWritableAddressValid
            && t.NextWritableAddress == t.StartLba
            && t.FreeBlocks >= TrailingAvdpSectors);

        long totalWrittenSectors = 0;
        long totalFreeSectors = 0;
        foreach (var trk in header.Tracks)
        {
            if (trk.IsBlank)
            {
                totalFreeSectors += Math.Max(0, trk.FreeBlocks);
            }
            else
            {
                int written = trk.LastRecordedAddressValid && trk.LastRecordedAddress >= trk.StartLba
                    ? trk.LastRecordedAddress - trk.StartLba + 1
                    : Math.Max(0, trk.TrackSize);
                totalWrittenSectors += written;
            }
        }

        var titles = new List<DiscoveredVtsTitle>();
        bool isLgDisc = false;
        string? detectedLabel = null;

        // Scan written tracks for DVDVIDEO-VTS IFOs, paired VOB tracks, BUPs, and LG metadata
        PendingVtsIfo? pendingIfo = null;
        foreach (var trk in header.Tracks)
        {
            ct.ThrowIfCancellationRequested();
            if (trk.IsBlank) continue;

            int written = trk.LastRecordedAddressValid && trk.LastRecordedAddress >= trk.StartLba
                ? trk.LastRecordedAddress - trk.StartLba + 1
                : trk.TrackSize;
            if (written <= 0) continue;

            int probeCount = Math.Min(written, 16);
            byte[]? head = ScsiOpticalDevice.ReadDataSectors10(handle, trk.StartLba, probeCount);
            if (head is null || head.Length < SectorSize) continue;

            if (StartsWithAscii(head, "DVDVIDEO-VTS"))
            {
                int vtsiLast = (int)BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(0x1C, 4));
                int ifoSectors = vtsiLast + 1;
                if (ifoSectors <= 0 || ifoSectors > 256)
                    ifoSectors = Math.Min(written, 32);

                byte[]? fullIfo = ifoSectors <= probeCount
                    ? head.AsSpan(0, ifoSectors * SectorSize).ToArray()
                    : ScsiOpticalDevice.ReadDataSectors10(handle, trk.StartLba, ifoSectors);

                if (fullIfo is not null && fullIfo.Length >= SectorSize)
                {
                    pendingIfo = ParseVtsIfo(trk.TrackNumber, trk.StartLba, ifoSectors, fullIfo);
                }
                continue;
            }

            if (IsLgMetadataHeader(head))
            {
                isLgDisc = true;
                detectedLabel ??= TryExtractLgTitleLabel(head);
            }

            if (pendingIfo is not null)
            {
                int expectedVobLba = pendingIfo.IfoStartLba + pendingIfo.VtsTtVobsOffset;
                int? vobStart = FindVobStartLba(handle, trk.StartLba, written, expectedVobLba);
                if (vobStart is int actualVobStart)
                {
                    int trackEndLba = trk.StartLba + written - 1;
                    int tailScanLen = Math.Min(written, 128);
                    int tailStartLba = trackEndLba - tailScanLen + 1;
                    byte[]? tail = ScsiOpticalDevice.ReadDataSectors10(handle, tailStartLba, tailScanLen);

                    int lastVobLba = actualVobStart + Math.Max(0, pendingIfo.MinVobSectors - 1);
                    int? bupLba = null;

                    if (tail is not null)
                    {
                        for (int s = 0; s < tailScanLen; s++)
                        {
                            var sec = tail.AsSpan(s * SectorSize, SectorSize);
                            int secLba = tailStartLba + s;
                            if (UnfinalizedDvdReader.IsMpeg2PackSector(sec))
                                lastVobLba = Math.Max(lastVobLba, secLba);
                            else if (StartsWithAscii(sec, "DVDVIDEO-VTS"))
                                bupLba = secLba;
                            else if (IsLgMetadataHeader(sec))
                                isLgDisc = true;
                        }
                    }

                    int vobSectors = Math.Max(pendingIfo.MinVobSectors, lastVobLba - actualVobStart + 1);
                    if (actualVobStart + vobSectors - 1 > trackEndLba)
                        vobSectors = trackEndLba - actualVobStart + 1;

                    titles.Add(new DiscoveredVtsTitle(
                        TitleNumber: titles.Count + 1,
                        IfoTrackNumber: pendingIfo.TrackNumber,
                        VobTrackNumber: trk.TrackNumber,
                        IfoStartLba: pendingIfo.IfoStartLba,
                        IfoSectorCount: pendingIfo.IfoSectorCount,
                        VobStartLba: actualVobStart,
                        VobSectorCount: vobSectors,
                        BupStartLba: bupLba,
                        ChapterCount: pendingIfo.ChapterCount,
                        CellCount: pendingIfo.CellCount,
                        Duration: pendingIfo.Duration,
                        VideoFormat: pendingIfo.VideoFormat,
                        AudioFormat: pendingIfo.AudioFormat,
                        RawIfoBytes: pendingIfo.RawIfoBytes));

                    pendingIfo = null;
                }
            }
        }

        string blockingReason = string.Empty;
        bool canFinalize = true;

        if (header.DiscStatus == 0)
        {
            canFinalize = false;
            blockingReason = "The inserted disc is blank and has no recordings to finalize.";
        }
        else if (header.DiscStatus == 2)
        {
            canFinalize = false;
            blockingReason = "This disc is already finalized.";
        }
        else if (header.CurrentProfile is not (0x0011 or 0x0014 or 0x0015 or 0x0016))
        {
            canFinalize = false;
            blockingReason = $"Unsupported media profile '{profileName}' (0x{header.CurrentProfile:X4}). Only unfinalized DVD-R / DVD-RW Sequential discs are supported.";
        }
        else if (!t1BlankReserved)
        {
            canFinalize = false;
            blockingReason = track1 is null
                ? "Track 1 could not be read from the disc."
                : $"Track 1 is not an open blank reserved track (blank={track1.IsBlank}, reserved={track1.IsReservedTrack}, NWA={track1.NextWritableAddress}, free={track1.FreeBlocks}).";
        }
        else if (titles.Count == 0)
        {
            canFinalize = false;
            blockingReason = "No DVD-Video titles (DVDVIDEO-VTS IFO + MPEG-2 VOB tracks) were found on this disc.";
        }

        string suggestedLabel = SanitizeVolumeLabel(detectedLabel);

        return new UnfinalizedDiscAnalysis(
            DriveLetter: letter,
            HasDisc: true,
            MediaProfile: header.CurrentProfile,
            MediaProfileName: profileName,
            DiscStatus: header.DiscStatus,
            LastSessionStatus: header.LastSessionStatus,
            DiscStatusText: discStatusText,
            IsLgRecorderDisc: isLgDisc,
            SuggestedVolumeLabel: suggestedLabel,
            Track1StartLba: track1?.StartLba ?? 0,
            Track1FreeSectors: track1?.FreeBlocks ?? 0,
            Track1IsBlankReserved: t1BlankReserved,
            TrailingTrackNumber: trailingTrack?.TrackNumber ?? 0,
            TrailingTrackStartLba: trailingTrack?.StartLba ?? 0,
            TrailingTrackFreeSectors: trailingTrack?.FreeBlocks ?? 0,
            Titles: titles,
            TotalWrittenBytes: totalWrittenSectors * SectorSize,
            FreeBytes: totalFreeSectors * SectorSize,
            CanFinalize: canFinalize,
            BlockingReason: blockingReason);
    }

    public static string SanitizeVolumeLabel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "DVD_VIDEO";

        string normalized = raw.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(32);
        bool prevUnderscore = false;

        foreach (char ch in normalized)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat == UnicodeCategory.NonSpacingMark)
                continue;

            char up = char.ToUpperInvariant(ch);
            if ((up >= 'A' && up <= 'Z') || (up >= '0' && up <= '9'))
            {
                sb.Append(up);
                prevUnderscore = false;
            }
            else if (up is ' ' or '_' or '-' or '.')
            {
                if (sb.Length > 0 && !prevUnderscore)
                {
                    sb.Append('_');
                    prevUnderscore = true;
                }
            }

            if (sb.Length >= 32)
                break;
        }

        string cleaned = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(cleaned) ? "DVD_VIDEO" : cleaned;
    }

    /// <summary>
    /// Builds the complete Track 1 (ISO9660 + UDF 1.02 + VIDEO_TS.IFO/BUP) image and optional
    /// 16-sector trailing UDF Anchor Volume Descriptor Pointer image for the open final track.
    /// Pure and deterministic — suitable for unit testing and virtual ISO verification.
    /// </summary>
    public static FinalizationImages BuildFinalizationImages(
        UnfinalizedDiscAnalysis analysis,
        string? volumeLabel = null,
        DateTime? timestampUtc = null,
        bool includePlayAllTitle = false)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        if (!analysis.CanFinalize)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(analysis.BlockingReason)
                ? "The disc cannot be finalized."
                : analysis.BlockingReason);

        int track1Sectors = analysis.Track1FreeSectors;
        if (track1Sectors < MinTrack1Sectors || track1Sectors % EccBlockSectors != 0)
            throw new InvalidOperationException($"Track 1 size ({track1Sectors} sectors) is invalid for DVD-R finalization.");

        string volId = SanitizeVolumeLabel(string.IsNullOrWhiteSpace(volumeLabel) ? analysis.SuggestedVolumeLabel : volumeLabel);
        DateTime dt = (timestampUtc ?? DateTime.UtcNow).ToUniversalTime();

        bool hasTrailingAvdp = analysis.TrailingTrackNumber > 1
            && analysis.TrailingTrackFreeSectors >= TrailingAvdpSectors
            && analysis.TrailingTrackStartLba > PartitionStartLba;

        // First compute file list skeleton (we need exact file count to place UDF FEs and VIDEO_TS.IFO/BUP cleanly)
        var vtsFileList = new List<FinalizedFileEntry>();
        var physicalVobChunks = new List<(int StartLba, int SectorCount)>();
        int maxWrittenEndLba = track1Sectors - 1;

        foreach (var title in analysis.Titles)
        {
            long ifoBytes = (long)title.IfoSectorCount * SectorSize;
            vtsFileList.Add(new FinalizedFileEntry($"VTS_{title.TitleNumber:00}_0.IFO", title.IfoStartLba, ifoBytes));
            maxWrittenEndLba = Math.Max(maxWrittenEndLba, title.IfoStartLba + title.IfoSectorCount - 1);

            int remaining = title.VobSectorCount;
            int curLba = title.VobStartLba;
            int partNum = 1;
            while (remaining > 0)
            {
                int take = Math.Min(remaining, MaxVobSectors);
                vtsFileList.Add(new FinalizedFileEntry($"VTS_{title.TitleNumber:00}_{partNum}.VOB", curLba, (long)take * SectorSize));
                physicalVobChunks.Add((curLba, take));
                maxWrittenEndLba = Math.Max(maxWrittenEndLba, curLba + take - 1);
                curLba += take;
                remaining -= take;
                partNum++;
            }

            if (title.BupStartLba is int bupLba)
            {
                vtsFileList.Add(new FinalizedFileEntry($"VTS_{title.TitleNumber:00}_0.BUP", bupLba, ifoBytes));
                maxWrittenEndLba = Math.Max(maxWrittenEndLba, bupLba + title.IfoSectorCount - 1);
            }
        }

        bool buildPlayAll = includePlayAllTitle && analysis.Titles.Count > 1 && analysis.Titles.Count < 99;
        int playAllVtsNum = analysis.Titles.Count + 1;
        List<FinalizedFileEntry> playAllVobFiles = buildPlayAll
            ? BuildPlayAllVobAliases(playAllVtsNum, physicalVobChunks)
            : [];
        if (buildPlayAll)
            vtsFileList.AddRange(playAllVobFiles);

        int totalFileCount = vtsFileList.Count + 2 + (buildPlayAll ? 2 : 0); // + VIDEO_TS.IFO/BUP (+ PlayAll IFO/BUP)

        // Reserve UDF Partition blocks:
        //   0: FSD, 1: TD
        //   2: root FE, 3: root FIDs
        //   4: AUDIO_TS FE, 5: AUDIO_TS FIDs
        //   6: VIDEO_TS FE, 7..(7+vtsFidSectors-1): VIDEO_TS FIDs
        //   next totalFileCount blocks: File Entries (FEs)
        // Estimate max FID sectors (worst-case 56 bytes per entry)
        int vtsFidSectors = Math.Max(1, ((totalFileCount + 1) * 56 + SectorSize - 1) / SectorSize);
        int firstFileFeBlock = 7 + vtsFidSectors;
        int afterFesLba = PartitionStartLba + firstFileFeBlock + totalFileCount;

        // Place VIDEO_TS.IFO at the next 16-sector ECC boundary >= 304 and >= afterFesLba
        int vmgIfoLba = AlignUp(Math.Max(304, afterFesLba), EccBlockSectors);
        byte[] vmgBytes = BuildVmgIfo(
            analysis.Titles,
            vmgIfoLba,
            out int vmgBupLba,
            playAllEntry: buildPlayAll ? (0, analysis.Titles.Sum(t => Math.Max(1, t.ChapterCount))) : null);
        int vmgSectors = vmgBytes.Length / SectorSize;

        int? playAllIfoLba = null;
        int playAllBupLba = 0;
        byte[]? playAllIfoBytes = null;
        if (buildPlayAll)
        {
            int afterVmgLba = AlignUp(vmgBupLba + vmgSectors + EccBlockSectors, EccBlockSectors);
            playAllIfoLba = afterVmgLba;
            playAllIfoBytes = BuildPlayAllVtsIfo(
                analysis.Titles,
                afterVmgLba,
                playAllVobFiles[0].StartLba,
                out playAllBupLba,
                out int playAllChapterCount);

            int playAllIfoSectors = playAllIfoBytes.Length / SectorSize;
            if (playAllBupLba + playAllIfoSectors > track1Sectors)
                throw new InvalidOperationException(
                    $"Track 1 ({track1Sectors} sectors) is too small to hold Play All VTS_{playAllVtsNum:00}_0.IFO/BUP (needed {playAllBupLba + playAllIfoSectors} sectors).");

            // Rebuild VMG with final Play All IFO LBA and exact chapter count
            vmgBytes = BuildVmgIfo(
                analysis.Titles,
                vmgIfoLba,
                out vmgBupLba,
                playAllEntry: (afterVmgLba, playAllChapterCount));

            vtsFileList.Add(new FinalizedFileEntry($"VTS_{playAllVtsNum:00}_0.IFO", afterVmgLba, playAllIfoBytes.Length));
            vtsFileList.Add(new FinalizedFileEntry($"VTS_{playAllVtsNum:00}_0.BUP", playAllBupLba, playAllIfoBytes.Length));
        }

        if (vmgBupLba + vmgSectors > track1Sectors)
            throw new InvalidOperationException(
                $"Track 1 ({track1Sectors} sectors) is too small to hold VIDEO_TS.IFO/BUP (needed {vmgBupLba + vmgSectors} sectors).");

        var allFiles = new List<FinalizedFileEntry>(totalFileCount)
        {
            new("VIDEO_TS.IFO", vmgIfoLba, vmgBytes.Length),
            new("VIDEO_TS.BUP", vmgBupLba, vmgBytes.Length)
        };
        allFiles.AddRange(vtsFileList);

        // Sort strictly alphabetically by ASCII filename for ISO9660 & clean UDF ordering
        allFiles.Sort((a, b) => StringComparer.Ordinal.Compare(a.FileName, b.FileName));

        int totalDiscSectors = hasTrailingAvdp
            ? analysis.TrailingTrackStartLba + TrailingAvdpSectors
            : maxWrittenEndLba + 1;
        int partitionLength = (hasTrailingAvdp ? analysis.TrailingTrackStartLba : totalDiscSectors) - PartitionStartLba;
        if (partitionLength <= 0)
            throw new InvalidOperationException("Computed UDF partition length is invalid.");

        var t1 = new byte[track1Sectors * SectorSize];
        void Put(int lba, ReadOnlySpan<byte> data)
        {
            if (lba < 0 || lba * SectorSize + data.Length > t1.Length)
                throw new InvalidOperationException($"Write out of Track 1 bounds at LBA {lba} ({data.Length} bytes).");
            data.CopyTo(t1.AsSpan(lba * SectorSize, data.Length));
        }

        // --- 1. ISO9660 Directories & Path Tables (LBA 24..31) ---
        var vtsIsoRecords = new List<byte[]>(allFiles.Count + 2)
        {
            BuildIsoDirRecord([0x00], 27, SectorSize, isDir: true, dt), // placeholder size, updated below
            BuildIsoDirRecord([0x01], 26, SectorSize, isDir: true, dt)
        };
        foreach (var f in allFiles)
        {
            byte[] isoName = Encoding.ASCII.GetBytes(f.FileName + ";1");
            if (f.Extents is { Count: > 1 } extents)
            {
                for (int e = 0; e < extents.Count; e++)
                {
                    vtsIsoRecords.Add(BuildIsoDirRecord(
                        isoName,
                        extents[e].StartLba,
                        (uint)extents[e].SizeBytes,
                        isDir: false,
                        dt,
                        multiExtent: e < extents.Count - 1));
                }
            }
            else
            {
                vtsIsoRecords.Add(BuildIsoDirRecord(isoName, f.StartLba, (uint)f.SizeBytes, isDir: false, dt));
            }
        }

        byte[] vtsIsoDirBytes = PackIsoDirectorySectors(vtsIsoRecords);
        int vtsIsoDirSectors = vtsIsoDirBytes.Length / SectorSize;
        if (27 + vtsIsoDirSectors >= 32)
            throw new InvalidOperationException($"ISO9660 VIDEO_TS directory ({vtsIsoDirSectors} sectors) exceeds LBA 27..30.");

        // Update self record size if multi-sector
        if (vtsIsoDirSectors > 1)
        {
            vtsIsoRecords[0] = BuildIsoDirRecord([0x00], 27, (uint)vtsIsoDirBytes.Length, isDir: true, dt);
            vtsIsoDirBytes = PackIsoDirectorySectors(vtsIsoRecords);
        }

        int audIsoLba = 27 + vtsIsoDirSectors;
        byte[] lPathTable = BuildIsoPathTable(bigEndian: false, rootLba: 26, audioLba: audIsoLba, videoLba: 27);
        byte[] mPathTable = BuildIsoPathTable(bigEndian: true, rootLba: 26, audioLba: audIsoLba, videoLba: 27);
        Put(24, PadSector(lPathTable));
        Put(25, PadSector(mPathTable));

        byte[] rootSelf = BuildIsoDirRecord([0x00], 26, SectorSize, isDir: true, dt);
        byte[] rootIsoDir = PackIsoDirectorySectors([
            rootSelf,
            BuildIsoDirRecord([0x01], 26, SectorSize, isDir: true, dt),
            BuildIsoDirRecord("AUDIO_TS"u8.ToArray(), audIsoLba, SectorSize, isDir: true, dt),
            BuildIsoDirRecord("VIDEO_TS"u8.ToArray(), 27, (uint)vtsIsoDirBytes.Length, isDir: true, dt)
        ]);
        Put(26, rootIsoDir);
        Put(27, vtsIsoDirBytes);
        Put(audIsoLba, PackIsoDirectorySectors([
            BuildIsoDirRecord([0x00], audIsoLba, SectorSize, isDir: true, dt),
            BuildIsoDirRecord([0x01], 26, SectorSize, isDir: true, dt)
        ]));

        Put(16, BuildIsoPvd(volId, totalDiscSectors, 24, 25, lPathTable.Length, rootSelf, dt));
        Put(17, BuildIsoVdst());
        Put(18, BuildVrsDescriptor("BEA01"u8));
        Put(19, BuildVrsDescriptor("NSR02"u8));
        Put(20, BuildVrsDescriptor("TEA01"u8));

        // --- 2. UDF 1.02 MVDS (LBA 32..37) & RVDS (LBA 48..53) ---
        foreach (int vdsBase in new[] { 32, 48 })
        {
            Put(vdsBase + 0, BuildUdfPvd(vdsBase + 0, volId, dt));
            Put(vdsBase + 1, BuildUdfIuvd(vdsBase + 1, volId));
            Put(vdsBase + 2, BuildUdfPd(vdsBase + 2, PartitionStartLba, partitionLength));
            Put(vdsBase + 3, BuildUdfLvd(vdsBase + 3, volId, lvidLoc: 64));
            Put(vdsBase + 4, BuildUdfUsd(vdsBase + 4));
            Put(vdsBase + 5, BuildUdfTd(vdsBase + 5));
        }

        // LVID at LBA 64, TD at LBA 65
        ulong nextUniqueId = (ulong)(20 + allFiles.Count);
        Put(64, BuildUdfLvid(64, partitionLength, allFiles.Count, numDirs: 3, nextUniqueId, dt));
        Put(65, BuildUdfTd(65));

        // Primary AVDP at LBA 256
        Put(256, BuildUdfAvdp(256, mvdsLoc: 32, rvdsLoc: 48));

        // --- 3. UDF 1.02 Partition Contents (starts at LBA 262 = part block 0) ---
        Put(PartitionStartLba + 0, BuildUdfFsd(0, volId, rootIcbLbn: 2, dt));
        Put(PartitionStartLba + 1, BuildUdfTd(1));

        byte[] rootFids = Concat(
            BuildUdfFid(3, null, 2, 0x0A, 0),
            BuildUdfFid(3, "AUDIO_TS", 4, 0x02, 16),
            BuildUdfFid(3, "VIDEO_TS", 6, 0x02, 17));
        Put(PartitionStartLba + 2, BuildUdfFe(2, isDir: true, linkCount: 3, rootFids.Length, dataLbn: 3, uid: 0, dt));
        Put(PartitionStartLba + 3, PadSector(rootFids));

        byte[] audFids = BuildUdfFid(5, null, 2, 0x0A, 0);
        Put(PartitionStartLba + 4, BuildUdfFe(4, isDir: true, linkCount: 1, audFids.Length, dataLbn: 5, uid: 16, dt));
        Put(PartitionStartLba + 5, PadSector(audFids));

        var vtsFidBuf = new List<byte>(vtsFidSectors * SectorSize);
        vtsFidBuf.AddRange(BuildUdfFid(7, null, 2, 0x0A, 0));
        for (int i = 0; i < allFiles.Count; i++)
        {
            var f = allFiles[i];
            int feLbn = firstFileFeBlock + i;
            ulong uid = (ulong)(18 + i);
            int curBlockRel = 7 + (vtsFidBuf.Count / SectorSize);
            vtsFidBuf.AddRange(BuildUdfFid(curBlockRel, f.FileName, feLbn, 0x00, (uint)uid));
            if (f.Extents is { Count: > 1 } extents)
            {
                var relExtents = extents
                    .Select(e => (e.StartLba - PartitionStartLba, e.SizeBytes))
                    .ToArray();
                Put(PartitionStartLba + feLbn, BuildUdfFeMultiExtent(feLbn, linkCount: 1, f.SizeBytes, relExtents, uid, dt));
            }
            else
            {
                Put(PartitionStartLba + feLbn, BuildUdfFe(feLbn, isDir: false, linkCount: 1, f.SizeBytes, f.StartLba - PartitionStartLba, uid, dt));
            }
        }

        if (vtsFidBuf.Count > vtsFidSectors * SectorSize)
            throw new InvalidOperationException("UDF VIDEO_TS directory FIDs exceeded reserved sectors.");

        byte[] vtsFidPadded = PadToMultiple(vtsFidBuf.ToArray(), SectorSize);
        Put(PartitionStartLba + 6, BuildUdfFe(6, isDir: true, linkCount: 1, vtsFidBuf.Count, dataLbn: 7, uid: 17, dt));
        Put(PartitionStartLba + 7, vtsFidPadded);

        // --- 4. VIDEO_TS.IFO & VIDEO_TS.BUP (+ optional Play All VTS_xx_0.IFO/.BUP) ---
        Put(vmgIfoLba, vmgBytes);
        Put(vmgBupLba, vmgBytes);
        if (playAllIfoBytes is not null && playAllIfoLba is int paIfoLba)
        {
            Put(paIfoLba, playAllIfoBytes);
            Put(playAllBupLba, playAllIfoBytes);
        }

        // --- 5. Optional 16-sector Trailing AVDP for last open track ---
        byte[]? trailingImg = null;
        int trailingStart = 0;
        if (hasTrailingAvdp)
        {
            trailingStart = analysis.TrailingTrackStartLba;
            trailingImg = new byte[TrailingAvdpSectors * SectorSize];
            int lastLba = trailingStart + TrailingAvdpSectors - 1;
            byte[] avdpEnd = BuildUdfAvdp(lastLba, mvdsLoc: 32, rvdsLoc: 48);
            Buffer.BlockCopy(avdpEnd, 0, trailingImg, (TrailingAvdpSectors - 1) * SectorSize, SectorSize);
        }

        var images = new FinalizationImages(
            Track1Image: t1,
            TrailingAvdpImage: trailingImg,
            TrailingStartLba: trailingStart,
            TotalDiscSectors: totalDiscSectors,
            PartitionStartLba: PartitionStartLba,
            PartitionLengthSectors: partitionLength,
            VideoTsIfoLba: vmgIfoLba,
            VideoTsBupLba: vmgBupLba,
            Files: allFiles);

        ValidateFinalizationImages(images);
        return images;
    }

    /// <summary>
    /// Verifies ISO9660 PVD, UDF 1.02 Descriptor Tag checksums and CRC-ITU values,
    /// and VIDEO_TS.IFO/BUP headers before any physical write occurs.
    /// </summary>
    public static void ValidateFinalizationImages(FinalizationImages images)
    {
        ArgumentNullException.ThrowIfNull(images);
        var t1 = images.Track1Image;
        if (t1.Length < MinTrack1Sectors * SectorSize || t1.Length % (EccBlockSectors * SectorSize) != 0)
            throw new InvalidOperationException("Track 1 image length is not 16-sector ECC aligned.");

        // Check ISO9660 PVD + VDST + VRS
        if (!t1.AsSpan(16 * SectorSize + 1, 5).SequenceEqual("CD001"u8))
            throw new InvalidOperationException("Invalid ISO9660 Primary Volume Descriptor.");
        if (!t1.AsSpan(18 * SectorSize + 1, 5).SequenceEqual("BEA01"u8) ||
            !t1.AsSpan(19 * SectorSize + 1, 5).SequenceEqual("NSR02"u8) ||
            !t1.AsSpan(20 * SectorSize + 1, 5).SequenceEqual("TEA01"u8))
            throw new InvalidOperationException("Invalid UDF Volume Recognition Sequence.");

        // Validate MVDS, RVDS, LVID, AVDP, FSD, root/AUDIO_TS/VIDEO_TS FEs
        int[] absTagLbas = [32, 33, 34, 35, 36, 37, 48, 49, 50, 51, 52, 53, 64, 65, 256];
        foreach (int lba in absTagLbas)
            VerifyUdfDescriptorTag(t1.AsSpan(lba * SectorSize, SectorSize), expectedLocation: lba);

        VerifyUdfDescriptorTag(t1.AsSpan(PartitionStartLba * SectorSize, SectorSize), expectedLocation: 0);
        VerifyUdfDescriptorTag(t1.AsSpan((PartitionStartLba + 1) * SectorSize, SectorSize), expectedLocation: 1);
        VerifyUdfDescriptorTag(t1.AsSpan((PartitionStartLba + 2) * SectorSize, SectorSize), expectedLocation: 2);
        VerifyUdfDescriptorTag(t1.AsSpan((PartitionStartLba + 4) * SectorSize, SectorSize), expectedLocation: 4);
        VerifyUdfDescriptorTag(t1.AsSpan((PartitionStartLba + 6) * SectorSize, SectorSize), expectedLocation: 6);

        // Validate VIDEO_TS.IFO and VIDEO_TS.BUP headers
        if (!t1.AsSpan(images.VideoTsIfoLba * SectorSize, 12).SequenceEqual("DVDVIDEO-VMG"u8))
            throw new InvalidOperationException("Invalid VIDEO_TS.IFO header.");
        if (!t1.AsSpan(images.VideoTsBupLba * SectorSize, 12).SequenceEqual("DVDVIDEO-VMG"u8))
            throw new InvalidOperationException("Invalid VIDEO_TS.BUP header.");

        if (images.TrailingAvdpImage is not null)
        {
            int lastSecOff = images.TrailingAvdpImage.Length - SectorSize;
            int lastLba = images.TrailingStartLba + (images.TrailingAvdpImage.Length / SectorSize) - 1;
            VerifyUdfDescriptorTag(images.TrailingAvdpImage.AsSpan(lastSecOff, SectorSize), expectedLocation: lastLba);
        }
    }

    public Task<DvdFinalizationResult> FinalizeDiscAsync(
        DvdFinalizationOptions options,
        UnfinalizedDiscAnalysis? precomputedAnalysis = null,
        IProgress<BurnProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Drive);

        return Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            string letter = options.Drive.Letter;
            using var _sleep = SystemPowerHelper.PreventSleep($"Finalizing DVD in {letter}:");

            progress?.Report(new BurnProgress(BurnPhase.Preparing, 2, Message: "Inspecting unfinalized DVD-R..."));
            ct.ThrowIfCancellationRequested();

            var analysis = precomputedAnalysis is not null && precomputedAnalysis.DriveLetter.Equals(letter, StringComparison.OrdinalIgnoreCase)
                ? precomputedAnalysis
                : InspectDisc(letter, ct);

            if (!analysis.CanFinalize)
                throw new InvalidOperationException(analysis.BlockingReason);

            string volLabel = SanitizeVolumeLabel(string.IsNullOrWhiteSpace(options.VolumeLabel)
                ? analysis.SuggestedVolumeLabel
                : options.VolumeLabel);

            progress?.Report(new BurnProgress(BurnPhase.Preparing, 8, Message: $"Building DVD-Video filesystem ({volLabel})..."));
            ct.ThrowIfCancellationRequested();

            var images = BuildFinalizationImages(analysis, volLabel, includePlayAllTitle: options.IncludePlayAllTitle);
            DiagnosticLogger.Info("DvdFinalizer",
                $"Starting finalization on {letter}: label='{volLabel}', titles={analysis.Titles.Count}, " +
                $"files={images.Files.Count}, track1={analysis.Track1FreeSectors}s, trailing={(images.TrailingAvdpImage is not null ? images.TrailingStartLba : -1)}");

            using var handle = ScsiOpticalDevice.OpenDrive(letter, writeAccess: true);
            if (handle.IsInvalid)
                throw new IOException($"Could not open drive {letter}: for write access.");

            // Final pre-flight check directly on the open handle before locking/writing
            var preflight = ScsiOpticalDevice.QueryRawDiscHeaderInfo(handle)
                ?? throw new IOException("Could not read disc status before writing.");
            var t1Info = preflight.Tracks.FirstOrDefault(t => t.TrackNumber == 1);
            if (preflight.DiscStatus != 1 || t1Info is null || !t1Info.IsBlank || !t1Info.IsReservedTrack || t1Info.NextWritableAddress != 0)
                throw new InvalidOperationException("Disc state changed before finalization could begin. Please refresh and try again.");

            ct.ThrowIfCancellationRequested();

            ScsiOpticalDevice.SetTrayLock(letter, true);
            try
            {
                // 1. Set Write Parameters Mode Page 0x05 (Incremental, BUFE=1, MultiSession=0 for Lead-Out)
                progress?.Report(new BurnProgress(BurnPhase.Preparing, 12, Message: "Configuring DVD-R incremental write parameters..."));
                ScsiOpticalDevice.ConfigureDvdIncrementalFinalizeWriteParameters(handle);

                // 2. Write Track 1 (LBA 0..Track1FreeSectors-1) — point of no return on write-once DVD-R
                progress?.Report(new BurnProgress(BurnPhase.Burning, 15, Message: "Writing Track 1 (UDF/ISO9660 + VIDEO_TS)..."));
                ScsiOpticalDevice.WriteDataSectors10EccAligned(
                    handle,
                    startLba: 0,
                    images.Track1Image,
                    onBatchWritten: (done, total) =>
                    {
                        int pct = 15 + (int)(done * 40.0 / Math.Max(1, total));
                        progress?.Report(new BurnProgress(
                            BurnPhase.Burning,
                            Math.Clamp(pct, 15, 55),
                            Message: $"Writing Track 1 filesystem... {done}/{total} sectors"));
                    });

                ScsiOpticalDevice.SynchronizeCache10(handle);

                var t1After = ScsiOpticalDevice.QueryRawTrackDetails(handle, 1);
                if (t1After is not null && (t1After.NextWritableAddressValid || t1After.FreeBlocks > 0))
                {
                    progress?.Report(new BurnProgress(BurnPhase.ClosingSession, 57, Message: "Closing Track 1..."));
                    ScsiOpticalDevice.CloseTrackOrSessionImmed(handle, closeFunction: 0x01, trackNumber: 1);
                }

                // 3. Write optional trailing UDF AVDP into the open last track
                if (images.TrailingAvdpImage is not null && analysis.TrailingTrackNumber > 1)
                {
                    var trailingNow = ScsiOpticalDevice.QueryRawTrackDetails(handle, analysis.TrailingTrackNumber);
                    if (trailingNow is not null && trailingNow.NextWritableAddressValid && trailingNow.NextWritableAddress == images.TrailingStartLba)
                    {
                        progress?.Report(new BurnProgress(BurnPhase.Burning, 60, Message: $"Writing trailing UDF anchor (Track {analysis.TrailingTrackNumber})..."));
                        ScsiOpticalDevice.WriteDataSectors10EccAligned(handle, images.TrailingStartLba, images.TrailingAvdpImage);
                        ScsiOpticalDevice.SynchronizeCache10(handle);
                        progress?.Report(new BurnProgress(BurnPhase.ClosingSession, 64, Message: $"Closing Track {analysis.TrailingTrackNumber}..."));
                        ScsiOpticalDevice.CloseTrackOrSessionImmed(handle, closeFunction: 0x01, trackNumber: (ushort)analysis.TrailingTrackNumber);
                    }
                }

                // 4. Finalize disc (Lead-In + Lead-Out)
                progress?.Report(new BurnProgress(BurnPhase.ClosingSession, 68, Message: "Finalizing disc (writing Lead-In / Lead-Out)..."));
                ScsiOpticalDevice.CloseTrackOrSessionImmed(
                    handle,
                    closeFunction: 0x02,
                    trackNumber: 0,
                    onProgress: pct =>
                    {
                        int mapped = pct.HasValue ? 68 + (int)(pct.Value * 0.28) : 75;
                        string msg = pct.HasValue
                            ? $"Finalizing disc (Lead-In / Lead-Out)... {pct.Value:0}%"
                            : "Finalizing disc (Lead-In / Lead-Out)...";
                        progress?.Report(new BurnProgress(BurnPhase.ClosingSession, Math.Clamp(mapped, 68, 96), Message: msg));
                    });

                var postHeader = ScsiOpticalDevice.QueryRawDiscHeaderInfo(handle);
                int finalStatus = postHeader?.DiscStatus ?? 0;

                if (finalStatus != 2)
                {
                    progress?.Report(new BurnProgress(BurnPhase.ClosingSession, 96, Message: "Completing disc finalization..."));
                    ScsiOpticalDevice.CloseTrackOrSessionImmed(handle, closeFunction: 0x05, trackNumber: 0);
                    postHeader = ScsiOpticalDevice.QueryRawDiscHeaderInfo(handle);
                    finalStatus = postHeader?.DiscStatus ?? 0;
                }

                DiagnosticLogger.Info("DvdFinalizer",
                    $"Finalization finished on {letter}: disc_status={finalStatus}, elapsed={sw.Elapsed.TotalSeconds:0.1}s");

                progress?.Report(new BurnProgress(
                    BurnPhase.Completed,
                    100,
                    Message: $"Finalized '{volLabel}' ({analysis.Titles.Count} title(s), {images.Files.Count} files)."));

                return new DvdFinalizationResult(
                    DriveLetter: letter,
                    VolumeLabel: volLabel,
                    TitlesFinalized: analysis.Titles.Count,
                    FilesMapped: images.Files.Count,
                    DiscStatusAfter: finalStatus,
                    Elapsed: sw.Elapsed);
            }
            finally
            {
                ScsiOpticalDevice.SetTrayLock(letter, false);
                if (options.EjectAfterFinalize)
                {
                    try { ScsiOpticalDevice.EjectTray(letter); }
                    catch { }
                }
            }
        }, ct);
    }

    // =========================================================================
    // VTS IFO / LG Metadata Parsing Helpers
    // =========================================================================

    private sealed record PendingVtsIfo(
        int TrackNumber,
        int IfoStartLba,
        int IfoSectorCount,
        int VtsTtVobsOffset,
        int MinVobSectors,
        int ChapterCount,
        int CellCount,
        TimeSpan Duration,
        string VideoFormat,
        string AudioFormat,
        byte[] RawIfoBytes);

    private static PendingVtsIfo ParseVtsIfo(int trackNum, int ifoStartLba, int ifoSectors, byte[] ifo)
    {
        int vtsTtVobs = (int)BinaryPrimitives.ReadUInt32BigEndian(ifo.AsSpan(0xC4, 4));
        int pttSec = (int)BinaryPrimitives.ReadUInt32BigEndian(ifo.AsSpan(0xC8, 4));
        int pgcitSec = (int)BinaryPrimitives.ReadUInt32BigEndian(ifo.AsSpan(0xCC, 4));
        int cadtSec = (int)BinaryPrimitives.ReadUInt32BigEndian(ifo.AsSpan(0xE0, 4));

        // Video attributes at 0x200
        ushort vattr = BinaryPrimitives.ReadUInt16BigEndian(ifo.AsSpan(0x200, 2));
        int coding = (vattr >> 14) & 3;
        int std = (vattr >> 12) & 3; // 0=NTSC, 1=PAL
        int aspect = (vattr >> 10) & 3; // 0=4:3, 3=16:9
        int resBits = (vattr >> 3) & 3;
        string res = std == 1
            ? resBits switch { 0 => "720×576", 1 => "704×576", 2 => "352×576", _ => "352×288" }
            : resBits switch { 0 => "720×480", 1 => "704×480", 2 => "352×480", _ => "352×240" };
        string videoFmt = $"{(std == 1 ? "PAL" : "NTSC")} {res} {(aspect == 3 ? "16:9" : "4:3")} MPEG-{coding + 1}";

        // Audio attributes at 0x202..
        int numAud = BinaryPrimitives.ReadUInt16BigEndian(ifo.AsSpan(0x202, 2));
        string audioFmt = "No Audio";
        if (numAud > 0 && ifo.Length >= 0x20C)
        {
            ulong aattr = BinaryPrimitives.ReadUInt64BigEndian(ifo.AsSpan(0x204, 8));
            int acode = (int)((aattr >> 61) & 7);
            string acodeName = acode switch { 0 => "AC-3", 2 => "MPEG-1", 3 => "MPEG-2", 4 => "LPCM", 6 => "DTS", _ => $"Audio({acode})" };
            int ch = (int)((aattr >> 48) & 7) + 1;
            audioFmt = $"{acodeName} {ch}ch";
        }

        // Chapters from VTS_PTT_SRPT
        int nrPtts = 1;
        if (pttSec > 0 && pttSec * SectorSize + 12 <= ifo.Length)
        {
            int pttOff = pttSec * SectorSize;
            uint pttLast = BinaryPrimitives.ReadUInt32BigEndian(ifo.AsSpan(pttOff + 4, 4));
            uint t1Off = BinaryPrimitives.ReadUInt32BigEndian(ifo.AsSpan(pttOff + 8, 4));
            if (pttLast >= t1Off)
                nrPtts = Math.Max(1, (int)((pttLast + 1 - t1Off) / 4));
        }

        // Duration & cells from VTS_PGCIT
        int nrCells = 1;
        TimeSpan duration = TimeSpan.Zero;
        if (pgcitSec > 0 && pgcitSec * SectorSize + 16 <= ifo.Length)
        {
            int off = pgcitSec * SectorSize;
            int pgcOff = off + (int)BinaryPrimitives.ReadUInt32BigEndian(ifo.AsSpan(off + 12, 4));
            if (pgcOff + 12 <= ifo.Length)
            {
                nrCells = Math.Max(1, (int)ifo[pgcOff + 3]);
                int h = Bcd(ifo[pgcOff + 4]);
                int m = Bcd(ifo[pgcOff + 5]);
                int s = Bcd(ifo[pgcOff + 6]);
                duration = new TimeSpan(h, m, s);
            }
        }

        // Min VOB sector count from VTS_C_ADT
        int minVobSectors = 0;
        if (cadtSec > 0 && cadtSec * SectorSize + 8 <= ifo.Length)
        {
            int off = cadtSec * SectorSize;
            uint lastByte = BinaryPrimitives.ReadUInt32BigEndian(ifo.AsSpan(off + 4, 4));
            int entries = (int)((lastByte + 1 - 8) / 12);
            for (int i = 0; i < entries && off + 8 + (i + 1) * 12 <= ifo.Length; i++)
            {
                int endSec = (int)BinaryPrimitives.ReadUInt32BigEndian(ifo.AsSpan(off + 8 + i * 12 + 8, 4));
                if (endSec + 1 > minVobSectors)
                    minVobSectors = endSec + 1;
            }
        }

        return new PendingVtsIfo(
            trackNum,
            ifoStartLba,
            ifoSectors,
            vtsTtVobs,
            minVobSectors,
            nrPtts,
            nrCells,
            duration,
            videoFmt,
            audioFmt,
            ifo);
    }

    private static int? FindVobStartLba(Microsoft.Win32.SafeHandles.SafeFileHandle handle, int trackStart, int written, int expectedLba)
    {
        int trackEnd = trackStart + written - 1;
        int[] candidates = expectedLba >= trackStart && expectedLba <= trackEnd
            ? [expectedLba, trackStart + 32, trackStart]
            : [trackStart + 32, trackStart];

        foreach (int cand in candidates)
        {
            if (cand < trackStart || cand > trackEnd) continue;
            byte[]? probe = ScsiOpticalDevice.ReadDataSectors10(handle, cand, 1);
            if (probe is not null && UnfinalizedDvdReader.IsMpeg2PackSector(probe))
                return cand;
        }
        return null;
    }

    private static bool IsLgMetadataHeader(ReadOnlySpan<byte> data) =>
        data.Length >= 4 && data[0] == (byte)'L' && data[1] == (byte)'G' && data[2] == 0 && data[3] == 0;

    internal static string? TryExtractLgTitleLabel(ReadOnlySpan<byte> trackHead)
    {
        if (trackHead.Length < 2 * SectorSize)
            return null;

        var sec1 = trackHead.Slice(SectorSize, SectorSize);
        if (!IsLgMetadataHeader(sec1))
            return null;

        // LG recorder stores UTF-16BE title strings inside 0x90-byte entries starting at 0x080
        var candidates = new List<string>();
        for (int i = 0; i < 12; i++)
        {
            int entryOff = 0x80 + i * 0x90;
            if (entryOff + 0x40 > sec1.Length) break;
            var entry = sec1.Slice(entryOff, Math.Min(0x90, sec1.Length - entryOff));

            // Title text begins after the 0x03 0xF2 0x00 0x00 marker (usually at +0x1A)
            int textStart = -1;
            for (int j = 0; j + 6 < entry.Length; j++)
            {
                if (entry[j] == 0x03 && entry[j + 1] == 0xF2 && entry[j + 2] == 0x00 && entry[j + 3] == 0x00)
                {
                    textStart = j + 4;
                    break;
                }
            }
            if (textStart < 0) continue;

            int end = textStart;
            while (end + 1 < entry.Length && !(entry[end] == 0 && entry[end + 1] == 0))
                end += 2;

            if (end > textStart)
            {
                string decoded = Encoding.BigEndianUnicode.GetString(entry.Slice(textStart, end - textStart)).Trim();
                if (decoded.Length >= 3)
                    candidates.Add(decoded);
            }
        }

        // Prefer a short clean user-entered title (without comma/EPG broadcast suffix) if present
        string? best = candidates.FirstOrDefault(c => !c.Contains(',')) ?? candidates.FirstOrDefault();
        return best;
    }

    private static int Bcd(byte b) => ((b >> 4) * 10) + (b & 0x0F);

    private static bool StartsWithAscii(ReadOnlySpan<byte> data, string ascii)
    {
        if (data.Length < ascii.Length) return false;
        for (int i = 0; i < ascii.Length; i++)
        {
            if (data[i] != (byte)ascii[i]) return false;
        }
        return true;
    }

    private static int AlignUp(int value, int alignment) =>
        ((value + alignment - 1) / alignment) * alignment;

    private static string FormatProfileName(ushort profile) => profile switch
    {
        0x0008 => "CD-ROM",
        0x0009 => "CD-R",
        0x000A => "CD-RW",
        0x0010 => "DVD-ROM",
        0x0011 => "DVD-R Sequential",
        0x0012 => "DVD-RAM",
        0x0013 => "DVD-RW Restricted Overwrite",
        0x0014 => "DVD-RW Sequential",
        0x0015 => "DVD-R DL Sequential",
        0x0016 => "DVD-R DL Layer Jump",
        0x001A => "DVD+RW",
        0x001B => "DVD+R",
        0x002B => "DVD+R DL",
        0x0040 => "BD-ROM",
        0x0041 or 0x0042 => "BD-R",
        0x0043 => "BD-RE",
        _ => profile == 0 ? "Unknown" : $"Optical Media (0x{profile:X4})"
    };

    // =========================================================================
    // VIDEO_TS.IFO (VMG) Builder
    // =========================================================================

    private static byte ToBcd(int value)
    {
        int clamped = Math.Clamp(value, 0, 99);
        return (byte)(((clamped / 10) << 4) | (clamped % 10));
    }

    private static void WriteDvdBcdDuration(Span<byte> dst4, TimeSpan duration, byte frameRateFlags)
    {
        int totalHours = (int)duration.TotalHours;
        dst4[0] = ToBcd(Math.Min(totalHours, 99));
        dst4[1] = ToBcd(duration.Minutes);
        dst4[2] = ToBcd(duration.Seconds);
        dst4[3] = (byte)(frameRateFlags & 0xC0); // 0 frames, preserve 25fps (0x40) / 29.97fps (0xC0) flag
    }

    private static List<FinalizedFileEntry> BuildPlayAllVobAliases(
        int playAllVtsNum,
        IReadOnlyList<(int StartLba, int SectorCount)> physicalVobChunks)
    {
        var buckets = new List<List<(int StartLba, long SizeBytes)>>();
        var current = new List<(int StartLba, long SizeBytes)>();
        int currentSectors = 0;

        foreach (var chunk in physicalVobChunks)
        {
            if (current.Count > 0 && currentSectors + chunk.SectorCount > MaxVobSectors)
            {
                buckets.Add(current);
                current = new List<(int StartLba, long SizeBytes)>();
                currentSectors = 0;
            }
            current.Add((chunk.StartLba, (long)chunk.SectorCount * SectorSize));
            currentSectors += chunk.SectorCount;
        }
        if (current.Count > 0)
            buckets.Add(current);

        if (buckets.Count > 9)
            throw new InvalidOperationException(
                $"Play All VOB aliases require {buckets.Count} files, exceeding DVD-Video limit of 9 VOB files per VTS.");

        var result = new List<FinalizedFileEntry>(buckets.Count);
        for (int i = 0; i < buckets.Count; i++)
        {
            var extents = buckets[i];
            long totalBytes = extents.Sum(e => e.SizeBytes);
            result.Add(new FinalizedFileEntry(
                FileName: $"VTS_{playAllVtsNum:00}_{i + 1}.VOB",
                StartLba: extents[0].StartLba,
                SizeBytes: totalBytes,
                Extents: extents.Count > 1 ? extents : null));
        }
        return result;
    }

    private static byte[] BuildPlayAllVtsIfo(
        IReadOnlyList<DiscoveredVtsTitle> titles,
        int allVtsIfoLba,
        int firstAllVobLba,
        out int allVtsBupLba,
        out int chapterCount)
    {
        // Determine frame rate flag from title 1 PGC (default 25fps = 0x40)
        byte frameRateFlags = 0x40;
        byte[]? firstPgcTemplate = null;
        if (titles[0].RawIfoBytes.Length >= SectorSize)
        {
            var r0 = titles[0].RawIfoBytes;
            uint pgcit0 = BinaryPrimitives.ReadUInt32BigEndian(r0.AsSpan(0xCC, 4));
            if (pgcit0 > 0 && (int)pgcit0 * SectorSize + 16 <= r0.Length)
            {
                int off0 = (int)pgcit0 * SectorSize;
                int pgc0 = off0 + (int)BinaryPrimitives.ReadUInt32BigEndian(r0.AsSpan(off0 + 12, 4));
                if (pgc0 + 0xEC <= r0.Length)
                {
                    firstPgcTemplate = r0.AsSpan(pgc0, 0xEC).ToArray();
                    if ((firstPgcTemplate[7] & 0xC0) != 0)
                        frameRateFlags = (byte)(firstPgcTemplate[7] & 0xC0);
                }
            }
        }

        var cells = new List<(byte[] Playback24, ushort VobId, byte CellId, uint StartSec, uint EndSec)>();
        var programMap = new List<byte>();
        var vobus = new List<uint>();

        uint vobBase = 0;
        for (int tIdx = 0; tIdx < titles.Count; tIdx++)
        {
            var title = titles[tIdx];
            var rawIfo = title.RawIfoBytes;
            ushort vobId = (ushort)(tIdx + 1);
            bool extractedCells = false;

            if (rawIfo.Length >= SectorSize)
            {
                uint pgcitSec = BinaryPrimitives.ReadUInt32BigEndian(rawIfo.AsSpan(0xCC, 4));
                if (pgcitSec > 0 && (int)pgcitSec * SectorSize + 16 <= rawIfo.Length)
                {
                    int off = (int)pgcitSec * SectorSize;
                    int pgcOff = off + (int)BinaryPrimitives.ReadUInt32BigEndian(rawIfo.AsSpan(off + 12, 4));
                    if (pgcOff + 0xEC <= rawIfo.Length)
                    {
                        int nrProgs = rawIfo[pgcOff + 2];
                        int nrCells = rawIfo[pgcOff + 3];
                        int srcProgMapOff = BinaryPrimitives.ReadUInt16BigEndian(rawIfo.AsSpan(pgcOff + 0xE6, 2));
                        int srcCellPlayOff = BinaryPrimitives.ReadUInt16BigEndian(rawIfo.AsSpan(pgcOff + 0xE8, 2));

                        if (nrCells > 0 && srcCellPlayOff > 0 && pgcOff + srcCellPlayOff + nrCells * 24 <= rawIfo.Length)
                        {
                            int baseCellIdx = cells.Count;
                            for (int c = 0; c < nrCells; c++)
                            {
                                var pb = rawIfo.AsSpan(pgcOff + srcCellPlayOff + c * 24, 24).ToArray();
                                if (c == 0 && tIdx > 0)
                                {
                                    // Title boundary: non-seamless + STC discontinuity
                                    pb[0] = (byte)((pb[0] & ~0x08) | 0x02);
                                }

                                uint firstSec = BinaryPrimitives.ReadUInt32BigEndian(pb.AsSpan(0x08, 4)) + vobBase;
                                uint ilvuEnd = BinaryPrimitives.ReadUInt32BigEndian(pb.AsSpan(0x0C, 4));
                                uint lastVobu = BinaryPrimitives.ReadUInt32BigEndian(pb.AsSpan(0x10, 4)) + vobBase;
                                uint lastSec = BinaryPrimitives.ReadUInt32BigEndian(pb.AsSpan(0x14, 4)) + vobBase;

                                BinaryPrimitives.WriteUInt32BigEndian(pb.AsSpan(0x08, 4), firstSec);
                                if (ilvuEnd != 0)
                                    BinaryPrimitives.WriteUInt32BigEndian(pb.AsSpan(0x0C, 4), ilvuEnd + vobBase);
                                BinaryPrimitives.WriteUInt32BigEndian(pb.AsSpan(0x10, 4), lastVobu);
                                BinaryPrimitives.WriteUInt32BigEndian(pb.AsSpan(0x14, 4), lastSec);

                                cells.Add((pb, vobId, (byte)Math.Min(255, c + 1), firstSec, lastSec));
                            }

                            if (nrProgs > 0 && srcProgMapOff > 0 && pgcOff + srcProgMapOff + nrProgs <= rawIfo.Length)
                            {
                                for (int p = 0; p < nrProgs && programMap.Count < 255; p++)
                                {
                                    int mapped = baseCellIdx + rawIfo[pgcOff + srcProgMapOff + p];
                                    programMap.Add((byte)Math.Min(255, mapped));
                                }
                            }
                            else if (programMap.Count < 255)
                            {
                                programMap.Add((byte)Math.Min(255, baseCellIdx + 1));
                            }

                            extractedCells = true;
                        }
                    }
                }

                bool extractedVobus = false;
                uint vobuSec = BinaryPrimitives.ReadUInt32BigEndian(rawIfo.AsSpan(0xE4, 4));
                if (vobuSec > 0 && (int)vobuSec * SectorSize + 4 <= rawIfo.Length)
                {
                    int vOff = (int)vobuSec * SectorSize;
                    uint endByte = BinaryPrimitives.ReadUInt32BigEndian(rawIfo.AsSpan(vOff, 4));
                    if (endByte >= 7 && vOff + (int)endByte + 1 <= rawIfo.Length)
                    {
                        int count = (int)((endByte + 1 - 4) / 4);
                        for (int v = 0; v < count; v++)
                        {
                            uint entry = BinaryPrimitives.ReadUInt32BigEndian(rawIfo.AsSpan(vOff + 4 + v * 4, 4));
                            vobus.Add(entry + vobBase);
                        }
                        extractedVobus = count > 0;
                    }
                }
                if (!extractedVobus)
                    vobus.Add(vobBase);
            }
            else
            {
                vobus.Add(vobBase);
            }

            if (!extractedCells)
            {
                uint startSec = vobBase;
                uint endSec = vobBase + (uint)Math.Max(0, title.VobSectorCount - 1);
                var pb = new byte[24];
                pb[0] = tIdx > 0 ? (byte)0x02 : (byte)0x00;
                WriteDvdBcdDuration(pb.AsSpan(4, 4), title.Duration, frameRateFlags);
                BinaryPrimitives.WriteUInt32BigEndian(pb.AsSpan(0x08, 4), startSec);
                BinaryPrimitives.WriteUInt32BigEndian(pb.AsSpan(0x10, 4), startSec);
                BinaryPrimitives.WriteUInt32BigEndian(pb.AsSpan(0x14, 4), endSec);
                cells.Add((pb, vobId, 1, startSec, endSec));
                if (programMap.Count < 255)
                    programMap.Add((byte)Math.Min(255, cells.Count));
            }

            vobBase += (uint)title.VobSectorCount;
        }

        // Guard PGC 1-byte cell count limit (max 255 cells)
        if (cells.Count > 255)
        {
            cells.Clear();
            programMap.Clear();
            uint cur = 0;
            for (int tIdx = 0; tIdx < titles.Count && cells.Count < 255; tIdx++)
            {
                var title = titles[tIdx];
                uint startSec = cur;
                uint endSec = cur + (uint)Math.Max(0, title.VobSectorCount - 1);
                var pb = new byte[24];
                pb[0] = tIdx > 0 ? (byte)0x02 : (byte)0x00;
                WriteDvdBcdDuration(pb.AsSpan(4, 4), title.Duration, frameRateFlags);
                BinaryPrimitives.WriteUInt32BigEndian(pb.AsSpan(0x08, 4), startSec);
                BinaryPrimitives.WriteUInt32BigEndian(pb.AsSpan(0x10, 4), startSec);
                BinaryPrimitives.WriteUInt32BigEndian(pb.AsSpan(0x14, 4), endSec);
                cells.Add((pb, (ushort)(tIdx + 1), 1, startSec, endSec));
                programMap.Add((byte)cells.Count);
                cur += (uint)title.VobSectorCount;
            }
        }

        chapterCount = Math.Clamp(programMap.Count, 1, 99);
        TimeSpan totalDuration = TimeSpan.Zero;
        foreach (var t in titles)
            totalDuration += t.Duration;

        // Build VTS_PTT_SRPT (Sector 1)
        int pttBytesLen = 12 + chapterCount * 4;
        int pttSectors = (pttBytesLen + SectorSize - 1) / SectorSize;
        var pttSec = new byte[pttSectors * SectorSize];
        BinaryPrimitives.WriteUInt16BigEndian(pttSec.AsSpan(0, 2), 1); // nr_of_srpts
        BinaryPrimitives.WriteUInt32BigEndian(pttSec.AsSpan(4, 4), (uint)(pttBytesLen - 1));
        BinaryPrimitives.WriteUInt32BigEndian(pttSec.AsSpan(8, 4), 12); // title 1 PTT table offset
        for (int p = 0; p < chapterCount; p++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(pttSec.AsSpan(12 + p * 4, 2), 1); // pgcn = 1
            BinaryPrimitives.WriteUInt16BigEndian(pttSec.AsSpan(12 + p * 4 + 2, 2), (ushort)(p + 1)); // pgn
        }

        // Build PGC inside VTS_PGCIT (include an explicit Exit post-command so the PGC stops cleanly)
        int cmdTblOff = 0xEC;
        int cmdTblLen = 16; // 8-byte header (0 pre, 1 post, 0 cell) + 8-byte Exit (30 01 00 00 00 00 00 00)
        int progMapOff = cmdTblOff + cmdTblLen;
        int cellPlayOff = progMapOff + ((programMap.Count + 1) & ~1); // align to 2 bytes
        int cellPosOff = cellPlayOff + cells.Count * 24;
        int pgcLen = cellPosOff + cells.Count * 4;
        var pgc = new byte[pgcLen];
        if (firstPgcTemplate is not null)
        {
            firstPgcTemplate.AsSpan(0, 0xEC).CopyTo(pgc);
            pgc.AsSpan(0xE4, 8).Clear();
        }
        else
        {
            BinaryPrimitives.WriteUInt16BigEndian(pgc.AsSpan(0x0C, 2), 0x8000); // Audio stream 0 active
        }
        pgc[0x02] = (byte)programMap.Count;
        pgc[0x03] = (byte)cells.Count;
        WriteDvdBcdDuration(pgc.AsSpan(0x04, 4), totalDuration, frameRateFlags);
        BinaryPrimitives.WriteUInt16BigEndian(pgc.AsSpan(0xE4, 2), (ushort)cmdTblOff);
        BinaryPrimitives.WriteUInt16BigEndian(pgc.AsSpan(0xE6, 2), (ushort)progMapOff);
        BinaryPrimitives.WriteUInt16BigEndian(pgc.AsSpan(0xE8, 2), (ushort)cellPlayOff);
        BinaryPrimitives.WriteUInt16BigEndian(pgc.AsSpan(0xEA, 2), (ushort)cellPosOff);

        // PGC Command Table: 0 pre-commands, 1 post-command (Exit), 0 cell-commands
        BinaryPrimitives.WriteUInt16BigEndian(pgc.AsSpan(cmdTblOff + 2, 2), 1); // nr_of_post
        BinaryPrimitives.WriteUInt16BigEndian(pgc.AsSpan(cmdTblOff + 6, 2), (ushort)(cmdTblLen - 1)); // last_byte
        pgc[cmdTblOff + 8] = 0x30;
        pgc[cmdTblOff + 9] = 0x01; // Exit

        for (int p = 0; p < programMap.Count; p++)
            pgc[progMapOff + p] = programMap[p];
        for (int c = 0; c < cells.Count; c++)
        {
            cells[c].Playback24.CopyTo(pgc.AsSpan(cellPlayOff + c * 24, 24));
            BinaryPrimitives.WriteUInt16BigEndian(pgc.AsSpan(cellPosOff + c * 4, 2), cells[c].VobId);
            pgc[cellPosOff + c * 4 + 2] = cells[c].CellId;
        }

        int pgcitBytesLen = 16 + pgc.Length;
        int pgcitSectors = (pgcitBytesLen + SectorSize - 1) / SectorSize;
        var pgcitBuf = new byte[pgcitSectors * SectorSize];
        BinaryPrimitives.WriteUInt16BigEndian(pgcitBuf.AsSpan(0, 2), 1); // nr_of_pgci_srp
        BinaryPrimitives.WriteUInt32BigEndian(pgcitBuf.AsSpan(4, 4), (uint)(pgcitBytesLen - 1));
        BinaryPrimitives.WriteUInt32BigEndian(pgcitBuf.AsSpan(8, 4), 0x81000000); // Title 1 entry PGC
        BinaryPrimitives.WriteUInt32BigEndian(pgcitBuf.AsSpan(12, 4), 16);
        pgc.CopyTo(pgcitBuf.AsSpan(16));

        // Build VTS_C_ADT
        int cadtBytesLen = 8 + cells.Count * 12;
        int cadtSectors = (cadtBytesLen + SectorSize - 1) / SectorSize;
        var cadtBuf = new byte[cadtSectors * SectorSize];
        BinaryPrimitives.WriteUInt16BigEndian(cadtBuf.AsSpan(0, 2), (ushort)titles.Count);
        BinaryPrimitives.WriteUInt32BigEndian(cadtBuf.AsSpan(4, 4), (uint)(cadtBytesLen - 1));
        for (int c = 0; c < cells.Count; c++)
        {
            int o = 8 + c * 12;
            BinaryPrimitives.WriteUInt16BigEndian(cadtBuf.AsSpan(o, 2), cells[c].VobId);
            cadtBuf[o + 2] = cells[c].CellId;
            BinaryPrimitives.WriteUInt32BigEndian(cadtBuf.AsSpan(o + 4, 4), cells[c].StartSec);
            BinaryPrimitives.WriteUInt32BigEndian(cadtBuf.AsSpan(o + 8, 4), cells[c].EndSec);
        }

        // Build VTS_VOBU_ADMAP
        int vobuBytesLen = 4 + vobus.Count * 4;
        int vobuSectors = (vobuBytesLen + SectorSize - 1) / SectorSize;
        var vobuBuf = new byte[vobuSectors * SectorSize];
        BinaryPrimitives.WriteUInt32BigEndian(vobuBuf.AsSpan(0, 4), (uint)(vobuBytesLen - 1));
        for (int v = 0; v < vobus.Count; v++)
            BinaryPrimitives.WriteUInt32BigEndian(vobuBuf.AsSpan(4 + v * 4, 4), vobus[v]);

        int pttStartSec = 1;
        int pgcitStartSec = pttStartSec + pttSectors;
        int cadtStartSec = pgcitStartSec + pgcitSectors;
        int vobuStartSec = cadtStartSec + cadtSectors;
        int ifoSectors = vobuStartSec + vobuSectors;

        allVtsBupLba = AlignUp(allVtsIfoLba + ifoSectors + EccBlockSectors, EccBlockSectors);
        int vtsLastSector = (allVtsBupLba - allVtsIfoLba) + ifoSectors - 1;

        var sec0 = new byte[SectorSize];
        "DVDVIDEO-VTS"u8.CopyTo(sec0.AsSpan(0, 12));
        BinaryPrimitives.WriteUInt32BigEndian(sec0.AsSpan(0x0C, 4), (uint)vtsLastSector);
        BinaryPrimitives.WriteUInt32BigEndian(sec0.AsSpan(0x1C, 4), (uint)(ifoSectors - 1));
        BinaryPrimitives.WriteUInt16BigEndian(sec0.AsSpan(0x20, 2), 0x0011);
        if (titles[0].RawIfoBytes.Length >= 0x400)
        {
            titles[0].RawIfoBytes.AsSpan(0x22, 4).CopyTo(sec0.AsSpan(0x22, 4));
            titles[0].RawIfoBytes.AsSpan(0x100, 0x300).CopyTo(sec0.AsSpan(0x100, 0x300));
        }
        BinaryPrimitives.WriteUInt32BigEndian(sec0.AsSpan(0x80, 4), 0x000007FF);
        BinaryPrimitives.WriteUInt32BigEndian(sec0.AsSpan(0xC0, 4), 0); // vtsm_vobs
        BinaryPrimitives.WriteUInt32BigEndian(sec0.AsSpan(0xC4, 4), firstAllVobLba > allVtsIfoLba ? (uint)(firstAllVobLba - allVtsIfoLba) : (uint)ifoSectors);
        BinaryPrimitives.WriteUInt32BigEndian(sec0.AsSpan(0xC8, 4), (uint)pttStartSec);
        BinaryPrimitives.WriteUInt32BigEndian(sec0.AsSpan(0xCC, 4), (uint)pgcitStartSec);
        BinaryPrimitives.WriteUInt32BigEndian(sec0.AsSpan(0xE0, 4), (uint)cadtStartSec);
        BinaryPrimitives.WriteUInt32BigEndian(sec0.AsSpan(0xE4, 4), (uint)vobuStartSec);

        return Concat(sec0, pttSec, pgcitBuf, cadtBuf, vobuBuf);
    }

    private static byte[] BuildVmgIfo(
        IReadOnlyList<DiscoveredVtsTitle> titles,
        int vmgIfoLba,
        out int vmgBupLba,
        (int IfoStartLba, int ChapterCount)? playAllEntry = null)
    {
        int nVts = titles.Count + (playAllEntry.HasValue ? 1 : 0);
        int atrtByteSize = 8 + 4 * nVts + 0x308 * nVts;
        int atrtSectors = (atrtByteSize + SectorSize - 1) / SectorSize;
        int ifoSectors = 3 + atrtSectors; // Sec 0: VMGI_MAT+FP_PGC, Sec 1: TT_SRPT, Sec 2: VMGM_PGCI_UT, Sec 3..: VMG_VTS_ATRT

        // Place VIDEO_TS.BUP in a separate 16-sector ECC block with at least 1 ECC block separation
        vmgBupLba = AlignUp(vmgIfoLba + ifoSectors + EccBlockSectors, EccBlockSectors);
        int vmgLastSector = (vmgBupLba - vmgIfoLba) + ifoSectors - 1;

        var sec0 = new byte[SectorSize];
        "DVDVIDEO-VMG"u8.CopyTo(sec0.AsSpan(0, 12));
        BinaryPrimitives.WriteUInt32BigEndian(sec0.AsSpan(0x0C, 4), (uint)vmgLastSector);
        BinaryPrimitives.WriteUInt32BigEndian(sec0.AsSpan(0x1C, 4), (uint)(ifoSectors - 1));
        BinaryPrimitives.WriteUInt16BigEndian(sec0.AsSpan(0x20, 2), 0x0011);
        BinaryPrimitives.WriteUInt32BigEndian(sec0.AsSpan(0x22, 4), 0x00000000); // Region free
        BinaryPrimitives.WriteUInt16BigEndian(sec0.AsSpan(0x26, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(sec0.AsSpan(0x28, 2), 1);
        sec0[0x2A] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(sec0.AsSpan(0x3E, 2), (ushort)nVts);
        "CDBURNER10_FINALIZE"u8.CopyTo(sec0.AsSpan(0x40));
        BinaryPrimitives.WriteUInt32BigEndian(sec0.AsSpan(0x84, 4), 0x00000400); // FP_PGC offset
        BinaryPrimitives.WriteUInt32BigEndian(sec0.AsSpan(0xC0, 4), 0);          // vmgm_vobs
        BinaryPrimitives.WriteUInt32BigEndian(sec0.AsSpan(0xC4, 4), 1);          // tt_srpt
        BinaryPrimitives.WriteUInt32BigEndian(sec0.AsSpan(0xC8, 4), 2);          // vmgm_pgci_ut
        BinaryPrimitives.WriteUInt32BigEndian(sec0.AsSpan(0xD0, 4), 3);          // vmg_vts_atrt

        if (titles[0].RawIfoBytes.Length >= 0x202)
            titles[0].RawIfoBytes.AsSpan(0x200, 2).CopyTo(sec0.AsSpan(0x100, 2));

        // FP_PGC at 0x400: JumpTT 1 (30 02 00 00 00 01 00 00)
        byte[] fpPgc = BuildDummyPgc([[0x30, 0x02, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00]]);
        fpPgc.CopyTo(sec0.AsSpan(0x400));
        BinaryPrimitives.WriteUInt32BigEndian(sec0.AsSpan(0x80, 4), (uint)(0x400 + fpPgc.Length - 1));

        // Sector 1: TT_SRPT
        var sec1 = new byte[SectorSize];
        BinaryPrimitives.WriteUInt16BigEndian(sec1.AsSpan(0, 2), (ushort)nVts);
        BinaryPrimitives.WriteUInt32BigEndian(sec1.AsSpan(4, 4), (uint)(8 + 12 * nVts - 1));
        for (int i = 0; i < titles.Count; i++)
        {
            var t = titles[i];
            int o = 8 + i * 12;
            sec1[o + 0] = 0x3C; // sequential, PTT/time search allowed
            sec1[o + 1] = 1;    // 1 angle
            BinaryPrimitives.WriteUInt16BigEndian(sec1.AsSpan(o + 2, 2), (ushort)Math.Clamp(t.ChapterCount, 1, 99));
            BinaryPrimitives.WriteUInt16BigEndian(sec1.AsSpan(o + 4, 2), 0);
            sec1[o + 6] = (byte)t.TitleNumber;
            sec1[o + 7] = 1;
            BinaryPrimitives.WriteUInt32BigEndian(sec1.AsSpan(o + 8, 4), (uint)t.IfoStartLba);
        }
        if (playAllEntry is var (paIfoLba, paChapters))
        {
            int o = 8 + titles.Count * 12;
            sec1[o + 0] = 0x3C;
            sec1[o + 1] = 1;
            BinaryPrimitives.WriteUInt16BigEndian(sec1.AsSpan(o + 2, 2), (ushort)Math.Clamp(paChapters, 1, 99));
            BinaryPrimitives.WriteUInt16BigEndian(sec1.AsSpan(o + 4, 2), 0);
            sec1[o + 6] = (byte)(titles.Count + 1);
            sec1[o + 7] = 1;
            BinaryPrimitives.WriteUInt32BigEndian(sec1.AsSpan(o + 8, 4), (uint)paIfoLba);
        }

        // Sector 2: VMGM_PGCI_UT (1 language unit 'en', PGC 1 = Title Menu -> JumpTT 1, PGC 2 = Exit)
        var sec2 = new byte[SectorSize];
        byte[] pgc1 = BuildDummyPgc([[0x30, 0x02, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00]]); // JumpTT 1
        byte[] pgc2 = BuildDummyPgc([[0x30, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]]); // Exit
        const int luOff = 16;
        const int pgc1Rel = 24;
        int pgc2Rel = pgc1Rel + pgc1.Length;
        int luEnd = pgc2Rel + pgc2.Length - 1;
        int utEnd = luOff + luEnd;

        BinaryPrimitives.WriteUInt16BigEndian(sec2.AsSpan(0, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(sec2.AsSpan(4, 4), (uint)utEnd);
        sec2[8] = (byte)'e';
        sec2[9] = (byte)'n';
        sec2[11] = 0x80; // Title menu exists
        BinaryPrimitives.WriteUInt32BigEndian(sec2.AsSpan(12, 4), luOff);

        BinaryPrimitives.WriteUInt16BigEndian(sec2.AsSpan(luOff, 2), 2);
        BinaryPrimitives.WriteUInt32BigEndian(sec2.AsSpan(luOff + 4, 4), (uint)luEnd);
        sec2[luOff + 8] = 0x82; // Entry ID: Title Menu
        BinaryPrimitives.WriteUInt32BigEndian(sec2.AsSpan(luOff + 12, 4), pgc1Rel);
        sec2[luOff + 16] = 0x00; // Non-entry PGC 2 (target of LG VTS post-command CallSS VMGM PGC 2)
        BinaryPrimitives.WriteUInt32BigEndian(sec2.AsSpan(luOff + 20, 4), (uint)pgc2Rel);

        pgc1.CopyTo(sec2.AsSpan(luOff + pgc1Rel));
        pgc2.CopyTo(sec2.AsSpan(luOff + pgc2Rel));

        // Sectors 3..(3+atrtSectors-1): VMG_VTS_ATRT
        var atrtBuf = new byte[atrtSectors * SectorSize];
        BinaryPrimitives.WriteUInt16BigEndian(atrtBuf.AsSpan(0, 2), (ushort)nVts);
        BinaryPrimitives.WriteUInt32BigEndian(atrtBuf.AsSpan(4, 4), (uint)(atrtByteSize - 1));
        int firstAttrOff = 8 + 4 * nVts;
        for (int i = 0; i < nVts; i++)
        {
            int off = firstAttrOff + i * 0x308;
            BinaryPrimitives.WriteUInt32BigEndian(atrtBuf.AsSpan(8 + i * 4, 4), (uint)off);
            BinaryPrimitives.WriteUInt32BigEndian(atrtBuf.AsSpan(off, 4), 0x00000307);
            var rawIfo = i < titles.Count ? titles[i].RawIfoBytes : titles[0].RawIfoBytes;
            if (rawIfo.Length >= 0x400)
            {
                rawIfo.AsSpan(0x22, 4).CopyTo(atrtBuf.AsSpan(off + 4, 4));
                rawIfo.AsSpan(0x100, 0x300).CopyTo(atrtBuf.AsSpan(off + 8, 0x300));
            }
        }

        return Concat(sec0, sec1, sec2, atrtBuf);
    }

    private static byte[] BuildDummyPgc(byte[][] preCommands)
    {
        int cmdLen = 8 + 8 * preCommands.Length;
        var pgc = new byte[0xEC + cmdLen];
        pgc[7] = 0x40; // 25fps timecode flag
        BinaryPrimitives.WriteUInt16BigEndian(pgc.AsSpan(0xE4, 2), 0xEC);
        BinaryPrimitives.WriteUInt16BigEndian(pgc.AsSpan(0xEC + 0, 2), (ushort)preCommands.Length);
        BinaryPrimitives.WriteUInt16BigEndian(pgc.AsSpan(0xEC + 6, 2), (ushort)(cmdLen - 1));
        for (int i = 0; i < preCommands.Length; i++)
            preCommands[i].CopyTo(pgc.AsSpan(0xEC + 8 + i * 8, 8));
        return pgc;
    }

    // =========================================================================
    // ISO9660 Builders
    // =========================================================================

    private static void WriteIsoBoth16(Span<byte> dst, ushort val)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(dst[..2], val);
        BinaryPrimitives.WriteUInt16BigEndian(dst.Slice(2, 2), val);
    }

    private static void WriteIsoBoth32(Span<byte> dst, uint val)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dst[..4], val);
        BinaryPrimitives.WriteUInt32BigEndian(dst.Slice(4, 4), val);
    }

    private static byte[] BuildIsoDirRecord(byte[] nameBytes, int lba, uint size, bool isDir, DateTime dt, bool multiExtent = false)
    {
        int rawLen = 33 + nameBytes.Length;
        int len = (rawLen & 1) == 1 ? rawLen + 1 : rawLen;
        var rec = new byte[len];
        rec[0] = (byte)len;
        rec[1] = 0;
        WriteIsoBoth32(rec.AsSpan(2, 8), (uint)lba);
        WriteIsoBoth32(rec.AsSpan(10, 8), size);
        rec[18] = (byte)Math.Clamp(dt.Year - 1900, 0, 255);
        rec[19] = (byte)dt.Month;
        rec[20] = (byte)dt.Day;
        rec[21] = (byte)dt.Hour;
        rec[22] = (byte)dt.Minute;
        rec[23] = (byte)dt.Second;
        rec[24] = 0;
        rec[25] = isDir ? (byte)0x02 : (multiExtent ? (byte)0x80 : (byte)0x00);
        WriteIsoBoth16(rec.AsSpan(28, 4), 1);
        rec[32] = (byte)nameBytes.Length;
        nameBytes.CopyTo(rec.AsSpan(33));
        return rec;
    }

    private static byte[] PackIsoDirectorySectors(IReadOnlyList<byte[]> records)
    {
        var output = new List<byte>(SectorSize);
        int posInSector = 0;

        foreach (var rec in records)
        {
            if (posInSector + rec.Length > SectorSize)
            {
                int pad = SectorSize - posInSector;
                for (int i = 0; i < pad; i++) output.Add(0);
                posInSector = 0;
            }
            output.AddRange(rec);
            posInSector += rec.Length;
        }

        if (posInSector > 0 || output.Count == 0)
        {
            int pad = SectorSize - posInSector;
            for (int i = 0; i < pad; i++) output.Add(0);
        }

        return output.ToArray();
    }

    private static byte[] BuildIsoPathTable(bool bigEndian, int rootLba, int audioLba, int videoLba)
    {
        using var ms = new MemoryStream();
        void AddEntry(byte[] name, int lba, ushort parent)
        {
            ms.WriteByte((byte)name.Length);
            ms.WriteByte(0);
            Span<byte> buf = stackalloc byte[6];
            if (bigEndian)
            {
                BinaryPrimitives.WriteUInt32BigEndian(buf[..4], (uint)lba);
                BinaryPrimitives.WriteUInt16BigEndian(buf.Slice(4, 2), parent);
            }
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(buf[..4], (uint)lba);
                BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(4, 2), parent);
            }
            ms.Write(buf);
            ms.Write(name);
            if ((name.Length & 1) == 1)
                ms.WriteByte(0);
        }

        AddEntry([0x00], rootLba, 1);
        AddEntry("AUDIO_TS"u8.ToArray(), audioLba, 1);
        AddEntry("VIDEO_TS"u8.ToArray(), videoLba, 1);
        return ms.ToArray();
    }

    private static byte[] BuildIsoPvd(
        string volId,
        int totalSectors,
        int lPathLba,
        int mPathLba,
        int pathTableBytes,
        byte[] rootRec,
        DateTime dt)
    {
        var pvd = new byte[SectorSize];
        pvd[0] = 1;
        "CD001"u8.CopyTo(pvd.AsSpan(1, 5));
        pvd[6] = 1;
        FillAsciiPadded(pvd.AsSpan(8, 32), string.Empty);
        FillAsciiPadded(pvd.AsSpan(40, 32), volId);
        WriteIsoBoth32(pvd.AsSpan(80, 8), (uint)totalSectors);
        WriteIsoBoth16(pvd.AsSpan(120, 4), 1);
        WriteIsoBoth16(pvd.AsSpan(124, 4), 1);
        WriteIsoBoth16(pvd.AsSpan(128, 4), SectorSize);
        WriteIsoBoth32(pvd.AsSpan(132, 8), (uint)pathTableBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(140, 4), (uint)lPathLba);
        BinaryPrimitives.WriteUInt32BigEndian(pvd.AsSpan(148, 4), (uint)mPathLba);
        rootRec.CopyTo(pvd.AsSpan(156));
        FillAsciiPadded(pvd.AsSpan(190, 128), string.Empty);
        FillAsciiPadded(pvd.AsSpan(318, 128), string.Empty);
        FillAsciiPadded(pvd.AsSpan(446, 128), string.Empty);
        FillAsciiPadded(pvd.AsSpan(574, 128), string.Empty);
        FillAsciiPadded(pvd.AsSpan(702, 37), string.Empty);
        FillAsciiPadded(pvd.AsSpan(739, 37), string.Empty);
        FillAsciiPadded(pvd.AsSpan(776, 37), string.Empty);
        byte[] ts = Encoding.ASCII.GetBytes(dt.ToString("yyyyMMddHHmmss00", CultureInfo.InvariantCulture));
        ts.CopyTo(pvd.AsSpan(813, 16));
        ts.CopyTo(pvd.AsSpan(830, 16));
        "0000000000000000"u8.CopyTo(pvd.AsSpan(847, 16));
        "0000000000000000"u8.CopyTo(pvd.AsSpan(864, 16));
        pvd[881] = 1;
        return pvd;
    }

    private static byte[] BuildIsoVdst()
    {
        var b = new byte[SectorSize];
        b[0] = 255;
        "CD001"u8.CopyTo(b.AsSpan(1, 5));
        b[6] = 1;
        return b;
    }

    private static byte[] BuildVrsDescriptor(ReadOnlySpan<byte> ident)
    {
        var b = new byte[SectorSize];
        b[0] = 0;
        ident.CopyTo(b.AsSpan(1, 5));
        b[6] = 1;
        return b;
    }

    private static void FillAsciiPadded(Span<byte> dst, string value)
    {
        dst.Fill((byte)' ');
        byte[] src = Encoding.ASCII.GetBytes(value);
        src.AsSpan(0, Math.Min(src.Length, dst.Length)).CopyTo(dst);
    }

    // =========================================================================
    // UDF 1.02 (ECMA-167) Builders & Validator
    // =========================================================================

    private static ushort[] BuildUdfCrcTable()
    {
        var tbl = new ushort[256];
        for (int i = 0; i < 256; i++)
        {
            int c = i << 8;
            for (int bit = 0; bit < 8; bit++)
                c = (c & 0x8000) != 0 ? ((c << 1) ^ 0x1021) & 0xFFFF : (c << 1) & 0xFFFF;
            tbl[i] = (ushort)c;
        }
        return tbl;
    }

    internal static ushort ComputeUdfCrc(ReadOnlySpan<byte> data)
    {
        ushort crc = 0;
        foreach (byte b in data)
            crc = (ushort)((crc << 8) ^ UdfCrcTable[((crc >> 8) ^ b) & 0xFF]);
        return crc;
    }

    private static byte[] BuildUdfTag(ushort tagId, int tagLoc, ReadOnlySpan<byte> body, ushort version = 2)
    {
        var result = new byte[16 + body.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(0, 2), tagId);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(2, 2), version);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(6, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(8, 2), ComputeUdfCrc(body));
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(10, 2), (ushort)body.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(12, 4), (uint)tagLoc);

        int sum = 0;
        for (int i = 0; i < 16; i++)
        {
            if (i != 4) sum += result[i];
        }
        result[4] = (byte)(sum & 0xFF);
        body.CopyTo(result.AsSpan(16));
        return result;
    }

    internal static void VerifyUdfDescriptorTag(ReadOnlySpan<byte> sector, int expectedLocation)
    {
        ushort tagId = BinaryPrimitives.ReadUInt16LittleEndian(sector[..2]);
        byte checksum = sector[4];
        ushort crc = BinaryPrimitives.ReadUInt16LittleEndian(sector.Slice(8, 2));
        ushort crcLen = BinaryPrimitives.ReadUInt16LittleEndian(sector.Slice(10, 2));
        int tagLoc = (int)BinaryPrimitives.ReadUInt32LittleEndian(sector.Slice(12, 4));

        int sum = 0;
        for (int i = 0; i < 16; i++)
        {
            if (i != 4) sum += sector[i];
        }
        if ((byte)(sum & 0xFF) != checksum)
            throw new InvalidOperationException($"UDF tag {tagId} at loc {expectedLocation} has invalid header checksum.");
        if (tagLoc != expectedLocation)
            throw new InvalidOperationException($"UDF tag {tagId} location mismatch: expected {expectedLocation}, got {tagLoc}.");
        if (16 + crcLen > sector.Length)
            throw new InvalidOperationException($"UDF tag {tagId} CRC length {crcLen} exceeds sector.");
        ushort actualCrc = ComputeUdfCrc(sector.Slice(16, crcLen));
        if (actualCrc != crc)
            throw new InvalidOperationException($"UDF tag {tagId} at loc {expectedLocation} has invalid CRC (expected 0x{crc:X4}, got 0x{actualCrc:X4}).");
    }

    private static byte[] BuildUdfDstring(string text, int fieldLen)
    {
        byte[] raw = Encoding.ASCII.GetBytes(text);
        int take = Math.Min(raw.Length, fieldLen - 2);
        var buf = new byte[fieldLen];
        buf[0] = 8; // CS0 8-bit
        raw.AsSpan(0, take).CopyTo(buf.AsSpan(1));
        buf[fieldLen - 1] = (byte)(1 + take);
        return buf;
    }

    private static byte[] BuildUdfRegId(string ident, ushort? udfRev = null)
    {
        var buf = new byte[32];
        byte[] raw = Encoding.ASCII.GetBytes(ident);
        raw.AsSpan(0, Math.Min(raw.Length, 23)).CopyTo(buf.AsSpan(1));
        if (udfRev.HasValue)
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(24, 2), udfRev.Value);
        return buf;
    }

    private static byte[] BuildUdfCharSpec()
    {
        var buf = new byte[64];
        "OSTA Compressed Unicode"u8.CopyTo(buf.AsSpan(1));
        return buf;
    }

    private static byte[] BuildUdfTimestamp(DateTime dt)
    {
        var buf = new byte[12];
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0, 2), 0x1000); // Type=1, UTC offset 0
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2, 2), (ushort)dt.Year);
        buf[4] = (byte)dt.Month;
        buf[5] = (byte)dt.Day;
        buf[6] = (byte)dt.Hour;
        buf[7] = (byte)dt.Minute;
        buf[8] = (byte)dt.Second;
        return buf;
    }

    private static byte[] BuildUdfPvd(int loc, string volId, DateTime dt)
    {
        var body = new byte[512 - 16];
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(0, 4), 1);
        BuildUdfDstring(volId, 32).CopyTo(body.AsSpan(8));
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(40, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(42, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(44, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(46, 2), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(48, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(52, 4), 1);
        BuildUdfDstring(dt.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + volId, 128).CopyTo(body.AsSpan(56));
        BuildUdfCharSpec().CopyTo(body.AsSpan(184));
        BuildUdfCharSpec().CopyTo(body.AsSpan(248));
        BuildUdfRegId("*CDBurner10").CopyTo(body.AsSpan(328));
        BuildUdfTimestamp(dt).CopyTo(body.AsSpan(360));
        BuildUdfRegId("*CDBurner10").CopyTo(body.AsSpan(372));
        return PadSector(BuildUdfTag(1, loc, body));
    }

    private static byte[] BuildUdfIuvd(int loc, string volId)
    {
        var body = new byte[512 - 16];
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(0, 4), 2);
        BuildUdfRegId("*UDF LV Info", 0x0102).CopyTo(body.AsSpan(4));
        BuildUdfCharSpec().CopyTo(body.AsSpan(36));
        BuildUdfDstring(volId, 128).CopyTo(body.AsSpan(100));
        BuildUdfDstring("Finalized DVD-Video", 36).CopyTo(body.AsSpan(228));
        BuildUdfRegId("*CDBurner10").CopyTo(body.AsSpan(336));
        return PadSector(BuildUdfTag(4, loc, body));
    }

    private static byte[] BuildUdfPd(int loc, int partStart, int partLen)
    {
        var body = new byte[512 - 16];
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(0, 4), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(4, 2), 1); // allocated
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(6, 2), 0); // partition 0
        BuildUdfRegId("+NSR02").CopyTo(body.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(168, 4), 1); // Read-Only
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(172, 4), (uint)partStart);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(176, 4), (uint)partLen);
        BuildUdfRegId("*CDBurner10").CopyTo(body.AsSpan(180));
        return PadSector(BuildUdfTag(5, loc, body));
    }

    private static byte[] BuildUdfLvd(int loc, string volId, int lvidLoc)
    {
        var body = new byte[424 + 6];
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(0, 4), 4);
        BuildUdfCharSpec().CopyTo(body.AsSpan(4));
        BuildUdfDstring(volId, 128).CopyTo(body.AsSpan(68));
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(196, 4), SectorSize);
        BuildUdfRegId("*OSTA UDF Compliant", 0x0102).CopyTo(body.AsSpan(200));
        // logicalVolumeContentsUse: long_ad to FSD (len=4096, lbn=0, part=0)
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(232, 4), 2 * SectorSize);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(248, 4), 6); // mapTableLength
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(252, 4), 1); // numberOfPartitionMaps
        BuildUdfRegId("*CDBurner10").CopyTo(body.AsSpan(256));
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(416, 4), 2 * SectorSize);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(420, 4), (uint)lvidLoc);
        // Type 1 partition map (6 bytes)
        body[424] = 1;
        body[425] = 6;
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(426, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(428, 2), 0);
        return PadSector(BuildUdfTag(6, loc, body));
    }

    private static byte[] BuildUdfUsd(int loc)
    {
        var body = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(0, 4), 5);
        return PadSector(BuildUdfTag(7, loc, body));
    }

    private static byte[] BuildUdfTd(int loc) =>
        PadSector(BuildUdfTag(8, loc, new byte[512 - 16]));

    private static byte[] BuildUdfLvid(int loc, int partLen, int numFiles, int numDirs, ulong nextUid, DateTime dt)
    {
        var impUse = new byte[46];
        BuildUdfRegId("*CDBurner10").CopyTo(impUse.AsSpan(0));
        BinaryPrimitives.WriteUInt32LittleEndian(impUse.AsSpan(32, 4), (uint)numFiles);
        BinaryPrimitives.WriteUInt32LittleEndian(impUse.AsSpan(36, 4), (uint)numDirs);
        BinaryPrimitives.WriteUInt16LittleEndian(impUse.AsSpan(40, 2), 0x0102);
        BinaryPrimitives.WriteUInt16LittleEndian(impUse.AsSpan(42, 2), 0x0102);
        BinaryPrimitives.WriteUInt16LittleEndian(impUse.AsSpan(44, 2), 0x0102);

        var body = new byte[72 + impUse.Length];
        BuildUdfTimestamp(dt).CopyTo(body.AsSpan(0));
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(12, 4), 1); // Closed Integrity
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(24, 8), nextUid);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(56, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(60, 4), (uint)impUse.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(64, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(68, 4), (uint)partLen);
        impUse.CopyTo(body.AsSpan(72));
        return PadSector(BuildUdfTag(9, loc, body));
    }

    private static byte[] BuildUdfAvdp(int loc, int mvdsLoc, int rvdsLoc)
    {
        var body = new byte[512 - 16];
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(0, 4), 16 * SectorSize);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4, 4), (uint)mvdsLoc);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8, 4), 16 * SectorSize);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(12, 4), (uint)rvdsLoc);
        return PadSector(BuildUdfTag(2, loc, body));
    }

    private static byte[] BuildUdfFsd(int partRelLoc, string volId, int rootIcbLbn, DateTime dt)
    {
        var body = new byte[512 - 16];
        BuildUdfTimestamp(dt).CopyTo(body.AsSpan(0));
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(12, 2), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(14, 2), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(16, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(20, 4), 1);
        BuildUdfCharSpec().CopyTo(body.AsSpan(32));
        BuildUdfDstring(volId, 128).CopyTo(body.AsSpan(96));
        BuildUdfCharSpec().CopyTo(body.AsSpan(224));
        BuildUdfDstring(volId, 32).CopyTo(body.AsSpan(288));
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(384, 4), SectorSize);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(388, 4), (uint)rootIcbLbn);
        BuildUdfRegId("*OSTA UDF Compliant", 0x0102).CopyTo(body.AsSpan(400));
        return PadSector(BuildUdfTag(256, partRelLoc, body));
    }

    private static byte[] BuildUdfFid(int dirBlockRel, string? name, int icbLbn, byte characteristics, uint uid)
    {
        byte[] idBytes = name is null ? [] : Concat([0x08], Encoding.ASCII.GetBytes(name));
        int rawBodyLen = 22 + idBytes.Length;
        int total = 16 + rawBodyLen;
        int pad = (4 - (total % 4)) % 4;
        var body = new byte[rawBodyLen + pad];

        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(0, 2), 1);
        body[2] = characteristics;
        body[3] = (byte)idBytes.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4, 4), SectorSize);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8, 4), (uint)icbLbn);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(16, 4), uid); // impUse[2..5]
        idBytes.CopyTo(body.AsSpan(22));

        return BuildUdfTag(257, dirBlockRel, body);
    }

    private static byte[] BuildUdfFe(
        int feLbn,
        bool isDir,
        ushort linkCount,
        long infoLen,
        int dataLbn,
        ulong uid,
        DateTime dt) =>
        BuildUdfFeMultiExtent(feLbn, isDir, linkCount, infoLen, [(dataLbn, infoLen)], uid, dt);

    private static byte[] BuildUdfFeMultiExtent(
        int feLbn,
        ushort linkCount,
        long infoLen,
        IReadOnlyList<(int DataLbn, long SizeBytes)> extents,
        ulong uid,
        DateTime dt) =>
        BuildUdfFeMultiExtent(feLbn, isDir: false, linkCount, infoLen, extents, uid, dt);

    private static byte[] BuildUdfFeMultiExtent(
        int feLbn,
        bool isDir,
        ushort linkCount,
        long infoLen,
        IReadOnlyList<(int DataLbn, long SizeBytes)> extents,
        ulong uid,
        DateTime dt)
    {
        int adLen = extents.Count * 8;
        if (16 + 160 + adLen > SectorSize)
            throw new ArgumentOutOfRangeException(nameof(extents), $"Too many UDF extents ({extents.Count}) for a single FE sector.");

        long recordedBlocks = 0;
        foreach (var (_, sz) in extents)
        {
            if (sz < 0 || sz > 0x3FFFFFFF)
                throw new ArgumentOutOfRangeException(nameof(extents), $"UDF 1.02 Short AD extent exceeds 1 GiB limit ({sz} bytes).");
            recordedBlocks += (sz + SectorSize - 1) / SectorSize;
        }

        var body = new byte[160 + adLen];
        // ICBTag (20 bytes at body 0..19)
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(4, 2), 4);            // StrategyType = 4
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(8, 2), 1);            // MaxEntries = 1
        body[11] = isDir ? (byte)4 : (byte)5;                                      // FileType: 4=Directory, 5=File
        // Flags = 0 (Short AD)

        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(20, 4), 0xFFFFFFFF);  // Uid
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(24, 4), 0xFFFFFFFF);  // Gid
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(28, 4), isDir ? 0x14A5u : 0x1084u);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(32, 2), linkCount);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(40, 8), (ulong)infoLen);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(48, 8), (ulong)recordedBlocks);
        BuildUdfTimestamp(dt).CopyTo(body.AsSpan(56));
        BuildUdfTimestamp(dt).CopyTo(body.AsSpan(68));
        BuildUdfTimestamp(dt).CopyTo(body.AsSpan(80));
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(92, 4), 1);           // Checkpoint
        BuildUdfRegId("*CDBurner10").CopyTo(body.AsSpan(112));
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(144, 8), uid);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(156, 4), (uint)adLen); // LengthOfAllocationDescriptors
        for (int i = 0; i < extents.Count; i++)
        {
            int o = 160 + i * 8;
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(o, 4), (uint)extents[i].SizeBytes);
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(o + 4, 4), (uint)extents[i].DataLbn);
        }

        return PadSector(BuildUdfTag(261, feLbn, body));
    }

    private static byte[] PadSector(byte[] data)
    {
        if (data.Length > SectorSize)
            throw new InvalidOperationException($"Descriptor exceeded 2048-byte sector ({data.Length} bytes).");
        if (data.Length == SectorSize) return data;
        var buf = new byte[SectorSize];
        Buffer.BlockCopy(data, 0, buf, 0, data.Length);
        return buf;
    }

    private static byte[] PadToMultiple(byte[] data, int multiple)
    {
        int rem = data.Length % multiple;
        if (rem == 0 && data.Length > 0) return data;
        int len = data.Length == 0 ? multiple : data.Length + (multiple - rem);
        var buf = new byte[len];
        Buffer.BlockCopy(data, 0, buf, 0, data.Length);
        return buf;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        int total = parts.Sum(p => p.Length);
        var buf = new byte[total];
        int off = 0;
        foreach (var p in parts)
        {
            Buffer.BlockCopy(p, 0, buf, off, p.Length);
            off += p.Length;
        }
        return buf;
    }
}
