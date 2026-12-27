namespace CDBurner10.Core.Telemetry;

public enum AppLaunchSource
{
    Gui,
    Cli
}

public enum TelemetryOperation
{
    BurnData,
    SaveDataIso,
    DiscSpanning,
    BurnAudio,
    RipAudio,
    SplitCue,
    BurnIso,
    ConvertImageToIso,
    EditIso,
    GrabDiscImage,
    CopyDisc,
    BurnVideoDvd,
    AuthorVideoDvd,
    BurnBluRay,
    AuthorBluRay,
    DvdToMp4,
    CopyMovies,
    FinalizeDvd,
    EraseDisc,
    LanBatch
}

public enum TelemetryOutcome
{
    Succeeded,
    Cancelled,
    Failed
}

public enum TelemetryMediaCategory
{
    None,
    Cd,
    Dvd,
    BluRay,
    ImageFile
}

public enum TelemetryMediaType
{
    None,
    CdRom,
    CdR,
    CdRw,
    DvdRom,
    DvdR,
    DvdRw,
    DvdRDl,
    DvdPlusR,
    DvdPlusRw,
    DvdPlusRDl,
    DvdRam,
    BdRom,
    BdR,
    BdRDl,
    BdRe,
    HdDvdRom,
    HdDvdR,
    HdDvdRDl,
    HdDvdRw
}

public enum TelemetryDriveManufacturer
{
    None,
    Asus,
    HitachiLg,
    Panasonic,
    Pioneer,
    LiteOn,
    ToshibaSamsung,
    PhilipsLiteOn,
    SonyOptiarc,
    Sony,
    Nec,
    Plextor,
    Teac,
    Samsung,
    Toshiba,
    Philips,
    Hp,
    Dell,
    Lenovo,
    Apple,
    Benq,
    Buffalo,
    Verbatim,
    Aopen,
    Ricoh,
    Yamaha,
    Mitsumi,
    Memorex,
    Msi,
    Virtual,
    Other
}

public enum TelemetryFileSystem
{
    None,
    Iso9660Joliet,
    Udf,
    AudioCd,
    VideoDvd,
    BluRayBdmv,
    Mp4
}

public enum TelemetryEncoder
{
    None,
    Nvenc,
    Qsv,
    Amf,
    MediaFoundation,
    CpuLibx264,
    Mpeg2
}

public enum TelemetryAudioMode
{
    None,
    Tao,
    Dao,
    CustomGaps,
    Crossfade
}

public enum TelemetryFailureStage
{
    None,
    Prepare,
    Dao,
    DaoFallbackTao,
    Tao,
    CloseSession
}

public enum TelemetryErrorCategory
{
    None,
    Cancelled,
    IoOrMedia,
    EncodingOrTool,
    Validation,
    NetworkOrAuth,
    Unknown
}

public enum TelemetryFeatureAction
{
    CoverPrinted,
    CoverExportedPng,
    LegacyDxpImported,
    LegacyAxpImported,
    LegacyIniImported,
    UpdateCheckAvailable,
    UpdateInstallStarted,
    LanClusterPaired,
    DropBoxUsed
}

public sealed record TelemetryLaunchInfo(
    AppLaunchSource LaunchSource,
    string AppVersion,
    string OsVersion,
    string AppLocale,
    bool IsPortable);

public sealed record TelemetryOperationRecord(
    AppLaunchSource Surface,
    TelemetryOperation Operation,
    TelemetryOutcome Outcome,
    TelemetryMediaCategory MediaCategory = TelemetryMediaCategory.None,
    TelemetryFileSystem FileSystem = TelemetryFileSystem.None,
    TelemetryEncoder Encoder = TelemetryEncoder.None,
    int DurationSeconds = 0,
    bool IsVerifyEnabled = false,
    bool IsLanExecution = false,
    TelemetryErrorCategory ErrorCategory = TelemetryErrorCategory.None,
    TelemetryMediaType MediaType = TelemetryMediaType.None,
    TelemetryDriveManufacturer DriveManufacturer = TelemetryDriveManufacturer.None,
    TelemetryAudioMode AudioMode = TelemetryAudioMode.None,
    TelemetryFailureStage FailureStage = TelemetryFailureStage.None);

public interface ITelemetryService : IDisposable
{
    bool IsEnabled { get; }
    bool IsConfigured { get; }
    void TrackAppLaunched(TelemetryLaunchInfo info);
    void TrackOperationCompleted(TelemetryOperationRecord record);
    void TrackFeatureAction(TelemetryFeatureAction action, string appVersion);
    Task FlushAndShutdownAsync(TimeSpan timeout);
}
