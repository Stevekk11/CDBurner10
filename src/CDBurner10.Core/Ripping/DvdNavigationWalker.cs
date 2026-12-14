using CDBurner10.Core.Burning;
using System.Diagnostics;
using CDBurner10.Core.Native;

namespace CDBurner10.Core.Ripping;

public enum DvdChapterMode
{
    AllChapters = 0,
    EachChapterSeparately = 1
}

public sealed record DvdChapterInfo(
    int ChapterNumber,
    TimeSpan Duration,
    int Pgcn = 0,
    long Sectors = 0);

public sealed record DvdChapterChoice(
    DvdChapterMode Mode,
    int ChapterNumber,
    string DisplayName);

public sealed record DvdTitleInfo(
    int TitleNumber,
    int Parts,
    TimeSpan Duration,
    int Angles = 1,
    long Sectors = 0,
    bool IsMultiPgc = false,
    IReadOnlyList<DvdChapterInfo>? Chapters = null);

public sealed record DvdAngleResolution(
    int AngleNumber,
    int TotalAngles,
    string? LanguageCode,
    bool ResolvedByVm);

public sealed record VmTitleCandidate(
    int TitleNumber,
    int Parts,
    TimeSpan PlayableCellDuration,
    uint PlayableBlocks);

public sealed class DvdWalkOptions
{
    /// <summary>
    /// When true, unreadable sectors encountered during libdvdnav playback are retried and then
    /// skipped via dvdnav_sector_search / dvdnav_next_pg_search instead of aborting the walk.
    /// </summary>
    public bool IgnoreBadBlocks { get; init; } = false;

    /// <summary>Number of additional retry attempts per failing block before skipping (0 = 1 attempt total).</summary>
    public int NumberOfReadRetries { get; init; } = 3;

    /// <summary>Temporarily disables drive-level hardware ECC retries via SCSI Mode Page 0x01 when reading an optical drive.</summary>
    public bool DisableHardwareErrorCorrection { get; init; } = false;

    /// <summary>
    /// Escalates skip distance (1 -> 2 -> 4 -> 8 -> 16 sectors) across sustained unreadable runs
    /// so scratched discs or bad-sector zones do not stall for long periods.
    /// </summary>
    public bool EnableAdaptiveSkip { get; init; } = true;

    /// <summary>
    /// Writes zero-filled 2048-byte blocks for skipped sectors when true; leaves them omitted (cleaner for MPEG-2 decoders) when false.
    /// </summary>
    public bool ZeroFillSkippedBlocks { get; init; } = false;

    /// <summary>
    /// Maximum consecutive unreadable blocks before jumping to the next program/chapter via dvdnav_next_pg_search.
    /// </summary>
    public int MaxConsecutiveBadBlocks { get; init; } = 1024;

    /// <summary>
    /// Guard against malformed/protected DVD VM infinite loops (consecutive non-block events without progress).
    /// </summary>
    public int MaxLoopStallEvents { get; init; } = 2000;

    /// <summary>
    /// Opt-in PathPlayer-style First-Play / menu button VM probe to detect the genuine main title
    /// on 99-title decoy discs when targetTitle &lt;= 0. Disabled by default.
    /// </summary>
    public bool EnableMenuVmTitleProbe { get; init; } = false;

    /// <summary>
    /// Target DVD angle (0 = auto/VM default, 1..9 = explicit angle).
    /// </summary>
    public int TargetAngle { get; init; } = 0;

    /// <summary>
    /// 1-based DVD chapter (PTT) number to extract, or 0 to walk the entire title.
    /// </summary>
    public int TargetChapter { get; init; } = 0;

    /// <summary>
    /// Optional preferred ISO-639 language code (e.g. "eng", "en", "ces", "cs") passed to libdvdnav's
    /// menu/audio/SPU language SPRMs before playback starts so localized angles select automatically.
    /// </summary>
    public string? PreferredLanguage { get; init; }
}

public sealed record DvdWalkResult(
    int TitleNumber,
    int Parts,
    long BlocksWritten,
    long BytesWritten,
    TimeSpan Elapsed,
    int BadSectorCount = 0,
    IReadOnlyList<LbaRange>? BadRanges = null,
    int SkippedPrograms = 0);

/// <summary>
/// Walks a DVD-Video disc by following its own PGC/cell navigation program via
/// libdvdnav + libdvdread (the same way a standalone player or VLC does), rather
/// than performing a linear sector sweep. Every byte written to the output stream
/// is a 2048-byte MPEG-2 program stream block selected by libdvdnav.
/// </summary>
public static class DvdNavigationWalker
{
    public const int BlockSize = DvdNavInterop.DVD_VIDEO_LB_LEN;

    public static bool IsAvailable => DvdNavInterop.IsAvailable;

    /// <summary>
    /// Formats a Windows drive letter ("E", "E:", "E:\", "\\.\E:") into the device path
    /// form expected by libdvdnav/libdvdread ("E:"), while leaving ISO files and folder
    /// paths unchanged.
    /// </summary>
    public static string NormalizeOpenPath(string driveOrPath)
    {
        if (string.IsNullOrWhiteSpace(driveOrPath))
            throw new ArgumentException("DVD path cannot be empty.", nameof(driveOrPath));

        string s = driveOrPath.Trim();
        if (TryExtractDriveLetter(s, out char letter))
            return $"{letter}:";

        return Path.GetFullPath(s);
    }

    public static bool IsDvdVideoDrive(DriveModel drive)
    {
        if (string.IsNullOrWhiteSpace(drive.Letter))
            return false;

        try
        {
            string videoTs = $"{char.ToUpperInvariant(drive.Letter[0])}:\\VIDEO_TS";
            return Directory.Exists(videoTs) ||
                   File.Exists(Path.Combine(videoTs, "VIDEO_TS.IFO"));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Enumerates all titles on the DVD. For optical drives and VIDEO_TS folders, reads
    /// VIDEO_TS.IFO and each unique VTS_xx_0.IFO once (with a per-file timeout and .BUP fallback)
    /// to avoid libdvdnav's O(N_titles) uncached IFO re-reads on 99-title discs; falls back to
    /// libdvdnav for .iso images or when direct IFO parsing is unavailable.
    /// </summary>
    public static IReadOnlyList<DvdTitleInfo> EnumerateTitles(string driveOrPath)
    {
        if (TryEnumerateTitlesFromIfoFiles(driveOrPath, out var ifoTitles) && ifoTitles.Count > 0)
            return ifoTitles;

        IntPtr dvd = OpenConfiguredHandle(driveOrPath);
        try
        {
            return EnumerateTitlesInternal(dvd);
        }
        finally
        {
            DvdNavInterop.dvdnav_close(dvd);
        }
    }

    /// <summary>
    /// Walks the specified title (or the main title when targetTitle &lt;= 0) and writes
    /// the continuous MPEG-2 program stream blocks selected by libdvdnav into <paramref name="output"/>.
    /// Supports PathPlayer-style bad-sector retry/skip recovery, adaptive skip escalation,
    /// program/chapter jump fallback, and VM infinite-loop stall protection.
    /// </summary>
    public static DvdWalkResult WalkTitleToStream(
        string driveOrPath,
        Stream output,
        int targetTitle = 0,
        IProgress<BurnProgress>? progress = null,
        CancellationToken ct = default,
        DvdWalkOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        var opts = options ?? new DvdWalkOptions();

        IDisposable? hwEcScope = null;
        if (opts.DisableHardwareErrorCorrection && TryExtractDriveLetter(driveOrPath, out char ecLetter))
            hwEcScope = ScsiOpticalDevice.EnterHardwareErrorCorrectionScope(ecLetter.ToString(), disableHardwareEc: true);

        BufferedRipStream? ownedBuffer = output is BufferedRipStream
            ? null
            : new BufferedRipStream(output, BufferedRipStream.DefaultFileBufferCapacityBytes, 0.75, leaveOpen: true, ct: ct);
        BufferedRipStream bufferedOutput = (output as BufferedRipStream) ?? ownedBuffer!;

        IntPtr dvd = IntPtr.Zero;
        try
        {
            IReadOnlyList<DvdTitleInfo> titles =
                TryEnumerateTitlesFromIfoFiles(driveOrPath, out var ifoTitles) && ifoTitles.Count > 0
                    ? ifoTitles
                    : Array.Empty<DvdTitleInfo>();

            dvd = OpenConfiguredHandle(driveOrPath);
            if (titles.Count == 0)
                titles = EnumerateTitlesInternal(dvd);
            if (titles.Count == 0)
                throw new InvalidOperationException("No playable DVD titles were found on the disc.");

            DvdTitleInfo selected;
            if (targetTitle > 0)
            {
                selected = titles.FirstOrDefault(t => t.TitleNumber == targetTitle)
                    ?? throw new InvalidOperationException(
                        $"DVD title {targetTitle} does not exist (disc has {titles.Count} title(s)).");
            }
            else
            {
                int? vmTitle = opts.EnableMenuVmTitleProbe
                    ? ProbeMainTitleViaMenuVm(driveOrPath, titles, ct: ct, preferredLanguage: opts.PreferredLanguage)
                    : null;
                selected = vmTitle.HasValue
                    ? titles.FirstOrDefault(t => t.TitleNumber == vmTitle.Value) ?? SelectMainTitle(titles)
                    : SelectMainTitle(titles);
            }

            ApplyPreferredLanguage(dvd, opts.PreferredLanguage);

            var playableChapters = GetPlayableChapters(selected);
            int targetChapter = opts.TargetChapter > 0 ? opts.TargetChapter : 0;
            if (targetChapter > 0 && selected.Parts > 0 && targetChapter > selected.Parts)
                throw new InvalidOperationException(
                    $"DVD chapter {targetChapter} does not exist in Title {selected.TitleNumber} ({selected.Parts} chapter(s)).");

            bool useMultiPgcChain = targetChapter == 0 && selected.IsMultiPgc && playableChapters.Count > 1;
            int multiPgcIndex = 0;

            if (targetChapter > 0)
            {
                if (DvdNavInterop.dvdnav_part_play(dvd, selected.TitleNumber, targetChapter) != DvdNavInterop.DVDNAV_STATUS_OK)
                    ThrowNavError(dvd, $"Failed to start DVD title {selected.TitleNumber} chapter {targetChapter}");
            }
            else if (useMultiPgcChain && playableChapters[0].ChapterNumber > 1)
            {
                if (DvdNavInterop.dvdnav_part_play(dvd, selected.TitleNumber, playableChapters[0].ChapterNumber) != DvdNavInterop.DVDNAV_STATUS_OK)
                    ThrowNavError(dvd, $"Failed to start DVD title {selected.TitleNumber} chapter {playableChapters[0].ChapterNumber}");
            }
            else
            {
                if (DvdNavInterop.dvdnav_title_play(dvd, selected.TitleNumber) != DvdNavInterop.DVDNAV_STATUS_OK)
                    ThrowNavError(dvd, $"Failed to start DVD title {selected.TitleNumber}");
            }

            TimeSpan playableDuration = targetChapter > 0
                ? (selected.Chapters?.FirstOrDefault(c => c.ChapterNumber == targetChapter)?.Duration ?? selected.Duration)
                : (useMultiPgcChain ? selected.Duration : GetPlayableCellDurationForTitle(dvd, selected.TitleNumber, selected.Duration));
            if (playableDuration <= TimeSpan.Zero)
                playableDuration = selected.Duration;

            long expectedTotalSectors = targetChapter > 0
                ? (selected.Chapters?.FirstOrDefault(c => c.ChapterNumber == targetChapter)?.Sectors ?? 0)
                : (useMultiPgcChain ? selected.Sectors : 0);

            if (opts.TargetAngle > 0 && selected.Angles > 1)
            {
                int clampedAngle = Math.Clamp(opts.TargetAngle, 1, selected.Angles);
                DvdNavInterop.dvdnav_angle_change(dvd, clampedAngle);
            }

            string chapterNote = targetChapter > 0 ? $", Chapter {targetChapter}" : string.Empty;
            string angleNote = opts.TargetAngle > 0 && selected.Angles > 1
                ? $", Angle {Math.Clamp(opts.TargetAngle, 1, selected.Angles)}/{selected.Angles}"
                : string.Empty;
            progress?.Report(new BurnProgress(
                BurnPhase.Grabbing,
                0,
                BufferPercent: bufferedOutput.BufferPercent,
                Message: $"Reading DVD title {selected.TitleNumber} ({selected.Parts} chapter(s){chapterNote}{angleNote}) via libdvdnav..."));

            var blockBuffer = new byte[BlockSize];
            var zeroBlock = opts.ZeroFillSkippedBlocks ? new byte[BlockSize] : null;
            var tracker = new BadSectorTracker();
            int maxRetries = Math.Max(0, opts.NumberOfReadRetries);
            int maxConsecutiveBad = Math.Max(16, opts.MaxConsecutiveBadBlocks);
            int maxLoopStall = Math.Max(100, opts.MaxLoopStallEvents);

            long blocksWritten = 0;
            long blocksWrittenInSegment = 0;
            long bytesWritten = 0;
            int lastPercent = -1;
            int lastReportedErrors = 0;
            int lastReportedBufferPercent = -1;
            long lastBufferReportMs = 0;
            int consecutiveErrors = 0;
            int consecutiveBadBlocks = 0;
            int consecutiveNonBlockEvents = 0;
            int skippedPrograms = 0;
            bool triedStallRecovery = false;
            var stopwatch = Stopwatch.StartNew();

            bool TryAdvanceNextMultiPgcChapter()
            {
                if (!useMultiPgcChain)
                    return false;

                int currentPgcn = playableChapters[multiPgcIndex].Pgcn;
                while (multiPgcIndex + 1 < playableChapters.Count)
                {
                    multiPgcIndex++;
                    var next = playableChapters[multiPgcIndex];
                    if (next.Pgcn > 0 && next.Pgcn == currentPgcn)
                        continue;

                    if (DvdNavInterop.dvdnav_part_play(dvd, selected.TitleNumber, next.ChapterNumber) == DvdNavInterop.DVDNAV_STATUS_OK)
                    {
                        if (opts.TargetAngle > 0 && selected.Angles > 1)
                        {
                            int clampedAngle = Math.Clamp(opts.TargetAngle, 1, selected.Angles);
                            DvdNavInterop.dvdnav_angle_change(dvd, clampedAngle);
                        }
                        blocksWrittenInSegment = 0;
                        consecutiveNonBlockEvents = 0;
                        consecutiveErrors = 0;
                        consecutiveBadBlocks = 0;
                        triedStallRecovery = false;
                        return true;
                    }
                    return false;
                }

                return false;
            }

            DvdWalkResult BuildResult()
            {
                if (ownedBuffer is not null)
                    ownedBuffer.Complete();
                else
                    bufferedOutput.Flush();

                string scopeLabel = targetChapter > 0
                    ? $"title {selected.TitleNumber} chapter {targetChapter}"
                    : $"title {selected.TitleNumber}";
                string doneMsg = tracker.BadSectorCount > 0
                    ? $"Navigated DVD {scopeLabel} complete ({blocksWritten:N0} blocks; {tracker.BadSectorCount:N0} unreadable sector(s) skipped)."
                    : $"Navigated DVD {scopeLabel} complete ({blocksWritten:N0} blocks).";
                progress?.Report(new BurnProgress(
                    BurnPhase.Completed,
                    100,
                    Message: doneMsg,
                    ReadErrors: tracker.BadSectorCount));
                return new DvdWalkResult(
                    selected.TitleNumber,
                    selected.Parts,
                    blocksWritten,
                    bytesWritten,
                    stopwatch.Elapsed,
                    tracker.BadSectorCount,
                    tracker.Ranges,
                    skippedPrograms);
            }

            int highestPartSeen = 0;
            uint highestPosSeen = 0;
            var tsRebaser = new MpegPsTimestampRebaser();

            while (true)
            {
                ct.ThrowIfCancellationRequested();

                int status = DvdNavInterop.dvdnav_get_next_block(dvd, blockBuffer, out int evt, out int len);
                if (status == DvdNavInterop.DVDNAV_STATUS_ERR)
                {
                    // Retry transient drive read errors before deciding to fail or skip.
                    for (int retry = 0; retry < maxRetries && status == DvdNavInterop.DVDNAV_STATUS_ERR; retry++)
                    {
                        ct.ThrowIfCancellationRequested();
                        Thread.Sleep(25);
                        status = DvdNavInterop.dvdnav_get_next_block(dvd, blockBuffer, out evt, out len);
                    }
                }

                if (status == DvdNavInterop.DVDNAV_STATUS_ERR)
                {
                    if (!opts.IgnoreBadBlocks)
                        ThrowNavError(dvd, "libdvdnav failed while reading next block");

                    consecutiveErrors++;
                    bool hasPos = DvdNavInterop.dvdnav_get_position(dvd, out uint curPos, out uint totalLen) == DvdNavInterop.DVDNAV_STATUS_OK;
                    int skipStep = ComputeAdaptiveSkipStep(consecutiveErrors, opts.EnableAdaptiveSkip);

                    if (hasPos && totalLen > 0)
                    {
                        long remaining = (long)totalLen - curPos;
                        if (remaining <= 1)
                            return BuildResult();

                        int clampedStep = (int)Math.Min(skipStep, remaining);
                        tracker.RecordBadRange(curPos, curPos + clampedStep - 1);
                        consecutiveBadBlocks += clampedStep;

                        if (zeroBlock is not null)
                        {
                            for (int z = 0; z < clampedStep; z++)
                            {
                                bufferedOutput.Write(zeroBlock, 0, BlockSize);
                                blocksWritten++;
                                blocksWrittenInSegment++;
                                bytesWritten += BlockSize;
                            }
                        }

                        if (consecutiveBadBlocks >= maxConsecutiveBad)
                        {
                            // Catastrophically damaged cell/program — jump to next chapter/program.
                            if (DvdNavInterop.dvdnav_next_pg_search(dvd) == DvdNavInterop.DVDNAV_STATUS_OK)
                            {
                                skippedPrograms++;
                                consecutiveBadBlocks = 0;
                                consecutiveErrors = 0;
                                ReportPosition(dvd, selected.TitleNumber, playableDuration, stopwatch.Elapsed, tracker.BadSectorCount, bufferedOutput.BufferPercent, ref lastPercent, ref lastReportedErrors, ref lastReportedBufferPercent, ref lastBufferReportMs, progress, blocksWritten, expectedTotalSectors);
                                continue;
                            }

                            if (TryAdvanceNextMultiPgcChapter())
                                continue;

                            return BuildResult();
                        }

                        long targetPos = curPos + clampedStep;
                        int seekOk = DvdNavInterop.dvdnav_sector_search(dvd, targetPos, DvdNavInterop.SEEK_SET);
                        if (seekOk != DvdNavInterop.DVDNAV_STATUS_OK)
                            seekOk = DvdNavInterop.dvdnav_sector_search(dvd, clampedStep, DvdNavInterop.SEEK_CUR);

                        if (seekOk != DvdNavInterop.DVDNAV_STATUS_OK)
                        {
                            if (DvdNavInterop.dvdnav_next_pg_search(dvd) == DvdNavInterop.DVDNAV_STATUS_OK)
                            {
                                skippedPrograms++;
                                consecutiveBadBlocks = 0;
                                consecutiveErrors = 0;
                            }
                            else if (TryAdvanceNextMultiPgcChapter())
                            {
                                skippedPrograms++;
                            }
                            else
                            {
                                return BuildResult();
                            }
                        }
                    }
                    else
                    {
                        // Position unavailable: record a synthetic bad block and try relative/program skip.
                        tracker.RecordBadSector(blocksWritten);
                        consecutiveBadBlocks++;
                        if (DvdNavInterop.dvdnav_sector_search(dvd, skipStep, DvdNavInterop.SEEK_CUR) != DvdNavInterop.DVDNAV_STATUS_OK)
                        {
                            if (DvdNavInterop.dvdnav_next_pg_search(dvd) == DvdNavInterop.DVDNAV_STATUS_OK)
                            {
                                skippedPrograms++;
                                consecutiveBadBlocks = 0;
                                consecutiveErrors = 0;
                            }
                            else if (TryAdvanceNextMultiPgcChapter())
                            {
                                skippedPrograms++;
                            }
                            else
                            {
                                return BuildResult();
                            }
                        }
                    }

                    ReportPosition(dvd, selected.TitleNumber, playableDuration, stopwatch.Elapsed, tracker.BadSectorCount, bufferedOutput.BufferPercent, ref lastPercent, ref lastReportedErrors, ref lastReportedBufferPercent, ref lastBufferReportMs, progress, blocksWritten, expectedTotalSectors);
                    continue;
                }

                // A libdvdnav call succeeded; reset read-error streak when we actually emit video blocks.
                switch (evt)
                {
                    case DvdNavInterop.DVDNAV_BLOCK_OK:
                        consecutiveErrors = 0;
                        consecutiveBadBlocks = 0;
                        consecutiveNonBlockEvents = 0;
                        triedStallRecovery = false;

                        if (len > 0)
                        {
                            tsRebaser.RebasePack(blockBuffer, len);
                            bufferedOutput.Write(blockBuffer, 0, len);
                            blocksWritten++;
                            blocksWrittenInSegment++;
                            bytesWritten += len;
                        }

                        if ((blocksWritten & 0x7F) == 0) // Every 128 blocks (~256 KB) for smooth buffer telemetry
                        {
                            // Detect backward sector wrap (e.g. looping PGC post-command or aliased VOB DSI nv_pck_lbn=0).
                            if (blocksWrittenInSegment > 256
                                && DvdNavInterop.dvdnav_get_position(dvd, out uint blockPos, out uint blockLen) == DvdNavInterop.DVDNAV_STATUS_OK
                                && blockLen > 0)
                            {
                                if (highestPosSeen > 256 && blockPos + 256 < highestPosSeen)
                                {
                                    if (TryAdvanceNextMultiPgcChapter())
                                    {
                                        highestPartSeen = 0;
                                        highestPosSeen = 0;
                                        break;
                                    }
                                    return BuildResult();
                                }
                                if (blockPos > highestPosSeen)
                                    highestPosSeen = blockPos;
                            }

                            ReportPosition(dvd, selected.TitleNumber, playableDuration, stopwatch.Elapsed, tracker.BadSectorCount, bufferedOutput.BufferPercent, ref lastPercent, ref lastReportedErrors, ref lastReportedBufferPercent, ref lastBufferReportMs, progress, blocksWritten, expectedTotalSectors);
                        }
                        break;

                    case DvdNavInterop.DVDNAV_STILL_FRAME:
                        consecutiveNonBlockEvents++;
                        if (DvdNavInterop.dvdnav_still_skip(dvd) != DvdNavInterop.DVDNAV_STATUS_OK)
                        {
                            if (!opts.IgnoreBadBlocks)
                                ThrowNavError(dvd, "libdvdnav failed to skip still frame");
                            if (DvdNavInterop.dvdnav_next_pg_search(dvd) != DvdNavInterop.DVDNAV_STATUS_OK)
                            {
                                if (TryAdvanceNextMultiPgcChapter())
                                    break;
                                return BuildResult();
                            }
                            skippedPrograms++;
                        }
                        break;

                    case DvdNavInterop.DVDNAV_WAIT:
                        consecutiveNonBlockEvents++;
                        if (DvdNavInterop.dvdnav_wait_skip(dvd) != DvdNavInterop.DVDNAV_STATUS_OK)
                        {
                            if (!opts.IgnoreBadBlocks)
                                ThrowNavError(dvd, "libdvdnav failed to skip wait state");
                            if (DvdNavInterop.dvdnav_next_pg_search(dvd) != DvdNavInterop.DVDNAV_STATUS_OK)
                            {
                                if (TryAdvanceNextMultiPgcChapter())
                                    break;
                                return BuildResult();
                            }
                            skippedPrograms++;
                        }
                        break;

                    case DvdNavInterop.DVDNAV_STOP:
                        if (blocksWrittenInSegment > 0 && TryAdvanceNextMultiPgcChapter())
                            break;
                        return BuildResult();

                    case DvdNavInterop.DVDNAV_VTS_CHANGE:
                    case DvdNavInterop.DVDNAV_CELL_CHANGE:
                        consecutiveNonBlockEvents++;
                        // If the disc VM jumped out of the target title (e.g. post-command to menu)
                        // or crossed past the requested chapter after we already read blocks, stop
                        // or advance to the next PGC chapter on multi-PGC discs.
                        if (blocksWrittenInSegment > 0)
                        {
                            if (DvdNavInterop.dvdnav_is_domain_vts(dvd) == 0)
                            {
                                if (TryAdvanceNextMultiPgcChapter())
                                    break;
                                return BuildResult();
                            }

                            if (DvdNavInterop.dvdnav_current_title_info(dvd, out int currentTitle, out int currentPart) == DvdNavInterop.DVDNAV_STATUS_OK)
                            {
                                if (currentTitle != selected.TitleNumber)
                                {
                                    if (TryAdvanceNextMultiPgcChapter())
                                        break;
                                    return BuildResult();
                                }

                                if (targetChapter > 0 && currentPart > targetChapter)
                                    return BuildResult();

                                if (currentPart > 0 && highestPartSeen > 0 && currentPart < highestPartSeen)
                                {
                                    if (TryAdvanceNextMultiPgcChapter())
                                    {
                                        highestPartSeen = 0;
                                        highestPosSeen = 0;
                                        break;
                                    }
                                    return BuildResult();
                                }
                                if (currentPart > highestPartSeen)
                                    highestPartSeen = currentPart;
                            }

                            if (DvdNavInterop.dvdnav_get_position(dvd, out uint cellPos, out uint cellLen) == DvdNavInterop.DVDNAV_STATUS_OK
                                && cellLen > 0)
                            {
                                if (highestPosSeen > 32 && cellPos + 32 < highestPosSeen)
                                {
                                    if (TryAdvanceNextMultiPgcChapter())
                                    {
                                        highestPartSeen = 0;
                                        highestPosSeen = 0;
                                        break;
                                    }
                                    return BuildResult();
                                }
                                if (cellPos > highestPosSeen)
                                    highestPosSeen = cellPos;
                            }
                        }
                        break;

                    default:
                        // Other events (NAV_PACKET, SPU/AUDIO_STREAM_CHANGE, CLUT, HIGHLIGHT, HOP_CHANNEL, NOP)
                        // are intentional no-ops for a copy operation.
                        consecutiveNonBlockEvents++;
                        break;
                }

                // PathPlayer-style VM infinite-loop / stall guard.
                if (consecutiveNonBlockEvents >= maxLoopStall)
                {
                    if (!triedStallRecovery && DvdNavInterop.dvdnav_next_pg_search(dvd) == DvdNavInterop.DVDNAV_STATUS_OK)
                    {
                        triedStallRecovery = true;
                        consecutiveNonBlockEvents = 0;
                        skippedPrograms++;
                    }
                    else
                    {
                        return BuildResult();
                    }
                }
            }
        }
        finally
        {
            if (dvd != IntPtr.Zero)
                DvdNavInterop.dvdnav_close(dvd);
            ownedBuffer?.Dispose();
            hwEcScope?.Dispose();
        }
    }

    /// <summary>
    /// Returns playable chapters for a title, excluding sub-1-second exit/padding markers (such as
    /// final empty tail PGCs on episodic DVDs) when longer playable chapters exist.
    /// </summary>
    public static IReadOnlyList<DvdChapterInfo> GetPlayableChapters(DvdTitleInfo? title)
    {
        if (title is null)
            return [];

        if (title.Chapters is { Count: > 0 } raw)
        {
            var filtered = raw
                .Where(c => c.Duration >= TimeSpan.FromSeconds(1) && (c.Sectors == 0 || c.Sectors >= 32))
                .ToList();
            return filtered.Count > 0 ? filtered : raw;
        }

        int count = Math.Clamp(title.Parts, 0, 99);
        if (count == 0)
            return [];

        var fallback = new List<DvdChapterInfo>(count);
        for (int ch = 1; ch <= count; ch++)
            fallback.Add(new DvdChapterInfo(ch, count == 1 ? title.Duration : TimeSpan.Zero));
        return fallback;
    }

    /// <summary>
    /// Builds dropdown options for selecting all chapters combined, each chapter separately,
    /// or an individual chapter.
    /// </summary>
    public static List<DvdChapterChoice> BuildChapterChoices(IReadOnlyList<DvdChapterInfo>? chapters)
    {
        var playable = chapters is { Count: > 0 }
            ? GetPlayableChapters(new DvdTitleInfo(1, chapters.Count, TimeSpan.Zero, 1, 0, false, chapters))
            : [];

        if (playable.Count <= 1)
        {
            return [new DvdChapterChoice(DvdChapterMode.AllChapters, 0, "All chapters")];
        }

        var choices = new List<DvdChapterChoice>(playable.Count + 2)
        {
            new(DvdChapterMode.AllChapters, 0, $"All chapters ({playable.Count})"),
            new(DvdChapterMode.EachChapterSeparately, 0, $"Each chapter separately ({playable.Count} files)")
        };

        foreach (var ch in playable)
        {
            string durSuffix = ch.Duration > TimeSpan.Zero
                ? $" ({(ch.Duration.TotalHours >= 1 ? ch.Duration.ToString(@"h\:mm\:ss") : ch.Duration.ToString(@"mm\:ss"))})"
                : string.Empty;
            choices.Add(new DvdChapterChoice(DvdChapterMode.AllChapters, ch.ChapterNumber, $"Chapter {ch.ChapterNumber}{durSuffix}"));
        }

        return choices;
    }

    /// <summary>
    /// Builds a per-chapter output file path (e.g. "Pat a Mat 6 - Chapter 01.mp4").
    /// </summary>
    public static string BuildChapterOutputPath(string baseOutputPath, int chapterNumber, int totalChapters = 99)
    {
        string dir = Path.GetDirectoryName(baseOutputPath) ?? string.Empty;
        string name = Path.GetFileNameWithoutExtension(baseOutputPath);
        if (string.IsNullOrWhiteSpace(name))
            name = "DiscVideo";
        string ext = Path.GetExtension(baseOutputPath);
        int digits = Math.Max(2, totalChapters.ToString().Length);
        string numStr = Math.Max(1, chapterNumber).ToString().PadLeft(digits, '0');
        return Path.Combine(dir, $"{name} - Chapter {numStr}{ext}");
    }

    public static DvdWalkResult WalkTitleToFile(
        string driveOrPath,
        string outputFilePath,
        int targetTitle = 0,
        IProgress<BurnProgress>? progress = null,
        CancellationToken ct = default,
        DvdWalkOptions? options = null)
    {
        var dir = Path.GetDirectoryName(outputFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        using var output = new FileStream(
            outputFilePath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 1024 * 1024,
            FileOptions.SequentialScan);

        return WalkTitleToStream(driveOrPath, output, targetTitle, progress, ct, options);
    }

    /// <summary>
    /// Computes the adaptive sector skip step for consecutive unreadable block errors
    /// (1 -> 2 -> 4 -> 8 -> 16 sectors, capped at one DVD ECC block of 16 sectors).
    /// </summary>
    public static int ComputeAdaptiveSkipStep(int consecutiveErrors, bool enableAdaptiveSkip = true)
    {
        if (!enableAdaptiveSkip || consecutiveErrors <= 4)
            return 1;
        if (consecutiveErrors <= 12)
            return 2;
        if (consecutiveErrors <= 28)
            return 4;
        if (consecutiveErrors <= 60)
            return 8;
        return 16; // One DVD ECC block (32 KB)
    }

    /// <summary>
    /// PathPlayer-inspired heuristic identifying bogus, empty, or structural-protection decoy titles
    /// (zero duration, implausibly long > 6 hour fake duration, > 99 chapters with sub-5s average length,
    /// or fake-duration tiny-VOB decoys claiming >= 10 minutes with fewer than 2,048 sectors / 4 MB).
    /// </summary>
    public static bool IsLikelyDecoyTitle(DvdTitleInfo title)
    {
        if (title.Duration <= TimeSpan.Zero)
            return true;
        if (title.Duration > TimeSpan.FromHours(6))
            return true;
        if (title.Parts > 99 && title.Duration.TotalSeconds / Math.Max(1, title.Parts) < 5.0)
            return true;
        if (title.Sectors > 0 && title.Duration >= TimeSpan.FromMinutes(10) && title.Sectors < 2048)
            return true;
        return false;
    }

    /// <summary>
    /// Returns playable non-decoy titles when any exist; otherwise returns the original list unchanged.
    /// </summary>
    public static IReadOnlyList<DvdTitleInfo> FilterPlayableTitles(IReadOnlyList<DvdTitleInfo> titles)
    {
        if (titles.Count == 0)
            return titles;

        var playable = titles.Where(t => !IsLikelyDecoyTitle(t)).ToList();
        return playable.Count > 0 ? playable : titles;
    }

    /// <summary>
    /// Detects Disney X-Project / 99-title structural protection (99 titles with multiple feature-length
    /// playlists, or >= 90 titles with >= 5 feature-length playlists).
    /// </summary>
    public static bool IsXProject99TitleProtected(IReadOnlyList<DvdTitleInfo>? titles)
    {
        if (titles is null || titles.Count < 90)
            return false;

        int featureLengthCount = titles.Count(t => !IsLikelyDecoyTitle(t) && t.Duration >= TimeSpan.FromMinutes(30));
        return (titles.Count == 99 && featureLengthCount >= 2) || featureLengthCount >= 5;
    }

    /// <summary>
    /// Returns all non-decoy feature-length titles (&gt;= 20 min) whose duration matches the longest
    /// playable title within 2 seconds (common on multi-language / multi-edition seamless-branching DVDs).
    /// </summary>
    public static IReadOnlyList<DvdTitleInfo> GetSameDurationFeatureTitles(IReadOnlyList<DvdTitleInfo>? titles)
    {
        if (titles is null || titles.Count < 2)
            return [];

        var playable = FilterPlayableTitles(titles);
        TimeSpan maxDur = playable.Count > 0 ? playable.Max(t => t.Duration) : TimeSpan.Zero;
        if (maxDur < TimeSpan.FromMinutes(20))
            return [];

        return playable
            .Where(t => Math.Abs((maxDur - t.Duration).TotalSeconds) <= 2.0)
            .OrderBy(t => t.TitleNumber)
            .ToList();
    }

    /// <summary>
    /// Returns true on non-99-title discs that contain multiple identical-length feature editions
    /// (e.g. localized Disney/Pixar VTS playlists selected by the disc's language menu).
    /// </summary>
    public static bool HasMultipleSameDurationFeatureTitles(IReadOnlyList<DvdTitleInfo>? titles) =>
        !IsXProject99TitleProtected(titles) && GetSameDurationFeatureTitles(titles).Count >= 2;

    public static DvdTitleInfo SelectMainTitle(IReadOnlyList<DvdTitleInfo> titles)
    {
        if (titles.Count == 0)
            throw new InvalidOperationException("No DVD titles available.");

        var candidates = FilterPlayableTitles(titles);
        return candidates
            .OrderByDescending(t => t.Duration)
            .ThenByDescending(t => t.Parts)
            .ThenBy(t => t.TitleNumber)
            .First();
    }

    /// <summary>
    /// Returns true when <paramref name="candidate"/> looks like the disc's genuine main feature
    /// rather than a short intro, FBI warning, or decoy title.
    /// </summary>
    public static bool IsFeatureTitleCandidate(DvdTitleInfo candidate, IReadOnlyList<DvdTitleInfo> allTitles)
    {
        if (IsLikelyDecoyTitle(candidate))
            return false;

        if (candidate.Duration >= TimeSpan.FromMinutes(20))
            return true;

        var playable = FilterPlayableTitles(allTitles);
        TimeSpan maxPlayable = playable.Count > 0 ? playable.Max(t => t.Duration) : candidate.Duration;
        return maxPlayable > TimeSpan.Zero && candidate.Duration.TotalSeconds >= maxPlayable.TotalSeconds * 0.5;
    }

    /// <summary>
    /// Computes the verified playable-cell duration from libdvdnav's cumulative 90 kHz chapter
    /// end-timestamp array, ignoring zero/sub-0.5s dummy padding cells and implausible (>4h)
    /// single-cell timestamp spikes used by structural-protection decoys.
    /// </summary>
    public static TimeSpan ComputePlayableCellDuration(ReadOnlySpan<ulong> chapterEndTicks90k)
    {
        const ulong MinPlayableCellTicks = 45_000;        // 0.5 seconds at 90 kHz
        const ulong MaxSingleCellTicks = 4UL * 3600 * 90_000; // 4 hours at 90 kHz

        ulong prev = 0;
        ulong playableTicks = 0;
        for (int i = 0; i < chapterEndTicks90k.Length; i++)
        {
            ulong cur = chapterEndTicks90k[i];
            if (cur <= prev)
                continue;

            ulong delta = cur - prev;
            prev = cur;

            if (delta < MinPlayableCellTicks || delta > MaxSingleCellTicks)
                continue;

            playableTicks += delta;
        }

        return TimeSpan.FromSeconds(playableTicks / 90000.0);
    }

    /// <summary>
    /// Ranks VM-discovered title candidates by verified playable-cell duration (descending),
    /// then readable block count, chapter count, and lowest title number.
    /// </summary>
    public static VmTitleCandidate? SelectBestVmCandidate(IReadOnlyList<VmTitleCandidate> candidates)
    {
        if (candidates.Count == 0)
            return null;

        return candidates
            .OrderByDescending(c => c.PlayableCellDuration)
            .ThenByDescending(c => c.PlayableBlocks)
            .ThenByDescending(c => c.Parts)
            .ThenBy(c => c.TitleNumber)
            .First();
    }

    /// <summary>
    /// Opt-in PathPlayer-style First-Play / multi-button menu VM probe: opens the disc at First-Play,
    /// explores the default highlighted button first and then alternative menu buttons (1..6) via
    /// dvdnav_reset if needed, verifies reached titles using playable-cell duration summing and
    /// readable block count, and returns the best genuine feature title within the step/time budget;
    /// otherwise returns null so callers fall back to <see cref="SelectMainTitle"/>.
    /// </summary>
    public static int? ProbeMainTitleViaMenuVm(
        string driveOrPath,
        IReadOnlyList<DvdTitleInfo>? knownTitles = null,
        int maxSteps = 2000,
        int maxMenuHops = 10,
        CancellationToken ct = default,
        string? preferredLanguage = null,
        IProgress<string>? statusProgress = null)
    {
        if (!IsAvailable)
            return null;

        IntPtr dvd = IntPtr.Zero;
        try
        {
            statusProgress?.Report("Navigating DVD menus to detect main title...");
            dvd = OpenConfiguredHandle(driveOrPath);
            string? effectiveLang = NormalizeIso639TwoLetter(preferredLanguage)
                ?? NormalizeIso639TwoLetter(System.Globalization.CultureInfo.CurrentCulture.Name)
                ?? NormalizeIso639TwoLetter(System.Globalization.CultureInfo.CurrentUICulture.Name);
            ApplyPreferredLanguage(dvd, effectiveLang);

            var titles = knownTitles is { Count: > 0 } ? knownTitles : EnumerateTitlesInternal(dvd);
            if (titles.Count == 0)
                return null;

            var byNumber = titles.ToDictionary(t => t.TitleNumber);
            var buffer = new byte[BlockSize];
            var sw = Stopwatch.StartNew();
            const long TotalBudgetMs = 10000;
            const int MaxBranchButtons = 3;

            var discoveredCandidates = new Dictionary<int, VmTitleCandidate>();
            var verifiedDurationCache = new Dictionary<int, TimeSpan>();
            var globalVisitedFirstMenuButtons = new HashSet<(int Domain, uint Pos, int Button)>();

            // Branch 0 = default highlighted button at each menu (fast path for normal discs).
            // Branches 1..3 = alternative buttons on the first menu ONLY if branch 0 hit a menu
            // and did not reach any valid feature title.
            for (int branch = 0; branch <= MaxBranchButtons && sw.ElapsedMilliseconds < TotalBudgetMs; branch++)
            {
                if (ct.IsCancellationRequested)
                    return null;

                if (branch > 0)
                {
                    if (discoveredCandidates.Count > 0 || globalVisitedFirstMenuButtons.Count == 0)
                        break;
                    statusProgress?.Report($"Testing menu button {branch + 1}...");
                    if (DvdNavInterop.dvdnav_reset(dvd) != DvdNavInterop.DVDNAV_STATUS_OK)
                        break;
                    ApplyPreferredLanguage(dvd, effectiveLang);
                }

                int? forcedFirstMenuButton = branch == 0 ? null : branch;
                int menuHops = 0;
                bool menuReadyForClick = false;
                int lastClickedButton = -1;
                uint lastMenuPos = uint.MaxValue;
                int lastMenuDomain = -1;
                int stillFramesInRow = 0;
                int shortTitleSkipCount = 0;
                var visitedMenuButtons = new HashSet<(int Domain, uint Pos, int Button)>();
                int branchSteps = branch == 0 ? maxSteps : Math.Min(maxSteps, 400);

                for (int step = 0; step < branchSteps && sw.ElapsedMilliseconds < TotalBudgetMs; step++)
                {
                    if (ct.IsCancellationRequested)
                        return null;

                    int status = DvdNavInterop.dvdnav_get_next_block(dvd, buffer, out int evt, out _);
                    if (status != DvdNavInterop.DVDNAV_STATUS_OK)
                        break;

                    int menuDomain = DvdNavInterop.dvdnav_is_domain_vtsm(dvd) != 0 ? 2
                        : DvdNavInterop.dvdnav_is_domain_vmgm(dvd) != 0 ? 1 : 0;
                    bool inMenu = menuDomain != 0;
                    bool inTitle = DvdNavInterop.dvdnav_is_domain_vts(dvd) != 0;

                    if (inTitle)
                    {
                        int titleInfoStatus = DvdNavInterop.dvdnav_current_title_info(dvd, out int curTitle, out _);
                        if (titleInfoStatus == DvdNavInterop.DVDNAV_STATUS_OK && byNumber.TryGetValue(curTitle, out var info))
                        {
                            uint playableBlocks = 0;
                            DvdNavInterop.dvdnav_get_position(dvd, out _, out playableBlocks);

                            bool hasValidBlocks = playableBlocks == 0 ||
                                                  playableBlocks >= 2048 ||
                                                  info.Duration < TimeSpan.FromMinutes(20);

                            if (hasValidBlocks && IsFeatureTitleCandidate(info, titles))
                            {
                                // Only verify playable cell duration on candidate feature titles, using an
                                // isolated handle so dvdnav_describe_title_chapters never mutates the active VM state.
                                if (!verifiedDurationCache.TryGetValue(curTitle, out TimeSpan verifiedDuration))
                                {
                                    verifiedDuration = GetPlayableCellDurationIsolated(driveOrPath, curTitle, info.Duration);
                                    verifiedDurationCache[curTitle] = verifiedDuration;
                                }
                                var verifiedInfo = info with { Duration = verifiedDuration };

                                if (IsFeatureTitleCandidate(verifiedInfo, titles))
                                {
                                    var cand = new VmTitleCandidate(curTitle, info.Parts, verifiedDuration, playableBlocks);
                                    if (!discoveredCandidates.TryGetValue(curTitle, out var existing) ||
                                        cand.PlayableCellDuration > existing.PlayableCellDuration)
                                    {
                                        discoveredCandidates[curTitle] = cand;
                                    }

                                    // Found a verified feature title — stop immediately to avoid extra seeks.
                                    return curTitle;
                                }
                            }
                        }

                        // Short intro / FBI warning / trailer OR unindexed VTS transition PGC (curTitle == 0)
                        // before the main menu: skip immediately to next program.
                        if (evt == DvdNavInterop.DVDNAV_BLOCK_OK)
                        {
                            if (++shortTitleSkipCount > 30)
                                break;
                            if (titleInfoStatus == DvdNavInterop.DVDNAV_STATUS_OK && curTitle > 0)
                                statusProgress?.Report($"Navigating DVD menus (skipping pre-menu Title {curTitle})...");
                            if (DvdNavInterop.dvdnav_next_pg_search(dvd) != DvdNavInterop.DVDNAV_STATUS_OK)
                                break;
                        }
                        continue;
                    }

                    uint curPos = 0;
                    if (inMenu)
                    {
                        DvdNavInterop.dvdnav_get_position(dvd, out curPos, out _);
                    }

                    switch (evt)
                    {
                        case DvdNavInterop.DVDNAV_STOP:
                            step = branchSteps; // end this branch
                            break;

                        case DvdNavInterop.DVDNAV_STILL_FRAME:
                            stillFramesInRow++;
                            if (inMenu && menuHops < maxMenuHops && stillFramesInRow == 1)
                            {
                                int? overrideBtn = menuHops == 0 ? forcedFirstMenuButton : null;
                                if (TryActivateMenuButton(
                                        dvd, menuDomain, curPos, overrideBtn,
                                        menuHops == 0 ? globalVisitedFirstMenuButtons : null,
                                        visitedMenuButtons, ref lastClickedButton, ref lastMenuPos, ref lastMenuDomain))
                                {
                                    menuHops++;
                                    menuReadyForClick = false;
                                    break;
                                }
                            }
                            if (DvdNavInterop.dvdnav_still_skip(dvd) != DvdNavInterop.DVDNAV_STATUS_OK)
                                step = branchSteps;
                            break;

                        case DvdNavInterop.DVDNAV_WAIT:
                            if (DvdNavInterop.dvdnav_wait_skip(dvd) != DvdNavInterop.DVDNAV_STATUS_OK)
                                step = branchSteps;
                            break;

                        case DvdNavInterop.DVDNAV_HIGHLIGHT:
                            if (inMenu)
                                menuReadyForClick = true;
                            break;

                        case DvdNavInterop.DVDNAV_NAV_PACKET:
                            stillFramesInRow = 0;
                            if (inMenu && menuReadyForClick && menuHops < maxMenuHops)
                            {
                                int? overrideBtn = menuHops == 0 ? forcedFirstMenuButton : null;
                                if (TryActivateMenuButton(
                                        dvd, menuDomain, curPos, overrideBtn,
                                        menuHops == 0 ? globalVisitedFirstMenuButtons : null,
                                        visitedMenuButtons, ref lastClickedButton, ref lastMenuPos, ref lastMenuDomain))
                                {
                                    menuHops++;
                                    menuReadyForClick = false;
                                }
                            }
                            break;

                        case DvdNavInterop.DVDNAV_VTS_CHANGE:
                        case DvdNavInterop.DVDNAV_CELL_CHANGE:
                            lastClickedButton = -1;
                            stillFramesInRow = 0;
                            break;
                    }
                }
            }

            return SelectBestVmCandidate(discoveredCandidates.Values.ToList())?.TitleNumber;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (dvd != IntPtr.Zero)
                DvdNavInterop.dvdnav_close(dvd);
        }
    }

    private static TimeSpan GetPlayableCellDurationIsolated(string driveOrPath, int titleNumber, TimeSpan fallbackDuration)
    {
        IntPtr isolatedDvd = IntPtr.Zero;
        try
        {
            isolatedDvd = OpenConfiguredHandle(driveOrPath);
            return GetPlayableCellDurationForTitle(isolatedDvd, titleNumber, fallbackDuration);
        }
        catch
        {
            return fallbackDuration;
        }
        finally
        {
            if (isolatedDvd != IntPtr.Zero)
                DvdNavInterop.dvdnav_close(isolatedDvd);
        }
    }

    private static TimeSpan GetPlayableCellDurationForTitle(IntPtr dvd, int titleNumber, TimeSpan fallbackDuration)
    {
        IntPtr timesPtr = IntPtr.Zero;
        try
        {
            uint chapterCount = DvdNavInterop.dvdnav_describe_title_chapters(dvd, titleNumber, out timesPtr, out _);
            if (chapterCount == 0 || timesPtr == IntPtr.Zero || chapterCount > 1024)
                return fallbackDuration;

            var chapterEndTicks = new ulong[chapterCount];
            for (int i = 0; i < chapterCount; i++)
            {
                chapterEndTicks[i] = (ulong)System.Runtime.InteropServices.Marshal.ReadInt64(timesPtr, i * sizeof(ulong));
            }

            TimeSpan computed = ComputePlayableCellDuration(chapterEndTicks);
            return computed > TimeSpan.Zero ? computed : fallbackDuration;
        }
        catch
        {
            return fallbackDuration;
        }
        finally
        {
            if (timesPtr != IntPtr.Zero)
                DvdNavInterop.CrtFree(timesPtr);
        }
    }

    private static bool TryActivateMenuButton(
        IntPtr dvd,
        int menuDomain,
        uint curPos,
        int? forcedButton,
        HashSet<(int Domain, uint Pos, int Button)>? globalFirstMenuVisited,
        HashSet<(int Domain, uint Pos, int Button)> visitedMenuButtons,
        ref int lastClickedButton,
        ref uint lastMenuPos,
        ref int lastMenuDomain)
    {
        IntPtr pci = DvdNavInterop.dvdnav_get_current_nav_pci(dvd);
        if (pci == IntPtr.Zero)
            return false;

        int button;
        if (forcedButton.HasValue && forcedButton.Value > 0)
        {
            button = forcedButton.Value;
        }
        else
        {
            button = 1;
            if (DvdNavInterop.dvdnav_get_current_highlight(dvd, out int highlighted) == DvdNavInterop.DVDNAV_STATUS_OK &&
                highlighted > 0)
            {
                button = highlighted;
            }
        }

        if (button == lastClickedButton && curPos == lastMenuPos && menuDomain == lastMenuDomain)
            return false;

        if (globalFirstMenuVisited is not null && !globalFirstMenuVisited.Add((menuDomain, curPos, button)))
            return false;

        if (!visitedMenuButtons.Add((menuDomain, curPos, button)))
            return false;

        if (DvdNavInterop.dvdnav_button_select_and_activate(dvd, pci, button) == DvdNavInterop.DVDNAV_STATUS_OK)
        {
            lastClickedButton = button;
            lastMenuPos = curPos;
            lastMenuDomain = menuDomain;
            return true;
        }

        return false;
    }

    private static IntPtr OpenConfiguredHandle(string driveOrPath)
    {
        if (!IsAvailable)
            throw new InvalidOperationException(
                $"The bundled '{DvdNavInterop.DvdNavDllName}' and '{DvdNavInterop.DvdReadDllName}' libraries were not found next to the application.");

        string primary = NormalizeOpenPath(driveOrPath);
        IntPtr dvd = IntPtr.Zero;

        if (DvdNavInterop.dvdnav_open(out dvd, primary) != DvdNavInterop.DVDNAV_STATUS_OK || dvd == IntPtr.Zero)
        {
            // For optical drives, retry with Win32 device path \\.\X: if X: failed.
            if (TryExtractDriveLetter(driveOrPath, out char letter))
            {
                string win32Device = $@"\\.\{letter}:";
                if (DvdNavInterop.dvdnav_open(out dvd, win32Device) != DvdNavInterop.DVDNAV_STATUS_OK || dvd == IntPtr.Zero)
                {
                    throw new InvalidOperationException(
                        $"libdvdnav could not open DVD drive '{primary}' or '{win32Device}'.");
                }
            }
            else
            {
                throw new InvalidOperationException($"libdvdnav could not open DVD source '{primary}'.");
            }
        }

        try
        {
            // Readahead ON for multi-sector optical reads (avoids 2 KB single-sector syscall bottleneck),
            // PGC positioning ON (per specification).
            if (DvdNavInterop.dvdnav_set_readahead_flag(dvd, 1) != DvdNavInterop.DVDNAV_STATUS_OK)
                ThrowNavError(dvd, "Failed to enable libdvdnav readahead");

            if (DvdNavInterop.dvdnav_set_PGC_positioning_flag(dvd, 1) != DvdNavInterop.DVDNAV_STATUS_OK)
                ThrowNavError(dvd, "Failed to enable libdvdnav PGC positioning");

            return dvd;
        }
        catch
        {
            DvdNavInterop.dvdnav_close(dvd);
            throw;
        }
    }

    private static List<DvdTitleInfo> EnumerateTitlesInternal(IntPtr dvd)
    {
        if (DvdNavInterop.dvdnav_get_number_of_titles(dvd, out int titleCount) != DvdNavInterop.DVDNAV_STATUS_OK)
            ThrowNavError(dvd, "Failed to query number of DVD titles");

        var result = new List<DvdTitleInfo>(Math.Max(0, titleCount));
        for (int title = 1; title <= titleCount; title++)
        {
            int parts = 0;
            if (DvdNavInterop.dvdnav_get_number_of_parts(dvd, title, out int p) == DvdNavInterop.DVDNAV_STATUS_OK)
                parts = p;

            TimeSpan duration = TimeSpan.Zero;
            List<DvdChapterInfo>? chapters = null;
            IntPtr timesPtr = IntPtr.Zero;
            try
            {
                uint chapterCount = DvdNavInterop.dvdnav_describe_title_chapters(dvd, title, out timesPtr, out ulong durationTicks);
                if (chapterCount > 0 && durationTicks > 0)
                {
                    // libdvdnav durations are in 90 kHz PTS ticks.
                    duration = TimeSpan.FromSeconds(durationTicks / 90000.0);
                    if (timesPtr != IntPtr.Zero && chapterCount <= 256)
                    {
                        chapters = new List<DvdChapterInfo>((int)chapterCount);
                        ulong prev = 0;
                        for (int c = 0; c < chapterCount; c++)
                        {
                            ulong endTick = (ulong)System.Runtime.InteropServices.Marshal.ReadInt64(timesPtr, c * sizeof(ulong));
                            ulong delta = endTick > prev ? endTick - prev : 0;
                            prev = Math.Max(prev, endTick);
                            chapters.Add(new DvdChapterInfo(c + 1, TimeSpan.FromSeconds(delta / 90000.0)));
                        }
                    }
                }
            }
            finally
            {
                if (timesPtr != IntPtr.Zero)
                    DvdNavInterop.CrtFree(timesPtr);
            }

            int angles = 1;
            if (DvdNavInterop.dvdnav_get_number_of_angles(dvd, title, out int a) == DvdNavInterop.DVDNAV_STATUS_OK && a > 0)
                angles = a;

            result.Add(new DvdTitleInfo(title, parts, duration, angles, 0, false, chapters));
        }

        return result;
    }

    /// <summary>
    /// Fast, cached pure-C# DVD-Video IFO title enumerator. Reads VIDEO_TS.IFO and each unique
    /// VTS_xx_0.IFO (with .BUP fallback and per-file timeout) at most once, avoiding libdvdnav's
    /// uncached O(N_titles) drive seeks on 99-title discs and extracting cell sector counts to
    /// catch 32 KB fake-duration decoy titles.
    /// </summary>
    public static bool TryEnumerateTitlesFromIfoFiles(
        string driveOrPath,
        out List<DvdTitleInfo> titles,
        int perIfoTimeoutMs = 3000)
    {
        titles = [];
        if (string.IsNullOrWhiteSpace(driveOrPath))
            return false;

        string? videoTsDir = ResolveVideoTsDirectory(driveOrPath);
        if (string.IsNullOrEmpty(videoTsDir))
            return false;

        byte[]? vmg = ReadIfoWithBupFallback(videoTsDir, "VIDEO_TS.IFO", "VIDEO_TS.BUP", perIfoTimeoutMs);
        if (vmg is null || vmg.Length < 2048)
            return false;

        uint ttSrptSector = ReadBeU32(vmg, 0xC4);
        long ttOff = (long)ttSrptSector * 2048;
        if (ttSrptSector == 0 || ttOff + 8 > vmg.Length)
            return false;

        int nrTitles = Math.Min(99, (int)ReadBeU16(vmg, (int)ttOff));
        if (nrTitles <= 0 || ttOff + 8 + nrTitles * 12 > vmg.Length)
            return false;

        // Collect unique VTS numbers referenced by TT_SRPT and read each VTS_xx_0.IFO once.
        var uniqueVts = new HashSet<int>();
        for (int i = 0; i < nrTitles; i++)
        {
            int entryOff = (int)ttOff + 8 + i * 12;
            int vts = vmg[entryOff + 6];
            if (vts >= 1 && vts <= 99)
                uniqueVts.Add(vts);
        }

        var vtsCache = new Dictionary<int, byte[]>();
        foreach (int vts in uniqueVts)
        {
            string ifoName = $"VTS_{vts:D2}_0.IFO";
            string bupName = $"VTS_{vts:D2}_0.BUP";
            byte[]? data = ReadIfoWithBupFallback(videoTsDir, ifoName, bupName, perIfoTimeoutMs);
            if (data is { Length: >= 2048 })
                vtsCache[vts] = data;
        }

        titles = ParseTitlesFromIfoBuffers(vmg, vtsCache);
        return titles.Count > 0;
    }

    /// <summary>
    /// Pure in-memory parser for DVD-Video VIDEO_TS.IFO (TT_SRPT) + cached VTS_xx_0.IFO buffers
    /// (VTS_PTT_SRPT + VTS_PGCIT + cell playback sector table).
    /// </summary>
    public static List<DvdTitleInfo> ParseTitlesFromIfoBuffers(
        byte[] vmgIfo,
        IReadOnlyDictionary<int, byte[]> vtsIfos)
    {
        var result = new List<DvdTitleInfo>();
        if (vmgIfo.Length < 2048)
            return result;

        uint ttSrptSector = ReadBeU32(vmgIfo, 0xC4);
        long ttOffLong = (long)ttSrptSector * 2048;
        if (ttSrptSector == 0 || ttOffLong + 8 > vmgIfo.Length)
            return result;

        int ttOff = (int)ttOffLong;
        int nrTitles = Math.Min(99, (int)ReadBeU16(vmgIfo, ttOff));
        if (nrTitles <= 0 || ttOff + 8 + nrTitles * 12 > vmgIfo.Length)
            return result;

        for (int i = 0; i < nrTitles; i++)
        {
            int e = ttOff + 8 + i * 12;
            int angles = Math.Max(1, (int)vmgIfo[e + 1]);
            int parts = ReadBeU16(vmgIfo, e + 2);
            int vts = vmgIfo[e + 6];
            int vtsTtn = vmgIfo[e + 7];

            TimeSpan duration = TimeSpan.Zero;
            long sectors = 0;
            bool isMultiPgc = false;
            List<DvdChapterInfo>? chapters = null;

            if (vtsIfos.TryGetValue(vts, out byte[]? ifo) && ifo.Length >= 2048)
            {
                long pttOffLong = (long)ReadBeU32(ifo, 0xC8) * 2048;
                long pgcitOffLong = (long)ReadBeU32(ifo, 0xCC) * 2048;
                if (pttOffLong > 0 && pttOffLong + 8 <= ifo.Length &&
                    pgcitOffLong > 0 && pgcitOffLong + 8 <= ifo.Length)
                {
                    int pttOff = (int)pttOffLong;
                    int pgcitOff = (int)pgcitOffLong;
                    int nrPttSrpts = ReadBeU16(ifo, pttOff);
                    int nrPgcs = ReadBeU16(ifo, pgcitOff);
                    if (vtsTtn >= 1 && vtsTtn <= nrPttSrpts && pttOff + 8 + vtsTtn * 4 <= ifo.Length)
                    {
                        uint relPtt = ReadBeU32(ifo, pttOff + 8 + (vtsTtn - 1) * 4);
                        long pttEntryLong = pttOffLong + relPtt;

                        // Bound this TTN's PTT table using the next offset (or TTU table end / IFO length).
                        long pttLimit = ifo.Length;
                        uint pttEndByte = ReadBeU32(ifo, pttOff + 4);
                        if (pttEndByte > 0 && pttOffLong + pttEndByte + 1 <= pttLimit)
                            pttLimit = pttOffLong + pttEndByte + 1;
                        if (vtsTtn < nrPttSrpts)
                        {
                            uint nextRel = ReadBeU32(ifo, pttOff + 8 + vtsTtn * 4);
                            if (nextRel > relPtt && pttOffLong + nextRel < pttLimit)
                                pttLimit = pttOffLong + nextRel;
                        }

                        int availablePtts = (int)Math.Max(0, (pttLimit - pttEntryLong) / 4);
                        int pttCount = Math.Min(parts > 0 ? parts : availablePtts, availablePtts);
                        if (pttCount > 0 && pttEntryLong + 4 <= ifo.Length)
                        {
                            var pttRefs = new List<(int Pgcn, int Pgn)>(pttCount);
                            var distinctPgcns = new HashSet<int>();
                            for (int p = 0; p < pttCount; p++)
                            {
                                int entryPos = (int)pttEntryLong + p * 4;
                                int pgcn = ReadBeU16(ifo, entryPos);
                                int pgn = ReadBeU16(ifo, entryPos + 2);
                                pttRefs.Add((pgcn, pgn));
                                if (pgcn >= 1 && pgcn <= nrPgcs)
                                    distinctPgcns.Add(pgcn);
                            }

                            isMultiPgc = distinctPgcns.Count >= 2;
                            chapters = new List<DvdChapterInfo>(pttRefs.Count);

                            if (!isMultiPgc)
                            {
                                int pgcn = pttRefs[0].Pgcn;
                                if (TryReadPgcMetrics(ifo, pgcitOff, nrPgcs, pgcn, out var pgcDur, out var pgcSec, out var progRanges))
                                {
                                    duration = pgcDur;
                                    sectors = pgcSec;
                                    foreach (var (refPgcn, refPgn) in pttRefs)
                                    {
                                        var (chDur, chSec) = refPgn >= 1 && refPgn <= progRanges.Count
                                            ? progRanges[refPgn - 1]
                                            : (pgcDur, pgcSec);
                                        chapters.Add(new DvdChapterInfo(chapters.Count + 1, chDur, refPgcn, chSec));
                                    }
                                }
                            }
                            else
                            {
                                var countedPgcns = new HashSet<int>();
                                for (int idx = 0; idx < pttRefs.Count; idx++)
                                {
                                    var (refPgcn, refPgn) = pttRefs[idx];
                                    if (TryReadPgcMetrics(ifo, pgcitOff, nrPgcs, refPgcn, out var pgcDur, out var pgcSec, out var progRanges))
                                    {
                                        if (countedPgcns.Add(refPgcn))
                                        {
                                            duration += pgcDur;
                                            sectors += pgcSec;
                                        }
                                        var (chDur, chSec) = progRanges.Count > 1 && refPgn >= 1 && refPgn <= progRanges.Count
                                            ? progRanges[refPgn - 1]
                                            : (pgcDur, pgcSec);
                                        chapters.Add(new DvdChapterInfo(idx + 1, chDur, refPgcn, chSec));
                                    }
                                    else
                                    {
                                        chapters.Add(new DvdChapterInfo(idx + 1, TimeSpan.Zero, refPgcn, 0));
                                    }
                                }
                            }
                        }
                    }
                }
            }

            result.Add(new DvdTitleInfo(i + 1, parts, duration, angles, sectors, isMultiPgc, chapters));
        }

        return result;
    }

    private static bool TryReadPgcMetrics(
        byte[] ifo,
        int pgcitOff,
        int nrPgcs,
        int pgcn,
        out TimeSpan pgcDuration,
        out long totalSectors,
        out List<(TimeSpan Duration, long Sectors)> programRanges)
    {
        pgcDuration = TimeSpan.Zero;
        totalSectors = 0;
        programRanges = [];

        if (pgcn < 1 || pgcn > nrPgcs || pgcitOff + 8 + pgcn * 8 > ifo.Length)
            return false;

        uint relPgc = ReadBeU32(ifo, pgcitOff + 8 + (pgcn - 1) * 8 + 4);
        long pgcOffLong = pgcitOff + relPgc;
        if (pgcOffLong + 0xEC > ifo.Length)
            return false;

        int pgcOff = (int)pgcOffLong;
        pgcDuration = ParseDvdBcdTime(ifo, pgcOff + 4);

        int nrProgs = ifo[pgcOff + 2];
        int nrCells = ifo[pgcOff + 3];
        int progMapRel = ReadBeU16(ifo, pgcOff + 0xE6);
        int cellTblRel = ReadBeU16(ifo, pgcOff + 0xE8);
        if (cellTblRel <= 0 || nrCells <= 0 || pgcOff + cellTblRel + nrCells * 24 > ifo.Length)
            return true;

        int cOff = pgcOff + cellTblRel;
        var cellDurs = new TimeSpan[nrCells];
        var cellSecs = new long[nrCells];
        for (int c = 0; c < nrCells; c++)
        {
            int ce = cOff + c * 24;
            int blockMode = (ifo[ce] >> 6) & 0x03;
            // 00 = normal cell, 01 = first angle cell; skip 10/11 duplicate angle cells.
            if (blockMode is 2 or 3)
                continue;

            cellDurs[c] = ParseDvdBcdTime(ifo, ce + 4);
            uint firstSec = ReadBeU32(ifo, ce + 8);
            uint lastSec = ReadBeU32(ifo, ce + 20);
            if (lastSec >= firstSec)
            {
                long sec = (long)(lastSec - firstSec) + 1;
                cellSecs[c] = sec;
                totalSectors += sec;
            }
        }

        if (progMapRel > 0 && nrProgs > 0 && pgcOff + progMapRel + nrProgs <= ifo.Length)
        {
            for (int p = 0; p < nrProgs; p++)
            {
                int startCell = Math.Clamp((int)ifo[pgcOff + progMapRel + p] - 1, 0, nrCells);
                int endCell = p + 1 < nrProgs
                    ? Math.Clamp((int)ifo[pgcOff + progMapRel + p + 1] - 1, startCell, nrCells)
                    : nrCells;
                TimeSpan pDur = TimeSpan.Zero;
                long pSec = 0;
                for (int c = startCell; c < endCell; c++)
                {
                    pDur += cellDurs[c];
                    pSec += cellSecs[c];
                }
                programRanges.Add((pDur, pSec));
            }
        }

        return true;
    }

    private static string? ResolveVideoTsDirectory(string driveOrPath)
    {
        try
        {
            if (TryExtractDriveLetter(driveOrPath, out char letter))
            {
                string dir = $@"{letter}:\VIDEO_TS";
                return Directory.Exists(dir) ? dir : null;
            }

            string full = Path.GetFullPath(driveOrPath.Trim());
            if (!Directory.Exists(full))
                return null;

            if (File.Exists(Path.Combine(full, "VIDEO_TS.IFO")) || File.Exists(Path.Combine(full, "VIDEO_TS.BUP")))
                return full;

            string sub = Path.Combine(full, "VIDEO_TS");
            if (Directory.Exists(sub) &&
                (File.Exists(Path.Combine(sub, "VIDEO_TS.IFO")) || File.Exists(Path.Combine(sub, "VIDEO_TS.BUP"))))
                return sub;

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? ReadIfoWithBupFallback(string videoTsDir, string ifoName, string bupName, int timeoutMs)
    {
        string ifoPath = Path.Combine(videoTsDir, ifoName);
        byte[]? data = ReadFileWithTimeout(ifoPath, timeoutMs);
        if (data is { Length: >= 2048 })
            return data;

        string bupPath = Path.Combine(videoTsDir, bupName);
        return ReadFileWithTimeout(bupPath, timeoutMs);
    }

    private static byte[]? ReadFileWithTimeout(string path, int timeoutMs)
    {
        try
        {
            if (!File.Exists(path))
                return null;

            var readTask = Task.Run(() => File.ReadAllBytes(path));
            if (readTask.Wait(Math.Max(250, timeoutMs)))
                return readTask.Result;
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static ushort ReadBeU16(byte[] buf, int off) =>
        (ushort)((buf[off] << 8) | buf[off + 1]);

    private static uint ReadBeU32(byte[] buf, int off) =>
        ((uint)buf[off] << 24) | ((uint)buf[off + 1] << 16) | ((uint)buf[off + 2] << 8) | buf[off + 3];

    private static int FromBcd(byte b) => ((b >> 4) * 10) + (b & 0x0F);

    private static TimeSpan ParseDvdBcdTime(byte[] buf, int off)
    {
        int h = FromBcd(buf[off]);
        int m = FromBcd(buf[off + 1]);
        int s = FromBcd(buf[off + 2]);
        int frames = FromBcd((byte)(buf[off + 3] & 0x3F));
        double fps = (buf[off + 3] & 0xC0) == 0xC0 ? 30.0 : 25.0;
        double totalSec = h * 3600.0 + m * 60.0 + s + (frames / fps);
        return totalSec > 0 ? TimeSpan.FromSeconds(totalSec) : TimeSpan.Zero;
    }

    private static readonly Dictionary<string, string> Iso639ThreeToTwo = new(StringComparer.OrdinalIgnoreCase)
    {
        ["eng"] = "en", ["ces"] = "cs", ["cze"] = "cs", ["deu"] = "de", ["ger"] = "de",
        ["fra"] = "fr", ["fre"] = "fr", ["spa"] = "es", ["ita"] = "it", ["pol"] = "pl",
        ["slk"] = "sk", ["slo"] = "sk", ["jpn"] = "ja", ["rus"] = "ru", ["por"] = "pt",
        ["nld"] = "nl", ["dut"] = "nl", ["zho"] = "zh", ["chi"] = "zh", ["kor"] = "ko",
        ["hun"] = "hu", ["swe"] = "sv", ["nor"] = "no", ["dan"] = "da", ["fin"] = "fi",
        ["tur"] = "tr", ["ara"] = "ar", ["ukr"] = "uk", ["ell"] = "el", ["gre"] = "el",
        ["heb"] = "he", ["ron"] = "ro", ["rum"] = "ro", ["hrv"] = "hr", ["srp"] = "sr",
        ["bul"] = "bg", ["tha"] = "th", ["vie"] = "vi", ["hin"] = "hi", ["ind"] = "id"
    };

    /// <summary>
    /// Converts a 2-letter, 3-letter ISO-639, or BCP-47 locale tag (e.g. "eng", "ces", "de-DE")
    /// into the lowercase 2-letter ISO-639-1 code expected by libdvdnav (e.g. "en", "cs", "de").
    /// </summary>
    public static string? NormalizeIso639TwoLetter(string? languageCode)
    {
        if (string.IsNullOrWhiteSpace(languageCode))
            return null;

        string s = languageCode.Trim();
        int sep = s.IndexOfAny(['-', '_']);
        if (sep > 0)
            s = s[..sep];

        if (s.Equals("und", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("unknown", StringComparison.OrdinalIgnoreCase))
            return null;

        if (s.Length == 2 && char.IsAsciiLetter(s[0]) && char.IsAsciiLetter(s[1]))
            return s.ToLowerInvariant();

        if (s.Length == 3 && Iso639ThreeToTwo.TryGetValue(s, out string? mapped))
            return mapped;

        return null;
    }

    private static void ApplyPreferredLanguage(IntPtr dvd, string? languageCode)
    {
        string? twoLetter = NormalizeIso639TwoLetter(languageCode);
        if (string.IsNullOrEmpty(twoLetter))
            return;

        DvdNavInterop.dvdnav_menu_language_select(dvd, twoLetter);
        DvdNavInterop.dvdnav_audio_language_select(dvd, twoLetter);
        DvdNavInterop.dvdnav_spu_language_select(dvd, twoLetter);
    }

    /// <summary>
    /// Resolves which DVD angle the disc's VM selects for <paramref name="languageCode"/> by
    /// setting libdvdnav's menu/audio/SPU language SPRMs, starting <paramref name="titleNumber"/>
    /// so its PGC pre-commands execute, and reading SPRM 3 via dvdnav_get_angle_info.
    /// Falls back to Angle 1 if the disc does not switch angles automatically.
    /// </summary>
    public static DvdAngleResolution ResolveAngleForLanguage(
        string driveOrPath,
        int titleNumber,
        string? languageCode,
        int angleCount = 0,
        CancellationToken ct = default)
    {
        string? lang2 = NormalizeIso639TwoLetter(languageCode);
        if (!IsAvailable || titleNumber <= 0 || (angleCount > 0 && angleCount <= 1))
            return new DvdAngleResolution(1, Math.Max(1, angleCount), lang2, ResolvedByVm: false);

        IntPtr dvd = IntPtr.Zero;
        try
        {
            dvd = OpenConfiguredHandle(driveOrPath);
            int totalAngles = angleCount;
            if (totalAngles <= 0 &&
                DvdNavInterop.dvdnav_get_number_of_angles(dvd, titleNumber, out int queried) == DvdNavInterop.DVDNAV_STATUS_OK &&
                queried > 0)
            {
                totalAngles = queried;
            }

            if (totalAngles <= 1)
                return new DvdAngleResolution(1, 1, lang2, ResolvedByVm: false);

            ApplyPreferredLanguage(dvd, lang2);

            // dvdnav_title_play executes the title's PGC pre-commands in memory from the IFOs
            // without reading VOB sectors from the optical drive (avoids drive seeking/thrashing).
            if (DvdNavInterop.dvdnav_title_play(dvd, titleNumber) != DvdNavInterop.DVDNAV_STATUS_OK)
                return new DvdAngleResolution(1, totalAngles, lang2, ResolvedByVm: false);

            if (DvdNavInterop.dvdnav_get_angle_info(dvd, out int vmAngle, out int vmCount) == DvdNavInterop.DVDNAV_STATUS_OK &&
                vmCount > 1 && vmAngle >= 1 && vmAngle <= vmCount)
            {
                return new DvdAngleResolution(vmAngle, vmCount, lang2, ResolvedByVm: true);
            }

            return new DvdAngleResolution(1, totalAngles, lang2, ResolvedByVm: false);
        }
        catch
        {
            return new DvdAngleResolution(1, Math.Max(1, angleCount), lang2, ResolvedByVm: false);
        }
        finally
        {
            if (dvd != IntPtr.Zero)
                DvdNavInterop.dvdnav_close(dvd);
        }
    }

    private static void ReportPosition(
        IntPtr dvd,
        int titleNumber,
        TimeSpan playableDuration,
        TimeSpan elapsed,
        int badSectorCount,
        int bufferPercent,
        ref int lastPercent,
        ref int lastReportedErrors,
        ref int lastReportedBufferPercent,
        ref long lastBufferReportMs,
        IProgress<BurnProgress>? progress,
        long blocksWritten = 0,
        long expectedSectors = 0)
    {
        if (progress is null) return;

        int percent;
        TimeSpan remaining;

        if (expectedSectors > 0 && blocksWritten > 0)
        {
            double frac = Math.Clamp((double)blocksWritten / expectedSectors, 0.0, 0.99);
            percent = Math.Max(Math.Max(0, lastPercent), (int)Math.Clamp(frac * 100.0, 0, 99));
            remaining = frac >= 0.01 && elapsed.TotalSeconds > 0.5
                ? TimeSpan.FromSeconds(elapsed.TotalSeconds * (1.0 - frac) / frac)
                : TimeSpan.Zero;
        }
        else
        {
            long curTicks = DvdNavInterop.dvdnav_get_current_time(dvd);
            uint pos = 0, totalLen = 0;
            if (DvdNavInterop.dvdnav_get_position(dvd, out pos, out totalLen) != DvdNavInterop.DVDNAV_STATUS_OK)
            {
                pos = 0;
                totalLen = 0;
            }

            var computed = ComputeWalkProgress(curTicks, playableDuration, pos, totalLen, elapsed, Math.Max(0, lastPercent));
            if (computed is var (pct, rem))
            {
                percent = pct;
                remaining = rem;
            }
            else
            {
                long elapsedMsFallback = (long)elapsed.TotalMilliseconds;
                bool bufPulseFallback = bufferPercent != lastReportedBufferPercent && elapsedMsFallback - lastBufferReportMs >= 250;
                if (badSectorCount == lastReportedErrors && !bufPulseFallback) return;
                percent = Math.Max(0, lastPercent);
                remaining = TimeSpan.Zero;
            }
        }

        long elapsedMs = (long)elapsed.TotalMilliseconds;
        bool bufferPulse = bufferPercent != lastReportedBufferPercent && elapsedMs - lastBufferReportMs >= 250;
        if (percent == lastPercent && badSectorCount == lastReportedErrors && !bufferPulse) return;
        lastPercent = percent;
        lastReportedErrors = badSectorCount;
        lastReportedBufferPercent = bufferPercent;
        lastBufferReportMs = elapsedMs;

        string errSuffix = badSectorCount > 0
            ? $" (Skipped bad sectors: {badSectorCount:N0})"
            : string.Empty;

        double readSpeedKBps = elapsed.TotalSeconds >= 0.5 && blocksWritten > 0
            ? (blocksWritten * (double)BlockSize / 1024.0) / elapsed.TotalSeconds
            : 0;

        progress.Report(new BurnProgress(
            BurnPhase.Grabbing,
            percent,
            BufferPercent: bufferPercent,
            TimeRemaining: remaining,
            Message: $"Reading DVD title {titleNumber} (navigated)... {percent}%{errSuffix}",
            ReadErrors: badSectorCount,
            ReadSpeedKBps: readSpeedKBps));
    }

    internal static (int Percent, TimeSpan Remaining)? ComputeWalkProgress(
        long currentTimeTicks,
        TimeSpan playableDuration,
        uint pos,
        uint totalLen,
        TimeSpan elapsed,
        int lastPercent)
    {
        const uint maxPhysicalDvd9Sectors = 4_500_000;

        if (currentTimeTicks > 0 && playableDuration > TimeSpan.FromSeconds(5))
        {
            double currentSec = currentTimeTicks / 90_000.0;
            double totalSec = playableDuration.TotalSeconds;
            if (currentSec > 0 && currentSec <= totalSec * 1.15)
            {
                double fraction = Math.Clamp(currentSec / totalSec, 0.0, 0.99);
                int pct = Math.Max(lastPercent, (int)Math.Clamp(fraction * 100.0, 0, 99));
                TimeSpan rem = TimeSpan.Zero;
                if (fraction >= 0.01 && elapsed.TotalSeconds > 0.5)
                    rem = TimeSpan.FromSeconds(elapsed.TotalSeconds * (1.0 - fraction) / fraction);
                return (pct, rem);
            }
        }

        if (totalLen > 0 && totalLen <= maxPhysicalDvd9Sectors)
        {
            double fraction = Math.Clamp((double)pos / totalLen, 0.0, 0.99);
            int pct = Math.Max(lastPercent, (int)Math.Clamp(fraction * 100.0, 0, 99));
            TimeSpan rem = TimeSpan.Zero;
            if (pos > 0 && pos < totalLen && elapsed.TotalSeconds > 0.5)
            {
                double blocksPerSec = pos / elapsed.TotalSeconds;
                if (blocksPerSec > 0)
                    rem = TimeSpan.FromSeconds((totalLen - pos) / blocksPerSec);
            }
            return (pct, rem);
        }

        return null;
    }

    private static void ThrowNavError(IntPtr dvd, string context)
    {
        string detail = DvdNavInterop.GetErrorString(dvd);
        throw new InvalidOperationException($"{context}: {detail}");
    }

    private static bool TryExtractDriveLetter(string input, out char letter)
    {
        letter = '\0';
        string s = input.Trim();
        if (s.StartsWith(@"\\.\", StringComparison.Ordinal))
            s = s[4..];

        if (s.Length == 1 && char.IsAsciiLetter(s[0]))
        {
            letter = char.ToUpperInvariant(s[0]);
            return true;
        }
        if (s.Length == 2 && char.IsAsciiLetter(s[0]) && s[1] == ':')
        {
            letter = char.ToUpperInvariant(s[0]);
            return true;
        }
        if (s.Length == 3 && char.IsAsciiLetter(s[0]) && s[1] == ':' && (s[2] == '\\' || s[2] == '/'))
        {
            letter = char.ToUpperInvariant(s[0]);
            return true;
        }
        return false;
    }
}

/// <summary>
/// Rebases MPEG-2 Program Stream Pack SCR and PES PTS/DTS timestamps continuously across DVD
/// cell/VOBU timestamp resets (common on seamless-branching Disney/Pixar discs).
/// Applying the exact same 90 kHz offset to SCR, video PTS/DTS, audio PTS, and subpicture PTS
/// preserves A/V sync within each cell while eliminating ffmpeg ts_discont double-offset freezes.
/// </summary>
internal sealed class MpegPsTimestampRebaser
{
    private const long Mask33 = 0x1FFFFFFFFL;
    private const long BackwardThreshold = 45_000;  // 0.5 s in 90 kHz ticks
    private const long ForwardThreshold = 180_000;  // 2.0 s in 90 kHz ticks
    private const long CellStepTicks = 3_600;       // 40 ms (1 PAL frame)

    private bool _hasScr;
    private long _offset;
    private long _lastRebasedScr;

    public void RebasePack(byte[] buf, int len)
    {
        // Must start with an MPEG-2 Pack Header (00 00 01 BA) with MPEG-2 marker bits (01xxxxxx).
        if (len < 14
            || buf[0] != 0x00 || buf[1] != 0x00 || buf[2] != 0x01 || buf[3] != 0xBA
            || (buf[4] & 0xC0) != 0x40)
        {
            return;
        }

        long rawScr = ReadScrBase(buf);
        if (!_hasScr)
        {
            _hasScr = true;
            _offset = 0;
            _lastRebasedScr = rawScr;
        }
        else
        {
            long candidate = rawScr + _offset;
            if (candidate < _lastRebasedScr - BackwardThreshold || candidate > _lastRebasedScr + ForwardThreshold)
            {
                _offset = (_lastRebasedScr + CellStepTicks) - rawScr;
                candidate = _lastRebasedScr + CellStepTicks;
            }
            if (candidate > _lastRebasedScr)
                _lastRebasedScr = candidate;
        }

        if (_offset != 0)
        {
            WriteScrBase(buf, Math.Max(0, rawScr + _offset));
        }

        // Walk PES packets inside this 2048-byte pack and apply the same offset to PTS/DTS.
        int stuffing = buf[13] & 0x07;
        int pos = 14 + stuffing;

        if (_offset == 0)
            return;

        while (pos + 6 <= len)
        {
            if (buf[pos] != 0x00 || buf[pos + 1] != 0x00 || buf[pos + 2] != 0x01)
                break;

            byte streamId = buf[pos + 3];
            int pesLen = (buf[pos + 4] << 8) | buf[pos + 5];

            if (streamId == 0xBB || streamId == 0xBE || streamId == 0xBF)
            {
                if (pesLen == 0)
                    break;
                pos += 6 + pesLen;
                continue;
            }

            if (streamId >= 0xBD && streamId <= 0xEF)
            {
                if (pos + 9 <= len && (buf[pos + 6] & 0xC0) == 0x80)
                {
                    int ptsDtsFlags = (buf[pos + 7] >> 6) & 0x03;
                    int hdrDataLen = buf[pos + 8];

                    if (ptsDtsFlags == 2 && hdrDataLen >= 5 && pos + 14 <= len)
                    {
                        long pts = ReadPesTimestamp(buf, pos + 9);
                        WritePesTimestamp(buf, pos + 9, Math.Max(0, pts + _offset));
                    }
                    else if (ptsDtsFlags == 3 && hdrDataLen >= 10 && pos + 19 <= len)
                    {
                        long pts = ReadPesTimestamp(buf, pos + 9);
                        long dts = ReadPesTimestamp(buf, pos + 14);
                        WritePesTimestamp(buf, pos + 9, Math.Max(0, pts + _offset));
                        WritePesTimestamp(buf, pos + 14, Math.Max(0, dts + _offset));
                    }
                }

                if (pesLen == 0)
                    break;
                pos += 6 + pesLen;
                continue;
            }

            break;
        }
    }

    internal static long ReadScrBase(byte[] buf) =>
        ((long)(buf[4] & 0x38) << 27)
        | ((long)(buf[4] & 0x03) << 28)
        | ((long)buf[5] << 20)
        | ((long)(buf[6] & 0xF8) << 12)
        | ((long)(buf[6] & 0x03) << 13)
        | ((long)buf[7] << 5)
        | ((long)(buf[8] & 0xF8) >> 3);

    internal static void WriteScrBase(byte[] buf, long scr)
    {
        scr &= Mask33;
        buf[4] = (byte)(0x44 | ((scr >> 27) & 0x38) | ((scr >> 28) & 0x03));
        buf[5] = (byte)((scr >> 20) & 0xFF);
        buf[6] = (byte)(0x04 | ((scr >> 12) & 0xF8) | ((scr >> 13) & 0x03));
        buf[7] = (byte)((scr >> 5) & 0xFF);
        buf[8] = (byte)((buf[8] & 0x07) | ((scr << 3) & 0xF8) | 0x04);
    }

    internal static long ReadPesTimestamp(byte[] buf, int offset) =>
        ((long)(buf[offset] & 0x0E) << 29)
        | ((long)buf[offset + 1] << 22)
        | ((long)(buf[offset + 2] & 0xFE) << 14)
        | ((long)buf[offset + 3] << 7)
        | ((long)(buf[offset + 4] & 0xFE) >> 1);

    internal static void WritePesTimestamp(byte[] buf, int offset, long ts)
    {
        ts &= Mask33;
        buf[offset] = (byte)((buf[offset] & 0xF0) | ((ts >> 29) & 0x0E) | 0x01);
        buf[offset + 1] = (byte)((ts >> 22) & 0xFF);
        buf[offset + 2] = (byte)(((ts >> 14) & 0xFE) | 0x01);
        buf[offset + 3] = (byte)((ts >> 7) & 0xFF);
        buf[offset + 4] = (byte)(((ts << 1) & 0xFE) | 0x01);
    }
}
