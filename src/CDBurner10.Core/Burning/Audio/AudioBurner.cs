using System.Runtime.InteropServices;
using CDBurner10.Core.Audio;
using CDBurner10.Core.Native;
using CDBurner10.Core.Settings;
using CDBurner10.Core.Telemetry;
using CDBurner10.Core.Utilities;

namespace CDBurner10.Core.Burning;

public enum AudioGapMode
{
    TaoPause,
    DaoGapless,
    CustomGaps,
    Crossfade
}

public sealed class AudioBurnOptions
{
    public required DriveModel Drive { get; init; }
    public int WriteSpeedKBps { get; init; } = 0;
    public AudioGapMode GapMode { get; init; } = AudioGapMode.TaoPause;
    public int PauseSeconds { get; init; } = 2;
    public double CrossfadeSeconds { get; init; } = 0;
    public bool EnableCdText { get; init; } = true;
    public ReplayGainMode ReplayGainMode { get; init; } = ReplayGainMode.None;
    public bool FinalizeDisc { get; init; } = true;
    public bool TestBurn { get; init; } = false;
    public bool EjectAfterBurn { get; init; } = true;
    public int Copies { get; init; } = 1;
    /// <summary>
    /// Optional callback invoked before burning copy 2..N.
    /// Parameters are (nextCopyNumber, totalCopies, cancellationToken); return true to proceed or false to stop cleanly.
    /// When null, multi-copy burns stop cleanly after copy 1 instead of overwriting the same disc.
    /// </summary>
    public Func<int, int, CancellationToken, Task<bool>>? ConfirmNextCopyAsync { get; init; }
}

public sealed class AudioBurner
{
    private readonly object _taoLock = new();
    private IDiscFormat2TrackAtOnce? _activeTao;
    private bool _isCancelled;
    private bool _isFinalizing;

    internal const int SectorsPerSecond = 75;
    internal const int Track1PreGapSectors = 150; // Mandatory 2s Red Book Track 1 pregap
    internal const int MinTrackSectors = 300;     // Mandatory 4s Red Book minimum track length
    internal const int MaxRedBookSectors = 449_999; // 99:59:74 MSF ceiling for lead-out start address
    internal const int NominalLeadOutSectors = 6_750; // 90s nominal Red Book lead-out length

    public bool IsCancelled => _isCancelled;
    public TelemetryFailureStage LastFailureStage { get; private set; } = TelemetryFailureStage.None;
    public TelemetryAudioMode EffectiveAudioMode { get; private set; } = TelemetryAudioMode.None;

    internal static TelemetryAudioMode ResolveEffectiveAudioMode(AudioGapMode gapMode, bool useDao) => gapMode switch
    {
        AudioGapMode.Crossfade => TelemetryAudioMode.Crossfade,
        AudioGapMode.CustomGaps => TelemetryAudioMode.CustomGaps,
        AudioGapMode.DaoGapless => TelemetryAudioMode.Dao,
        AudioGapMode.TaoPause => useDao ? TelemetryAudioMode.Dao : TelemetryAudioMode.Tao,
        _ => TelemetryAudioMode.None
    };

    internal static bool ShouldEjectAfterBurn(AudioBurnOptions options, bool isCancelled) =>
        options.EjectAfterBurn && !options.TestBurn && !isCancelled;

    internal static void ValidateImapiTaoTestBurn(bool testBurn)
    {
        if (testBurn)
        {
            throw new NotSupportedException(
                "Hardware test burn (simulation) is not supported in IMAPI2 Track-at-Once (TAO) mode. Use Disc-at-Once (DAO) mode on a blank CD-R/CD-RW for simulation burns.");
        }
    }

    internal static async Task<bool> WaitForNextCopyAsync(
        AudioBurnOptions options,
        int nextCopy,
        int totalCopies,
        CancellationToken ct)
    {
        if (options.ConfirmNextCopyAsync is null)
            return false;

        return await options.ConfirmNextCopyAsync(nextCopy, totalCopies, ct).ConfigureAwait(false);
    }

    public Task BurnAsync(
        AudioCompilation compilation,
        AudioBurnOptions options,
        IProgress<BurnProgress>? progress = null,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            using var powerGuard = SystemPowerHelper.PreventSleep("Burning audio CD");

            lock (_taoLock)
            {
                _isCancelled = false;
                _isFinalizing = false;
            }
            LastFailureStage = TelemetryFailureStage.Prepare;
            EffectiveAudioMode = TelemetryMappers.MapAudioMode(options.GapMode);

            using var burnCts = new CancellationTokenSource();
            using var reg = ct.Register(() =>
            {
                bool shouldCancel;
                lock (_taoLock)
                {
                    shouldCancel = !_isFinalizing;
                }
                if (shouldCancel)
                {
                    Cancel();
                    try { burnCts.Cancel(); } catch { }
                }
            });

            var trackedProgress = new StageTrackingProgress(progress, EnterClosingSession);

            ValidateTrackCount(compilation.Tracks.Count);

            var currentDisc = options.Drive.GetDiscInfo(refresh: false);
            ValidateWritableCdMedia(currentDisc);

            bool useDao = ShouldUseDao(
                compilation,
                options.GapMode,
                options.EnableCdText,
                options.FinalizeDisc,
                options.Drive.Letter,
                currentDisc);
            EffectiveAudioMode = ResolveEffectiveAudioMode(options.GapMode, useDao);

            if (useDao && !options.FinalizeDisc)
            {
                DiagnosticLogger.Warn(
                    "AudioBurner",
                    "Disc-at-Once (DAO) mode always finalizes the disc; ignoring FinalizeDisc=false.");
                trackedProgress.Report(new BurnProgress(
                    BurnPhase.Preparing,
                    0,
                    Message: "Disc-at-Once (DAO) mode always finalizes the disc."));
            }

            ValidateDiscCapacity(compilation, options, currentDisc, useDao);

            string burnTempDir = Path.Combine(
                SettingsService.Default.GetTempDirectory(),
                "AudioBurn",
                Guid.NewGuid().ToString("N"));

            var tempFiles = new List<string>();
            try
            {
                bool useCrossfade = options.GapMode == AudioGapMode.Crossfade &&
                                    double.IsFinite(options.CrossfadeSeconds) &&
                                    options.CrossfadeSeconds > 0;
                bool useCustomGaps = options.GapMode == AudioGapMode.CustomGaps;

                long estimatedTempBytes = EstimateTempWavBytes(
                    compilation,
                    useCrossfade,
                    useCustomGaps,
                    options.ReplayGainMode);
                if (estimatedTempBytes > 0)
                {
                    ValidateTempDiskSpace(burnTempDir, estimatedTempBytes);
                }

                BassAudioEngine.Initialize();

                // Prepare tracks (convert to 44.1kHz 16-bit stereo WAV if needed)
                var preparedPaths = PrepareTracks(compilation, options, burnTempDir, tempFiles, trackedProgress, burnCts.Token);

                int copies = Math.Max(1, options.Copies);
                bool stoppedBeforeNextCopy = false;
                for (int copy = 1; copy <= copies; copy++)
                {
                    burnCts.Token.ThrowIfCancellationRequested();

                    if (copy > 1)
                    {
                        bool proceed = WaitForNextCopyAsync(options, copy, copies, burnCts.Token).GetAwaiter().GetResult();
                        if (!proceed)
                        {
                            DiagnosticLogger.Info(
                                "AudioBurner",
                                options.ConfirmNextCopyAsync is null
                                    ? $"Stopping multi-copy burn before copy {copy}/{copies}: no next-disc confirmation callback provided."
                                    : $"User cancelled multi-copy burn before copy {copy}/{copies}.");
                            lock (_taoLock)
                            {
                                _isCancelled = true;
                            }
                            stoppedBeforeNextCopy = true;
                            trackedProgress.Report(new BurnProgress(
                                BurnPhase.Cancelled,
                                100,
                                Message: options.ConfirmNextCopyAsync is null
                                    ? $"Stopped before copy {copy}/{copies}: insert a blank disc for additional copies."
                                    : $"Multi-copy burn stopped before copy {copy}/{copies}."));
                            break;
                        }

                        lock (_taoLock)
                        {
                            _isFinalizing = false;
                        }

                        currentDisc = options.Drive.GetDiscInfo(refresh: true);
                        ValidateWritableCdMedia(currentDisc);
                        useDao = ShouldUseDao(
                            compilation,
                            options.GapMode,
                            options.EnableCdText,
                            options.FinalizeDisc,
                            options.Drive.Letter,
                            currentDisc);
                        EffectiveAudioMode = ResolveEffectiveAudioMode(options.GapMode, useDao);
                        ValidateDiscCapacity(compilation, options, currentDisc, useDao);
                    }

                    if (useDao)
                    {
                        var daoTracks = BuildDaoTracks(compilation, preparedPaths, options.GapMode, options.PauseSeconds);

                        try
                        {
                            LastFailureStage = TelemetryFailureStage.Dao;
                            ScsiOpticalDevice.BurnAudioDao(
                                options.Drive.Letter,
                                daoTracks,
                                AudioTrackItem.StripToCdTextSize(compilation.Title),
                                AudioTrackItem.StripToCdTextSize(compilation.Artist),
                                options.EnableCdText,
                                options.TestBurn,
                                options.WriteSpeedKBps,
                                trackedProgress,
                                burnCts.Token);
                        }
                        catch (DaoPreWriteRejectedException ex) when (!burnCts.IsCancellationRequested)
                        {
                            // Fallback to IMAPI2 TAO only when drive rejected DAO *before* writing any Track 1 sectors
                            DiagnosticLogger.Warn(
                                "AudioBurner",
                                $"DAO/SAO burn rejected before write ({ex.Message}); falling back to TAO (CD-Text will not be written).");
                            trackedProgress.Report(new BurnProgress(
                                BurnPhase.Preparing,
                                0,
                                Message: options.EnableCdText
                                    ? "Drive rejected DAO mode; falling back to TAO without CD-Text..."
                                    : "Drive rejected DAO mode; falling back to TAO..."));
                            LastFailureStage = TelemetryFailureStage.DaoFallbackTao;
                            EffectiveAudioMode = TelemetryAudioMode.Tao;
                            BurnTaoImapi2(preparedPaths, options, trackedProgress, burnCts.Token);
                        }
                    }
                    else
                    {
                        LastFailureStage = TelemetryFailureStage.Tao;
                        BurnTaoImapi2(preparedPaths, options, trackedProgress, burnCts.Token);
                    }

                    if (ShouldEjectAfterBurn(options, _isCancelled))
                    {
                        try { options.Drive.Eject(); } catch { }
                    }
                }

                if (!stoppedBeforeNextCopy)
                {
                    LastFailureStage = TelemetryFailureStage.None;
                    trackedProgress.Report(new BurnProgress(
                        _isCancelled ? BurnPhase.Cancelled : BurnPhase.Completed,
                        100,
                        Message: _isCancelled ? "Audio burn cancelled." : "Audio CD burned successfully."));
                }
            }
            finally
            {
                foreach (var tmp in tempFiles)
                {
                    PathHelper.TryDeleteFile(tmp);
                }

                try
                {
                    if (Directory.Exists(burnTempDir))
                        Directory.Delete(burnTempDir, recursive: true);
                }
                catch
                {
                    // Best-effort cleanup of per-burn temporary folder
                }
            }
        }, ct);
    }

    private void EnterClosingSession()
    {
        lock (_taoLock)
        {
            _isFinalizing = true;
        }
        LastFailureStage = TelemetryFailureStage.CloseSession;
    }

    private sealed class StageTrackingProgress(
        IProgress<BurnProgress>? inner,
        Action onClosingSession) : IProgress<BurnProgress>
    {
        public void Report(BurnProgress value)
        {
            if (value.Phase == BurnPhase.ClosingSession)
                onClosingSession();
            inner?.Report(value);
        }
    }

    internal static void ValidateTrackCount(int trackCount)
    {
        if (trackCount == 0)
            throw new InvalidOperationException("No audio tracks in compilation.");

        if (trackCount > 99)
            throw new InvalidOperationException($"Audio CDs support at most 99 tracks (compilation has {trackCount}).");
    }

    internal static void ValidateWritableCdMedia(DiscInfoModel disc)
    {
        if (!disc.HasDisc)
            throw new InvalidOperationException("No writable CD-R/CD-RW disc detected in the selected drive.");

        if (!disc.IsCd)
            throw new InvalidOperationException($"Inserted media ({disc.DiscTypeDescription}) is not a CD. Audio CD burning requires a writable CD-R or CD-RW disc.");

        if (!disc.IsBlank && !disc.IsNextSessionAllowed)
            throw new InvalidOperationException("The inserted CD is finalized or not writable. Insert a blank or appendable CD-R/CD-RW disc.");
    }

    internal static long EstimateTotalSectors(
        AudioCompilation compilation,
        AudioGapMode gapMode,
        int pauseSeconds,
        double crossfadeSeconds,
        bool useDao = true,
        bool includeLeadOut = false)
    {
        if (compilation.Tracks.Count == 0)
            return 0;

        bool useCrossfade = gapMode == AudioGapMode.Crossfade &&
                            double.IsFinite(crossfadeSeconds) &&
                            crossfadeSeconds > 0;
        bool useCustomGaps = gapMode == AudioGapMode.CustomGaps;

        int count = compilation.Tracks.Count;
        var trackSeconds = new double[count];
        var trackPreGapSectors = new long[count];
        for (int i = 0; i < count; i++)
        {
            var t = compilation.Tracks[i];
            double sec = Math.Max(0, t.Duration.TotalSeconds);
            if (useCustomGaps)
            {
                trackPreGapSectors[i] = (long)Math.Round(Math.Max(0, t.PreGap.TotalSeconds) * SectorsPerSecond);
                sec += Math.Max(0, t.PostGap.TotalSeconds);
            }
            trackSeconds[i] = sec;
        }

        // Subtract crossfade overlaps mirroring CrossfadingAudioConverter's per-pair cap
        if (useCrossfade)
        {
            double prevRemaining = trackSeconds[0];
            for (int i = 0; i < count - 1; i++)
            {
                double nextSec = trackSeconds[i + 1];
                double overlap = Math.Min(crossfadeSeconds, Math.Min(prevRemaining / 2.0, nextSec / 2.0));
                if (overlap > 0)
                {
                    trackSeconds[i] = Math.Max(0, trackSeconds[i] - overlap);
                    prevRemaining = Math.Max(0, nextSec - overlap);
                }
                else
                {
                    prevRemaining = nextSec;
                }
            }
        }

        // Track 1 pregap is at least 150 Red Book sectors; in CustomGaps do NOT double it.
        long totalSectors = useCustomGaps
            ? Math.Max(Track1PreGapSectors, trackPreGapSectors[0])
            : Track1PreGapSectors;
        long interTrackGapSectors = gapMode == AudioGapMode.TaoPause
            ? (useDao ? Math.Max(0, pauseSeconds) : 2) * SectorsPerSecond
            : 0;

        for (int i = 0; i < count; i++)
        {
            if (i > 0)
                totalSectors += useCustomGaps ? trackPreGapSectors[i] : interTrackGapSectors;

            long audioSectors = (long)Math.Ceiling(trackSeconds[i] * SectorsPerSecond);
            totalSectors += Math.Max(MinTrackSectors, audioSectors);
        }

        if (includeLeadOut)
            totalSectors += NominalLeadOutSectors;

        return totalSectors;
    }

    internal static void ValidateDiscCapacity(
        AudioCompilation compilation,
        AudioBurnOptions options,
        DiscInfoModel disc,
        bool useDao)
    {
        long estimatedSectors = EstimateTotalSectors(
            compilation,
            options.GapMode,
            options.PauseSeconds,
            options.CrossfadeSeconds,
            useDao,
            includeLeadOut: false);

        if (estimatedSectors > MaxRedBookSectors)
        {
            var estDuration = TimeSpan.FromSeconds(estimatedSectors / (double)SectorsPerSecond);
            throw new InvalidOperationException(
                $"Audio CD exceeds the Red Book maximum of 99:59:74 ({MaxRedBookSectors:N0} sectors). Estimated size: {estDuration:hh\\:mm\\:ss} ({estimatedSectors:N0} sectors including pre-gap and track gaps).");
        }

        long capacityBytes = disc.IsBlank
            ? Math.Max(disc.FreeSizeBytes, disc.TotalSizeBytes)
            : disc.FreeSizeBytes;
        long discFreeSectors = capacityBytes > 0 ? capacityBytes / ScsiOpticalDevice.DataSectorSize : 0;

        // IMAPI2 reports blank CD capacity starting at LBA 0 (after Track 1's mandatory 150-sector pregap at LBA -150..-1),
        // so exclude the mandatory 150-sector Track 1 pregap when comparing against FreeSizeBytes / 2048 on blank discs.
        long sectorsRequiringDiscSpace = disc.IsBlank
            ? Math.Max(0, estimatedSectors - Track1PreGapSectors)
            : estimatedSectors;

        if (discFreeSectors > 0 && sectorsRequiringDiscSpace > discFreeSectors)
        {
            var estDuration = TimeSpan.FromSeconds(sectorsRequiringDiscSpace / (double)SectorsPerSecond);
            var capDuration = TimeSpan.FromSeconds(discFreeSectors / (double)SectorsPerSecond);
            throw new InvalidOperationException(
                $"Audio CD exceeds the inserted disc capacity. Estimated: {estDuration:hh\\:mm\\:ss} ({sectorsRequiringDiscSpace:N0} sectors), available: {capDuration:hh\\:mm\\:ss} ({discFreeSectors:N0} sectors).");
        }
    }

    internal static long EstimateTempWavBytes(
        AudioCompilation compilation,
        bool useCrossfade,
        bool useCustomGaps,
        ReplayGainMode replayGainMode)
    {
        long totalBytes = 0;
        foreach (var track in compilation.Tracks)
        {
            if (!NeedsConversion(track, useCrossfade, useCustomGaps, replayGainMode))
                continue;

            double sec = Math.Max(0, track.Duration.TotalSeconds);
            if (useCustomGaps)
                sec += Math.Max(0, track.PostGap.TotalSeconds);

            long sectors = Math.Max(MinTrackSectors, (long)Math.Ceiling(sec * SectorsPerSecond));
            totalBytes += sectors * ScsiOpticalDevice.AudioSectorSize + 44;
        }

        if (useCrossfade)
            totalBytes *= 2;

        return totalBytes;
    }

    private static void ValidateTempDiskSpace(string tempDir, long requiredBytes)
    {
        try
        {
            string fullPath = Path.GetFullPath(tempDir);
            string? root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrWhiteSpace(root))
                return;

            var drive = new DriveInfo(root);
            if (!drive.IsReady)
                return;

            if (drive.AvailableFreeSpace < requiredBytes)
            {
                long needMb = (requiredBytes + (1024 * 1024 - 1)) / (1024 * 1024);
                long freeMb = drive.AvailableFreeSpace / (1024 * 1024);
                throw new IOException(
                    $"Insufficient free disk space in temporary folder '{tempDir}': need approximately {needMb} MB, only {freeMb} MB available.");
            }
        }
        catch (IOException)
        {
            throw;
        }
        catch
        {
            // Skip gracefully if DriveInfo cannot inspect the temp path (e.g., UNC/virtual path)
        }
    }

    public static bool HasAnyCdText(AudioCompilation compilation)
    {
        if (!string.IsNullOrWhiteSpace(compilation.Title) || !string.IsNullOrWhiteSpace(compilation.Artist))
            return true;

        foreach (var t in compilation.Tracks)
        {
            if (!string.IsNullOrWhiteSpace(t.CDTextTitle) ||
                !string.IsNullOrWhiteSpace(t.Title) ||
                !string.IsNullOrWhiteSpace(t.CDTextArtist) ||
                !string.IsNullOrWhiteSpace(t.Artist))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool ShouldUseDao(
        AudioCompilation compilation,
        AudioGapMode gapMode,
        bool enableCdText,
        bool finalizeDisc,
        string? driveLetter,
        DiscInfoModel disc)
    {
        if (string.IsNullOrWhiteSpace(driveLetter) || !disc.HasDisc || !disc.IsCd || !disc.IsBlank)
            return false;

        return ShouldUseDao(compilation, gapMode, enableCdText, finalizeDisc, driveLetter, isBlankOrUnknownDisc: true);
    }

    internal static bool ShouldUseDao(
        AudioCompilation compilation,
        AudioGapMode gapMode,
        bool enableCdText,
        bool finalizeDisc,
        string? driveLetter,
        bool isBlankOrUnknownDisc)
    {
        if (string.IsNullOrWhiteSpace(driveLetter) || !isBlankOrUnknownDisc)
            return false;

        if (gapMode != AudioGapMode.TaoPause)
            return true;

        // CD-Text is stored in the Lead-In R-W subchannel and requires SAO/DAO writing.
        // When the user leaves the default 2-second pause mode with CD-Text and Finalize enabled,
        // write in DAO mode with inter-track pre-gaps so both the pauses and CD-Text are written.
        return enableCdText && finalizeDisc && HasAnyCdText(compilation);
    }

    internal static List<ScsiOpticalDevice.DaoAudioTrack> BuildDaoTracks(
        AudioCompilation compilation,
        IReadOnlyList<string> preparedPaths,
        AudioGapMode gapMode,
        int pauseSeconds)
    {
        var daoTracks = new List<ScsiOpticalDevice.DaoAudioTrack>(preparedPaths.Count);
        int interTrackPreGapSectors = gapMode == AudioGapMode.TaoPause
            ? Math.Max(0, pauseSeconds) * 75
            : 0;

        for (int i = 0; i < preparedPaths.Count; i++)
        {
            var src = compilation.Tracks[i];
            string title = AudioTrackItem.StripToCdTextSize(
                string.IsNullOrWhiteSpace(src.CDTextTitle) ? src.Title : src.CDTextTitle);
            string artist = AudioTrackItem.StripToCdTextSize(
                string.IsNullOrWhiteSpace(src.CDTextArtist) ? src.Artist : src.CDTextArtist);
            int preGap;
            if (gapMode == AudioGapMode.CustomGaps)
            {
                int requested = (int)Math.Round(Math.Max(0, src.PreGap.TotalSeconds) * SectorsPerSecond);
                preGap = i == 0
                    ? Math.Max(Track1PreGapSectors, requested)
                    : requested;
            }
            else
            {
                preGap = i > 0 ? interTrackPreGapSectors : 0;
            }
            daoTracks.Add(new ScsiOpticalDevice.DaoAudioTrack(preparedPaths[i], title, artist, PreGapSectors: preGap));
        }

        return daoTracks;
    }

    private void BurnTaoImapi2(
        List<string> wavPaths,
        AudioBurnOptions options,
        IProgress<BurnProgress>? progress,
        CancellationToken ct)
    {
        IDiscRecorder2? recorder = null;
        IDiscFormat2TrackAtOnce? tao = null;
        bool mediaPrepared = false;

        try
        {
            recorder = options.Drive.OpenRecorder();
            tao = Imapi2Interop.CreateDiscFormat2TrackAtOnce();
            if (!tao.IsRecorderSupported(recorder))
                throw new InvalidOperationException($"Drive '{options.Drive.DisplayName}' does not support Audio CD burning.");

            if (!tao.IsCurrentMediaSupported(recorder))
            {
                // IMAPI2 TrackAtOnce only supports blank CD-R/CD-RW discs.
                // If an open multi-session CD-R/CD-RW is inserted, fall back to direct SPTI MMC TAO burning!
                var discInfo = options.Drive.GetDiscInfo(refresh: false);
                if (discInfo.HasDisc && discInfo.IsCd && (discInfo.IsNextSessionAllowed || discInfo.FreeSizeBytes > 0) && !string.IsNullOrWhiteSpace(options.Drive.Letter))
                {
                    Imapi2Interop.SafeRelease(tao);
                    tao = null;
                    Imapi2Interop.SafeRelease(recorder);
                    recorder = null;

                    ScsiOpticalDevice.BurnAudioTao(
                        options.Drive.Letter,
                        wavPaths,
                        options.FinalizeDisc,
                        options.TestBurn,
                        options.WriteSpeedKBps,
                        progress,
                        ct);
                    return;
                }

                throw new InvalidOperationException("No writable CD-R/CD-RW disc detected in the selected drive.");
            }

            tao.put_Recorder(recorder);
            tao.put_ClientName("CDBurner10");

            ValidateImapiTaoTestBurn(options.TestBurn);

            int totalTracks = wavPaths.Count;
            int currentTrackIdx = 0;

            var sink = new DiscFormat2TrackAtOnceEventSink(args =>
            {
                int bufPct = args.TotalSystemBuffer > 0
                    ? (int)Math.Clamp(args.UsedSystemBuffer * 100.0 / args.TotalSystemBuffer, 0, 100)
                    : 100;

                int trackPct = args.SectorCount > 0
                    ? (int)Math.Clamp((args.LastWrittenLba - args.StartLba) * 100.0 / args.SectorCount, 0, 100)
                    : 0;
                int overall = totalTracks > 0
                    ? (int)Math.Clamp((currentTrackIdx * 100.0 + trackPct) / totalTracks, 0, 100)
                    : trackPct;

                progress?.Report(new BurnProgress(
                    BurnPhase.Burning,
                    overall,
                    bufPct,
                    TimeSpan.FromSeconds(Math.Max(0, args.RemainingTime)),
                    currentTrackIdx + 1,
                    totalTracks,
                    $"Burning audio track {currentTrackIdx + 1}/{totalTracks}... {overall}%"));
            });

            lock (_taoLock)
            {
                _activeTao = tao;
            }
            using (Imapi2Interop.AdviseEventSink(tao, typeof(DDiscFormat2TrackAtOnceEvents).GUID, sink))
            {
                tao.PrepareMedia();
                mediaPrepared = true;

                // IMAPI2 TrackAtOnce requires PrepareMedia() before setting BUF, DoNotFinalizeMedia, or write speed
                try { tao.put_BufferUnderrunFreeDisabled(false); } catch (COMException) { }
                tao.put_DoNotFinalizeMedia(!options.FinalizeDisc);
                if (options.WriteSpeedKBps > 0)
                {
                    try { tao.SetWriteSpeed(Math.Max(1, options.WriteSpeedKBps / 2), false); } catch (COMException) { }
                }

                for (int i = 0; i < wavPaths.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    currentTrackIdx = i;

                    var (dataOffset, dataLength) = ScsiOpticalDevice.ReadWavPcmBounds(wavPaths[i]);
                    using var fs = new FileStream(wavPaths[i], FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var pcmSlice = new PcmSliceStream(fs, dataOffset, dataLength);
                    using var comStream = new ManagedComStream(pcmSlice, leaveOpen: true);

                    try
                    {
                        tao.AddAudioTrack(comStream);
                    }
                    catch (COMException ex) when (_isCancelled || ct.IsCancellationRequested)
                    {
                        throw new OperationCanceledException("Audio burn was cancelled.", ex, ct);
                    }

                    if (_isCancelled || ct.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(ct);
                    }
                }

                EnterClosingSession();
                progress?.Report(new BurnProgress(BurnPhase.ClosingSession, 99, 100, Message: "Closing audio session..."));
                tao.ReleaseMedia();
                mediaPrepared = false;
            }
        }
        finally
        {
            lock (_taoLock)
            {
                var target = _activeTao ?? tao;
                _activeTao = null;
                if (mediaPrepared && target is not null)
                {
                    try { target.ReleaseMedia(); } catch { }
                }
                Imapi2Interop.SafeRelease(target);
                tao = null;
            }
            Imapi2Interop.SafeRelease(recorder);
        }
    }

    internal static bool NeedsConversion(
        AudioTrackItem track,
        bool useCrossfade,
        bool useCustomGaps,
        ReplayGainMode replayGainMode)
    {
        bool isVirtualTrack = track.IsCda || track.FileName.StartsWith("MixedMode:", StringComparison.OrdinalIgnoreCase);
        if (!isVirtualTrack && !File.Exists(track.FileName))
            throw new FileNotFoundException($"Audio file not found: '{track.FileName}'", track.FileName);

        if (useCrossfade ||
            replayGainMode != ReplayGainMode.None ||
            (useCustomGaps && track.PostGap > TimeSpan.Zero) ||
            isVirtualTrack ||
            !Path.GetExtension(track.FileName).Equals(".wav", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!ScsiOpticalDevice.IsRedBookPcmWav(track.FileName, out string? reason))
        {
            DiagnosticLogger.Info(
                "AudioBurner",
                $"WAV '{track.FileName}' requires conversion to Red Book PCM: {reason}");
            return true;
        }

        return false;
    }

    private static List<string> PrepareTracks(
        AudioCompilation compilation,
        AudioBurnOptions options,
        string tempDirectory,
        List<string> tempFiles,
        IProgress<BurnProgress>? progress,
        CancellationToken ct)
    {
        var result = new List<string>(compilation.Tracks.Count);
        bool useCrossfade = options.GapMode == AudioGapMode.Crossfade &&
                            double.IsFinite(options.CrossfadeSeconds) &&
                            options.CrossfadeSeconds > 0;
        bool useCustomGaps = options.GapMode == AudioGapMode.CustomGaps;

        using var converter = new CrossfadingAudioConverter
        {
            TargetSampleRate = 44100,
            ProcessReplayGain = options.ReplayGainMode,
            CrossfadeLength = useCrossfade ? TimeSpan.FromSeconds(options.CrossfadeSeconds) : TimeSpan.Zero,
            TempDirectory = tempDirectory,
            Items = compilation.Tracks.Select(t => t.FileName).ToArray()
        };

        for (int i = 0; i < compilation.Tracks.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var track = compilation.Tracks[i];

            if (!NeedsConversion(track, useCrossfade, useCustomGaps, options.ReplayGainMode))
            {
                result.Add(track.FileName);
                continue;
            }

            int trackIdx = i;
            var trackProg = new Progress<double>(p =>
            {
                int overall = (int)((trackIdx * 100.0 + p) / compilation.Tracks.Count);
                progress?.Report(new BurnProgress(
                    BurnPhase.Converting,
                    overall,
                    CurrentTrack: trackIdx + 1,
                    TotalTracks: compilation.Tracks.Count,
                    Message: $"Converting track {trackIdx + 1}/{compilation.Tracks.Count}: {track.Title}"));
            });

            // In CustomGaps DAO mode, PreGap is written as Red Book INDEX 00 (PreGapSectors);
            // only PostGap is baked as trailing silence in INDEX 01 WAV data.
            string wavPath = useCrossfade
                ? converter.NextToWav(trackProg, ct)
                : converter.ToWav(
                    track.FileName,
                    0f,
                    useCustomGaps ? (float)track.PostGap.TotalSeconds : 0f,
                    trackProg,
                    ct);

            tempFiles.Add(wavPath);
            result.Add(wavPath);
        }

        return result;
    }

    public void Cancel()
    {
        lock (_taoLock)
        {
            if (_isFinalizing)
                return;
            _isCancelled = true;
            var tao = _activeTao;
            if (tao is not null)
            {
                _ = Task.Run(() =>
                {
                    lock (_taoLock)
                    {
                        if (!_isFinalizing && ReferenceEquals(_activeTao, tao))
                        {
                            try { tao.CancelAddTrack(); } catch { }
                        }
                    }
                });
            }
        }
    }

    /// <summary>
    /// Exposes the raw 44.1kHz 16-bit stereo PCM payload of a WAV file padded to 2352-byte CD-DA sector boundaries.
    /// </summary>
    internal sealed class PcmSliceStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _start;
        private readonly long _dataLength;
        private readonly long _paddedLength;
        private long _position;

        public PcmSliceStream(Stream inner, long start, long dataLength)
        {
            _inner = inner;
            _start = start;
            _dataLength = Math.Max(0, dataLength);
            long rem = _dataLength % ScsiOpticalDevice.AudioSectorSize;
            long sectorAligned = rem == 0 ? _dataLength : _dataLength + (ScsiOpticalDevice.AudioSectorSize - rem);
            long minTrackBytes = (long)MinTrackSectors * ScsiOpticalDevice.AudioSectorSize;
            _paddedLength = Math.Max(sectorAligned, minTrackBytes);
            _inner.Seek(_start, SeekOrigin.Begin);
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _paddedLength;
        public override long Position
        {
            get => _position;
            set => Seek(value, SeekOrigin.Begin);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= _paddedLength) return 0;
            int toProvide = (int)Math.Min(count, _paddedLength - _position);
            int totalRead = 0;

            if (_position < _dataLength)
            {
                int fromFile = (int)Math.Min(toProvide, _dataLength - _position);
                _inner.Seek(_start + _position, SeekOrigin.Begin);
                int r = _inner.Read(buffer, offset, fromFile);
                _position += r;
                totalRead += r;
                offset += r;
                toProvide -= r;
            }

            if (toProvide > 0 && _position >= _dataLength)
            {
                Array.Clear(buffer, offset, toProvide);
                _position += toProvide;
                totalRead += toProvide;
            }

            return totalRead;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _paddedLength + offset,
                _ => _position
            };
            _position = Math.Clamp(target, 0, _paddedLength);
            return _position;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
