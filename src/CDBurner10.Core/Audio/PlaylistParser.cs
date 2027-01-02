using System.Text;
using System.Xml;
using CDBurner10.Core.Audio.Cue;
using CDBurner10.Core.Utilities;

namespace CDBurner10.Core.Audio;

public static class PlaylistParser
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static bool IsCue(string filePath) =>
        Path.GetExtension(filePath).Equals(".cue", StringComparison.OrdinalIgnoreCase);

    public static bool IsM3u(string filePath)
    {
        var ext = Path.GetExtension(filePath);
        return ext.Equals(".m3u", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".m3u8", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsWpl(string filePath) =>
        Path.GetExtension(filePath).Equals(".wpl", StringComparison.OrdinalIgnoreCase);

    public static bool IsNra(string filePath) =>
        Path.GetExtension(filePath).Equals(".nra", StringComparison.OrdinalIgnoreCase);

    public static bool IsSupportedPlaylist(string filePath) =>
        IsM3u(filePath) || IsWpl(filePath) || IsNra(filePath) || IsCue(filePath);

    public static string[] GetFilesFromPlaylist(string filePath)
    {
        if (IsM3u(filePath)) return GetFilesFromM3u(filePath);
        if (IsWpl(filePath)) return GetFilesFromWpl(filePath);
        if (IsNra(filePath)) return GetFilesFromNra(filePath);
        if (IsCue(filePath)) return GetFilesFromCue(filePath);
        return [];
    }

    public static string[] GetFilesFromCue(string filePath)
    {
        var cue = CueSheet.LoadFromFile(filePath);
        var files = new List<string>();
        string? prevFile = null;
        foreach (var track in cue.Tracks)
        {
            if (string.IsNullOrWhiteSpace(track.DataFileName) || !File.Exists(track.DataFileName))
                continue;

            var idx01 = track.GetIndex(1);
            bool isSameSingleFileTrack = string.Equals(prevFile, track.DataFileName, StringComparison.OrdinalIgnoreCase) &&
                                         !(idx01.HasValue && idx01.Value.Minutes == 0 && idx01.Value.Seconds == 0 && idx01.Value.Frames == 0);
            if (!isSameSingleFileTrack)
            {
                files.Add(track.DataFileName);
                prevFile = track.DataFileName;
            }
        }
        return files.ToArray();
    }

    public static string[] GetFilesFromM3u(string filePath)
    {
        var list = new List<string>();
        try
        {
            var text = ReadPlaylistText(filePath);
            using var reader = new StringReader(text);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                line = line.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                    continue;

                var fullPath = ResolvePlaylistEntryPath(filePath, line);
                if (BassAudioEngine.IsAudioFile(fullPath) && File.Exists(fullPath))
                {
                    list.Add(fullPath);
                }
            }
        }
        catch
        {
            // Ignore IO errors
        }
        return list.ToArray();
    }

    public static string[] GetFilesFromWpl(string filePath)
    {
        var list = new List<string>();
        try
        {
            var doc = new XmlDocument();
            doc.Load(filePath);
            var mediaNodes = doc.GetElementsByTagName("media");
            foreach (XmlNode node in mediaNodes)
            {
                var src = node.Attributes?["src"]?.Value;
                if (string.IsNullOrWhiteSpace(src)) continue;
                var fullPath = ResolvePlaylistEntryPath(filePath, src);
                if (BassAudioEngine.IsAudioFile(fullPath) && File.Exists(fullPath))
                {
                    list.Add(fullPath);
                }
            }
        }
        catch
        {
            // Ignore malformed WPL
        }
        return list.ToArray();
    }

    public static string[] GetFilesFromNra(string filePath)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            byte[] bytes = File.ReadAllBytes(filePath);
            for (int i = 0; i + 2 < bytes.Length; i++)
            {
                // UTF-16LE drive path pattern: X\0:\0\\0
                if (i + 5 < bytes.Length &&
                    IsAsciiDriveLetter(bytes[i]) &&
                    bytes[i + 1] == 0 &&
                    bytes[i + 2] == ':' &&
                    bytes[i + 3] == 0 &&
                    bytes[i + 4] == '\\' &&
                    bytes[i + 5] == 0)
                {
                    int end = i;
                    while (end + 1 < bytes.Length && (bytes[end] != 0 || bytes[end + 1] != 0))
                    {
                        end += 2;
                    }
                    var path = Encoding.Unicode.GetString(bytes, i, end - i).TrimEnd('\0');
                    if (IsValidExtractedNraPath(path) && seen.Add(path))
                    {
                        list.Add(path);
                    }
                    i = end;
                }
                // ASCII drive path pattern: X:\
                else if (IsAsciiDriveLetter(bytes[i]) &&
                         bytes[i + 1] == ':' &&
                         bytes[i + 2] == '\\')
                {
                    int end = i;
                    while (end < bytes.Length && bytes[end] >= 0x20 && bytes[end] != 0x7F)
                    {
                        end++;
                    }
                    var path = Encoding.ASCII.GetString(bytes, i, end - i).TrimEnd('\0');
                    if (IsValidExtractedNraPath(path) && seen.Add(path))
                    {
                        list.Add(path);
                    }
                    i = end;
                }
            }
        }
        catch
        {
            // Ignore malformed NRA
        }
        return list.ToArray();
    }

    public static bool IsCda(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        if (filePath.StartsWith("MixedMode:", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!Path.GetExtension(filePath).Equals(".cda", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            byte[] header = new byte[24];
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Read(header, 0, 24) < 24) return false;
            string cdda = Encoding.ASCII.GetString(header, 8, 4);
            string fmt = Encoding.ASCII.GetString(header, 12, 3);
            return header[20] == 1 && cdda == "CDDA" && fmt == "fmt";
        }
        catch
        {
            return false;
        }
    }

    private static string ReadPlaylistText(string filePath)
    {
        byte[] bytes = File.ReadAllBytes(filePath);

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
            return Encoding.UTF32.GetString(bytes, 4, bytes.Length - 4);
        if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
            return new UTF32Encoding(bigEndian: true, byteOrderMark: false).GetString(bytes, 4, bytes.Length - 4);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(1252).GetString(bytes);
        }
    }

    private static string ResolvePlaylistEntryPath(string playlistPath, string entry)
    {
        var trimmed = entry.Trim().Trim('"');
        if (trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.IsFile)
                return uri.LocalPath;

            var stripped = trimmed.StartsWith("file:///", StringComparison.OrdinalIgnoreCase)
                ? trimmed[8..]
                : trimmed[7..];
            var unescaped = Uri.UnescapeDataString(stripped).Replace('/', Path.DirectorySeparatorChar);
            return PathHelper.ResolveRelativePath(playlistPath, unescaped);
        }

        return PathHelper.ResolveRelativePath(playlistPath, trimmed);
    }

    private static bool IsAsciiDriveLetter(byte b) =>
        (b >= (byte)'A' && b <= (byte)'Z') || (b >= (byte)'a' && b <= (byte)'z');

    private static bool IsValidExtractedNraPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length < 4 || path.Length > 1024)
            return false;

        foreach (char c in path)
        {
            if (char.IsControl(c))
                return false;
        }

        return BassAudioEngine.IsAudioFile(path) && File.Exists(path);
    }
}
