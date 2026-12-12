using CDBurner10.Core.Burning;
using CDBurner10.Core.Dvd;

namespace CDBurner10.Core.BluRay;

/// <summary>Target writable Blu-ray disc capacity.</summary>
public enum BluRayDiscType
{
    /// <summary>Single-layer BD-R (25 GB / ~23,000 MiB usable).</summary>
    Bd25,

    /// <summary>Dual-layer BD-R DL (50 GB / ~46,000 MiB usable).</summary>
    Bd50,

    /// <summary>Single-layer rewritable BD-RE (25 GB / ~23,000 MiB usable).</summary>
    BdRe25
}

/// <summary>Target video standard when encoding non-compliant source streams for Blu-ray.</summary>
public enum BluRayVideoStandard
{
    /// <summary>1080p progressive (1920×1080 @ 23.976 / 24 / 25 / 30 fps).</summary>
    Progressive1080p,

    /// <summary>1080i interlaced / broadcast standard (1920×1080i).</summary>
    Interlaced1080i,

    /// <summary>720p progressive HD (1280×720p).</summary>
    Progressive720p
}

/// <summary>Configuration for authoring MP4/MKV sources to Video Blu-ray via tsMuxeR.</summary>
public sealed class BluRayAuthoringOptions
{
    public required IReadOnlyList<DvdSourceVideo> Sources { get; init; }
    public DriveModel? Drive { get; init; }
    public int WriteSpeedKBps { get; init; } = 0;
    public BluRayDiscType TargetDisc { get; init; } = BluRayDiscType.Bd25;
    public BluRayVideoStandard Standard { get; init; } = BluRayVideoStandard.Progressive1080p;
    public DvdAspectRatio AspectRatio { get; init; } = DvdAspectRatio.Auto;
    public DvdQualityPreset Quality { get; init; } = DvdQualityPreset.BestFit;
    public DvdAudioSelection AudioSelection { get; init; } = DvdAudioSelection.FirstTrack;
    public DvdSubtitleMode SubtitleMode { get; init; } = DvdSubtitleMode.None;
    public string VolumeName { get; init; } = "MY_BLURAY";
    public bool VerifyAfterBurn { get; init; } = true;
    public bool EjectAfterBurn { get; init; } = true;
}

/// <summary>Track entry returned by <c>tsMuxeR --json</c> for a source container or elementary stream.</summary>
public sealed record TsMuxerTrackInfo(
    int Id,
    string Kind,
    string Type,
    string Codec,
    string Info,
    string? Language,
    int DelayMs = 0);

/// <summary>Source file analysis returned by <c>tsMuxeR --json</c>.</summary>
public sealed record TsMuxerSourceInfo(
    string SourcePath,
    TimeSpan Duration,
    IReadOnlyList<TsMuxerTrackInfo> Tracks);

/// <summary>Title entry returned by <c>tsMuxeR --json</c> for a BDMV folder or ISO.</summary>
public sealed record TsMuxerDiscTitleInfo(
    int Number,
    string Playlist,
    TimeSpan Duration,
    int ChapterCount,
    IReadOnlyList<string> AudioLanguages,
    bool IsMain,
    int PictureLines);

/// <summary>Blu-ray disc/ISO summary returned by <c>tsMuxeR --json</c>.</summary>
public sealed record TsMuxerDiscInfo(
    string SourcePath,
    string DiscType,
    IReadOnlyList<TsMuxerDiscTitleInfo> Titles);

/// <summary>Input track specification serialized into a tsMuxeR <c>.meta</c> job.</summary>
public sealed record TsMuxerInputTrack(
    string Codec,
    string SourcePath,
    int? TrackId = null,
    string? Language = null,
    string? Fps = null,
    bool IsH264 = false,
    bool IsSubtitleText = false,
    int VideoWidth = 1920,
    int VideoHeight = 1080,
    int DelayMs = 0);

/// <summary>Global MUXOPT settings for a tsMuxeR Blu-ray mux job.</summary>
public sealed record TsMuxerBluRayMuxOptions
{
    public string VolumeLabel { get; init; } = "MY_BLURAY";
    public BluRayDiscType TargetDisc { get; init; } = BluRayDiscType.Bd25;
    public int AutoChaptersMinutes { get; init; } = 5;
    public int MplsOffset { get; init; } = 0;
    public int M2tsOffset { get; init; } = 0;
    public bool InsertBlankPlaylist { get; init; } = false;
    public bool EnforceDiscSizeLimit { get; init; } = true;
}
