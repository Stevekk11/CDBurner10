using System.Diagnostics;
using System.Globalization;
using CDBurner10.Core.Dvd;
using NAudio.Wave;

namespace CDBurner10.Core.Audio;

public sealed record AudioTagInfo(
    string Title,
    string Artist,
    string Album,
    string AlbumArtist,
    string Genre,
    int TrackNumber,
    TimeSpan Duration,
    int BitrateKbps,
    string Format,
    double? ReplayGainTrackDb,
    double? ReplayGainAlbumDb,
    string? EmbeddedCueSheet,
    double? ReplayGainTrackPeak = null,
    double? ReplayGainAlbumPeak = null);

public sealed record ReplayGainInfo(
    double? TrackGainDb,
    double? AlbumGainDb,
    double? TrackPeak,
    double? AlbumPeak);

public static class AudioTagReader
{
    public static AudioTagInfo Read(string filePath)
    {
        string fallbackTitle = Path.GetFileNameWithoutExtension(filePath);

        // Short-circuit .cda / MixedMode: tracks before TagLib, NAudio, or ffprobe.
        if (IsCdaOrMixedMode(filePath))
        {
            int cdaTrackNum = 0;
            string cdaTitle = fallbackTitle;
            if (PlaylistParser.IsCda(filePath))
            {
                CdAudioDevice.TryReadCdaTrackNumber(filePath, out cdaTrackNum);
                var cdTextTitle = CdAudioDevice.GetCdTextTrackTitle(filePath);
                if (!string.IsNullOrWhiteSpace(cdTextTitle))
                    cdaTitle = cdTextTitle;
            }
            return new AudioTagInfo(
                cdaTitle,
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                cdaTrackNum,
                TimeSpan.Zero,
                1411,
                "CD-DA",
                null,
                null,
                null);
        }

        string format = Path.GetExtension(filePath).TrimStart('.').ToUpperInvariant();

        string title = fallbackTitle;
        string artist = string.Empty;
        string album = string.Empty;
        string albumArtist = string.Empty;
        string genre = string.Empty;
        int trackNumber = 0;
        TimeSpan duration = TimeSpan.Zero;
        int bitrate = 0;
        double? rgTrack = null;
        double? rgAlbum = null;
        double? peakTrack = null;
        double? peakAlbum = null;
        string? embeddedCue = null;

        try
        {
            using var tfile = TagLib.File.Create(filePath);
            if (!string.IsNullOrWhiteSpace(tfile.Tag.Title)) title = tfile.Tag.Title.Trim();
            artist = tfile.Tag.FirstPerformer?.Trim() ?? string.Empty;
            album = tfile.Tag.Album?.Trim() ?? string.Empty;
            albumArtist = tfile.Tag.FirstAlbumArtist?.Trim() ?? string.Empty;
            genre = tfile.Tag.FirstGenre?.Trim() ?? string.Empty;
            trackNumber = (int)tfile.Tag.Track;
            duration = tfile.Properties.Duration;
            bitrate = tfile.Properties.AudioBitrate;

            var rg = ReadReplayGainFromTag(tfile);
            rgTrack = rg.TrackGainDb;
            rgAlbum = rg.AlbumGainDb;
            peakTrack = rg.TrackPeak;
            peakAlbum = rg.AlbumPeak;

            if (tfile.GetTag(TagLib.TagTypes.Xiph) is TagLib.Ogg.XiphComment xiph)
            {
                var cue = xiph.GetFirstField("CUESHEET");
                if (!string.IsNullOrWhiteSpace(cue)) embeddedCue = cue;
            }
        }
        catch
        {
            // Fallback to NAudio / ffprobe for duration if TagLib doesn't support the format
        }

        if (duration <= TimeSpan.Zero)
        {
            duration = GetDurationFallback(filePath);
        }

        return new AudioTagInfo(
            title,
            artist,
            album,
            albumArtist,
            genre,
            trackNumber,
            duration,
            bitrate,
            format,
            rgTrack,
            rgAlbum,
            embeddedCue,
            peakTrack,
            peakAlbum);
    }

    /// <summary>
    /// Lightweight ReplayGain reader that skips duration fallback (NAudio/ffprobe) and CD-Text IOCTLs.
    /// </summary>
    public static ReplayGainInfo ReadReplayGainInfo(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || IsCdaOrMixedMode(filePath) || !File.Exists(filePath))
            return new ReplayGainInfo(null, null, null, null);

        try
        {
            using var tfile = TagLib.File.Create(filePath);
            return ReadReplayGainFromTag(tfile);
        }
        catch
        {
            return new ReplayGainInfo(null, null, null, null);
        }
    }

    public static (double? TrackGainDb, double? AlbumGainDb) ReadReplayGain(string filePath)
    {
        var info = ReadReplayGainInfo(filePath);
        return (info.TrackGainDb, info.AlbumGainDb);
    }

    private static bool IsCdaOrMixedMode(string filePath) =>
        !string.IsNullOrWhiteSpace(filePath) &&
        (filePath.StartsWith("MixedMode:", StringComparison.OrdinalIgnoreCase) ||
         PlaylistParser.IsCda(filePath) ||
         Path.GetExtension(filePath).Equals(".cda", StringComparison.OrdinalIgnoreCase));

    private static ReplayGainInfo ReadReplayGainFromTag(TagLib.File tfile)
    {
        double? rgTrack = ValidateGainDb(tfile.Tag.ReplayGainTrackGain);
        double? rgAlbum = ValidateGainDb(tfile.Tag.ReplayGainAlbumGain);
        double? peakTrack = ValidatePeak(tfile.Tag.ReplayGainTrackPeak);
        double? peakAlbum = ValidatePeak(tfile.Tag.ReplayGainAlbumPeak);

        if (tfile.GetTag(TagLib.TagTypes.Xiph) is TagLib.Ogg.XiphComment xiph)
        {
            rgTrack ??= ParseReplayGainDb(xiph.GetFirstField("REPLAYGAIN_TRACK_GAIN"));
            rgAlbum ??= ParseReplayGainDb(xiph.GetFirstField("REPLAYGAIN_ALBUM_GAIN"));
            peakTrack ??= ParseReplayGainPeak(xiph.GetFirstField("REPLAYGAIN_TRACK_PEAK"));
            peakAlbum ??= ParseReplayGainPeak(xiph.GetFirstField("REPLAYGAIN_ALBUM_PEAK"));
        }
        if (tfile.GetTag(TagLib.TagTypes.Ape) is TagLib.Ape.Tag ape)
        {
            rgTrack ??= ParseReplayGainDb(ape.GetItem("REPLAYGAIN_TRACK_GAIN")?.ToString());
            rgAlbum ??= ParseReplayGainDb(ape.GetItem("REPLAYGAIN_ALBUM_GAIN")?.ToString());
            peakTrack ??= ParseReplayGainPeak(ape.GetItem("REPLAYGAIN_TRACK_PEAK")?.ToString());
            peakAlbum ??= ParseReplayGainPeak(ape.GetItem("REPLAYGAIN_ALBUM_PEAK")?.ToString());
        }

        return new ReplayGainInfo(rgTrack, rgAlbum, peakTrack, peakAlbum);
    }

    private static TimeSpan GetDurationFallback(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return TimeSpan.Zero;

        // 1. Try NAudio (handles WAV, MP3, WMA, M4A, AAC, AIFF via Windows Media Foundation)
        try
        {
            using var reader = new AudioFileReader(filePath);
            if (reader.TotalTime > TimeSpan.Zero)
                return reader.TotalTime;
        }
        catch
        {
            // Fall through to ffprobe
        }

        // 2. Try ffprobe (handles Opus, APE, WavPack, MPC, OGG, FLAC, etc.)
        Process? process = null;
        try
        {
            string? ffprobe = DvdVideoConverter.FindFfprobe();
            if (string.IsNullOrWhiteSpace(ffprobe)) return TimeSpan.Zero;

            var psi = new ProcessStartInfo
            {
                FileName = ffprobe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            // Note: ffprobe does not support ffmpeg's -nostdin flag; closing redirected stdin prevents any stdin wait.
            psi.ArgumentList.Add("-v");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-show_entries");
            psi.ArgumentList.Add("format=duration");
            psi.ArgumentList.Add("-of");
            psi.ArgumentList.Add("default=noprint_wrappers=1:nokey=1");
            psi.ArgumentList.Add(filePath);

            process = Process.Start(psi);
            if (process is null) return TimeSpan.Zero;
            try { process.StandardInput.Close(); } catch { }

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(3000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                try { process.WaitForExit(1000); } catch { }
                try { Task.WaitAll([stdoutTask, stderrTask], TimeSpan.FromSeconds(1)); } catch { }
                return TimeSpan.Zero;
            }

            string output = string.Empty;
            try
            {
                if (stdoutTask.Wait(TimeSpan.FromSeconds(1)))
                    output = stdoutTask.Result.Trim();
            }
            catch { }
            try { stderrTask.Wait(TimeSpan.FromSeconds(1)); } catch { }

            if (process.ExitCode == 0 &&
                double.TryParse(output, NumberStyles.Float, CultureInfo.InvariantCulture, out double secs) &&
                double.IsFinite(secs) &&
                secs > 0 &&
                secs < TimeSpan.MaxValue.TotalSeconds)
            {
                return TimeSpan.FromSeconds(secs);
            }
        }
        catch
        {
            // Ignore probe failures
        }
        finally
        {
            if (process is not null)
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
                catch { }
                process.Dispose();
            }
        }

        return TimeSpan.Zero;
    }

    internal static double? ValidateGainDb(double value) =>
        double.IsFinite(value) ? value : null;

    internal static double? ValidatePeak(double value) =>
        double.IsFinite(value) && value > 0.0 ? value : null;

    internal static double? ParseReplayGainDb(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var cleaned = raw.Trim().Replace("dB", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
        return double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out double val) &&
               double.IsFinite(val)
            ? val
            : null;
    }

    internal static double? ParseReplayGainPeak(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var cleaned = raw.Trim();
        return double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out double val) &&
               double.IsFinite(val) &&
               val > 0.0
            ? val
            : null;
    }
}
