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
        TelemetryOperation.EditIso => "edit_iso",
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

    public static string ToSnakeCase(TelemetryMediaType mediaType) => mediaType switch
    {
        TelemetryMediaType.None => "none",
        TelemetryMediaType.CdRom => "cd_rom",
        TelemetryMediaType.CdR => "cd_r",
        TelemetryMediaType.CdRw => "cd_rw",
        TelemetryMediaType.DvdRom => "dvd_rom",
        TelemetryMediaType.DvdR => "dvd_r",
        TelemetryMediaType.DvdRw => "dvd_rw",
        TelemetryMediaType.DvdRDl => "dvd_r_dl",
        TelemetryMediaType.DvdPlusR => "dvd_plus_r",
        TelemetryMediaType.DvdPlusRw => "dvd_plus_rw",
        TelemetryMediaType.DvdPlusRDl => "dvd_plus_r_dl",
        TelemetryMediaType.DvdRam => "dvd_ram",
        TelemetryMediaType.BdRom => "bd_rom",
        TelemetryMediaType.BdR => "bd_r",
        TelemetryMediaType.BdRDl => "bd_r_dl",
        TelemetryMediaType.BdRe => "bd_re",
        TelemetryMediaType.HdDvdRom => "hd_dvd_rom",
        TelemetryMediaType.HdDvdR => "hd_dvd_r",
        TelemetryMediaType.HdDvdRDl => "hd_dvd_r_dl",
        TelemetryMediaType.HdDvdRw => "hd_dvd_rw",
        _ => "none"
    };

    public static string ToSnakeCase(TelemetryDriveManufacturer manufacturer) => manufacturer switch
    {
        TelemetryDriveManufacturer.None => "none",
        TelemetryDriveManufacturer.Asus => "asus",
        TelemetryDriveManufacturer.HitachiLg => "hitachi_lg",
        TelemetryDriveManufacturer.Panasonic => "panasonic",
        TelemetryDriveManufacturer.Pioneer => "pioneer",
        TelemetryDriveManufacturer.LiteOn => "lite_on",
        TelemetryDriveManufacturer.ToshibaSamsung => "toshiba_samsung",
        TelemetryDriveManufacturer.PhilipsLiteOn => "philips_lite_on",
        TelemetryDriveManufacturer.SonyOptiarc => "sony_optiarc",
        TelemetryDriveManufacturer.Sony => "sony",
        TelemetryDriveManufacturer.Nec => "nec",
        TelemetryDriveManufacturer.Plextor => "plextor",
        TelemetryDriveManufacturer.Teac => "teac",
        TelemetryDriveManufacturer.Samsung => "samsung",
        TelemetryDriveManufacturer.Toshiba => "toshiba",
        TelemetryDriveManufacturer.Philips => "philips",
        TelemetryDriveManufacturer.Hp => "hp",
        TelemetryDriveManufacturer.Dell => "dell",
        TelemetryDriveManufacturer.Lenovo => "lenovo",
        TelemetryDriveManufacturer.Apple => "apple",
        TelemetryDriveManufacturer.Benq => "benq",
        TelemetryDriveManufacturer.Buffalo => "buffalo",
        TelemetryDriveManufacturer.Verbatim => "verbatim",
        TelemetryDriveManufacturer.Aopen => "aopen",
        TelemetryDriveManufacturer.Ricoh => "ricoh",
        TelemetryDriveManufacturer.Yamaha => "yamaha",
        TelemetryDriveManufacturer.Mitsumi => "mitsumi",
        TelemetryDriveManufacturer.Memorex => "memorex",
        TelemetryDriveManufacturer.Msi => "msi",
        TelemetryDriveManufacturer.Virtual => "virtual",
        TelemetryDriveManufacturer.Other => "other",
        _ => "other"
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

    public static string ToSnakeCase(TelemetryAudioMode audioMode) => audioMode switch
    {
        TelemetryAudioMode.None => "none",
        TelemetryAudioMode.Tao => "tao",
        TelemetryAudioMode.Dao => "dao",
        TelemetryAudioMode.CustomGaps => "custom_gaps",
        TelemetryAudioMode.Crossfade => "crossfade",
        _ => "none"
    };

    public static string ToSnakeCase(TelemetryFailureStage stage) => stage switch
    {
        TelemetryFailureStage.None => "none",
        TelemetryFailureStage.Prepare => "prepare",
        TelemetryFailureStage.Dao => "dao",
        TelemetryFailureStage.DaoFallbackTao => "dao_fallback_tao",
        TelemetryFailureStage.Tao => "tao",
        TelemetryFailureStage.CloseSession => "close_session",
        _ => "none"
    };

    public static TelemetryAudioMode MapAudioMode(AudioGapMode mode) => mode switch
    {
        AudioGapMode.TaoPause => TelemetryAudioMode.Tao,
        AudioGapMode.DaoGapless => TelemetryAudioMode.Dao,
        AudioGapMode.CustomGaps => TelemetryAudioMode.CustomGaps,
        AudioGapMode.Crossfade => TelemetryAudioMode.Crossfade,
        _ => TelemetryAudioMode.None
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

    public static TelemetryMediaType MapMediaType(OpticalDiscType discType)
    {
        if (discType == OpticalDiscType.None)
            return TelemetryMediaType.None;

        if ((discType & OpticalDiscType.BdRe) != 0) return TelemetryMediaType.BdRe;
        if ((discType & OpticalDiscType.BdRDl) != 0) return TelemetryMediaType.BdRDl;
        if ((discType & OpticalDiscType.BdR) != 0) return TelemetryMediaType.BdR;
        if ((discType & OpticalDiscType.BdRom) != 0) return TelemetryMediaType.BdRom;
        if ((discType & OpticalDiscType.HdDvdRw) != 0) return TelemetryMediaType.HdDvdRw;
        if ((discType & OpticalDiscType.HdDvdRDl) != 0) return TelemetryMediaType.HdDvdRDl;
        if ((discType & OpticalDiscType.HdDvdR) != 0) return TelemetryMediaType.HdDvdR;
        if ((discType & OpticalDiscType.HdDvdRom) != 0) return TelemetryMediaType.HdDvdRom;
        if ((discType & OpticalDiscType.DvdRam) != 0) return TelemetryMediaType.DvdRam;
        if ((discType & OpticalDiscType.DvdPlusRDl) != 0) return TelemetryMediaType.DvdPlusRDl;
        if ((discType & OpticalDiscType.DvdPlusRw) != 0) return TelemetryMediaType.DvdPlusRw;
        if ((discType & OpticalDiscType.DvdPlusR) != 0) return TelemetryMediaType.DvdPlusR;
        if ((discType & OpticalDiscType.DvdRDl) != 0) return TelemetryMediaType.DvdRDl;
        if ((discType & OpticalDiscType.DvdRw) != 0) return TelemetryMediaType.DvdRw;
        if ((discType & OpticalDiscType.DvdR) != 0) return TelemetryMediaType.DvdR;
        if ((discType & OpticalDiscType.DvdRom) != 0) return TelemetryMediaType.DvdRom;
        if ((discType & OpticalDiscType.CdRw) != 0) return TelemetryMediaType.CdRw;
        if ((discType & OpticalDiscType.CdR) != 0) return TelemetryMediaType.CdR;
        if ((discType & OpticalDiscType.CdRom) != 0) return TelemetryMediaType.CdRom;

        return TelemetryMediaType.None;
    }

    /// <summary>
    /// Maps a SCSI optical drive VendorId (and optionally ProductId when VendorId is generic like "ATAPI")
    /// to a strictly allowlisted manufacturer enum. Never emits raw model numbers, firmware, or serials.
    /// </summary>
    public static TelemetryDriveManufacturer MapDriveManufacturer(string? vendor, string? product = null)
    {
        bool hasVendor = !string.IsNullOrWhiteSpace(vendor);
        bool hasProduct = !string.IsNullOrWhiteSpace(product);
        if (!hasVendor && !hasProduct)
            return TelemetryDriveManufacturer.None;

        if (hasVendor)
        {
            var matched = MatchManufacturerToken(vendor!.Trim());
            if (matched != TelemetryDriveManufacturer.Other)
                return matched;
        }

        if (hasProduct)
        {
            var matched = MatchManufacturerFromProduct(product!.Trim());
            if (matched != TelemetryDriveManufacturer.Other)
                return matched;
        }

        return TelemetryDriveManufacturer.Other;
    }

    private static TelemetryDriveManufacturer MatchManufacturerToken(string raw)
    {
        var upper = raw.ToUpperInvariant();

        if (upper.Contains("HL-DT-ST", StringComparison.Ordinal) ||
            upper.Contains("HLDTST", StringComparison.Ordinal) ||
            upper.Contains("HITACHI-LG", StringComparison.Ordinal) ||
            upper.Contains("HITACHI", StringComparison.Ordinal) ||
            upper == "LG" || upper.StartsWith("LG ", StringComparison.Ordinal) || upper.StartsWith("LG-", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.HitachiLg;

        if (upper.Contains("ASUS", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Asus;

        if (upper.Contains("MATSHITA", StringComparison.Ordinal) ||
            upper.Contains("MATSUSHITA", StringComparison.Ordinal) ||
            upper.Contains("PANASONIC", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Panasonic;

        if (upper.Contains("PIONEER", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Pioneer;

        if (upper.Contains("TSST", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.ToshibaSamsung;

        if (upper.Contains("PLDS", StringComparison.Ordinal) ||
            upper.Contains("PBDS", StringComparison.Ordinal) ||
            upper.Contains("PHILIPS & LITE-ON", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.PhilipsLiteOn;

        if (upper.Contains("LITE-ON", StringComparison.Ordinal) ||
            upper.Contains("LITEON", StringComparison.Ordinal) ||
            upper.Contains("SLIMTYPE", StringComparison.Ordinal) ||
            upper.Contains("JLMS", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.LiteOn;

        if (upper.Contains("OPTIARC", StringComparison.Ordinal) ||
            (upper.Contains("SONY", StringComparison.Ordinal) && upper.Contains("NEC", StringComparison.Ordinal)))
            return TelemetryDriveManufacturer.SonyOptiarc;

        if (upper.Contains("SONY", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Sony;

        if (upper == "NEC" || upper.StartsWith("NEC ", StringComparison.Ordinal) || upper.StartsWith("NEC_", StringComparison.Ordinal) || upper.Contains("_NEC", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Nec;

        if (upper.Contains("PLEXTOR", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Plextor;

        if (upper.Contains("TEAC", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Teac;

        if (upper.Contains("SAMSUNG", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Samsung;

        if (upper.Contains("TOSHIBA", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Toshiba;

        if (upper.Contains("PHILIPS", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Philips;

        if (upper == "HP" || upper.StartsWith("HP ", StringComparison.Ordinal) || upper.StartsWith("HP-", StringComparison.Ordinal) || upper.Contains("HEWLETT", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Hp;

        if (upper.Contains("DELL", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Dell;

        if (upper.Contains("LENOVO", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Lenovo;

        if (upper.Contains("APPLE", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Apple;

        if (upper.Contains("BENQ", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Benq;

        if (upper.Contains("BUFFALO", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Buffalo;

        if (upper.Contains("VERBATIM", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Verbatim;

        if (upper.Contains("AOPEN", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Aopen;

        if (upper.Contains("RICOH", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Ricoh;

        if (upper.Contains("YAMAHA", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Yamaha;

        if (upper.Contains("MITSUMI", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Mitsumi;

        if (upper.Contains("MEMOREX", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Memorex;

        if (upper == "MSI" || upper.StartsWith("MSI ", StringComparison.Ordinal) || upper.StartsWith("MSI-", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Msi;

        if (upper.Contains("MSFT", StringComparison.Ordinal) ||
            upper.Contains("MICROSOFT", StringComparison.Ordinal) ||
            upper.Contains("VIRTUAL", StringComparison.Ordinal) ||
            upper.Contains("ELBY", StringComparison.Ordinal) ||
            upper.Contains("DTSOFT", StringComparison.Ordinal) ||
            upper.Contains("MAGICISO", StringComparison.Ordinal) ||
            upper.Contains("POWERISO", StringComparison.Ordinal) ||
            upper.Contains("VBOX", StringComparison.Ordinal) ||
            upper.Contains("VMWARE", StringComparison.Ordinal) ||
            upper.Contains("QEMU", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Virtual;

        return TelemetryDriveManufacturer.Other;
    }

    private static TelemetryDriveManufacturer MatchManufacturerFromProduct(string product)
    {
        var direct = MatchManufacturerToken(product);
        if (direct != TelemetryDriveManufacturer.Other)
            return direct;

        var upper = product.ToUpperInvariant();
        if (upper.Contains("IHAS", StringComparison.Ordinal) ||
            upper.Contains("IHBS", StringComparison.Ordinal) ||
            upper.Contains("IHES", StringComparison.Ordinal) ||
            upper.Contains("DH-", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.LiteOn;

        if (upper.StartsWith("DRW-", StringComparison.Ordinal) ||
            upper.StartsWith("BW-", StringComparison.Ordinal) ||
            upper.StartsWith("BC-", StringComparison.Ordinal) ||
            upper.StartsWith("SDRW-", StringComparison.Ordinal) ||
            upper.StartsWith("SBW-", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Asus;

        if (upper.StartsWith("BDR-", StringComparison.Ordinal) ||
            upper.StartsWith("DVR-", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Pioneer;

        if (upper.StartsWith("UJ-", StringComparison.Ordinal) ||
            upper.StartsWith("UJDA", StringComparison.Ordinal) ||
            upper.StartsWith("UJ8", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.Panasonic;

        if (upper.Contains("WH16", StringComparison.Ordinal) ||
            upper.Contains("BH16", StringComparison.Ordinal) ||
            upper.Contains("GH24", StringComparison.Ordinal) ||
            upper.Contains("GSA-", StringComparison.Ordinal) ||
            upper.Contains("BP50", StringComparison.Ordinal) ||
            upper.Contains("BP60", StringComparison.Ordinal) ||
            upper.Contains("GP65", StringComparison.Ordinal))
            return TelemetryDriveManufacturer.HitachiLg;

        return TelemetryDriveManufacturer.Other;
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
            FileNotFoundException or DirectoryNotFoundException => TelemetryErrorCategory.Validation,
            FileTooBigException or FileNameTooLongException or ArgumentException or FormatException or InvalidDataException or NotSupportedException => TelemetryErrorCategory.Validation,
            LanSecurityException or LanCertificateMismatchException or HttpRequestException or SocketException or AuthenticationException => TelemetryErrorCategory.NetworkOrAuth,
            COMException or IOException or UnauthorizedAccessException => TelemetryErrorCategory.IoOrMedia,
            InvalidOperationException inv => ClassifyInvalidOperation(inv),
            Win32Exception => TelemetryErrorCategory.EncodingOrTool,
            _ => TelemetryErrorCategory.Unknown
        };
    }

    private static TelemetryErrorCategory ClassifyInvalidOperation(InvalidOperationException exception)
    {
        string msg = exception.Message;
        if (string.IsNullOrWhiteSpace(msg))
            return TelemetryErrorCategory.EncodingOrTool;

        if (msg.Contains("no audio tracks", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("no writable", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("is not a cd", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("finalized or not writable", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("does not support audio cd burning", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("does not support image burning", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("audio cds support at most", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("exceeds the red book maximum", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("exceeds the inserted disc capacity", StringComparison.OrdinalIgnoreCase))
        {
            return TelemetryErrorCategory.Validation;
        }

        return TelemetryErrorCategory.EncodingOrTool;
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
