using System.Text;
using CDBurner10.Core.Audio;
using CDBurner10.Core.Audio.Cue;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Settings;

namespace CDBurner10.Tests;

public sealed class CueSheetAndCompilationTests
{
    [Fact]
    public void InferFileType_MapsKnownExtensionsAndDefaultsToWave()
    {
        Assert.Equal(CueFileType.MP3, CueSheet.InferFileType("track.mp3"));
        Assert.Equal(CueFileType.MP3, CueSheet.InferFileType(@"C:\Music\SONG.MP3"));
        Assert.Equal(CueFileType.AIFF, CueSheet.InferFileType("track.aif"));
        Assert.Equal(CueFileType.AIFF, CueSheet.InferFileType("track.AIFF"));
        Assert.Equal(CueFileType.WAVE, CueSheet.InferFileType("track.wav"));
        Assert.Equal(CueFileType.WAVE, CueSheet.InferFileType("track.flac"));
        Assert.Equal(CueFileType.WAVE, CueSheet.InferFileType("track.ogg"));
        Assert.Equal(CueFileType.WAVE, CueSheet.InferFileType("track.opus"));
        Assert.Equal(CueFileType.WAVE, CueSheet.InferFileType("track.unknown"));
    }

    [Fact]
    public void SaveAsCue_And_ImportPlaylist_RoundTripPreservesMetadataGapsAndNoBom()
    {
        using var tmp = new TempDirectory();
        var wav1 = tmp.CreateSyntheticWav("01_open.wav", 200);
        var mp3 = tmp.CreateFile("02_mid.mp3", [0x00]); // Filename fallback for tags
        var cuePath = Path.Combine(tmp.Path, "album.cue");

        var comp = new AudioCompilation
        {
            Title = "Night Drive",
            Artist = "The Testers"
        };

        var t1 = AudioTrackItem.FromFile(wav1);
        t1.CDTextTitle = "Opening";
        t1.CDTextArtist = "The Testers";
        t1.PreGap = TimeSpan.FromSeconds(0.5); // 37.5 -> 38 frames
        t1.PostGap = TimeSpan.FromMinutes(65) + TimeSpan.FromSeconds(10) + TimeSpan.FromSeconds(0.5); // >60m, no wrap

        var t2 = AudioTrackItem.FromFile(mp3);
        t2.CDTextTitle = "Midnight Run";
        t2.CDTextArtist = "Guest Star";
        t2.PreGap = TimeSpan.FromSeconds(2);
        t2.PostGap = TimeSpan.Zero;

        comp.Tracks.Add(t1);
        comp.Tracks.Add(t2);

        comp.SaveAsCue(cuePath);

        // Verify UTF-8 without BOM
        byte[] raw = File.ReadAllBytes(cuePath);
        Assert.False(raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF,
            "CUE file should be saved as UTF-8 without BOM.");

        // Verify file types, MSF rounding, >60m no-wrap, and PERFORMER-before-TITLE ordering
        string cueText = File.ReadAllText(cuePath, Encoding.UTF8);
        Assert.Contains($"FILE \"{wav1}\" WAVE", cueText);
        Assert.Contains($"FILE \"{mp3}\" MP3", cueText);
        Assert.Contains("PREGAP 00:00:38", cueText);
        Assert.Contains("POSTGAP 65:10:38", cueText);
        Assert.Contains("PREGAP 00:02:00", cueText);
        Assert.True(cueText.IndexOf("PERFORMER \"The Testers\"", StringComparison.Ordinal) <
                    cueText.IndexOf("TITLE \"Night Drive\"", StringComparison.Ordinal));
        Assert.True(cueText.IndexOf("PERFORMER \"Guest Star\"", StringComparison.Ordinal) <
                    cueText.IndexOf("TITLE \"Midnight Run\"", StringComparison.Ordinal));

        // Clear and import back
        comp.Tracks.Clear();
        comp.Title = string.Empty;
        comp.Artist = string.Empty;

        var errors = comp.ImportPlaylist(cuePath);
        Assert.Empty(errors);
        Assert.Equal("Night Drive", comp.Title);
        Assert.Equal("The Testers", comp.Artist);
        Assert.Equal(2, comp.Tracks.Count);

        Assert.Equal(Path.GetFullPath(wav1), Path.GetFullPath(comp.Tracks[0].FileName));
        Assert.Equal("Opening", comp.Tracks[0].CDTextTitle);
        Assert.Equal("The Testers", comp.Tracks[0].CDTextArtist);
        Assert.Equal(new CueIndex(0, 0, 0, 38).ToTimeSpan(), comp.Tracks[0].PreGap);
        Assert.Equal(new CueIndex(0, 65, 10, 38).ToTimeSpan(), comp.Tracks[0].PostGap);

        Assert.Equal(Path.GetFullPath(mp3), Path.GetFullPath(comp.Tracks[1].FileName));
        Assert.Equal("Midnight Run", comp.Tracks[1].CDTextTitle);
        Assert.Equal("Guest Star", comp.Tracks[1].CDTextArtist);
        Assert.Equal(TimeSpan.FromSeconds(2), comp.Tracks[1].PreGap);
        Assert.Equal(TimeSpan.Zero, comp.Tracks[1].PostGap);
    }

    [Fact]
    public void ImportPlaylist_ExternalCue_AppliesCueTitleAndPerformerOverFilename_Issue18()
    {
        using var tmp = new TempDirectory();
        const string fileName = "Bruno Mars - Grenade (Official Music Video).mp3";
        tmp.CreateFile(fileName, [0x00]);

        string cueContent = $"""
            PERFORMER "Bruno Mars"
            TITLE "Doo-Wops & Hooligans"
            FILE "{fileName}" MP3
              TRACK 01 AUDIO
                TITLE "Bruno Mars - Grenade"
                PERFORMER "Bruno Mars"
                INDEX 01 00:00:00
            """;
        var cuePath = tmp.CreateTextFile("grenade.cue", cueContent, new UTF8Encoding(false));

        var comp = new AudioCompilation();
        var errors = comp.ImportPlaylist(cuePath, autoPopulateCdText: true);

        Assert.Empty(errors);
        Assert.Equal("Doo-Wops & Hooligans", comp.Title);
        Assert.Equal("Bruno Mars", comp.Artist);
        Assert.Single(comp.Tracks);
        Assert.Equal("Bruno Mars - Grenade", comp.Tracks[0].CDTextTitle);
        Assert.Equal("Bruno Mars", comp.Tracks[0].CDTextArtist);

        // Save back out and verify CUE retains exact metadata
        var outCue = Path.Combine(tmp.Path, "exported.cue");
        comp.SaveAsCue(outCue);
        string exported = File.ReadAllText(outCue, Encoding.UTF8);
        Assert.Contains("TITLE \"Bruno Mars - Grenade\"", exported);
        Assert.Contains("PERFORMER \"Bruno Mars\"", exported);
        Assert.Contains("MP3", exported);
    }

    [Fact]
    public void ImportPlaylist_ExternalCue_FallsBackToDiscPerformerWhenTrackPerformerMissing()
    {
        using var tmp = new TempDirectory();
        tmp.CreateSyntheticWav("track.wav", 150);
        var cuePath = tmp.CreateTextFile("disc_artist.cue", """
            PERFORMER "Album Artist"
            TITLE "Album Name"
            FILE "track.wav" WAVE
              TRACK 01 AUDIO
                TITLE "First Song"
                INDEX 01 00:00:00
            """);

        var comp = new AudioCompilation();
        var errors = comp.ImportPlaylist(cuePath);

        Assert.Empty(errors);
        Assert.Single(comp.Tracks);
        Assert.Equal("First Song", comp.Tracks[0].CDTextTitle);
        Assert.Equal("Album Artist", comp.Tracks[0].CDTextArtist);
    }

    [Fact]
    public void Parse_SupportsTabs_NonStandardFileTypes_AndPreservesAllMetadata()
    {
        string cueContent = string.Join("\r\n",
            "REM\tGENRE\tElectronic",
            "CATALOG\t0123456789012",
            "CDTEXTFILE\t\"disc.cdt\"",
            "PERFORMER\t\"Disc Artist\"",
            "SONGWRITER\t\"Disc Writer\"",
            "TITLE\t\"Disc Title\"",
            "FILE\t\"album.flac\"\tFLAC",
            "\tTRACK\t01\tAUDIO",
            "\t\tPERFORMER\t\"Track Artist\"",
            "\t\tSONGWRITER\t\"Track Writer\"",
            "\t\tTITLE\t\"Track One\"",
            "\t\tISRC\tUSRC17607839",
            "\t\tREM\tCOMMENT\t\"Live take\"",
            "\t\tFLAGS\tDCP\tPRE",
            "\t\tPREGAP\t00:01:25",
            "\t\tINDEX\t01\t00:00:00",
            "\t\tPOSTGAP\t00:00:50",
            "FILE\t\"song.ogg\"\tOGG",
            "\tTRACK\t02\tAUDIO",
            "\t\tTITLE\t\"Track Two\"",
            "\t\tINDEX\t01\t00:00:00",
            "FILE\t\"song2.opus\"\tOPUS",
            "\tTRACK\t03\tAUDIO",
            "\t\tTITLE\t\"Track Three\"",
            "\t\tINDEX\t01\t00:00:00");

        var cue = CueSheet.Parse(cueContent);
        Assert.Equal("0123456789012", cue.Catalog);
        Assert.Equal("disc.cdt", cue.CdTextFile);
        Assert.Equal("Disc Artist", cue.Performer);
        Assert.Equal("Disc Writer", cue.Songwriter);
        Assert.Equal("Disc Title", cue.Title);
        Assert.Single(cue.Comments);

        Assert.Equal(3, cue.Tracks.Count);
        var t1 = cue.Tracks[0];
        Assert.Equal(CueFileType.WAVE, t1.DataFileType);
        Assert.Equal("Track Artist", t1.Performer);
        Assert.Equal("Track Writer", t1.Songwriter);
        Assert.Equal("Track One", t1.Title);
        Assert.Equal("USRC17607839", t1.Isrc);
        Assert.Equal(["COMMENT\t\"Live take\""], t1.Comments);
        Assert.Equal(["DCP", "PRE"], t1.Flags);
        Assert.Equal(new CueIndex(0, 0, 1, 25), t1.PreGap);
        Assert.Equal(new CueIndex(0, 0, 0, 50), t1.PostGap);
        Assert.Equal(CueFileType.WAVE, cue.Tracks[1].DataFileType);
        Assert.Equal(CueFileType.WAVE, cue.Tracks[2].DataFileType);

        // Ensure ToCueString preserves CDTEXTFILE, SONGWRITER, ISRC, and track REM
        string serialized = cue.ToCueString();
        Assert.Contains("CDTEXTFILE \"disc.cdt\"", serialized);
        Assert.Contains("SONGWRITER \"Disc Writer\"", serialized);
        Assert.Contains("SONGWRITER \"Track Writer\"", serialized);
        Assert.Contains("ISRC USRC17607839", serialized);
        Assert.Contains("REM COMMENT\t\"Live take\"", serialized);
        Assert.True(serialized.IndexOf("PERFORMER \"Track Artist\"", StringComparison.Ordinal) <
                    serialized.IndexOf("TITLE \"Track One\"", StringComparison.Ordinal));
    }

    [Fact]
    public void LoadFromFile_FallsBackToWindows1252_ForAnsiCueFiles()
    {
        using var tmp = new TempDirectory();
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var cp1252 = Encoding.GetEncoding(1252);

        string ansiText = """
            PERFORMER "Motörhead"
            TITLE "Café Müller — Live"
            FILE "chanson_été.wav" WAVE
              TRACK 01 AUDIO
                TITLE "Naïve Façade"
                INDEX 01 00:00:00
            """;
        var cuePath = tmp.CreateFile("ansi.cue", cp1252.GetBytes(ansiText));

        var cue = CueSheet.LoadFromFile(cuePath);
        Assert.Equal("Motörhead", cue.Performer);
        Assert.Equal("Café Müller — Live", cue.Title);
        Assert.Single(cue.Tracks);
        Assert.Equal("chanson_été.wav", cue.Tracks[0].DataFileName);
        Assert.Equal("Naïve Façade", cue.Tracks[0].Title);
    }

    [Fact]
    public void LoadFromFile_HandlesUtf8WithBom()
    {
        using var tmp = new TempDirectory();
        var cuePath = tmp.CreateTextFile("bom.cue", """
            PERFORMER "Björk"
            TITLE "Homogenic"
            FILE "joga.wav" WAVE
              TRACK 01 AUDIO
                TITLE "Jóga"
                INDEX 01 00:00:00
            """, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var cue = CueSheet.LoadFromFile(cuePath);
        Assert.Equal("Björk", cue.Performer);
        Assert.Equal("Homogenic", cue.Title);
        Assert.Single(cue.Tracks);
        Assert.Equal("Jóga", cue.Tracks[0].Title);
    }

    [Fact]
    public void ToCueString_EmitsSeparateFileLines_ForConsecutiveDuplicateFiles()
    {
        var cue = new CueSheet { Title = "Dupes" };
        var t1 = cue.AddTrack("First Play", "Artist", @"C:\Music\same.wav", CueFileType.WAVE);
        t1.AddIndex(1, 0, 0, 0);
        var t2 = cue.AddTrack("Second Play", "Artist", @"C:\Music\same.wav", CueFileType.WAVE);
        t2.AddIndex(1, 0, 0, 0);

        string text = cue.ToCueString();
        int fileOccurrences = text.Split("FILE \"C:\\Music\\same.wav\" WAVE", StringSplitOptions.None).Length - 1;
        Assert.Equal(2, fileOccurrences);

        // Single-file multi-track CUE (INDEX 01 advances) should still emit only one FILE line
        var single = new CueSheet { Title = "Single" };
        var s1 = single.AddTrack("T1", "A", @"C:\Music\album.wav", CueFileType.WAVE);
        s1.AddIndex(1, 0, 0, 0);
        var s2 = single.AddTrack("T2", "A", @"C:\Music\album.wav", CueFileType.WAVE);
        s2.AddIndex(1, 3, 25, 10);

        string singleText = single.ToCueString();
        int singleOccurrences = singleText.Split("FILE \"C:\\Music\\album.wav\" WAVE", StringSplitOptions.None).Length - 1;
        Assert.Equal(1, singleOccurrences);
    }

    [Fact]
    public void ImportPlaylist_DoesNotCollapseDuplicateConsecutiveTracks_AndReportsMissingOrMalformedCue()
    {
        using var tmp = new TempDirectory();
        var wav = tmp.CreateSyntheticWav("repeat.wav", 150);

        // 1. Consecutive duplicate tracks pointing to the same file
        var dupeCue = tmp.CreateTextFile("dupe.cue", """
            TITLE "Repeats"
            FILE "repeat.wav" WAVE
              TRACK 01 AUDIO
                TITLE "Play 1"
                INDEX 01 00:00:00
            FILE "repeat.wav" WAVE
              TRACK 02 AUDIO
                TITLE "Play 2"
                INDEX 01 00:00:00
            """);

        var comp = new AudioCompilation();
        var dupeErrors = comp.ImportPlaylist(dupeCue);
        Assert.Empty(dupeErrors);
        Assert.Equal(2, comp.Tracks.Count);
        Assert.Equal("Play 1", comp.Tracks[0].CDTextTitle);
        Assert.Equal("Play 2", comp.Tracks[1].CDTextTitle);

        // PlaylistParser.GetFilesFromCue preserves consecutive separate-file duplicates
        var dupeFiles = PlaylistParser.GetFilesFromCue(dupeCue);
        Assert.Equal(2, dupeFiles.Length);

        // 2. Single-file multi-track CUE: ImportPlaylist keeps all tracks; GetFilesFromCue deduplicates
        var singleFileCue = tmp.CreateTextFile("single.cue", """
            FILE "repeat.wav" WAVE
              TRACK 01 AUDIO
                TITLE "Part 1"
                INDEX 01 00:00:00
              TRACK 02 AUDIO
                TITLE "Part 2"
                INDEX 01 00:00:10
            """);
        var singleComp = new AudioCompilation();
        Assert.Empty(singleComp.ImportPlaylist(singleFileCue));
        Assert.Equal(2, singleComp.Tracks.Count);
        Assert.Single(PlaylistParser.GetFilesFromCue(singleFileCue));

        // 3. Missing audio file produces ItemAddError
        var missingCue = tmp.CreateTextFile("missing.cue", """
            FILE "does_not_exist.wav" WAVE
              TRACK 01 AUDIO
                TITLE "Ghost"
                INDEX 01 00:00:00
            """);
        var missingComp = new AudioCompilation();
        var missingErrors = missingComp.ImportPlaylist(missingCue);
        Assert.Single(missingErrors);
        Assert.Empty(missingComp.Tracks);
        Assert.Contains("does_not_exist.wav", missingErrors[0].FilePath);

        // 4. Malformed / garbage CUE produces ItemAddError instead of disappearing silently
        var badCue = tmp.CreateTextFile("bad.cue", "this is not a valid cue sheet {{{{");
        var badComp = new AudioCompilation();
        var badErrors = badComp.ImportPlaylist(badCue);
        Assert.Single(badErrors);
        Assert.Empty(badComp.Tracks);

        // 5. Non-existent CUE file produces ItemAddError and GetFilesFromCue throws instead of swallowing
        var nonExistentCue = Path.Combine(tmp.Path, "nope.cue");
        var ioErrors = badComp.ImportPlaylist(nonExistentCue);
        Assert.Single(ioErrors);
        Assert.Throws<FileNotFoundException>(() => PlaylistParser.GetFilesFromCue(nonExistentCue));
    }

    [Fact]
    public void IsCda_ReturnsTrueForMixedModePrefixBeforeExtensionCheck()
    {
        Assert.True(PlaylistParser.IsCda("MixedMode:0,1"));
        Assert.True(PlaylistParser.IsCda("mixedmode:2,3"));
        Assert.False(PlaylistParser.IsCda("track.mp3"));
        Assert.False(PlaylistParser.IsCda(string.Empty));
    }

    [Fact]
    public void PlaylistParser_DecodesWindows1252M3u_AndFileUrisInM3uAndWpl()
    {
        using var tmp = new TempDirectory();
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var cp1252 = Encoding.GetEncoding(1252);

        var ansiWav = tmp.CreateSyntheticWav("café_été.wav", 150);
        var spacedWav = tmp.CreateSyntheticWav("my song #1.wav", 150);
        var fileUri = new Uri(spacedWav).AbsoluteUri;
        var ansiUri = new Uri(ansiWav).AbsoluteUri;

        // Windows-1252 .m3u with non-UTF-8 accented filename + file:/// URI
        var m3uContent = $"#EXTM3U\r\ncafé_été.wav\r\n{fileUri}\r\n";
        var m3uPath = tmp.CreateFile("ansi.m3u", cp1252.GetBytes(m3uContent));

        var m3uFiles = PlaylistParser.GetFilesFromM3u(m3uPath);
        Assert.Equal(2, m3uFiles.Length);
        Assert.Equal(Path.GetFullPath(ansiWav), Path.GetFullPath(m3uFiles[0]));
        Assert.Equal(Path.GetFullPath(spacedWav), Path.GetFullPath(m3uFiles[1]));

        // .wpl with file:/// URI
        var wplContent = $"""
            <?wpl version="1.0"?>
            <smil>
              <body>
                <seq>
                  <media src="{fileUri}"/>
                  <media src="{ansiUri}"/>
                </seq>
              </body>
            </smil>
            """;
        var wplPath = tmp.CreateTextFile("uris.wpl", wplContent, new UTF8Encoding(false));
        var wplFiles = PlaylistParser.GetFilesFromWpl(wplPath);
        Assert.Equal(2, wplFiles.Length);
        Assert.Equal(Path.GetFullPath(spacedWav), Path.GetFullPath(wplFiles[0]));
        Assert.Equal(Path.GetFullPath(ansiWav), Path.GetFullPath(wplFiles[1]));

        // SaveAsM3u writes Windows-1252 for .m3u and round-trips accented track path
        var comp = new AudioCompilation();
        comp.Tracks.Add(AudioTrackItem.FromFile(ansiWav, autoPopulateCdText: false));
        var savedM3u = Path.Combine(tmp.Path, "saved_ansi.m3u");
        comp.SaveAsM3u(savedM3u);
        var roundTripped = PlaylistParser.GetFilesFromM3u(savedM3u);
        Assert.Single(roundTripped);
        Assert.Equal(Path.GetFullPath(ansiWav), Path.GetFullPath(roundTripped[0]));
    }

    [Fact]
    public void GetFilesFromNra_FiltersGarbageMissingNonAudioAndDeduplicates()
    {
        using var tmp = new TempDirectory();
        var validWav = tmp.CreateSyntheticWav("valid.wav", 150);
        var nonAudioTxt = tmp.CreateTextFile("notes.txt", "not audio");
        var missingWav = Path.Combine(tmp.Path, "missing.wav");

        using var ms = new MemoryStream();
        // Fake non-letter drive prefix between 'Z' and 'a': "[:\"
        ms.Write(Encoding.ASCII.GetBytes(@"[:\fake\song.wav" + "\0"));
        // Malformed UTF-16LE missing null byte at i+3
        ms.Write(new byte[] { (byte)'C', 0x00, (byte)':', 0x22, (byte)'\\', 0x00, (byte)'x', 0x00, 0x00, 0x00 });
        // Non-audio existing file
        ms.Write(Encoding.Unicode.GetBytes(nonAudioTxt + "\0"));
        ms.Write(new byte[] { 0x00, 0x00 });
        // Valid UTF-16LE audio file
        ms.Write(Encoding.Unicode.GetBytes(validWav + "\0"));
        ms.Write(new byte[] { 0x00, 0x00 });
        // Missing audio file
        ms.Write(Encoding.ASCII.GetBytes(missingWav + "\0"));
        // Non-adjacent duplicate valid audio file (ASCII)
        ms.Write(Encoding.ASCII.GetBytes(validWav + "\0"));

        var nraPath = tmp.CreateFile("mixed.nra", ms.ToArray());
        var files = PlaylistParser.GetFilesFromNra(nraPath);

        Assert.Single(files);
        Assert.Equal(validWav, files[0]);
    }

    [Fact]
    public void AudioCompilation_Load_ResolvesRelativePaths_ResetsMetadata_AndGuardsInvalidGaps()
    {
        using var tmp = new TempDirectory();
        var relWav = tmp.CreateSyntheticWav("sub/rel.wav", 150);

        var axpPath = tmp.CreateTextFile("relative.axp", """
            <?xml version="1.0" encoding="utf-8"?>
            <layout type="Audio" version="10.0.0.0">
              <track path="sub\rel.wav" title="Rel" artist="Artist" pregap="NaN" postgap="-5" />
              <track path="sub\rel.wav" title="Rel2" artist="Artist" pregap="Infinity" postgap="2.5" />
            </layout>
            """);

        var comp = new AudioCompilation { Title = "Stale Title", Artist = "Stale Artist" };
        var errors = comp.Load(axpPath);

        Assert.Empty(errors);
        Assert.Equal(string.Empty, comp.Title);
        Assert.Equal(string.Empty, comp.Artist);
        Assert.Equal(2, comp.Tracks.Count);
        Assert.Equal(Path.GetFullPath(relWav), Path.GetFullPath(comp.Tracks[0].FileName));
        Assert.Equal(TimeSpan.Zero, comp.Tracks[0].PreGap);
        Assert.Equal(TimeSpan.Zero, comp.Tracks[0].PostGap);
        Assert.Equal(TimeSpan.Zero, comp.Tracks[1].PreGap);
        Assert.Equal(TimeSpan.FromSeconds(2.5), comp.Tracks[1].PostGap);
    }

    [Fact]
    public void AudioCompilation_Save_AvoidsDuplicateTempRipCollisions_AndChecksTrailingSeparator()
    {
        using var tmp = new TempDirectory();
        var ripDir = SettingsService.Default.GetTempRipDirectory();
        var runId = Guid.NewGuid().ToString("N")[..8];
        var sub1 = Path.Combine(ripDir, $"test_sub1_{runId}");
        var sub2 = Path.Combine(ripDir, $"test_sub2_{runId}");
        var siblingDir = Path.Combine(Path.GetDirectoryName(ripDir)!, $"RipBackup_{runId}");
        Directory.CreateDirectory(sub1);
        Directory.CreateDirectory(sub2);
        Directory.CreateDirectory(siblingDir);

        try
        {
            var srcWav = tmp.CreateSyntheticWav("seed.wav", 150);
            var temp1 = Path.Combine(sub1, "track.wav");
            var temp2 = Path.Combine(sub2, "track.wav");
            var sibling = Path.Combine(siblingDir, "outside.wav");
            File.Copy(srcWav, temp1);
            File.Copy(srcWav, temp2);
            File.Copy(srcWav, sibling);

            var saveDir = Path.Combine(tmp.Path, "saved");
            Directory.CreateDirectory(saveDir);
            var axpPath = Path.Combine(saveDir, "proj.axp");

            var comp = new AudioCompilation { Title = "Collide" };
            comp.Tracks.Add(AudioTrackItem.FromFile(temp1, autoPopulateCdText: false));
            comp.Tracks.Add(AudioTrackItem.FromFile(temp2, autoPopulateCdText: false));
            comp.Tracks.Add(AudioTrackItem.FromFile(sibling, autoPopulateCdText: false));

            comp.Save(axpPath, copyTempRipFiles: true);

            var loaded = new AudioCompilation();
            var errors = loaded.Load(axpPath);
            Assert.Empty(errors);
            Assert.Equal(3, loaded.Tracks.Count);

            // Both temp rips copied into saveDir with distinct non-colliding filenames
            Assert.StartsWith(saveDir + Path.DirectorySeparatorChar, loaded.Tracks[0].FileName, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(saveDir + Path.DirectorySeparatorChar, loaded.Tracks[1].FileName, StringComparison.OrdinalIgnoreCase);
            Assert.NotEqual(loaded.Tracks[0].FileName, loaded.Tracks[1].FileName);
            Assert.True(File.Exists(loaded.Tracks[0].FileName));
            Assert.True(File.Exists(loaded.Tracks[1].FileName));

            // Sibling directory RipBackup_* must NOT match Temp\Rip prefix
            Assert.Equal(Path.GetFullPath(sibling), Path.GetFullPath(loaded.Tracks[2].FileName));
        }
        finally
        {
            try { Directory.Delete(sub1, true); } catch { }
            try { Directory.Delete(sub2, true); } catch { }
            try { Directory.Delete(siblingDir, true); } catch { }
        }
    }

    [Fact]
    public void SettingsService_GetTempRipFileName_IsUniqueClampedAndReservedNameSafe()
    {
        using var tmp = new TempDirectory();
        var svc = new SettingsService(tmp.Path);

        var first = svc.GetTempRipFileName("Track_01", ".wav");
        var second = svc.GetTempRipFileName("Track_01", ".wav");
        Assert.NotEqual(first, second);
        Assert.EndsWith(".wav", first, StringComparison.OrdinalIgnoreCase);

        var longName = svc.GetTempRipFileName(new string('x', 200), ".wav");
        var longFileName = Path.GetFileNameWithoutExtension(longName);
        Assert.True(longFileName.Length <= 64 + 1 + 8, $"Unexpectedly long temp filename: {longFileName} ({longFileName.Length})");

        foreach (var reserved in new[] { "CON", "NUL", "com1", "LPT9", "con.bak" })
        {
            var generated = svc.GetTempRipFileName(reserved, ".wav");
            var nameOnly = Path.GetFileNameWithoutExtension(generated);
            Assert.StartsWith("_", nameOnly);
        }
    }
}
