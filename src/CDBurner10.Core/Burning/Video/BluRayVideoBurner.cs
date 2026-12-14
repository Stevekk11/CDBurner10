using CDBurner10.Core.BluRay;
using CDBurner10.Core.Settings;

namespace CDBurner10.Core.Burning;

public sealed class BluRayVideoBurnOptions
{
    public DriveModel? Drive { get; init; }
    public required string BdmvDirectory { get; init; }
    public string VolumeName { get; init; } = "MY_BLURAY";
    public BluRayDiscType TargetDisc { get; init; } = BluRayDiscType.Bd25;
    public int WriteSpeedKBps { get; init; } = 0;
    public bool KeepExtraFiles { get; init; } = true;
    public bool VerifyData { get; init; } = true;
    public bool TestBurn { get; init; } = false;
    public bool EjectAfterBurn { get; init; } = true;
    public int Copies { get; init; } = 1;
}

/// <summary>
/// Validates BDMV Blu-ray folder layouts, builds UDF 2.50 ISO images via tsMuxeR
/// (<c>--bdmv-to-iso</c>), and burns Blu-ray Video discs to BD-R / BD-R DL / BD-RE media.
/// </summary>
public sealed class BluRayVideoBurner
{
    private readonly object _cancelLock = new();
    private CancellationTokenSource? _activeCts;
    private ImageBurner? _activeImageBurner;
    private bool _isCancelled;

    public bool IsCancelled => _isCancelled;

    public static (bool IsValid, string Message, long TotalBytes, string? ResolvedRoot) ValidateBdmvFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            return (false, "BDMV directory does not exist.", 0, null);

        string trimmed = Path.GetFullPath(folderPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string bdmvDir;
        string discRoot;

        string nestedBdmv = Path.Combine(trimmed, "BDMV");
        if (Directory.Exists(nestedBdmv))
        {
            discRoot = trimmed;
            bdmvDir = nestedBdmv;
        }
        else if (Path.GetFileName(trimmed).Equals("BDMV", StringComparison.OrdinalIgnoreCase) &&
                 (File.Exists(Path.Combine(trimmed, "index.bdmv")) || Directory.Exists(Path.Combine(trimmed, "STREAM"))))
        {
            bdmvDir = trimmed;
            discRoot = Directory.GetParent(trimmed)?.FullName ?? trimmed;
        }
        else if (File.Exists(Path.Combine(trimmed, "index.bdmv")) && Directory.Exists(Path.Combine(trimmed, "STREAM")))
        {
            // User selected the BDMV folder under a custom folder name; pass its parent if needed.
            bdmvDir = trimmed;
            discRoot = Directory.GetParent(trimmed)?.FullName ?? trimmed;
        }
        else
        {
            return (false, "Folder must contain a valid Blu-ray BDMV structure (index.bdmv, PLAYLIST, STREAM).", 0, null);
        }

        bool hasIndex = File.Exists(Path.Combine(bdmvDir, "index.bdmv"));
        bool hasMovieObject = File.Exists(Path.Combine(bdmvDir, "MovieObject.bdmv"));
        string playlistDir = Path.Combine(bdmvDir, "PLAYLIST");
        string streamDir = Path.Combine(bdmvDir, "STREAM");
        bool hasPlaylist = Directory.Exists(playlistDir) &&
                           Directory.GetFiles(playlistDir, "*.mpls", SearchOption.TopDirectoryOnly).Length > 0;
        bool hasStream = Directory.Exists(streamDir) &&
                         Directory.GetFiles(streamDir, "*.m2ts", SearchOption.TopDirectoryOnly).Length > 0;

        long totalBytes = 0;
        try
        {
            foreach (string file in Directory.EnumerateFiles(discRoot, "*", SearchOption.AllDirectories))
                totalBytes += new FileInfo(file).Length;
        }
        catch
        {
            // Fallback to summing BDMV subtree if another folder is unreadable.
            totalBytes = Directory.EnumerateFiles(bdmvDir, "*", SearchOption.AllDirectories)
                .Sum(f => new FileInfo(f).Length);
        }

        if (!hasIndex || !hasPlaylist || !hasStream)
        {
            return (false, "BDMV folder must contain index.bdmv, at least one .mpls playlist, and one .m2ts stream.", totalBytes, null);
        }

        string message = hasMovieObject
            ? "Valid Blu-ray BDMV folder."
            : "Valid Blu-ray BDMV folder (warning: MovieObject.bdmv is missing).";
        return (true, message, totalBytes, discRoot);
    }

    public async Task SaveIsoAsync(
        BluRayVideoBurnOptions options,
        string outputIsoPath,
        IProgress<BurnProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(outputIsoPath))
            throw new ArgumentException("Output ISO path is required.", nameof(outputIsoPath));

        var validation = ValidateBdmvFolder(options.BdmvDirectory);
        if (!validation.IsValid || string.IsNullOrWhiteSpace(validation.ResolvedRoot))
            throw new InvalidOperationException(validation.Message);

        _isCancelled = false;
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_cancelLock)
        {
            _activeCts = linkedCts;
            _activeImageBurner = null;
        }

        try
        {
            progress?.Report(new BurnProgress(
                BurnPhase.Preparing,
                0,
                Message: "Building Blu-ray UDF 2.50 ISO via tsMuxeR..."));

            await TsMuxerService.ConvertBdmvToIsoAsync(
                validation.ResolvedRoot,
                outputIsoPath,
                options.VolumeName,
                options.TargetDisc,
                options.KeepExtraFiles,
                frac =>
                {
                    int pct = (int)Math.Clamp(Math.Round(frac * 100.0), 0, 99);
                    progress?.Report(new BurnProgress(
                        BurnPhase.Burning,
                        pct,
                        Message: $"Saving Blu-ray ISO... {pct}%"));
                },
                linkedCts.Token).ConfigureAwait(false);

            progress?.Report(new BurnProgress(
                BurnPhase.Completed,
                100,
                Message: "Blu-ray Video ISO saved successfully."));
        }
        catch (OperationCanceledException)
        {
            _isCancelled = true;
            TryDeleteFile(outputIsoPath);
            progress?.Report(new BurnProgress(BurnPhase.Cancelled, 0, Message: "Blu-ray ISO creation cancelled."));
            throw;
        }
        finally
        {
            lock (_cancelLock)
            {
                if (ReferenceEquals(_activeCts, linkedCts))
                    _activeCts = null;
            }
        }
    }

    public async Task BurnAsync(
        BluRayVideoBurnOptions options,
        IProgress<BurnProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Drive is null)
            throw new InvalidOperationException("Target optical drive is required.");

        var validation = ValidateBdmvFolder(options.BdmvDirectory);
        if (!validation.IsValid || string.IsNullOrWhiteSpace(validation.ResolvedRoot))
            throw new InvalidOperationException(validation.Message);

        _isCancelled = false;
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        string tempIso = Path.Combine(
            SettingsService.Default.GetTempDirectory(),
            "BluRayBurn",
            $"bd_{Guid.NewGuid():N}.iso");

        lock (_cancelLock)
        {
            _activeCts = linkedCts;
            _activeImageBurner = null;
        }

        try
        {
            // Phase 1 (0..35%): Wrap BDMV into a spec-compliant UDF 2.50 BD-ROM ISO via tsMuxeR.
            progress?.Report(new BurnProgress(
                BurnPhase.Preparing,
                0,
                Message: "Building UDF 2.50 Blu-ray image via tsMuxeR..."));

            await TsMuxerService.ConvertBdmvToIsoAsync(
                validation.ResolvedRoot,
                tempIso,
                options.VolumeName,
                options.TargetDisc,
                options.KeepExtraFiles,
                frac =>
                {
                    int pct = (int)Math.Clamp(Math.Round(frac * 35.0), 0, 35);
                    progress?.Report(new BurnProgress(
                        BurnPhase.Preparing,
                        pct,
                        Message: $"Preparing Blu-ray image... {(int)Math.Round(frac * 100.0)}%"));
                },
                linkedCts.Token).ConfigureAwait(false);

            // Phase 2 (35..100%): Burn the UDF 2.50 image to BD-R / BD-R DL / BD-RE via IMAPI2.
            var imageBurner = new ImageBurner();
            lock (_cancelLock)
            {
                _activeImageBurner = imageBurner;
            }

            var burnProgress = new Progress<BurnProgress>(p =>
            {
                if (_isCancelled) return;
                int mappedPct = p.Phase == BurnPhase.Completed
                    ? 100
                    : 35 + (int)Math.Clamp(Math.Round(p.Percent * 0.65), 0, 65);
                progress?.Report(p with { Percent = mappedPct });
            });

            await imageBurner.BurnAsync(
                new ImageBurnOptions
                {
                    Drive = options.Drive,
                    ImageFileName = tempIso,
                    WriteSpeedKBps = options.WriteSpeedKBps,
                    FinalizeDisc = true,
                    VerifyData = options.VerifyData,
                    TestBurn = options.TestBurn,
                    EjectAfterBurn = options.EjectAfterBurn,
                    Copies = options.Copies
                },
                burnProgress,
                linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _isCancelled = true;
            progress?.Report(new BurnProgress(BurnPhase.Cancelled, 0, Message: "Blu-ray Video burn cancelled."));
            throw;
        }
        finally
        {
            lock (_cancelLock)
            {
                _activeImageBurner = null;
                if (ReferenceEquals(_activeCts, linkedCts))
                    _activeCts = null;
            }

            TryDeleteFile(tempIso);
        }
    }

    public void Cancel()
    {
        _isCancelled = true;
        CancellationTokenSource? cts;
        ImageBurner? burner;
        lock (_cancelLock)
        {
            cts = _activeCts;
            burner = _activeImageBurner;
        }

        try { cts?.Cancel(); } catch { }
        try { burner?.Cancel(); } catch { }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort temp ISO cleanup.
        }
    }
}
