using CDBurner10.Core.Audio;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Ripping;
using CDBurner10.Core.Dvd;
using CDBurner10.Core.Settings;
using CDBurner10.Core.Utilities;

namespace CDBurner10.Core.Lan;

public sealed record LanExecutionUpdate(
    LanPeerOpState State,
    int Percent,
    int BufferPercent = 0,
    TimeSpan TimeRemaining = default,
    string Message = "",
    string DriveDisplayName = "",
    string? OutputFilePath = null,
    IReadOnlyList<string>? OutputFilePaths = null);

/// <summary>
/// Abstraction for executing optical media operations on the local machine (for both local and remote-triggered LAN tasks).
/// </summary>
public interface ILanOperationExecutor
{
    Task<IReadOnlyList<LanDriveSummary>> GetDrivesAsync(CancellationToken ct = default);

    Task<string> ResolveDriveDisplayNameAsync(string? targetDriveLetter, LanOperationType opType, CancellationToken ct = default);

    Task ExecuteAsync(
        LanOperationRequest request,
        string? stagedIsoFilePath,
        IProgress<LanExecutionUpdate> progress,
        CancellationToken ct = default);

    Task GrabDiscToFileAsync(
        string? sourceDriveLetter,
        string outputIsoPath,
        int readSpeedKBps,
        bool ignoreBadBlocks,
        bool disableHardwareEc,
        int readRetries,
        bool decryptCss,
        IProgress<LanExecutionUpdate> progress,
        CancellationToken ct = default);
}

/// <summary>
/// Production executor backed by CDBurner10's IMAPI2 / SPTI burning and grabbing engines.
/// </summary>
public sealed class LocalOpticalOperationExecutor : ILanOperationExecutor
{
    private readonly SettingsService _settings;

    public LocalOpticalOperationExecutor(SettingsService? settings = null)
    {
        _settings = settings ?? SettingsService.Default;
    }

    public Task<IReadOnlyList<LanDriveSummary>> GetDrivesAsync(CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<LanDriveSummary>>(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (!BurningEngine.IsInitialized)
            {
                try { BurningEngine.Initialize(); } catch { }
            }

            if (!BurningEngine.IsInitialized)
                return Array.Empty<LanDriveSummary>();

            var drives = BurningEngine.RefreshDrives();
            var list = new List<LanDriveSummary>(drives.Count);
            foreach (var d in drives)
            {
                ct.ThrowIfCancellationRequested();
                DiscInfoModel disc;
                try
                {
                    disc = d.GetDiscInfo(refresh: true);
                }
                catch
                {
                    disc = DiscInfoModel.Empty;
                }

                list.Add(new LanDriveSummary(
                    d.Index,
                    d.Letter,
                    d.DisplayName,
                    d.IsWriter,
                    disc.HasDisc,
                    disc.DiscTypeDescription,
                    disc.DiscLabel,
                    disc.IsBlank,
                    disc.IsErasable,
                    disc.FreeSizeBytes,
                    disc.TotalSizeBytes,
                    d.SupportedWriteSpeeds));
            }

            return list;
        }, ct);
    }

    public Task<string> ResolveDriveDisplayNameAsync(string? targetDriveLetter, LanOperationType opType, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            bool requireWriter = opType is LanOperationType.BurnIso or LanOperationType.EraseDisc;
            var drive = ResolveDrive(targetDriveLetter, requireWriter);
            return drive.DisplayName;
        }, ct);
    }

    public async Task GrabDiscToFileAsync(
        string? sourceDriveLetter,
        string outputIsoPath,
        int readSpeedKBps,
        bool ignoreBadBlocks,
        bool disableHardwareEc,
        int readRetries,
        bool decryptCss,
        IProgress<LanExecutionUpdate> progress,
        CancellationToken ct = default)
    {
        var sourceDrive = ResolveDrive(sourceDriveLetter, requireWriter: false);
        string driveName = sourceDrive.DisplayName;

        var discInfo = await sourceDrive.RefreshDiscInfoAsync().ConfigureAwait(false);
        if (!discInfo.HasDisc)
            throw new InvalidOperationException($"No disc inserted in source drive {driveName}.");

        var grabber = new DiscGrabber();
        var grabOpts = new GrabOptions
        {
            Drive = sourceDrive,
            TargetPath = outputIsoPath,
            ReadSpeedKBps = Math.Max(0, readSpeedKBps),
            IgnoreBadBlocks = ignoreBadBlocks,
            DisableHardwareErrorCorrection = disableHardwareEc,
            NumberOfReadRetries = Math.Clamp(readRetries, 0, 20),
            DecryptCss = decryptCss,
            ReadMode = DiscReadMode.Linear,
            AllowUnfinalizedRecovery = false
        };

        var grabProgress = new Progress<BurnProgress>(p =>
        {
            string msg = string.IsNullOrWhiteSpace(p.Message)
                ? $"Reading disc... {p.Percent}%"
                : p.Message;
            if (p.ReadErrors > 0)
                msg += $" ({p.ReadErrors} read error(s))";

            progress.Report(new LanExecutionUpdate(
                LanPeerOpState.Grabbing,
                Math.Clamp(p.Percent, 0, 100),
                Math.Clamp(p.BufferPercent, 0, 100),
                p.TimeRemaining,
                msg,
                driveName));
        });

        await grabber.GrabDiscAsync(grabOpts, grabProgress, ct).ConfigureAwait(false);
    }

    public async Task ExecuteAsync(
        LanOperationRequest request,
        string? stagedIsoFilePath,
        IProgress<LanExecutionUpdate> progress,
        CancellationToken ct = default)
    {
        bool requireWriter = request.OperationType is LanOperationType.BurnIso or LanOperationType.EraseDisc;
        var drive = ResolveDrive(request.TargetDriveLetter, requireWriter);
        string driveName = drive.DisplayName;

        switch (request.OperationType)
        {
            case LanOperationType.BurnIso:
                if (string.IsNullOrWhiteSpace(stagedIsoFilePath) || !File.Exists(stagedIsoFilePath))
                    throw new FileNotFoundException("Staged ISO image file is missing.");

                await BurnImageAsync(drive, stagedIsoFilePath, request, progress, ct).ConfigureAwait(false);
                break;

            case LanOperationType.EraseDisc:
                var eraser = new DiscEraserService();
                var eraseProgress = new Progress<EraseProgress>(p =>
                {
                    progress.Report(new LanExecutionUpdate(
                        p.Percent >= 100 ? LanPeerOpState.Completed : LanPeerOpState.Erasing,
                        Math.Clamp(p.Percent, 0, 100),
                        0,
                        p.TimeRemaining,
                        string.IsNullOrWhiteSpace(p.Message) ? $"Erasing... {p.Percent}%" : p.Message,
                        driveName));
                });

                await eraser.EraseAsync(drive, request.FullErase, request.EjectAfterErase, eraseProgress, ct).ConfigureAwait(false);
                break;

            case LanOperationType.CopyDiscToImage:
                await ExecuteCopyDiscToImageAsync(drive, request, progress, ct).ConfigureAwait(false);
                break;

            case LanOperationType.CopyDiscToDisc:
                await ExecuteCopyDiscToDiscAsync(drive, request, progress, ct).ConfigureAwait(false);
                break;

            case LanOperationType.DvdToMp4:
                await ExecuteDvdToMp4Async(drive, request, progress, ct).ConfigureAwait(false);
                break;

            case LanOperationType.CopyMovies:
                await ExecuteCopyMoviesAsync(drive, request, progress, ct).ConfigureAwait(false);
                break;

            case LanOperationType.RipAudioCd:
                await ExecuteRipAudioCdAsync(drive, request, progress, ct).ConfigureAwait(false);
                break;

            case LanOperationType.EjectTray:
                progress.Report(new LanExecutionUpdate(LanPeerOpState.Preparing, 30, Message: $"Ejecting tray on {driveName}...", DriveDisplayName: driveName));
                await drive.EjectAsync().ConfigureAwait(false);
                progress.Report(new LanExecutionUpdate(LanPeerOpState.Completed, 100, Message: $"Tray ejected on {driveName}.", DriveDisplayName: driveName));
                break;

            case LanOperationType.LoadTray:
                progress.Report(new LanExecutionUpdate(LanPeerOpState.Preparing, 30, Message: $"Closing tray on {driveName}...", DriveDisplayName: driveName));
                await drive.LoadAsync().ConfigureAwait(false);
                progress.Report(new LanExecutionUpdate(LanPeerOpState.Completed, 100, Message: $"Tray closed on {driveName}.", DriveDisplayName: driveName));
                break;

            default:
                throw new InvalidOperationException($"Unsupported LAN operation type: {request.OperationType}");
        }
    }

    private async Task BurnImageAsync(
        DriveModel drive,
        string isoPath,
        LanOperationRequest request,
        IProgress<LanExecutionUpdate> progress,
        CancellationToken ct)
    {
        string driveName = drive.DisplayName;
        var burner = new ImageBurner();
        var burnOptions = new ImageBurnOptions
        {
            Drive = drive,
            ImageFileName = isoPath,
            WriteSpeedKBps = Math.Max(0, request.WriteSpeedKBps),
            Mode = request.WriteMode,
            FinalizeDisc = request.FinalizeDisc,
            VerifyData = request.VerifyData,
            TestBurn = request.TestBurn,
            EjectAfterBurn = request.EjectAfterBurn,
            Copies = Math.Clamp(request.Copies, 1, 99)
        };

        var burnProgress = new Progress<BurnProgress>(p =>
        {
            progress.Report(new LanExecutionUpdate(
                MapBurnPhase(p.Phase),
                Math.Clamp(p.Percent, 0, 100),
                Math.Clamp(p.BufferPercent, 0, 100),
                p.TimeRemaining,
                string.IsNullOrWhiteSpace(p.Message) ? $"{p.Phase} ({p.Percent}%)" : p.Message,
                driveName));
        });

        await burner.BurnAsync(burnOptions, burnProgress, ct).ConfigureAwait(false);
    }

    private async Task ExecuteCopyDiscToImageAsync(
        DriveModel sourceDrive,
        LanOperationRequest request,
        IProgress<LanExecutionUpdate> progress,
        CancellationToken ct)
    {
        string driveName = sourceDrive.DisplayName;
        var discInfo = await sourceDrive.RefreshDiscInfoAsync().ConfigureAwait(false);
        if (!discInfo.HasDisc)
            throw new InvalidOperationException($"No disc inserted in {driveName}.");

        string copyDir = GetSafeLanCopyOutputDirectory();
        Directory.CreateDirectory(copyDir);
        string ext = request.CopyMainTitleMpg ? ".mpg" : ".iso";
        string outputPath = LanSecurity.CreateSafeCopyOutputPath(
            copyDir,
            request.OperationId,
            request.CopyOutputNamePrefix,
            discInfo.DiscLabel,
            extension: ext);

        progress.Report(new LanExecutionUpdate(
            LanPeerOpState.Preparing,
            0,
            Message: $"Preparing to grab disc from {driveName} to '{Path.GetFileName(outputPath)}'...",
            DriveDisplayName: driveName));

        var grabber = new DiscGrabber();
        var grabOpts = new GrabOptions
        {
            Drive = sourceDrive,
            TargetPath = outputPath,
            ReadSpeedKBps = Math.Max(0, request.ReadSpeedKBps),
            IgnoreBadBlocks = request.IgnoreBadBlocks,
            DisableHardwareErrorCorrection = request.DisableHardwareErrorCorrection,
            NumberOfReadRetries = Math.Clamp(request.ReadRetries, 0, 20),
            DecryptCss = request.DecryptCss,
            IsDvdVideo = request.CopyMainTitleMpg || DvdNavigationWalker.IsDvdVideoDrive(sourceDrive),
            ReadMode = request.CopyMainTitleMpg ? DiscReadMode.Navigated : DiscReadMode.Linear,
            TargetTitle = Math.Clamp(request.DvdTitleNumber, 0, 99),
            TargetChapter = Math.Clamp(request.DvdChapterNumber, 0, 99),
            ChapterMode = request.DvdChapterMode,
            EnableMenuVmTitleProbe = _settings.Current.DvdMenuProbeTitleDetection,
            AllowUnfinalizedRecovery = request.AllowUnfinalizedRecovery
        };

        var grabProgress = new Progress<BurnProgress>(p =>
        {
            string msg = string.IsNullOrWhiteSpace(p.Message)
                ? $"Reading disc... {p.Percent}%"
                : p.Message;
            if (p.ReadErrors > 0)
                msg += $" ({p.ReadErrors} read error(s))";

            progress.Report(new LanExecutionUpdate(
                p.Phase == BurnPhase.Completed ? LanPeerOpState.Grabbing : MapBurnPhase(p.Phase),
                Math.Clamp(p.Percent, 0, 99),
                Math.Clamp(p.BufferPercent, 0, 100),
                p.TimeRemaining,
                msg,
                driveName));
        });

        var (result, outputFiles) = await grabber.GrabDiscChaptersAsync(grabOpts, grabProgress, ct).ConfigureAwait(false);
        long size = outputFiles.Where(File.Exists).Sum(f => new FileInfo(f).Length);
        if (size <= 0)
            size = result.BytesWritten;

        if (request.EjectAfterCopy)
        {
            try { await sourceDrive.EjectAsync().ConfigureAwait(false); } catch { }
        }

        string badNote = result.BadSectorCount > 0 ? $" • {result.BadSectorCount} bad sector(s) zero-filled" : "";
        string savedSummary = outputFiles.Count > 1
            ? $"Saved {outputFiles.Count} chapter file(s) ({FileSizeFormatter.Format(size)}){badNote}"
            : $"Saved '{Path.GetFileName(outputFiles[0])}' ({FileSizeFormatter.Format(size)}){badNote}";
        progress.Report(new LanExecutionUpdate(
            LanPeerOpState.Completed,
            100,
            Message: savedSummary,
            DriveDisplayName: driveName,
            OutputFilePath: outputFiles.FirstOrDefault(),
            OutputFilePaths: outputFiles));
    }

    private async Task ExecuteCopyDiscToDiscAsync(
        DriveModel sourceDrive,
        LanOperationRequest request,
        IProgress<LanExecutionUpdate> progress,
        CancellationToken ct)
    {
        // Resolve destination writer (must be a different drive on the same machine for unattended LAN copy)
        DriveModel destDrive;
        if (!string.IsNullOrWhiteSpace(request.CopyDestinationDriveLetter))
        {
            destDrive = ResolveDrive(request.CopyDestinationDriveLetter, requireWriter: true);
        }
        else
        {
            var drives = BurningEngine.Drives;
            destDrive = drives.FirstOrDefault(d =>
                            d.IsWriter && !d.Letter.Equals(sourceDrive.Letter, StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidOperationException(
                            $"Peer-local Disc-to-Disc copy requires a second optical writer drive (only '{sourceDrive.DisplayName}' is available). Use 'Duplicate Master Disc to All Peers' or 'Grab Disc to ISO' instead.");
        }

        if (destDrive.Letter.Equals(sourceDrive.Letter, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Source and destination drives cannot be the same for unattended LAN Disc-to-Disc copy.");

        var sourceInfo = await sourceDrive.RefreshDiscInfoAsync().ConfigureAwait(false);
        if (!sourceInfo.HasDisc)
            throw new InvalidOperationException($"No source disc inserted in {sourceDrive.DisplayName}.");

        string stagingDir = Path.Combine(_settings.GetTempDirectory(), "LanStaging");
        string tempIso = LanSecurity.CreateSafeStagingFilePath(stagingDir, request.OperationId, ".iso");
        string? tempDir = Path.GetDirectoryName(tempIso);
        if (!string.IsNullOrEmpty(tempDir))
            Directory.CreateDirectory(tempDir);

        string drivePairLabel = $"{sourceDrive.Letter}: → {destDrive.DisplayName}";

        try
        {
            // Phase 1 (0–50%): Grab source disc to temporary ISO
            var grabber = new DiscGrabber();
            var grabOpts = new GrabOptions
            {
                Drive = sourceDrive,
                TargetPath = tempIso,
                ReadSpeedKBps = Math.Max(0, request.ReadSpeedKBps),
                IgnoreBadBlocks = request.IgnoreBadBlocks,
                DisableHardwareErrorCorrection = request.DisableHardwareErrorCorrection,
                NumberOfReadRetries = Math.Clamp(request.ReadRetries, 0, 20),
                DecryptCss = request.DecryptCss,
                ReadMode = DiscReadMode.Linear,
                AllowUnfinalizedRecovery = false
            };

            var grabProgress = new Progress<BurnProgress>(p =>
            {
                int scaled = (int)Math.Clamp(p.Percent * 0.5, 0, 50);
                progress.Report(new LanExecutionUpdate(
                    LanPeerOpState.Grabbing,
                    scaled,
                    Math.Clamp(p.BufferPercent, 0, 100),
                    p.TimeRemaining,
                    $"Reading {sourceDrive.Letter}:... {p.Percent}%",
                    drivePairLabel));
            });

            await grabber.GrabDiscAsync(grabOpts, grabProgress, ct).ConfigureAwait(false);

            // Phase 2 (50–100%): Burn temporary ISO to destination drive
            var burnProgress = new Progress<LanExecutionUpdate>(u =>
            {
                int scaled = u.State == LanPeerOpState.Completed
                    ? 100
                    : 50 + (int)Math.Clamp(u.Percent * 0.5, 0, 50);
                progress.Report(u with { Percent = scaled, DriveDisplayName = drivePairLabel });
            });

            await BurnImageAsync(destDrive, tempIso, request, burnProgress, ct).ConfigureAwait(false);

            if (request.EjectAfterCopy)
            {
                try { await sourceDrive.EjectAsync().ConfigureAwait(false); } catch { }
            }
        }
        finally
        {
            try
            {
                if (File.Exists(tempIso)) File.Delete(tempIso);
                if (!string.IsNullOrEmpty(tempDir) && Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch { }
        }
    }

    private async Task ExecuteDvdToMp4Async(
        DriveModel sourceDrive,
        LanOperationRequest request,
        IProgress<LanExecutionUpdate> progress,
        CancellationToken ct)
    {
        string driveName = sourceDrive.DisplayName;
        if (string.IsNullOrWhiteSpace(sourceDrive.Letter))
            throw new InvalidOperationException($"Optical drive '{driveName}' does not have an assigned drive letter.");

        var discInfo = await sourceDrive.RefreshDiscInfoAsync().ConfigureAwait(false);
        if (!discInfo.HasDisc)
            throw new InvalidOperationException($"No DVD inserted in {driveName}.");

        string sourceRoot = $"{sourceDrive.Letter}:\\";

        progress.Report(new LanExecutionUpdate(
            LanPeerOpState.Preparing,
            0,
            Message: $"Probing DVD in {driveName}...",
            DriveDisplayName: driveName));

        var probeStatus = new Progress<string>(msg =>
        {
            progress.Report(new LanExecutionUpdate(
                LanPeerOpState.Preparing,
                0,
                Message: msg,
                DriveDisplayName: driveName));
        });

        var info = await DvdVideoConverter.ProbeAsync(
            sourceRoot,
            Math.Clamp(request.DvdTitleNumber, 0, 99),
            ct,
            enableMenuVmProbe: _settings.Current.DvdMenuProbeTitleDetection,
            statusProgress: probeStatus).ConfigureAwait(false);

        string outDir = GetSafeLanCopyOutputDirectory();
        Directory.CreateDirectory(outDir);
        string outputPath = LanSecurity.CreateSafeCopyOutputPath(
            outDir,
            request.OperationId,
            request.CopyOutputNamePrefix,
            discInfo.DiscLabel,
            extension: ".mp4");

        int audioOrdinal = 0;
        if (!string.IsNullOrWhiteSpace(request.DvdPreferredAudioLanguage) && info.AudioTracks.Count > 0)
        {
            var matchedAudio = info.AudioTracks.FirstOrDefault(t =>
                string.Equals(t.Language, request.DvdPreferredAudioLanguage, StringComparison.OrdinalIgnoreCase));
            if (matchedAudio is not null)
                audioOrdinal = matchedAudio.Ordinal;
        }

        int? subOrdinal = null;
        if (request.DvdIncludeFirstSubtitle && info.SubtitleTracks.Count > 0)
        {
            var matchedSub = !string.IsNullOrWhiteSpace(request.DvdPreferredSubtitleLanguage)
                ? info.SubtitleTracks.FirstOrDefault(t =>
                    string.Equals(t.Language, request.DvdPreferredSubtitleLanguage, StringComparison.OrdinalIgnoreCase))
                : null;
            subOrdinal = matchedSub?.Ordinal ?? 0;
        }

        var mp4Options = new DvdMp4Options
        {
            TitleNumber = info.TitleNumber,
            AngleNumber = Math.Clamp(request.DvdAngleNumber, 0, 9),
            ChapterMode = request.DvdChapterMode,
            ChapterNumber = Math.Clamp(request.DvdChapterNumber, 0, 99),
            AudioOrdinal = audioOrdinal,
            SubtitleOrdinal = subOrdinal,
            SubtitleOutputMode = request.DvdSubtitleOutputMode,
            SubtitleOcrLanguage = !string.IsNullOrWhiteSpace(request.DvdSubtitleOcrLanguage)
                ? request.DvdSubtitleOcrLanguage
                : _settings.Current.SubtitleOcrLanguage,
            TessdataPath = _settings.Current.TessdataPath,
            Crf = Math.Clamp(request.DvdCrf, 14, 32),
            Preset = LanSecurity.SanitizeFfmpegPreset(request.DvdPreset),
            Encoder = request.DvdEncoder,
            AspectRatio = request.DvdAspectRatio,
            Deinterlace = request.DvdDeinterlace,
            StereoDownmix = request.DvdStereoDownmix,
            ReadSpeedKBps = Math.Max(0, request.ReadSpeedKBps),
            UseReadBufferPipe = request.DvdUseReadBufferPipe
        };

        var convProgress = new Progress<DvdMp4Progress>(p =>
        {
            string speedInfo = p.Speed > 0 ? $" • {p.Speed:0.0}x" : "";
            string fpsInfo = p.Fps > 0 ? $" ({p.Fps:0} fps)" : "";
            string msg = string.IsNullOrWhiteSpace(p.Message)
                ? $"Converting to MP4... {p.Percent}%{speedInfo}{fpsInfo}"
                : $"{p.Message}{speedInfo}{fpsInfo}";

            progress.Report(new LanExecutionUpdate(
                LanPeerOpState.Converting,
                Math.Clamp(p.Percent, 0, 99),
                p.ReadBufferPercent >= 0 ? Math.Clamp(p.ReadBufferPercent, 0, 100) : 0,
                p.TimeRemaining,
                msg,
                driveName));
        });

        var outputFiles = await DvdVideoConverter.ConvertChaptersAsync(sourceRoot, outputPath, info, mp4Options, convProgress, ct)
            .ConfigureAwait(false);

        long outSize = outputFiles.Where(File.Exists).Sum(f => new FileInfo(f).Length);
        if (request.EjectAfterCopy)
        {
            try { await sourceDrive.EjectAsync().ConfigureAwait(false); } catch { }
        }

        string savedMsg = outputFiles.Count > 1
            ? $"Saved {outputFiles.Count} chapter MP4 file(s) ({FileSizeFormatter.Format(outSize)})"
            : $"Saved '{Path.GetFileName(outputFiles[0])}' ({FileSizeFormatter.Format(outSize)})";
        progress.Report(new LanExecutionUpdate(
            LanPeerOpState.Completed,
            100,
            Message: savedMsg,
            DriveDisplayName: driveName,
            OutputFilePath: outputFiles.FirstOrDefault(),
            OutputFilePaths: outputFiles));
    }

    private async Task ExecuteCopyMoviesAsync(
        DriveModel sourceDrive,
        LanOperationRequest request,
        IProgress<LanExecutionUpdate> progress,
        CancellationToken ct)
    {
        string driveName = sourceDrive.DisplayName;
        var discInfo = await sourceDrive.RefreshDiscInfoAsync().ConfigureAwait(false);
        if (!discInfo.HasDisc)
            throw new InvalidOperationException($"No disc inserted in {driveName}.");

        string root = $"{sourceDrive.Letter}:\\";
        var mediaFilter = request.CopyMoviesMediaFilter;
        string mediaLabel = mediaFilter switch
        {
            DiscMediaFilter.PicturesOnly => "picture",
            DiscMediaFilter.MoviesAndPictures => "movie and picture",
            _ => "movie"
        };
        progress.Report(new LanExecutionUpdate(
            LanPeerOpState.Preparing,
            0,
            Message: $"Scanning {driveName} for {mediaLabel} files...",
            DriveDisplayName: driveName));

        var movies = await Task.Run(() => DiscMovieCopier.ScanDirectory(root, ct, mediaFilter), ct).ConfigureAwait(false);
        if (movies.Count == 0)
            throw new InvalidOperationException($"No {mediaLabel} files found on {driveName}.");

        string baseOut = GetSafeLanCopyOutputDirectory();
        string folderName = LanSecurity.SanitizeFileToken(
            string.IsNullOrWhiteSpace(request.CopyOutputNamePrefix) ? discInfo.DiscLabel : request.CopyOutputNamePrefix,
            $"Movies_{DateTime.Now:yyyyMMdd_HHmmss}");
        string destDir = Path.Combine(baseOut, folderName);
        Directory.CreateDirectory(destDir);

        var copyProgress = new Progress<MovieCopyProgress>(p =>
        {
            progress.Report(new LanExecutionUpdate(
                LanPeerOpState.Grabbing,
                Math.Clamp(p.Percent, 0, 99),
                p.ReadBufferPercent >= 0 ? Math.Clamp(p.ReadBufferPercent, 0, 100) : 0,
                Message: $"Copying {p.CurrentFileName} ({p.CurrentFileIndex}/{p.TotalFiles})...",
                DriveDisplayName: driveName));
        });

        var result = await DiscMovieCopier.CopyMoviesAsync(
            movies,
            destDir,
            preserveSubfolders: request.CopyMoviesPreserveSubfolders,
            includeSubtitles: request.CopyMoviesIncludeSubtitles,
            overwriteExisting: false,
            convertLegacyToMp4: request.CopyMoviesConvertLegacyToMp4,
            progress: copyProgress,
            ct: ct).ConfigureAwait(false);

        if (request.EjectAfterCopy)
        {
            try { await sourceDrive.EjectAsync().ConfigureAwait(false); } catch { }
        }

        progress.Report(new LanExecutionUpdate(
            LanPeerOpState.Completed,
            100,
            Message: $"Copied {result.FilesCopied} movie(s) ({FileSizeFormatter.Format(result.TotalBytesCopied)}) to '{folderName}'.",
            DriveDisplayName: driveName));
    }

    private async Task ExecuteRipAudioCdAsync(
        DriveModel sourceDrive,
        LanOperationRequest request,
        IProgress<LanExecutionUpdate> progress,
        CancellationToken ct)
    {
        string driveName = sourceDrive.DisplayName;
        var discInfo = await sourceDrive.RefreshDiscInfoAsync().ConfigureAwait(false);
        if (!discInfo.HasDisc)
            throw new InvalidOperationException($"No Audio CD inserted in {driveName}.");

        var audioTracks = discInfo.Sessions
            .SelectMany(s => s.Tracks)
            .Where(t => t.IsAudio)
            .ToList();

        if (audioTracks.Count == 0)
            throw new InvalidOperationException($"No audio tracks found on {driveName}.");

        string baseOut = GetSafeLanCopyOutputDirectory();
        var cdText = await Task.Run(() => CdAudioDevice.ReadCdText(sourceDrive.Letter), ct).ConfigureAwait(false);
        cdText.TryGetValue("Album", out string? albumTitle);
        string folderName = LanSecurity.SanitizeFileToken(
            string.IsNullOrWhiteSpace(request.CopyOutputNamePrefix) ? (albumTitle ?? discInfo.DiscLabel) : request.CopyOutputNamePrefix,
            $"AudioCD_{DateTime.Now:yyyyMMdd_HHmmss}");
        string destDir = Path.Combine(baseOut, folderName);
        Directory.CreateDirectory(destDir);

        int total = audioTracks.Count;
        for (int i = 0; i < total; i++)
        {
            ct.ThrowIfCancellationRequested();
            var track = audioTracks[i];
            int trackNum = track.TrackNumber > 0 ? track.TrackNumber : (i + 1);
            string trackName = cdText.TryGetValue($"Track{trackNum}", out var title) && !string.IsNullOrWhiteSpace(title)
                ? $"{trackNum:00} - {LanSecurity.SanitizeFileToken(title, $"Track{trackNum:00}")}.wav"
                : $"Track {trackNum:00}.wav";
            string outPath = Path.Combine(destDir, trackName);

            int basePct = i * 100 / total;
            progress.Report(new LanExecutionUpdate(
                LanPeerOpState.Grabbing,
                basePct,
                Message: $"Ripping track {trackNum}/{total} ({trackName})...",
                DriveDisplayName: driveName));

            int lastAudioBufPct = 0;
            var trackProgress = new Progress<double>(pct =>
            {
                int overall = Math.Clamp((int)((i + pct / 100.0) / total * 100.0), 0, 99);
                progress.Report(new LanExecutionUpdate(
                    LanPeerOpState.Grabbing,
                    overall,
                    BufferPercent: Volatile.Read(ref lastAudioBufPct),
                    Message: $"Ripping track {trackNum}/{total} ({(int)pct}%)...",
                    DriveDisplayName: driveName));
            });

            await Task.Run(() =>
                CdAudioDevice.RipTrackToWav(sourceDrive.Letter, trackNum, outPath, trackProgress, ct,
                    onBufferPercent: b => Volatile.Write(ref lastAudioBufPct, b)), ct).ConfigureAwait(false);
        }

        if (request.EjectAfterCopy)
        {
            try { await sourceDrive.EjectAsync().ConfigureAwait(false); } catch { }
        }

        progress.Report(new LanExecutionUpdate(
            LanPeerOpState.Completed,
            100,
            Message: $"Ripped {total} audio track(s) to '{folderName}'.",
            DriveDisplayName: driveName));
    }

    private string GetSafeLanCopyOutputDirectory()
    {
        if (!string.IsNullOrWhiteSpace(_settings.Current.LanCopyOutputDirectory))
            return _settings.Current.LanCopyOutputDirectory;

        string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!string.IsNullOrWhiteSpace(docs))
            return Path.Combine(docs, "CDBurner10", "LanCopies");

        return Path.Combine(_settings.GetTempDirectory(), "LanCopies");
    }

    private static DriveModel ResolveDrive(string? targetDriveLetter, bool requireWriter)
    {
        if (!BurningEngine.IsInitialized)
        {
            BurningEngine.Initialize();
        }

        var drives = BurningEngine.Drives;
        if (drives.Count == 0)
            drives = BurningEngine.RefreshDrives();

        if (drives.Count == 0)
            throw new InvalidOperationException("No optical drive detected on this machine.");

        if (!string.IsNullOrWhiteSpace(targetDriveLetter))
        {
            string normalized = targetDriveLetter.Trim().TrimEnd(':', '\\');
            var match = drives.FirstOrDefault(d => d.Letter.Equals(normalized, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                return match;

            throw new InvalidOperationException($"Optical drive '{normalized}:' was not found on this machine.");
        }

        if (requireWriter)
        {
            var writer = drives.FirstOrDefault(d => d.IsWriter);
            if (writer is not null)
                return writer;
        }

        return drives[0];
    }

    public static LanPeerOpState MapBurnPhase(BurnPhase phase) => phase switch
    {
        BurnPhase.Preparing => LanPeerOpState.Preparing,
        BurnPhase.Converting => LanPeerOpState.Converting,
        BurnPhase.Grabbing => LanPeerOpState.Grabbing,
        BurnPhase.Burning => LanPeerOpState.Burning,
        BurnPhase.ClosingSession => LanPeerOpState.ClosingSession,
        BurnPhase.Verifying => LanPeerOpState.Verifying,
        BurnPhase.Erasing => LanPeerOpState.Erasing,
        BurnPhase.Completed => LanPeerOpState.Completed,
        BurnPhase.Cancelled => LanPeerOpState.Cancelled,
        BurnPhase.Failed => LanPeerOpState.Failed,
        _ => LanPeerOpState.Preparing
    };
}
