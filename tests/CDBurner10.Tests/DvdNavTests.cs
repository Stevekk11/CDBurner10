using CDBurner10.Core.Burning;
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
}
