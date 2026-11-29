using System.Diagnostics;
using CDBurner10.Core.Native;

namespace CDBurner10.Core.Burning;

public sealed record DvdTitleInfo(
    int TitleNumber,
    int Parts,
    TimeSpan Duration,
    int Angles = 1);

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
    /// Enumerates all titles on the DVD via dvdnav_get_number_of_titles,
    /// dvdnav_get_number_of_parts, and dvdnav_describe_title_chapters.
    /// </summary>
    public static IReadOnlyList<DvdTitleInfo> EnumerateTitles(string driveOrPath)
    {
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

        IntPtr dvd = IntPtr.Zero;
        try
        {
            dvd = OpenConfiguredHandle(driveOrPath);
            var titles = EnumerateTitlesInternal(dvd);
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
                    ? ProbeMainTitleViaMenuVm(driveOrPath, titles, ct: ct)
                    : null;
                selected = vmTitle.HasValue
                    ? titles.FirstOrDefault(t => t.TitleNumber == vmTitle.Value) ?? SelectMainTitle(titles)
                    : SelectMainTitle(titles);
            }

            ApplyPreferredLanguage(dvd, opts.PreferredLanguage);

            if (DvdNavInterop.dvdnav_title_play(dvd, selected.TitleNumber) != DvdNavInterop.DVDNAV_STATUS_OK)
                ThrowNavError(dvd, $"Failed to start DVD title {selected.TitleNumber}");

            if (opts.TargetAngle > 0 && selected.Angles > 1)
            {
                int clampedAngle = Math.Clamp(opts.TargetAngle, 1, selected.Angles);
                DvdNavInterop.dvdnav_angle_change(dvd, clampedAngle);
            }

            string angleNote = opts.TargetAngle > 0 && selected.Angles > 1
                ? $", Angle {Math.Clamp(opts.TargetAngle, 1, selected.Angles)}/{selected.Angles}"
                : string.Empty;
            progress?.Report(new BurnProgress(
                BurnPhase.Grabbing,
                0,
                Message: $"Reading DVD title {selected.TitleNumber} ({selected.Parts} chapter(s){angleNote}) via libdvdnav..."));

            var blockBuffer = new byte[BlockSize];
            var zeroBlock = opts.ZeroFillSkippedBlocks ? new byte[BlockSize] : null;
            var tracker = new BadSectorTracker();
            int maxRetries = Math.Max(0, opts.NumberOfReadRetries);
            int maxConsecutiveBad = Math.Max(16, opts.MaxConsecutiveBadBlocks);
            int maxLoopStall = Math.Max(100, opts.MaxLoopStallEvents);

            long blocksWritten = 0;
            long bytesWritten = 0;
            int lastPercent = -1;
            int lastReportedErrors = 0;
            int consecutiveErrors = 0;
            int consecutiveBadBlocks = 0;
            int consecutiveNonBlockEvents = 0;
            int skippedPrograms = 0;
            bool triedStallRecovery = false;
            var stopwatch = Stopwatch.StartNew();

            DvdWalkResult BuildResult()
            {
                output.Flush();
                string doneMsg = tracker.BadSectorCount > 0
                    ? $"Navigated DVD title {selected.TitleNumber} complete ({blocksWritten:N0} blocks; {tracker.BadSectorCount:N0} unreadable sector(s) skipped)."
                    : $"Navigated DVD title {selected.TitleNumber} complete ({blocksWritten:N0} blocks).";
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
                                output.Write(zeroBlock, 0, BlockSize);
                                blocksWritten++;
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
                                ReportPosition(dvd, selected.TitleNumber, stopwatch.Elapsed, tracker.BadSectorCount, ref lastPercent, ref lastReportedErrors, progress);
                                continue;
                            }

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
                            else
                            {
                                return BuildResult();
                            }
                        }
                    }

                    ReportPosition(dvd, selected.TitleNumber, stopwatch.Elapsed, tracker.BadSectorCount, ref lastPercent, ref lastReportedErrors, progress);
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
                            output.Write(blockBuffer, 0, len);
                            blocksWritten++;
                            bytesWritten += len;
                        }

                        if ((blocksWritten & 0xFF) == 0) // Every 256 blocks (~512 KB)
                        {
                            ReportPosition(dvd, selected.TitleNumber, stopwatch.Elapsed, tracker.BadSectorCount, ref lastPercent, ref lastReportedErrors, progress);
                        }
                        break;

                    case DvdNavInterop.DVDNAV_STILL_FRAME:
                        consecutiveNonBlockEvents++;
                        if (DvdNavInterop.dvdnav_still_skip(dvd) != DvdNavInterop.DVDNAV_STATUS_OK)
                        {
                            if (!opts.IgnoreBadBlocks)
                                ThrowNavError(dvd, "libdvdnav failed to skip still frame");
                            if (DvdNavInterop.dvdnav_next_pg_search(dvd) != DvdNavInterop.DVDNAV_STATUS_OK)
                                return BuildResult();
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
                                return BuildResult();
                            skippedPrograms++;
                        }
                        break;

                    case DvdNavInterop.DVDNAV_STOP:
                        return BuildResult();

                    case DvdNavInterop.DVDNAV_VTS_CHANGE:
                    case DvdNavInterop.DVDNAV_CELL_CHANGE:
                        consecutiveNonBlockEvents++;
                        // If the disc VM jumped out of the target title (e.g. post-command to menu)
                        // after we already read blocks, stop cleanly instead of looping in menus.
                        if (blocksWritten > 0)
                        {
                            if (DvdNavInterop.dvdnav_is_domain_vts(dvd) == 0)
                                return BuildResult();

                            if (DvdNavInterop.dvdnav_current_title_info(dvd, out int currentTitle, out _) == DvdNavInterop.DVDNAV_STATUS_OK &&
                                currentTitle != selected.TitleNumber)
                            {
                                return BuildResult();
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
            hwEcScope?.Dispose();
        }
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
    /// (zero duration, implausibly long > 6 hour fake duration, or > 99 chapters with sub-5s average length).
    /// </summary>
    public static bool IsLikelyDecoyTitle(DvdTitleInfo title)
    {
        if (title.Duration <= TimeSpan.Zero)
            return true;
        if (title.Duration > TimeSpan.FromHours(6))
            return true;
        if (title.Parts > 99 && title.Duration.TotalSeconds / Math.Max(1, title.Parts) < 5.0)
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
        int maxSteps = 1200,
        int maxMenuHops = 4,
        CancellationToken ct = default)
    {
        if (!IsAvailable)
            return null;

        IntPtr dvd = IntPtr.Zero;
        try
        {
            dvd = OpenConfiguredHandle(driveOrPath);
            var titles = knownTitles is { Count: > 0 } ? knownTitles : EnumerateTitlesInternal(dvd);
            if (titles.Count == 0)
                return null;

            var byNumber = titles.ToDictionary(t => t.TitleNumber);
            var buffer = new byte[BlockSize];
            var sw = Stopwatch.StartNew();
            const long TotalBudgetMs = 4000;
            const int MaxBranchButtons = 6;

            var discoveredCandidates = new Dictionary<int, VmTitleCandidate>();
            var globalVisitedFirstMenuButtons = new HashSet<(uint Pos, int Button)>();

            // Branch 0 = default highlighted button at each menu (fast path for normal discs).
            // Branches 1..6 = explicit alternative buttons on the first menu if default didn't
            // lead to a verified feature title (e.g., default highlight was "Setup" or a decoy).
            for (int branch = 0; branch <= MaxBranchButtons && sw.ElapsedMilliseconds < TotalBudgetMs; branch++)
            {
                if (ct.IsCancellationRequested)
                    return null;

                if (branch > 0)
                {
                    if (DvdNavInterop.dvdnav_reset(dvd) != DvdNavInterop.DVDNAV_STATUS_OK)
                        break;
                }

                int? forcedFirstMenuButton = branch == 0 ? null : branch;
                int menuHops = 0;
                bool menuReadyForClick = false;
                int lastClickedButton = -1;
                uint lastMenuPos = uint.MaxValue;
                int stillFramesInRow = 0;
                int shortTitleSkipCount = 0;
                var visitedMenuButtons = new HashSet<(uint Pos, int Button)>();
                int branchSteps = branch == 0 ? maxSteps : Math.Min(maxSteps, 400);

                for (int step = 0; step < branchSteps && sw.ElapsedMilliseconds < TotalBudgetMs; step++)
                {
                    if (ct.IsCancellationRequested)
                        return null;

                    int status = DvdNavInterop.dvdnav_get_next_block(dvd, buffer, out int evt, out _);
                    if (status != DvdNavInterop.DVDNAV_STATUS_OK)
                        break;

                    bool inMenu = DvdNavInterop.dvdnav_is_domain_vmgm(dvd) != 0 ||
                                  DvdNavInterop.dvdnav_is_domain_vtsm(dvd) != 0;
                    bool inTitle = DvdNavInterop.dvdnav_is_domain_vts(dvd) != 0;

                    if (inTitle &&
                        DvdNavInterop.dvdnav_current_title_info(dvd, out int curTitle, out _) == DvdNavInterop.DVDNAV_STATUS_OK &&
                        byNumber.TryGetValue(curTitle, out var info))
                    {
                        TimeSpan verifiedDuration = GetPlayableCellDurationForTitle(dvd, curTitle, info.Duration);
                        var verifiedInfo = info with { Duration = verifiedDuration };

                        uint playableBlocks = 0;
                        DvdNavInterop.dvdnav_get_position(dvd, out _, out playableBlocks);

                        bool hasValidBlocks = playableBlocks == 0 ||
                                              playableBlocks >= 2048 ||
                                              verifiedDuration < TimeSpan.FromMinutes(20);

                        if (hasValidBlocks && IsFeatureTitleCandidate(verifiedInfo, titles))
                        {
                            var cand = new VmTitleCandidate(curTitle, info.Parts, verifiedDuration, playableBlocks);
                            if (!discoveredCandidates.TryGetValue(curTitle, out var existing) ||
                                cand.PlayableCellDuration > existing.PlayableCellDuration)
                            {
                                discoveredCandidates[curTitle] = cand;
                            }

                            // Fast-path: if the default highlighted button immediately reached a
                            // verified feature title (>= 38 min, matching PathPlayer's threshold),
                            // return right away without spending time on alternative menu branches.
                            if (branch == 0 && verifiedDuration >= TimeSpan.FromMinutes(38))
                                return curTitle;

                            break;
                        }

                        // Short intro / FBI warning / trailer before the main menu: skip immediately to next program.
                        if (evt == DvdNavInterop.DVDNAV_BLOCK_OK)
                        {
                            if (++shortTitleSkipCount > 8)
                                break;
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
                                        dvd, curPos, overrideBtn,
                                        menuHops == 0 ? globalVisitedFirstMenuButtons : null,
                                        visitedMenuButtons, ref lastClickedButton, ref lastMenuPos))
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
                                        dvd, curPos, overrideBtn,
                                        menuHops == 0 ? globalVisitedFirstMenuButtons : null,
                                        visitedMenuButtons, ref lastClickedButton, ref lastMenuPos))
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
        uint curPos,
        int? forcedButton,
        HashSet<(uint Pos, int Button)>? globalFirstMenuVisited,
        HashSet<(uint Pos, int Button)> visitedMenuButtons,
        ref int lastClickedButton,
        ref uint lastMenuPos)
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

        if (button == lastClickedButton && curPos == lastMenuPos)
            return false;

        if (globalFirstMenuVisited is not null && !globalFirstMenuVisited.Add((curPos, button)))
            return false;

        if (!visitedMenuButtons.Add((curPos, button)))
            return false;

        if (DvdNavInterop.dvdnav_button_select_and_activate(dvd, pci, button) == DvdNavInterop.DVDNAV_STATUS_OK)
        {
            lastClickedButton = button;
            lastMenuPos = curPos;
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
            // Readahead OFF, PGC positioning ON (per specification).
            if (DvdNavInterop.dvdnav_set_readahead_flag(dvd, 0) != DvdNavInterop.DVDNAV_STATUS_OK)
                ThrowNavError(dvd, "Failed to disable libdvdnav readahead");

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
            IntPtr timesPtr = IntPtr.Zero;
            try
            {
                uint chapterCount = DvdNavInterop.dvdnav_describe_title_chapters(dvd, title, out timesPtr, out ulong durationTicks);
                if (chapterCount > 0 && durationTicks > 0)
                {
                    // libdvdnav durations are in 90 kHz PTS ticks.
                    duration = TimeSpan.FromSeconds(durationTicks / 90000.0);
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

            result.Add(new DvdTitleInfo(title, parts, duration, angles));
        }

        return result;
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

            if (DvdNavInterop.dvdnav_title_play(dvd, titleNumber) != DvdNavInterop.DVDNAV_STATUS_OK)
                return new DvdAngleResolution(1, totalAngles, lang2, ResolvedByVm: false);

            var buf = new byte[BlockSize];
            var sw = Stopwatch.StartNew();
            for (int step = 0; step < 64 && sw.ElapsedMilliseconds < 600; step++)
            {
                if (ct.IsCancellationRequested)
                    break;

                int status = DvdNavInterop.dvdnav_get_next_block(dvd, buf, out int evt, out _);
                if (status != DvdNavInterop.DVDNAV_STATUS_OK)
                    break;

                if (evt == DvdNavInterop.DVDNAV_STILL_FRAME)
                    DvdNavInterop.dvdnav_still_skip(dvd);
                else if (evt == DvdNavInterop.DVDNAV_WAIT)
                    DvdNavInterop.dvdnav_wait_skip(dvd);
                else if (evt == DvdNavInterop.DVDNAV_BLOCK_OK || evt == DvdNavInterop.DVDNAV_NAV_PACKET)
                    break;
            }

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
        TimeSpan elapsed,
        int badSectorCount,
        ref int lastPercent,
        ref int lastReportedErrors,
        IProgress<BurnProgress>? progress)
    {
        if (progress is null) return;
        if (DvdNavInterop.dvdnav_get_position(dvd, out uint pos, out uint totalLen) != DvdNavInterop.DVDNAV_STATUS_OK || totalLen == 0)
            return;

        int percent = (int)Math.Clamp((double)pos / totalLen * 100.0, 0, 99);
        if (percent == lastPercent && badSectorCount == lastReportedErrors) return;
        lastPercent = percent;
        lastReportedErrors = badSectorCount;

        TimeSpan remaining = TimeSpan.Zero;
        if (pos > 0 && pos < totalLen && elapsed.TotalSeconds > 0.5)
        {
            double blocksPerSec = pos / elapsed.TotalSeconds;
            if (blocksPerSec > 0)
                remaining = TimeSpan.FromSeconds((totalLen - pos) / blocksPerSec);
        }

        string errSuffix = badSectorCount > 0
            ? $" (Skipped bad sectors: {badSectorCount:N0})"
            : string.Empty;

        progress.Report(new BurnProgress(
            BurnPhase.Grabbing,
            percent,
            TimeRemaining: remaining,
            Message: $"Reading DVD title {titleNumber} (navigated)... {percent}%{errSuffix}",
            ReadErrors: badSectorCount));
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
