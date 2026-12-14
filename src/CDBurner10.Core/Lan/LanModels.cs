using CDBurner10.Core.Burning;
using CDBurner10.Core.Ripping;
using CDBurner10.Core.Dvd;

namespace CDBurner10.Core.Lan;

public static class LanConstants
{
    public const int ProtocolVersion = 1;
    public const int DefaultDiscoveryPort = 49100;
    public const int DefaultTcpPort = 49101;
    public const string MulticastGroupAddress = "239.255.10.10";
    public const int MaxControlFrameBytes = 256 * 1024; // 256 KiB
    public const int FileChunkSizeBytes = 256 * 1024;   // 256 KiB raw binary chunks
    public const int MaxFileChunkFrameBytes = FileChunkSizeBytes + 16;
    public const int MaxConcurrentConnections = 16;
    public const int HandshakeTimeoutMs = 10_000;
    public const int ControlReadTimeoutMs = 30_000;
    public const int DiscoveryIntervalMs = 5_000;
    public const int PeerExpirySeconds = 25;
}

public enum LanOperationType
{
    BurnIso = 0,
    EraseDisc = 1,
    EjectTray = 2,
    LoadTray = 3,
    CopyDiscToImage = 4,
    CopyDiscToDisc = 5,
    DvdToMp4 = 6,
    CopyMovies = 7,
    RipAudioCd = 8
}

public enum LanPeerTrustState
{
    Unknown = 0,
    Trusted = 1,
    FingerprintMismatch = 2,
    AuthFailed = 3
}

public enum LanPeerOpState
{
    Pending = 0,
    Connecting = 1,
    Authenticating = 2,
    Transferring = 3,
    Preparing = 4,
    Grabbing = 5,
    Burning = 6,
    ClosingSession = 7,
    Verifying = 8,
    Erasing = 9,
    Completed = 10,
    Cancelled = 11,
    Failed = 12,
    Converting = 13
}

public sealed record LanTrustedPeerRecord(
    string PeerId,
    string DisplayName,
    string CertFingerprint,
    DateTime TrustedAtUtc);

public sealed record LanManualPeerRecord(
    string Address,
    int TcpPort,
    string Label = "");

public sealed record LanDriveSummary(
    int DriveIndex,
    string Letter,
    string DisplayName,
    bool IsWriter,
    bool HasDisc,
    string DiscTypeDescription,
    string DiscLabel,
    bool IsBlank,
    bool IsErasable,
    long FreeSizeBytes,
    long TotalSizeBytes,
    IReadOnlyList<DriveSpeedModel>? SupportedWriteSpeeds = null)
{
    public int DriveIndex { get; set; } = DriveIndex;
    public string Letter { get; set; } = Letter;
    public string DisplayName { get; set; } = DisplayName;
    public bool IsWriter { get; set; } = IsWriter;
    public bool HasDisc { get; set; } = HasDisc;
    public string DiscTypeDescription { get; set; } = DiscTypeDescription;
    public string DiscLabel { get; set; } = DiscLabel;
    public bool IsBlank { get; set; } = IsBlank;
    public bool IsErasable { get; set; } = IsErasable;
    public long FreeSizeBytes { get; set; } = FreeSizeBytes;
    public long TotalSizeBytes { get; set; } = TotalSizeBytes;
    public IReadOnlyList<DriveSpeedModel>? SupportedWriteSpeeds { get; set; } = SupportedWriteSpeeds;

    public string StatusSummary
    {
        get
        {
            if (!HasDisc) return "No disc inserted";
            if (IsBlank) return $"{DiscTypeDescription} • Blank";
            return string.IsNullOrWhiteSpace(DiscLabel)
                ? DiscTypeDescription
                : $"{DiscTypeDescription} • {DiscLabel}";
        }
    }

    public override string ToString() => $"{DisplayName} ({StatusSummary})";
}

public sealed record LanPeerInfo(
    string PeerId,
    string DisplayName,
    string Address,
    int TcpPort,
    string AppVersion,
    string CertFingerprint,
    DateTime LastSeenUtc,
    bool IsManual = false,
    bool IsLocal = false,
    LanPeerTrustState TrustState = LanPeerTrustState.Unknown,
    IReadOnlyList<LanDriveSummary>? Drives = null,
    bool IsBusy = false,
    string? ActiveOperationSummary = null,
    string? LastError = null)
{
    public string Endpoint => IsLocal ? "Local PC" : $"{Address}:{TcpPort}";

    public string ShortFingerprint => LanSecurity.FormatShortFingerprint(CertFingerprint);
}

public sealed record LanPeerStatusSnapshot(
    string PeerId,
    string DisplayName,
    string AppVersion,
    string CertFingerprint,
    bool IsBusy,
    string? ActiveOperationSummary,
    IReadOnlyList<LanDriveSummary> Drives);

public sealed record LanOperationRequest
{
    public string OperationId { get; init; } = Guid.NewGuid().ToString("N");
    public required LanOperationType OperationType { get; init; }
    public string DisplayTitle { get; init; } = string.Empty;
    public string? TargetDriveLetter { get; init; }

    // BurnIso payload metadata (worker never accepts arbitrary client-specified file paths)
    public string DisplayFileName { get; init; } = string.Empty;
    public long IsoPayloadSizeBytes { get; init; }
    public string IsoPayloadSha256 { get; init; } = string.Empty;

    // Burn options
    public int WriteSpeedKBps { get; init; }
    public WriteMode WriteMode { get; init; } = WriteMode.Auto;
    public bool FinalizeDisc { get; init; } = true;
    public bool VerifyData { get; init; }
    public bool TestBurn { get; init; }
    public bool EjectAfterBurn { get; init; } = true;
    public int Copies { get; init; } = 1;

    // Erase options
    public bool FullErase { get; init; }
    public bool EjectAfterErase { get; init; } = true;

    // Copy / Grab options (worker always writes into its own sandboxed output directory)
    public string? CopyDestinationDriveLetter { get; init; }
    public string? CopyOutputNamePrefix { get; init; }
    public int ReadSpeedKBps { get; init; }
    public bool IgnoreBadBlocks { get; init; }
    public bool DisableHardwareErrorCorrection { get; init; }
    public int ReadRetries { get; init; } = 3;
    public bool DecryptCss { get; init; } = true;
    public bool EjectAfterCopy { get; init; }
    public bool CopyMainTitleMpg { get; init; }
    public bool AllowUnfinalizedRecovery { get; init; }
    public bool PullOutputToCoordinator { get; init; }

    // DVD to MP4 & Chapter options
    public int DvdTitleNumber { get; init; }
    public int DvdAngleNumber { get; init; }
    public DvdChapterMode DvdChapterMode { get; init; } = DvdChapterMode.AllChapters;
    public int DvdChapterNumber { get; init; }
    public int DvdCrf { get; init; } = 21;
    public string DvdPreset { get; init; } = "medium";
    public DvdVideoEncoder DvdEncoder { get; init; } = DvdVideoEncoder.Auto;
    public DvdMp4AspectRatio DvdAspectRatio { get; init; } = DvdMp4AspectRatio.Auto;
    public bool DvdDeinterlace { get; init; } = true;
    public bool DvdStereoDownmix { get; init; } = true;
    public bool DvdUseReadBufferPipe { get; init; }
    public bool DvdIncludeFirstSubtitle { get; init; }
    public DvdSubtitleOutputMode DvdSubtitleOutputMode { get; init; } = DvdSubtitleOutputMode.BurnIn;
    public string? DvdPreferredAudioLanguage { get; init; }
    public string? DvdPreferredSubtitleLanguage { get; init; }
    public string? DvdSubtitleOcrLanguage { get; init; }

    // Copy Movies & Audio CD Rip options
    public bool CopyMoviesPreserveSubfolders { get; init; } = true;
    public bool CopyMoviesIncludeSubtitles { get; init; } = true;
    public bool CopyMoviesConvertLegacyToMp4 { get; init; }
    public DiscMediaFilter CopyMoviesMediaFilter { get; init; } = DiscMediaFilter.MoviesOnly;
    public string RipAudioFormat { get; init; } = "wav";
}

public sealed record LanOperationProgressEvent(
    string OperationId,
    string PeerId,
    string PeerDisplayName,
    string Endpoint,
    string DriveDisplayName,
    LanPeerOpState State,
    int Percent,
    int BufferPercent = 0,
    TimeSpan TimeRemaining = default,
    string Message = "",
    string? ErrorMessage = null,
    long BytesTransferred = 0,
    long TotalBytes = 0)
{
    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;

    public bool IsTerminal => State is LanPeerOpState.Completed or LanPeerOpState.Cancelled or LanPeerOpState.Failed;
}

public sealed record LanTargetPeerSpec(
    LanPeerInfo Peer,
    string? TargetDriveLetter = null,
    string? CopyDestinationDriveLetter = null);

public sealed record LanBatchOperationSpec
{
    public required LanOperationType OperationType { get; init; }
    public required string Title { get; init; }
    public required IReadOnlyList<LanTargetPeerSpec> Targets { get; init; }

    // Local ISO path on the coordinator machine (streamed over TLS to remote peers, used directly by local peer)
    public string? LocalIsoFilePath { get; init; }

    // Optional local master optical drive on coordinator for 1-to-Many disc duplication (grabs once, burns to all targets)
    public string? LocalMasterSourceDriveLetter { get; init; }

    // Optional async builder on coordinator that builds a temp ISO (e.g. Data Compilation or Video DVD) during Phase 0
    public Func<string, IProgress<BurnProgress>, CancellationToken, Task>? LocalIsoBuilder { get; init; }

    // Optional temp ISO file created for this batch that should be deleted once all peers finish
    public bool DeleteLocalIsoOnCompletion { get; init; }

    // Burn options
    public int WriteSpeedKBps { get; init; }
    public WriteMode WriteMode { get; init; } = WriteMode.Auto;
    public bool FinalizeDisc { get; init; } = true;
    public bool VerifyData { get; init; }
    public bool TestBurn { get; init; }
    public bool EjectAfterBurn { get; init; } = true;
    public int Copies { get; init; } = 1;

    // Erase options
    public bool FullErase { get; init; }
    public bool EjectAfterErase { get; init; } = true;

    // Copy / Grab options
    public string? CopyOutputNamePrefix { get; init; }
    public int ReadSpeedKBps { get; init; }
    public bool IgnoreBadBlocks { get; init; }
    public bool DisableHardwareErrorCorrection { get; init; }
    public int ReadRetries { get; init; } = 3;
    public bool DecryptCss { get; init; } = true;
    public bool EjectAfterCopy { get; init; }
    public bool CopyMainTitleMpg { get; init; }
    public bool AllowUnfinalizedRecovery { get; init; }
    public bool PullOutputToCoordinator { get; init; }

    // DVD to MP4 & Chapter options
    public int DvdTitleNumber { get; init; }
    public int DvdAngleNumber { get; init; }
    public DvdChapterMode DvdChapterMode { get; init; } = DvdChapterMode.AllChapters;
    public int DvdChapterNumber { get; init; }
    public int DvdCrf { get; init; } = 21;
    public string DvdPreset { get; init; } = "medium";
    public DvdVideoEncoder DvdEncoder { get; init; } = DvdVideoEncoder.Auto;
    public DvdMp4AspectRatio DvdAspectRatio { get; init; } = DvdMp4AspectRatio.Auto;
    public bool DvdDeinterlace { get; init; } = true;
    public bool DvdStereoDownmix { get; init; } = true;
    public bool DvdUseReadBufferPipe { get; init; }
    public bool DvdIncludeFirstSubtitle { get; init; }
    public DvdSubtitleOutputMode DvdSubtitleOutputMode { get; init; } = DvdSubtitleOutputMode.BurnIn;
    public string? DvdPreferredAudioLanguage { get; init; }
    public string? DvdPreferredSubtitleLanguage { get; init; }
    public string? DvdSubtitleOcrLanguage { get; init; }

    // Copy Movies & Audio CD Rip options
    public bool CopyMoviesPreserveSubfolders { get; init; } = true;
    public bool CopyMoviesIncludeSubtitles { get; init; } = true;
    public bool CopyMoviesConvertLegacyToMp4 { get; init; }
    public DiscMediaFilter CopyMoviesMediaFilter { get; init; } = DiscMediaFilter.MoviesOnly;
    public string RipAudioFormat { get; init; } = "wav";
}

public sealed class LanSecurityException : Exception
{
    public LanSecurityException(string message) : base(message) { }
    public LanSecurityException(string message, Exception innerException) : base(message, innerException) { }
}

public sealed class LanCertificateMismatchException : Exception
{
    public string PeerId { get; }
    public string ExpectedFingerprint { get; }
    public string ActualFingerprint { get; }

    public LanCertificateMismatchException(string peerId, string expectedFingerprint, string actualFingerprint)
        : base($"TLS certificate fingerprint mismatch for peer '{peerId}'. Expected {LanSecurity.FormatShortFingerprint(expectedFingerprint)}, got {LanSecurity.FormatShortFingerprint(actualFingerprint)}. Possible MITM attack or peer reinstallation.")
    {
        PeerId = peerId;
        ExpectedFingerprint = expectedFingerprint;
        ActualFingerprint = actualFingerprint;
    }
}
