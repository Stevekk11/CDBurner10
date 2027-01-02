using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Xml;
using CDBurner10.Core.Audio;
using CDBurner10.Core.Audio.Cue;
using CDBurner10.Core.Settings;
using CDBurner10.Core.Utilities;

namespace CDBurner10.Core.Burning;

public sealed class AudioTrackItem
{
    public string FileName { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public string AlbumArtist { get; set; } = string.Empty;
    public string Genre { get; set; } = string.Empty;
    public int TrackNumber { get; set; }
    public TimeSpan Duration { get; set; }
    public int BitrateKbps { get; set; }
    public string Format { get; set; } = string.Empty;
    public string CDTextTitle { get; set; } = string.Empty;
    public string CDTextArtist { get; set; } = string.Empty;
    public TimeSpan PreGap { get; set; } = TimeSpan.Zero;
    public TimeSpan PostGap { get; set; } = TimeSpan.Zero;
    public double? ReplayGainTrackDb { get; set; }
    public double? ReplayGainAlbumDb { get; set; }
    public bool IsCda => PlaylistParser.IsCda(FileName);

    public AudioTrackItem() { }

    public static AudioTrackItem FromFile(string filePath, bool autoPopulateCdText = true)
    {
        if (!File.Exists(filePath) && !filePath.StartsWith("MixedMode:", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException($"Audio file not found: '{filePath}'", filePath);

        var tag = AudioTagReader.Read(filePath);
        var item = new AudioTrackItem
        {
            FileName = filePath,
            Title = tag.Title,
            Artist = tag.Artist,
            Album = tag.Album,
            AlbumArtist = tag.AlbumArtist,
            Genre = tag.Genre,
            TrackNumber = tag.TrackNumber,
            Duration = tag.Duration,
            BitrateKbps = tag.BitrateKbps,
            Format = tag.Format,
            ReplayGainTrackDb = tag.ReplayGainTrackDb,
            ReplayGainAlbumDb = tag.ReplayGainAlbumDb
        };

        if (autoPopulateCdText)
        {
            item.CDTextTitle = StripToCdTextSize(tag.Title);
            item.CDTextArtist = StripToCdTextSize(tag.Artist);
        }

        return item;
    }

    public static string StripToCdTextSize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var trimmed = text.Trim();
        return trimmed.Length > 32 ? trimmed[..32] : trimmed;
    }
}

public sealed class AudioCompilation
{
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public List<AudioTrackItem> Tracks { get; } = [];

    public TimeSpan TotalDuration =>
        TimeSpan.FromSeconds(Tracks.Sum(t => t.Duration.TotalSeconds + t.PreGap.TotalSeconds + t.PostGap.TotalSeconds));

    public AudioCompilation() { }

    public AudioCompilation(IEnumerable<AudioTrackItem> tracks)
    {
        Tracks.AddRange(tracks);
    }

    public ItemAddError[] Load(string axpFilePath, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var errors = new List<ItemAddError>();
        Tracks.Clear();
        Title = string.Empty;
        Artist = string.Empty;

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            ValidationType = ValidationType.None
        };

        using var fs = new FileStream(axpFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = XmlReader.Create(fs, settings);

        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            if (reader.NodeType != XmlNodeType.Element) continue;

            if (reader.Name.Equals("compilation", StringComparison.OrdinalIgnoreCase))
            {
                Artist = reader.GetAttribute("artist") ?? string.Empty;
                Title = reader.GetAttribute("title") ?? string.Empty;
            }
            else if (reader.Name.Equals("track", StringComparison.OrdinalIgnoreCase))
            {
                if (fs.Length > 0) progress?.Report(fs.Position * 100.0 / fs.Length);
                var rawPath = reader.GetAttribute("path") ?? reader.GetAttribute("Path") ?? string.Empty;
                var path = rawPath.StartsWith("MixedMode:", StringComparison.OrdinalIgnoreCase)
                    ? rawPath
                    : PathHelper.ResolveRelativePath(axpFilePath, rawPath);
                try
                {
                    var track = AudioTrackItem.FromFile(path, autoPopulateCdText: false);
                    track.CDTextTitle = reader.GetAttribute("title") ?? AudioTrackItem.StripToCdTextSize(track.Title);
                    track.CDTextArtist = reader.GetAttribute("artist") ?? AudioTrackItem.StripToCdTextSize(track.Artist);
                    if (double.TryParse(reader.GetAttribute("pregap"), NumberStyles.Float, CultureInfo.InvariantCulture, out var pre) &&
                        double.IsFinite(pre) && pre >= 0 && pre <= 9_000_000_000)
                        track.PreGap = TimeSpan.FromSeconds(pre);
                    if (double.TryParse(reader.GetAttribute("postgap"), NumberStyles.Float, CultureInfo.InvariantCulture, out var post) &&
                        double.IsFinite(post) && post >= 0 && post <= 9_000_000_000)
                        track.PostGap = TimeSpan.FromSeconds(post);
                    Tracks.Add(track);
                }
                catch (Exception ex)
                {
                    errors.Add(new ItemAddError(path, ex.Message, ex));
                }
            }
        }

        progress?.Report(100);
        return errors.ToArray();
    }

    public void Save(string axpFilePath, IProgress<double>? progress = null, bool copyTempRipFiles = true)
    {
        var dir = Path.GetDirectoryName(axpFilePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var fullSaveDir = string.IsNullOrEmpty(dir) ? string.Empty : Path.GetFullPath(dir);
        var tempRipDir = Path.GetFullPath(SettingsService.Default.GetTempRipDirectory());
        var tempRipPrefix = tempRipDir.EndsWith(Path.DirectorySeparatorChar)
            ? tempRipDir
            : tempRipDir + Path.DirectorySeparatorChar;
        var usedDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using var fs = new FileStream(axpFilePath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var writer = XmlWriter.Create(fs, new XmlWriterSettings { Indent = true, Encoding = Encoding.UTF8 });

        writer.WriteStartDocument(standalone: true);
        writer.WriteDocType("layout", "http://www.cdburnerxp.se/help/audio.dtd", null, null);
        writer.WriteProcessingInstruction("xml-stylesheet", "type='text/xsl' href='http://www.cdburnerxp.se/help/compilation.xsl'");
        writer.WriteComment("audio compilation created by CDBurner10 (CDBurnerXP compatible)");
        writer.WriteStartElement("layout");
        writer.WriteAttributeString("type", "Audio");
        writer.WriteAttributeString("version", "10.0.0.0");
        writer.WriteAttributeString("date", DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        writer.WriteAttributeString("time", DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture));

        writer.WriteStartElement("compilation");
        writer.WriteAttributeString("name", "audio-template");
        writer.WriteAttributeString("title", Title);
        writer.WriteAttributeString("artist", Artist);

        for (int i = 0; i < Tracks.Count; i++)
        {
            var track = Tracks[i];
            string pathToSave = track.FileName;
            string fullTrackPath = track.FileName;
            bool isInTempRip = false;
            if (!string.IsNullOrWhiteSpace(track.FileName) &&
                !track.FileName.StartsWith("MixedMode:", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    fullTrackPath = Path.GetFullPath(track.FileName);
                    isInTempRip = fullTrackPath.StartsWith(tempRipPrefix, StringComparison.OrdinalIgnoreCase);
                }
                catch
                {
                    isInTempRip = false;
                }
            }

            if (copyTempRipFiles &&
                !string.IsNullOrEmpty(fullSaveDir) &&
                isInTempRip &&
                File.Exists(fullTrackPath) &&
                !string.Equals(Path.GetDirectoryName(fullTrackPath), fullSaveDir, StringComparison.OrdinalIgnoreCase))
            {
                var baseName = Path.GetFileNameWithoutExtension(fullTrackPath);
                var ext = Path.GetExtension(fullTrackPath);
                var dest = Path.Combine(fullSaveDir, baseName + ext);
                int suffix = 1;
                while (usedDestinations.Contains(dest) || File.Exists(dest))
                {
                    dest = Path.Combine(fullSaveDir, $"{baseName}_{suffix}{ext}");
                    suffix++;
                }

                try
                {
                    File.Copy(fullTrackPath, dest, overwrite: false);
                    usedDestinations.Add(dest);
                    pathToSave = dest;
                }
                catch (Exception ex)
                {
                    Trace.TraceWarning($"Failed to copy temp rip '{fullTrackPath}' to '{dest}': {ex.Message}");
                    pathToSave = track.FileName;
                }
            }

            writer.WriteStartElement("track");
            writer.WriteAttributeString("path", pathToSave);
            writer.WriteAttributeString("title", track.CDTextTitle);
            writer.WriteAttributeString("artist", track.CDTextArtist);
            writer.WriteAttributeString("pregap", track.PreGap.TotalSeconds.ToString(CultureInfo.InvariantCulture));
            writer.WriteAttributeString("postgap", track.PostGap.TotalSeconds.ToString(CultureInfo.InvariantCulture));
            writer.WriteAttributeString("number", (i + 1).ToString(CultureInfo.InvariantCulture));
            writer.WriteEndElement();

            progress?.Report((i + 1) * 100.0 / Math.Max(1, Tracks.Count));
        }

        writer.WriteEndElement();
        writer.WriteEndElement();
        writer.WriteEndDocument();
        progress?.Report(100);
    }

    public void SaveAsCue(string filePath)
    {
        var cue = new CueSheet { Performer = Artist, Title = Title };
        foreach (var track in Tracks)
        {
            var ct = cue.AddTrack(
                string.IsNullOrWhiteSpace(track.CDTextTitle) ? track.Title : track.CDTextTitle,
                string.IsNullOrWhiteSpace(track.CDTextArtist) ? track.Artist : track.CDTextArtist,
                track.FileName,
                CueSheet.InferFileType(track.FileName));
            ct.AddIndex(1, 0, 0, 0);
            if (track.PreGap > TimeSpan.Zero)
                ct.PreGap = TimeSpanToCueIndex(0, track.PreGap);
            if (track.PostGap > TimeSpan.Zero)
                ct.PostGap = TimeSpanToCueIndex(0, track.PostGap);
        }
        cue.Save(filePath);
    }

    private static CueIndex TimeSpanToCueIndex(int number, TimeSpan duration)
    {
        int totalFrames = (int)Math.Round(Math.Max(0, duration.TotalSeconds) * 75.0, MidpointRounding.AwayFromZero);
        int frames = totalFrames % 75;
        int totalSeconds = totalFrames / 75;
        int seconds = totalSeconds % 60;
        int minutes = totalSeconds / 60;
        return new CueIndex(number, minutes, seconds, frames);
    }

    public void SaveAsM3u(string filePath)
    {
        bool utf8 = filePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
        Encoding encoding;
        if (utf8)
        {
            encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        }
        else
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            encoding = Encoding.GetEncoding(1252);
        }
        using var sw = new StreamWriter(filePath, false, encoding);
        sw.WriteLine("#EXTM3U");
        foreach (var track in Tracks)
        {
            sw.WriteLine($"#EXTINF:{(int)Math.Round(track.Duration.TotalSeconds)},{track.Artist} - {track.Title}");
            sw.WriteLine(track.FileName);
        }
    }

    public ItemAddError[] ImportPlaylist(string playlistPath, bool autoPopulateCdText = true)
    {
        var errors = new List<ItemAddError>();

        if (PlaylistParser.IsCue(playlistPath))
        {
            CueSheet cue;
            try
            {
                cue = CueSheet.LoadFromFile(playlistPath);
            }
            catch (Exception ex)
            {
                errors.Add(new ItemAddError(playlistPath, ex.Message, ex));
                return errors.ToArray();
            }

            if (cue.Tracks.Count == 0)
            {
                errors.Add(new ItemAddError(playlistPath, "CUE sheet contains no valid TRACK entries."));
                return errors.ToArray();
            }

            bool compilationWasEmpty = Tracks.Count == 0;
            if (!string.IsNullOrWhiteSpace(cue.Title) && (compilationWasEmpty || string.IsNullOrWhiteSpace(Title)))
                Title = cue.Title;
            if (!string.IsNullOrWhiteSpace(cue.Performer) && (compilationWasEmpty || string.IsNullOrWhiteSpace(Artist)))
                Artist = cue.Performer;

            var cueDir = Path.GetDirectoryName(playlistPath) ?? string.Empty;
            foreach (var cueTrack in cue.Tracks)
            {
                string resolvedPath = cueTrack.DataFileName;
                if (string.IsNullOrWhiteSpace(resolvedPath))
                {
                    errors.Add(new ItemAddError(playlistPath, $"Track {cueTrack.TrackNumber:D2} has no FILE reference."));
                    continue;
                }

                if (!Path.IsPathRooted(resolvedPath))
                    resolvedPath = Path.Combine(cueDir, resolvedPath);

                try
                {
                    resolvedPath = Path.GetFullPath(resolvedPath);
                    var item = AudioTrackItem.FromFile(resolvedPath, autoPopulateCdText);

                    if (!string.IsNullOrWhiteSpace(cueTrack.Title))
                        item.CDTextTitle = AudioTrackItem.StripToCdTextSize(cueTrack.Title);

                    var performer = !string.IsNullOrWhiteSpace(cueTrack.Performer)
                        ? cueTrack.Performer
                        : cue.Performer;
                    if (!string.IsNullOrWhiteSpace(performer))
                        item.CDTextArtist = AudioTrackItem.StripToCdTextSize(performer);

                    if (cueTrack.PreGap.HasValue)
                        item.PreGap = cueTrack.PreGap.Value.ToTimeSpan();
                    if (cueTrack.PostGap.HasValue)
                        item.PostGap = cueTrack.PostGap.Value.ToTimeSpan();

                    Tracks.Add(item);
                }
                catch (Exception ex)
                {
                    errors.Add(new ItemAddError(resolvedPath, ex.Message, ex));
                }
            }

            return errors.ToArray();
        }

        var files = PlaylistParser.GetFilesFromPlaylist(playlistPath);
        foreach (var file in files)
        {
            try
            {
                Tracks.Add(AudioTrackItem.FromFile(file, autoPopulateCdText));
            }
            catch (Exception ex)
            {
                errors.Add(new ItemAddError(file, ex.Message, ex));
            }
        }
        return errors.ToArray();
    }
}
