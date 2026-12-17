using System.ComponentModel;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Dvd;
using CDBurner10.Core.Lan;

namespace CDBurner10.Core.Telemetry;

public static class TelemetryMappers
{
    public static string ToSnakeCase(AppLaunchSource source) => source switch
    {
        AppLaunchSource.Gui => "gui",
        AppLaunchSource.Cli => "cli",
        _ => "gui"
    };

    public static string ToSnakeCase(TelemetryOperation operation) => operation switch
    {
        TelemetryOperation.BurnData => "burn_data",
        TelemetryOperation.SaveDataIso => "save_data_iso",
        TelemetryOperation.DiscSpanning => "disc_spanning",
        TelemetryOperation.BurnAudio => "burn_audio",
        TelemetryOperation.RipAudio => "rip_audio",
        TelemetryOperation.SplitCue => "split_cue",
        TelemetryOperation.BurnIso => "burn_iso",
        TelemetryOperation.ConvertImageToIso => "convert_image_to_iso",
        TelemetryOperation.GrabDiscImage => "grab_disc_image",
        TelemetryOperation.CopyDisc => "copy_disc",
        TelemetryOperation.BurnVideoDvd => "burn_video_dvd",
        TelemetryOperation.AuthorVideoDvd => "author_video_dvd",
        TelemetryOperation.BurnBluRay => "burn_blu_ray",
        TelemetryOperation.AuthorBluRay => "author_blu_ray",
        TelemetryOperation.DvdToMp4 => "dvd_to_mp4",
        TelemetryOperation.CopyMovies => "copy_movies",
        TelemetryOperation.FinalizeDvd => "finalize_dvd",
        TelemetryOperation.EraseDisc => "erase_disc",
        TelemetryOperation.LanBatch => "lan_batch",
        _ => "unknown"
    };

    public static string ToSnakeCase(TelemetryOutcome outcome) => outcome switch
    {
        TelemetryOutcome.Succeeded => "succeeded",
        TelemetryOutcome.Cancelled => "cancelled",
        TelemetryOutcome.Failed => "failed",
        _ => "failed"
    };

    public static string ToSnakeCase(TelemetryMediaCategory category) => category switch
    {
        TelemetryMediaCategory.None => "none",
        TelemetryMediaCategory.Cd => "cd",
        TelemetryMediaCategory.Dvd => "dvd",
        TelemetryMediaCategory.BluRay => "blu_ray",
        TelemetryMediaCategory.ImageFile => "image_file",
        _ => "none"
    };

    public static string ToSnakeCase(TelemetryFileSystem fileSystem) => fileSystem switch
    {
        TelemetryFileSystem.None => "none",
        TelemetryFileSystem.Iso9660Joliet => "iso9660_joliet",
        TelemetryFileSystem.Udf => "udf",
        TelemetryFileSystem.AudioCd => "audio_cd",
        TelemetryFileSystem.VideoDvd => "video_dvd",
        TelemetryFileSystem.BluRayBdmv => "blu_ray_bdmv",
        TelemetryFileSystem.Mp4 => "mp4",
        _ => "none"
    };

    public static string ToSnakeCase(TelemetryEncoder encoder) => encoder switch
    {
        TelemetryEncoder.None => "none",
        TelemetryEncoder.Nvenc => "nvenc",
        TelemetryEncoder.Qsv => "qsv",
        TelemetryEncoder.Amf => "amf",
        TelemetryEncoder.MediaFoundation => "media_foundation",
        TelemetryEncoder.CpuLibx264 => "cpu_libx264",
        TelemetryEncoder.Mpeg2 => "mpeg2",
        _ => "none"
    };

    public static string ToSnakeCase(TelemetryErrorCategory category) => category switch
    {
        TelemetryErrorCategory.None => "none",
        TelemetryErrorCategory.Cancelled => "cancelled",
        TelemetryErrorCategory.IoOrMedia => "io_or_media",
        TelemetryErrorCategory.EncodingOrTool => "encoding_or_tool",
        TelemetryErrorCategory.Validation => "validation",
        TelemetryErrorCategory.NetworkOrAuth => "network_or_auth",
        TelemetryErrorCategory.Unknown => "unknown",
        _ => "unknown"
    };

    public static string ToSnakeCase(TelemetryFeatureAction action) => action switch
    {
        TelemetryFeatureAction.CoverPrinted => "cover_printed",
        TelemetryFeatureAction.CoverExportedPng => "cover_exported_png",
        TelemetryFeatureAction.LegacyDxpImported => "legacy_dxp_imported",
        TelemetryFeatureAction.LegacyAxpImported => "legacy_axp_imported",
        TelemetryFeatureAction.LegacyIniImported => "legacy_ini_imported",
        TelemetryFeatureAction.UpdateCheckAvailable => "update_check_available",
        TelemetryFeatureAction.UpdateInstallStarted => "update_install_started",
        TelemetryFeatureAction.LanClusterPaired => "lan_cluster_paired",
        TelemetryFeatureAction.DropBoxUsed => "drop_box_used",
        _ => "unknown"
    };

    public static TelemetryMediaCategory MapMediaCategory(OpticalDiscType discType)
    {
        if (discType == OpticalDiscType.None)
        {
            return TelemetryMediaCategory.None;
        }

        if ((discType & (OpticalDiscType.BdRom | OpticalDiscType.BdR | OpticalDiscType.BdRDl | OpticalDiscType.BdRe)) != 0)
        {
            return TelemetryMediaCategory.BluRay;
        }

        if ((discType & (OpticalDiscType.CdRom | OpticalDiscType.CdR | OpticalDiscType.CdRw)) != 0)
        {
            return TelemetryMediaCategory.Cd;
        }

        return TelemetryMediaCategory.Dvd;
    }

    public static TelemetryFileSystem MapFileSystem(DataFileSystem fileSystem) => fileSystem switch
    {
        DataFileSystem.IsoJoliet => TelemetryFileSystem.Iso9660Joliet,
        DataFileSystem.Udf => TelemetryFileSystem.Udf,
        _ => TelemetryFileSystem.None
    };

    public static TelemetryEncoder MapEncoder(DvdVideoEncoder encoder, string? resolvedCodecName = null)
    {
        if (!string.IsNullOrWhiteSpace(resolvedCodecName))
        {
            var normalized = resolvedCodecName.Trim().ToLowerInvariant();
            if (normalized.Contains("nvenc", StringComparison.Ordinal)) return TelemetryEncoder.Nvenc;
            if (normalized.Contains("qsv", StringComparison.Ordinal)) return TelemetryEncoder.Qsv;
            if (normalized.Contains("amf", StringComparison.Ordinal)) return TelemetryEncoder.Amf;
            if (normalized.Contains("mf", StringComparison.Ordinal) ||
                normalized.Contains("mediafoundation", StringComparison.Ordinal))
                return TelemetryEncoder.MediaFoundation;
            if (normalized.Contains("mpeg2", StringComparison.Ordinal)) return TelemetryEncoder.Mpeg2;
            if (normalized.Contains("264", StringComparison.Ordinal)) return TelemetryEncoder.CpuLibx264;
        }

        return encoder == DvdVideoEncoder.Software
            ? TelemetryEncoder.CpuLibx264
            : TelemetryEncoder.None;
    }

    public static TelemetryErrorCategory MapExceptionToErrorCategory(Exception? exception)
    {
        if (exception is null)
        {
            return TelemetryErrorCategory.None;
        }

        if (exception is AggregateException agg)
        {
            var flat = agg.Flatten();
            if (flat.InnerExceptions.Count > 0)
            {
                exception = flat.InnerExceptions[0];
            }
        }

        return exception switch
        {
            OperationCanceledException => TelemetryErrorCategory.Cancelled,
            FileTooBigException or FileNameTooLongException or ArgumentException or FormatException or InvalidDataException or NotSupportedException => TelemetryErrorCategory.Validation,
            LanSecurityException or LanCertificateMismatchException or HttpRequestException or SocketException or AuthenticationException => TelemetryErrorCategory.NetworkOrAuth,
            COMException or IOException or UnauthorizedAccessException => TelemetryErrorCategory.IoOrMedia,
            Win32Exception or InvalidOperationException => TelemetryErrorCategory.EncodingOrTool,
            _ => TelemetryErrorCategory.Unknown
        };
    }

    public static string GetSafeOsVersion()
    {
        var v = Environment.OSVersion.Version;
        return $"{v.Major}.{v.Minor}.{v.Build}";
    }

    public static string NormalizeAppVersion(string? appVersion)
    {
        if (string.IsNullOrWhiteSpace(appVersion))
        {
            return "unknown";
        }

        var trimmed = appVersion.Trim();
        int plusIdx = trimmed.IndexOf('+');
        if (plusIdx > 0)
        {
            trimmed = trimmed[..plusIdx];
        }

        return trimmed.Length > 32 ? trimmed[..32] : trimmed;
    }

    public static string NormalizeVersionString(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return "unknown";
        }

        var trimmed = version.Trim();
        return trimmed.Length > 32 ? trimmed[..32] : trimmed;
    }

    public static string NormalizeLocale(string? locale)
    {
        var candidate = string.IsNullOrWhiteSpace(locale)
            ? CultureInfo.CurrentUICulture.Name
            : locale.Trim();

        if (string.IsNullOrWhiteSpace(candidate))
        {
            return "en";
        }

        return candidate.Length > 16 ? candidate[..16] : candidate;
    }
}
