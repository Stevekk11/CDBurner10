using CDBurner10.Core.Dvd;

namespace CDBurner10.Core.BluRay;

/// <summary>
/// Evaluates stream compatibility with Blu-ray Video specifications, calculates target
/// disc capacities/bitrates, and estimates BDMV payload sizes.
/// </summary>
public static class BluRayMediaProber
{
    /// <summary>Usable payload capacity of a 25 GB single-layer BD-R / BD-RE (~23,000 MiB).</summary>
    public const long Bd25UsableBytes = 23_000L * 1024 * 1024;

    /// <summary>Usable payload capacity of a 50 GB dual-layer BD-R DL (~46,000 MiB).</summary>
    public const long Bd50UsableBytes = 46_000L * 1024 * 1024;

    public const int MinVideoBitrateKbps = 4000;
    public const int MaxVideoBitrateKbps = 28000;
    public const int DefaultAc3AudioBitrateKbps = 448;
    private const double MuxOverheadFactor = 1.07;

    public static long GetUsableDiscBytes(BluRayDiscType discType) => discType switch
    {
        BluRayDiscType.Bd50 => Bd50UsableBytes,
        _ => Bd25UsableBytes
    };

    public static string GetCapacityLabel(BluRayDiscType discType) => discType switch
    {
        BluRayDiscType.Bd50 => "50 GB",
        _ => "25 GB"
    };

    public static int CalculateVideoBitrateKbps(
        TimeSpan totalDuration,
        BluRayDiscType targetDisc,
        DvdQualityPreset quality,
        int audioStreams = 1)
    {
        int preset = quality switch
        {
            DvdQualityPreset.High => 24000,
            DvdQualityPreset.Medium => 16000,
            DvdQualityPreset.Low => 8500,
            _ => MaxVideoBitrateKbps
        };

        double seconds = Math.Max(1.0, totalDuration.TotalSeconds);
        long usableBytes = GetUsableDiscBytes(targetDisc);
        double usableBits = usableBytes * 8.0 / MuxOverheadFactor;
        double audioBits = Math.Max(1, audioStreams) * (DefaultAc3AudioBitrateKbps * 1000.0) * seconds;
        int fitKbps = (int)Math.Floor((usableBits - audioBits) / (seconds * 1000.0));

        int maxAllowed = quality == DvdQualityPreset.BestFit ? MaxVideoBitrateKbps : preset;
        return Math.Clamp(Math.Min(fitKbps, maxAllowed), MinVideoBitrateKbps, MaxVideoBitrateKbps);
    }

    public static long EstimateDiscBytes(
        TimeSpan totalDuration,
        int videoBitrateKbps,
        int audioBitrateKbps = DefaultAc3AudioBitrateKbps)
    {
        double seconds = Math.Max(1.0, totalDuration.TotalSeconds);
        double bits = (videoBitrateKbps + Math.Max(0, audioBitrateKbps)) * 1000.0 * seconds * MuxOverheadFactor;
        return (long)Math.Ceiling(bits / 8.0);
    }

    public static bool IsBluRayNativeVideoCodec(string? tsMuxerCodec) =>
        tsMuxerCodec is "V_MPEG4/ISO/AVC" or "V_MPEG-2" or "V_MS/VFW/WVC1";

    public static bool IsBluRayNativeAudioCodec(string? tsMuxerCodec) =>
        tsMuxerCodec is "A_AC3" or "A_DTS" or "A_MLP" or "A_LPCM";

    public static bool IsStandardBluRayResolution(int width, int height) =>
        (width, height) is
            (1920, 1080) or
            (1440, 1080) or
            (1280, 720) or
            (720, 576) or
            (720, 480);

    public static bool CanMuxVideoDirectly(
        TsMuxerTrackInfo? videoTrack,
        DvdMediaInfo mediaInfo,
        BluRayAuthoringOptions options)
    {
        if (videoTrack is null || !IsBluRayNativeVideoCodec(videoTrack.Codec))
            return false;

        if (!IsStandardBluRayResolution(mediaInfo.Width, mediaInfo.Height))
            return false;

        if (options.AspectRatio != DvdAspectRatio.Auto)
            return false;

        if (options.Quality == DvdQualityPreset.BestFit)
            return true;

        return options.Standard switch
        {
            BluRayVideoStandard.Progressive720p => mediaInfo.Width == 1280 && mediaInfo.Height == 720,
            BluRayVideoStandard.Interlaced1080i => false,
            _ => mediaInfo.Width == 1920 && mediaInfo.Height == 1080
        };
    }

    public static bool NeedsAudioTranscode(TsMuxerSourceInfo sourceInfo, DvdAudioSelection selection)
    {
        var audioTracks = sourceInfo.Tracks
            .Where(t => string.Equals(t.Kind, "audio", StringComparison.OrdinalIgnoreCase))
            .Take(selection == DvdAudioSelection.AllTracks ? 8 : 1)
            .ToList();

        return audioTracks.Any(t => !IsBluRayNativeAudioCodec(t.Codec));
    }

    public static (int Width, int Height, bool Interlaced) GetTargetDimensions(BluRayVideoStandard standard) =>
        standard switch
        {
            BluRayVideoStandard.Progressive720p => (1280, 720, false),
            BluRayVideoStandard.Interlaced1080i => (1920, 1080, true),
            _ => (1920, 1080, false)
        };
}
