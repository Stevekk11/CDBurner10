using CDBurner10.Core.Burning;
using CDBurner10.Core.Ripping;
using CDBurner10.Core.Dvd;
using CDBurner10.Core.Native;

namespace CDBurner10.Tests;

public sealed class DvdNavTests
{
    [Fact]
    public void DvdNavInterop_LoadsNativeLibraryAndReturnsVersion()
    {
        Assert.True(DvdNavInterop.IsAvailable);
        Assert.True(DvdNavigationWalker.IsAvailable);

        string version = DvdNavInterop.GetVersion();
        Assert.False(string.IsNullOrWhiteSpace(version));
    }

    [Theory]
    [InlineData("D", "D:")]
    [InlineData("d:", "D:")]
    [InlineData(@"D:\", "D:")]
    [InlineData(@"\\.\d:", "D:")]
    public void NormalizeOpenPath_NormalizesWindowsOpticalDriveLetters(string input, string expected)
    {
        Assert.Equal(expected, DvdNavigationWalker.NormalizeOpenPath(input));
    }

    [Fact]
    public void SelectMainTitle_PicksLongestDurationThenMostParts()
    {
        var titles = new[]
        {
            new DvdTitleInfo(1, 1, TimeSpan.FromSeconds(15)),
            new DvdTitleInfo(2, 18, TimeSpan.FromMinutes(112)),
            new DvdTitleInfo(3, 4, TimeSpan.FromMinutes(22)),
            new DvdTitleInfo(4, 24, TimeSpan.FromMinutes(112))
        };

        var main = DvdNavigationWalker.SelectMainTitle(titles);
        Assert.Equal(4, main.TitleNumber);
    }

    [Fact]
    public void SelectMainTitle_FiltersOutZeroAndFakeLongDecoyTitles()
    {
        var titles = new[]
        {
            new DvdTitleInfo(1, 0, TimeSpan.Zero),                        // Empty / broken title
            new DvdTitleInfo(2, 99, TimeSpan.FromHours(14)),              // Implausible fake-duration decoy
            new DvdTitleInfo(3, 120, TimeSpan.FromSeconds(180)),          // >99 chapters with 1.5s avg decoy
            new DvdTitleInfo(4, 16, TimeSpan.FromMinutes(104)),           // Genuine main feature
            new DvdTitleInfo(5, 4, TimeSpan.FromMinutes(18))              // Bonus feature
        };

        Assert.True(DvdNavigationWalker.IsLikelyDecoyTitle(titles[0]));
        Assert.True(DvdNavigationWalker.IsLikelyDecoyTitle(titles[1]));
        Assert.True(DvdNavigationWalker.IsLikelyDecoyTitle(titles[2]));
        Assert.False(DvdNavigationWalker.IsLikelyDecoyTitle(titles[3]));

        var playable = DvdNavigationWalker.FilterPlayableTitles(titles);
        Assert.Equal(2, playable.Count);
        Assert.Equal(4, DvdNavigationWalker.SelectMainTitle(titles).TitleNumber);
    }

    [Fact]
    public void SelectMainTitle_FallsBackWhenAllTitlesLookLikeDecoys()
    {
        var titles = new[]
        {
            new DvdTitleInfo(1, 1, TimeSpan.FromHours(7)),
            new DvdTitleInfo(2, 2, TimeSpan.FromHours(8))
        };

        Assert.Equal(2, DvdNavigationWalker.SelectMainTitle(titles).TitleNumber);
    }

    [Theory]
    [InlineData(1, true, 1)]
    [InlineData(4, true, 1)]
    [InlineData(5, true, 2)]
    [InlineData(12, true, 2)]
    [InlineData(13, true, 4)]
    [InlineData(28, true, 4)]
    [InlineData(29, true, 8)]
    [InlineData(60, true, 8)]
    [InlineData(61, true, 16)]
    [InlineData(500, true, 16)]
    [InlineData(100, false, 1)]
    public void ComputeAdaptiveSkipStep_EscalatesUpToOneDvdEccBlock(int consecutiveErrors, bool enabled, int expectedStep)
    {
        Assert.Equal(expectedStep, DvdNavigationWalker.ComputeAdaptiveSkipStep(consecutiveErrors, enabled));
    }

    [Fact]
    public void IsFeatureTitleCandidate_RejectsShortIntrosAndDecoys_AcceptsMainFeature()
    {
        var all = new[]
        {
            new DvdTitleInfo(1, 1, TimeSpan.FromSeconds(30)),        // FBI warning / intro
            new DvdTitleInfo(2, 16, TimeSpan.FromMinutes(98)),       // Real movie
            new DvdTitleInfo(3, 99, TimeSpan.FromHours(12))          // Fake-duration decoy
        };

        Assert.False(DvdNavigationWalker.IsFeatureTitleCandidate(all[0], all));
        Assert.True(DvdNavigationWalker.IsFeatureTitleCandidate(all[1], all));
        Assert.False(DvdNavigationWalker.IsFeatureTitleCandidate(all[2], all));

        // Short home DVD where main title is 12 minutes
        var shortDisc = new[]
        {
            new DvdTitleInfo(1, 1, TimeSpan.FromSeconds(10)),
            new DvdTitleInfo(2, 3, TimeSpan.FromMinutes(12))
        };
        Assert.False(DvdNavigationWalker.IsFeatureTitleCandidate(shortDisc[0], shortDisc));
        Assert.True(DvdNavigationWalker.IsFeatureTitleCandidate(shortDisc[1], shortDisc));
    }

    [Fact]
    public void MenuVmTitleProbe_IsOptInAndDisabledByDefault()
    {
        Assert.False(new CDBurner10.Core.Settings.AppSettings().DvdMenuProbeTitleDetection);
        Assert.False(new DvdWalkOptions().EnableMenuVmTitleProbe);
        Assert.False(new GrabOptions { Drive = null!, TargetPath = "out.mpg" }.EnableMenuVmTitleProbe);
    }

    [Fact]
    public void ComputePlayableCellDuration_IgnoresDummyPaddingAndCorruptSpikes()
    {
        const ulong Sec = 90_000;
        // 3 real chapters (10 min, 20 min, 15 min) + 0.1s dummy padding + corrupt 6-hour spike
        ulong c1 = 10 * 60 * Sec;
        ulong pad = c1 + 9_000;                 // 0.1s dummy cell (< 0.5s -> ignored)
        ulong c2 = pad + 20 * 60 * Sec;         // 20 min real cell
        ulong spike = c2 + 6UL * 3600 * Sec;    // 6-hour corrupt/spoofed spike (> 4h -> ignored)
        ulong c3 = spike + 15 * 60 * Sec;       // 15 min real cell

        var verified = DvdNavigationWalker.ComputePlayableCellDuration([c1, pad, c2, spike, c3]);
        Assert.Equal(TimeSpan.FromMinutes(45), verified);
    }

    [Fact]
    public void SelectBestVmCandidate_RanksByPlayableCellDurationThenBlocksThenParts()
    {
        var candidates = new[]
        {
            new VmTitleCandidate(1, 12, TimeSpan.FromMinutes(42), 500_000),
            new VmTitleCandidate(4, 18, TimeSpan.FromMinutes(105), 1_200_000),
            new VmTitleCandidate(7, 16, TimeSpan.FromMinutes(105), 1_500_000)
        };

        var best = DvdNavigationWalker.SelectBestVmCandidate(candidates);
        Assert.NotNull(best);
        Assert.Equal(7, best.TitleNumber);
    }

    [Theory]
    [InlineData("eng", "en")]
    [InlineData("ces", "cs")]
    [InlineData("cze", "cs")]
    [InlineData("de-DE", "de")]
    [InlineData("fre", "fr")]
    [InlineData("en", "en")]
    [InlineData("und", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void NormalizeIso639TwoLetter_MapsLanguageTagsForLibdvdnav(string? input, string? expected)
    {
        Assert.Equal(expected, DvdNavigationWalker.NormalizeIso639TwoLetter(input));
    }

    [Fact]
    public void BuildFfmpegArguments_IncludesAngleOnlyWhenMultiAngleOrExplicit()
    {
        var singleAngleInfo = new DvdVideoInfo(
            TimeSpan.FromMinutes(90), 720, 576,
            [new DvdAudioTrack(1, 0, "ac3", 2, "eng", null)],
            [])
        { AngleCount = 1 };

        var defaultArgs = DvdVideoConverter.BuildFfmpegArguments(
            "E:", @"C:\out.mp4", singleAngleInfo, new DvdMp4Options { Encoder = DvdVideoEncoder.Software }, "libx264");
        Assert.DoesNotContain("-angle", defaultArgs);

        var multiAngleInfo = singleAngleInfo with { AngleCount = 3 };
        var angleArgs = DvdVideoConverter.BuildFfmpegArguments(
            "E:", @"C:\out.mp4", multiAngleInfo, new DvdMp4Options { Encoder = DvdVideoEncoder.Software, AngleNumber = 2 }, "libx264");
        Assert.Contains("-angle", angleArgs);
        Assert.Equal("2", angleArgs[angleArgs.IndexOf("-angle") + 1]);
    }

    [Fact]
    public void IsLikelyDecoyTitle_RejectsTinyVobFakeDurationDecoys()
    {
        // Classic Disney X-Project 32 KB (16-sector) decoy claiming 1h40m duration
        var disneyDecoy = new DvdTitleInfo(2, 1, TimeSpan.FromMinutes(100), Angles: 1, Sectors: 16);
        var realMovie = new DvdTitleInfo(4, 33, TimeSpan.FromMinutes(99), Angles: 2, Sectors: 3_200_000);

        Assert.True(DvdNavigationWalker.IsLikelyDecoyTitle(disneyDecoy));
        Assert.False(DvdNavigationWalker.IsLikelyDecoyTitle(realMovie));
        Assert.Equal(4, DvdNavigationWalker.SelectMainTitle([disneyDecoy, realMovie]).TitleNumber);
    }

    [Fact]
    public void ParseTitlesFromIfoBuffers_ExtractsDurationAnglesAndCellSectors()
    {
        // Build minimal VIDEO_TS.IFO (sector 0 = VMGI_MAT, sector 1 = TT_SRPT with 1 title)
        var vmg = new byte[4096];
        vmg[0xC4 + 3] = 1; // TT_SRPT at sector 1
        int ttOff = 2048;
        vmg[ttOff + 1] = 1; // 1 title
        int e = ttOff + 8;
        vmg[e + 1] = 2;     // 2 angles
        vmg[e + 3] = 12;    // 12 parts
        vmg[e + 6] = 1;     // VTS_01
        vmg[e + 7] = 1;     // TTN 1

        // Build minimal VTS_01_0.IFO (sector 0 = VTSI_MAT, sector 1 = VTS_PTT_SRPT, sector 2 = VTS_PGCIT)
        var vts = new byte[6144];
        vts[0xC8 + 3] = 1; // VTS_PTT_SRPT at sector 1
        vts[0xCC + 3] = 2; // VTS_PGCIT at sector 2

        int pttOff = 2048;
        vts[pttOff + 1] = 1; // 1 title
        vts[pttOff + 8 + 3] = 12; // offset 12 -> pttOff + 12
        vts[pttOff + 12 + 1] = 1; // pgcn = 1

        int pgcitOff = 4096;
        vts[pgcitOff + 1] = 1; // 1 PGC
        vts[pgcitOff + 8 + 4 + 3] = 16; // PGC offset 16 -> pgcitOff + 16

        int pgcOff = pgcitOff + 16;
        vts[pgcOff + 3] = 2; // 2 cells (1 normal + 1 duplicate angle cell)
        // BCD playback time: 01:30:00 @ 25fps (0x01, 0x30, 0x00, 0x40)
        vts[pgcOff + 4] = 0x01;
        vts[pgcOff + 5] = 0x30;
        vts[pgcOff + 6] = 0x00;
        vts[pgcOff + 7] = 0x40;
        vts[pgcOff + 0xE8 + 1] = 0xEC; // cell playback table at pgcOff + 0xEC

        int c0 = pgcOff + 0xEC;
        vts[c0] = 0x40; // first angle cell (blockMode = 1 -> counted)
        vts[c0 + 8 + 3] = 0;      // first_sector = 0
        vts[c0 + 20 + 2] = 0x0F;  // last_sector = 0x0FFF (4096 sectors)
        vts[c0 + 20 + 3] = 0xFF;

        int c1 = c0 + 24;
        vts[c1] = 0xC0; // last angle cell (blockMode = 3 -> skipped!)
        vts[c1 + 20 + 2] = 0x0F;
        vts[c1 + 20 + 3] = 0xFF;

        var parsed = DvdNavigationWalker.ParseTitlesFromIfoBuffers(vmg, new Dictionary<int, byte[]> { [1] = vts });
        Assert.Single(parsed);
        Assert.Equal(1, parsed[0].TitleNumber);
        Assert.Equal(12, parsed[0].Parts);
        Assert.Equal(2, parsed[0].Angles);
        Assert.Equal(TimeSpan.FromMinutes(90), parsed[0].Duration);
        Assert.Equal(4096, parsed[0].Sectors);
    }

    [Fact]
    public void IsXProject99TitleProtected_Detects99TitleMultiFeatureDiscs()
    {
        var normal = new[] { new DvdTitleInfo(1, 16, TimeSpan.FromMinutes(100), 1, 2_500_000) };
        Assert.False(DvdNavigationWalker.IsXProject99TitleProtected(normal));

        var xProject = Enumerable.Range(1, 99)
            .Select(i => i <= 37
                ? new DvdTitleInfo(i, 33, TimeSpan.FromMinutes(99), 2, 3_200_000)
                : new DvdTitleInfo(i, 1, TimeSpan.FromSeconds(15), 1, 500))
            .ToList();
        Assert.True(DvdNavigationWalker.IsXProject99TitleProtected(xProject));
    }

    [Fact]
    public void BuildFfmpegArguments_AppliesDisableTrimAndPreWalkedStreamFlags()
    {
        var info = new DvdVideoInfo(
            TimeSpan.FromMinutes(90),
            720,
            576,
            [new DvdAudioTrack(1, 0, "ac3", 2, "eng", null)],
            [])
        {
            DisableTrim = true
        };
        var options = new DvdMp4Options { Encoder = DvdVideoEncoder.Software };

        var trimArgs = DvdVideoConverter.BuildFfmpegArguments("E:", @"C:\out.mp4", info, options, "libx264", isPreWalkedMpegStream: false);
        Assert.Contains("-trim", trimArgs);
        Assert.Equal("0", trimArgs[trimArgs.IndexOf("-trim") + 1]);

        var preWalkedArgs = DvdVideoConverter.BuildFfmpegArguments(@"C:\temp.mpg", @"C:\out.mp4", info, options, "libx264", isPreWalkedMpegStream: true);
        Assert.DoesNotContain("-f", preWalkedArgs);
        Assert.DoesNotContain("-trim", preWalkedArgs);
        Assert.Equal(@"C:\temp.mpg", preWalkedArgs[preWalkedArgs.IndexOf("-i") + 1]);

        var pipedArgs = DvdVideoConverter.BuildFfmpegArguments("E:", @"C:\out.mp4", info, options, "libx264", isPipedMpegStream: true);
        Assert.Equal("mpeg", pipedArgs[pipedArgs.IndexOf("-f") + 1]);
        Assert.Equal("pipe:0", pipedArgs[pipedArgs.IndexOf("-i") + 1]);
        Assert.DoesNotContain("-nostdin", pipedArgs);
    }

    [Fact]
    public void UnfinalizedDvdReader_DetectsMpeg2PackStartCode()
    {
        Assert.True(UnfinalizedDvdReader.IsAvailable);
        Assert.True(UnfinalizedDvdReader.IsMpeg2PackSector([0x00, 0x00, 0x01, 0xBA, 0x44, 0x00]));
        Assert.False(UnfinalizedDvdReader.IsMpeg2PackSector([0x00, 0x00, 0x00, 0x00, 0x00, 0x00]));
        Assert.False(UnfinalizedDvdReader.IsMpeg2PackSector([0x00, 0x00, 0x01]));
    }

    [Fact]
    public void HasMultipleSameDurationFeatureTitles_DetectsLocalizedMultiEditionDiscs()
    {
        var toyStoryLayout = new[]
        {
            new DvdTitleInfo(1, 35, TimeSpan.FromMinutes(96), 2, 3_079_093),
            new DvdTitleInfo(2, 35, TimeSpan.FromMinutes(96), 2, 3_080_301),
            new DvdTitleInfo(3, 35, TimeSpan.FromMinutes(96), 2, 3_082_272),
            new DvdTitleInfo(5, 1, TimeSpan.FromMinutes(3.5), 1, 87_023),
            new DvdTitleInfo(16, 35, TimeSpan.FromMinutes(96), 2, 3_084_141),
        };

        Assert.False(DvdNavigationWalker.IsXProject99TitleProtected(toyStoryLayout));
        Assert.True(DvdNavigationWalker.HasMultipleSameDurationFeatureTitles(toyStoryLayout));
        var editions = DvdNavigationWalker.GetSameDurationFeatureTitles(toyStoryLayout);
        Assert.Equal([1, 2, 3, 16], editions.Select(t => t.TitleNumber).ToArray());

        var singleFeature = new[]
        {
            new DvdTitleInfo(1, 20, TimeSpan.FromMinutes(100), 1, 2_500_000),
            new DvdTitleInfo(2, 1, TimeSpan.FromMinutes(3), 1, 80_000),
        };
        Assert.False(DvdNavigationWalker.HasMultipleSameDurationFeatureTitles(singleFeature));
    }

    [Fact]
    public void ComputeWalkProgress_PrefersPlayableTimeWhenArccosInflatesTotalLen()
    {
        // Simulate ARccOS-padded totalLen (e.g. ~1770 hours worth of virtual sectors)
        // while playback time is 18 minutes into a 90-minute movie (20%).
        var playableDuration = TimeSpan.FromMinutes(90);
        long currentTimeTicks = 90_000L * (18 * 60);
        var elapsed = TimeSpan.FromMinutes(3);

        var result = DvdNavigationWalker.ComputeWalkProgress(
            currentTimeTicks,
            playableDuration,
            pos: 50_000,
            totalLen: 200_000_000,
            elapsed,
            lastPercent: 19);

        Assert.NotNull(result);
        Assert.Equal(20, result!.Value.Percent);
        Assert.InRange(result.Value.Remaining.TotalMinutes, 11.9, 12.1);
    }

    [Fact]
    public void ComputeWalkProgress_IgnoresBogusTotalLenWhenTimeUnavailable_AndUsesSaneSectorRange()
    {
        Assert.Null(DvdNavigationWalker.ComputeWalkProgress(
            currentTimeTicks: 0,
            playableDuration: TimeSpan.Zero,
            pos: 1000,
            totalLen: 200_000_000,
            elapsed: TimeSpan.FromSeconds(5),
            lastPercent: 0));

        var sane = DvdNavigationWalker.ComputeWalkProgress(
            currentTimeTicks: 0,
            playableDuration: TimeSpan.Zero,
            pos: 50_000,
            totalLen: 200_000,
            elapsed: TimeSpan.FromSeconds(10),
            lastPercent: 10);

        Assert.NotNull(sane);
        Assert.Equal(25, sane!.Value.Percent);
        Assert.Equal(TimeSpan.FromSeconds(30), sane.Value.Remaining);
    }

    [Fact]
    public void ParseTitlesFromIfoBuffers_SumsMultiPgcTitleDurationsAndExtractsChapters()
    {
        static void WriteBe16(byte[] buf, int off, ushort val)
        {
            buf[off] = (byte)(val >> 8);
            buf[off + 1] = (byte)(val & 0xFF);
        }
        static void WriteBe32(byte[] buf, int off, uint val)
        {
            buf[off] = (byte)(val >> 24);
            buf[off + 1] = (byte)((val >> 16) & 0xFF);
            buf[off + 2] = (byte)((val >> 8) & 0xFF);
            buf[off + 3] = (byte)(val & 0xFF);
        }
        static byte ToBcd(int v) => (byte)(((v / 10) << 4) | (v % 10));

        // Synthetic VMG IFO: 1 title with 3 chapters in VTS_01 TTN 1
        var vmg = new byte[4096];
        WriteBe32(vmg, 0xC4, 1); // TT_SRPT at sector 1 (2048)
        WriteBe16(vmg, 2048, 1); // nrTitles = 1
        vmg[2048 + 8 + 1] = 1;   // angles = 1
        WriteBe16(vmg, 2048 + 8 + 2, 3); // parts = 3
        vmg[2048 + 8 + 6] = 1;   // vts = 1
        vmg[2048 + 8 + 7] = 1;   // ttn = 1

        // Synthetic VTS_01_0.IFO: 3 separate PGCs (7:00, 7:00, and 0:00 marker)
        var vts = new byte[8192];
        WriteBe32(vts, 0xC8, 1); // VTS_PTT_SRPT at sector 1 (2048)
        WriteBe32(vts, 0xCC, 2); // VTS_PGCIT at sector 2 (4096)

        WriteBe16(vts, 2048, 1);       // nrPttSrpts = 1
        WriteBe32(vts, 2048 + 4, 23);  // end byte
        WriteBe32(vts, 2048 + 8, 12);  // relPtt[0] = 12
        WriteBe16(vts, 2048 + 12, 1); WriteBe16(vts, 2048 + 14, 1);
        WriteBe16(vts, 2048 + 16, 2); WriteBe16(vts, 2048 + 18, 1);
        WriteBe16(vts, 2048 + 20, 3); WriteBe16(vts, 2048 + 22, 1);

        const int pgcit = 4096;
        WriteBe16(vts, pgcit, 3); // nrPgcs = 3
        for (int p = 0; p < 3; p++)
        {
            uint relPgc = (uint)(64 + p * 300);
            WriteBe32(vts, pgcit + 8 + p * 8 + 4, relPgc);
            int pgc = pgcit + (int)relPgc;
            vts[pgc + 2] = 1; // nrProgs
            vts[pgc + 3] = 1; // nrCells
            vts[pgc + 4] = ToBcd(0);
            vts[pgc + 5] = ToBcd(p < 2 ? 7 : 0);
            vts[pgc + 6] = ToBcd(0);
            vts[pgc + 7] = p < 2 ? (byte)0x80 : (byte)0x84; // 0.16s marker on PGC 3
            WriteBe16(vts, pgc + 0xE6, 0xEC); // progMapRel
            vts[pgc + 0xEC] = 1;
            WriteBe16(vts, pgc + 0xE8, 0xF0); // cellTblRel
            int ce = pgc + 0xF0;
            vts[ce + 4] = vts[pgc + 4];
            vts[ce + 5] = vts[pgc + 5];
            vts[ce + 6] = vts[pgc + 6];
            vts[ce + 7] = vts[pgc + 7];
            uint secStart = (uint)(p * 10000);
            uint secLen = p < 2 ? 9999u : 10u; // 10000 sectors vs 11 sectors
            WriteBe32(vts, ce + 8, secStart);
            WriteBe32(vts, ce + 20, secStart + secLen);
        }

        var parsed = DvdNavigationWalker.ParseTitlesFromIfoBuffers(vmg, new Dictionary<int, byte[]> { [1] = vts });
        var title = Assert.Single(parsed);

        Assert.True(title.IsMultiPgc);
        Assert.Equal(3, title.Parts);
        Assert.Equal(20011, title.Sectors);
        Assert.InRange(title.Duration.TotalMinutes, 13.9, 14.1);
        Assert.NotNull(title.Chapters);
        Assert.Equal(3, title.Chapters!.Count);

        var playable = DvdNavigationWalker.GetPlayableChapters(title);
        Assert.Equal(2, playable.Count);
        Assert.Equal([1, 2], playable.Select(c => c.ChapterNumber).ToArray());

        var choices = DvdNavigationWalker.BuildChapterChoices(title.Chapters);
        Assert.Equal(4, choices.Count);
        Assert.Equal(DvdChapterMode.AllChapters, choices[0].Mode);
        Assert.Equal(0, choices[0].ChapterNumber);
        Assert.Equal(DvdChapterMode.EachChapterSeparately, choices[1].Mode);
        Assert.Equal(0, choices[1].ChapterNumber);
        Assert.Equal(1, choices[2].ChapterNumber);
        Assert.Equal(2, choices[3].ChapterNumber);
    }

    [Fact]
    public void BuildChapterOutputPath_PadsChapterNumbersUniformly()
    {
        string path = DvdNavigationWalker.BuildChapterOutputPath(@"C:\Videos\Pat a Mat 6.mp4", 3, 12);
        Assert.Equal(@"C:\Videos\Pat a Mat 6 - Chapter 03.mp4", path);
    }
}
