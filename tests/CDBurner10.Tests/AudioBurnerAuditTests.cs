using System.Buffers.Binary;
using System.Text;
using CDBurner10.Core.Audio;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Native;
using CDBurner10.Core.Settings;
using CDBurner10.Core.Telemetry;

namespace CDBurner10.Tests;

public sealed class AudioBurnerAuditTests : IDisposable
{
    private readonly string _tempDir;

    public AudioBurnerAuditTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"CDBurner10_AudioBurnerAudit_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    private string WriteWavFile(
        string name,
        ushort audioFormat = 1,
        ushort channels = 2,
        uint sampleRate = 44100,
        ushort bitsPerSample = 16,
        int pcmBytes = 2352)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        ushort blockAlign = (ushort)(channels * (bitsPerSample / 8));
        uint byteRate = sampleRate * blockAlign;

        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(0u);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16u);
        bw.Write(audioFormat);
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(byteRate);
        bw.Write(blockAlign);
        bw.Write(bitsPerSample);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write((uint)pcmBytes);
        bw.Write(new byte[pcmBytes]);

        byte[] bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), (uint)(bytes.Length - 8));

        string path = Path.Combine(_tempDir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static DiscInfoModel MakeDisc(
        OpticalDiscType type,
        string desc,
        bool hasDisc,
        bool isCd,
        bool isBlank,
        bool isNextSessionAllowed,
        long totalBytes = 736_960_512L,
        long freeBytes = 736_960_512L) =>
        new(
            type,
            desc,
            string.Empty,
            totalBytes,
            isBlank ? 0 : Math.Max(0, totalBytes - freeBytes),
            freeBytes,
            isBlank,
            IsErasable: false,
            isCd,
            isNextSessionAllowed,
            hasDisc,
            DvdRegionMask: 0,
            Sessions: []);

    private static AudioCompilation MakeCompilation(params TimeSpan[] durations)
    {
        var comp = new AudioCompilation { Title = "Test Album", Artist = "Test Artist" };
        for (int i = 0; i < durations.Length; i++)
        {
            comp.Tracks.Add(new AudioTrackItem
            {
                FileName = $"track_{i + 1:D2}.wav",
                Title = $"Track {i + 1}",
                Artist = "Test Artist",
                Duration = durations[i]
            });
        }
        return comp;
    }

    [Fact]
    public void PcmSliceStream_PadsShortTracksToRedBookMinimum705600Bytes()
    {
        const int expectedMinBytes = 300 * ScsiOpticalDevice.AudioSectorSize;
        Assert.Equal(705_600, expectedMinBytes);

        byte[] source = new byte[1000];
        Array.Fill<byte>(source, 0x5A);
        using var inner = new MemoryStream(source);
        using var slice = new AudioBurner.PcmSliceStream(inner, start: 0, dataLength: source.Length);

        Assert.Equal(expectedMinBytes, slice.Length);

        byte[] output = new byte[expectedMinBytes + 128];
        int totalRead = 0;
        int read;
        while ((read = slice.Read(output, totalRead, output.Length - totalRead)) > 0)
            totalRead += read;

        Assert.Equal(expectedMinBytes, totalRead);
        Assert.All(output.AsSpan(0, source.Length).ToArray(), b => Assert.Equal((byte)0x5A, b));
        Assert.All(output.AsSpan(source.Length, expectedMinBytes - source.Length).ToArray(), b => Assert.Equal((byte)0, b));
    }

    [Fact]
    public void PcmSliceStream_AlignsLongerTracksToSectorBoundary()
    {
        int rawLength = 305 * ScsiOpticalDevice.AudioSectorSize + 17;
        int expectedLength = 306 * ScsiOpticalDevice.AudioSectorSize;

        byte[] source = new byte[44 + rawLength];
        Array.Fill<byte>(source, 0x33, 44, rawLength);
        using var inner = new MemoryStream(source);
        using var slice = new AudioBurner.PcmSliceStream(inner, start: 44, dataLength: rawLength);

        Assert.Equal(expectedLength, slice.Length);
        Assert.Equal(0, slice.Length % ScsiOpticalDevice.AudioSectorSize);

        slice.Seek(rawLength, SeekOrigin.Begin);
        byte[] tail = new byte[ScsiOpticalDevice.AudioSectorSize];
        int read = slice.Read(tail, 0, tail.Length);
        Assert.Equal(ScsiOpticalDevice.AudioSectorSize - 17, read);
        Assert.All(tail.AsSpan(0, read).ToArray(), b => Assert.Equal((byte)0, b));
    }

    [Fact]
    public void ValidateTrackCount_RejectsZeroAnd100_Accepts1And99()
    {
        Assert.Throws<InvalidOperationException>(() => AudioBurner.ValidateTrackCount(0));
        Assert.Throws<InvalidOperationException>(() => AudioBurner.ValidateTrackCount(100));

        AudioBurner.ValidateTrackCount(1);
        AudioBurner.ValidateTrackCount(99);
    }

    [Fact]
    public void ShouldUseDao_ReturnsFalseForEmptyDriveAndNonCdDiscs()
    {
        var comp = MakeCompilation(TimeSpan.FromSeconds(180));
        var blankDvd = MakeDisc(OpticalDiscType.DvdR, "DVD-R", hasDisc: true, isCd: false, isBlank: true, isNextSessionAllowed: true, 4_700_000_000L, 4_700_000_000L);
        var blankBd = MakeDisc(OpticalDiscType.BdR, "BD-R", hasDisc: true, isCd: false, isBlank: true, isNextSessionAllowed: true, 25_000_000_000L, 25_000_000_000L);
        var appendableCd = MakeDisc(OpticalDiscType.CdR, "CD-R", hasDisc: true, isCd: true, isBlank: false, isNextSessionAllowed: true, 736_960_512L, 500_000_000L);
        var blankCd = MakeDisc(OpticalDiscType.CdR, "CD-R", hasDisc: true, isCd: true, isBlank: true, isNextSessionAllowed: true);

        Assert.False(AudioBurner.ShouldUseDao(comp, AudioGapMode.DaoGapless, true, true, "D", DiscInfoModel.Empty));
        Assert.False(AudioBurner.ShouldUseDao(comp, AudioGapMode.DaoGapless, true, true, "D", blankDvd));
        Assert.False(AudioBurner.ShouldUseDao(comp, AudioGapMode.TaoPause, true, true, "D", blankBd));
        Assert.False(AudioBurner.ShouldUseDao(comp, AudioGapMode.DaoGapless, true, true, "D", appendableCd));

        Assert.True(AudioBurner.ShouldUseDao(comp, AudioGapMode.DaoGapless, false, true, "D", blankCd));
        Assert.True(AudioBurner.ShouldUseDao(comp, AudioGapMode.TaoPause, true, true, "D", blankCd));
    }

    [Fact]
    public void ValidateWritableCdMedia_AllowsBlankAndAppendableCd_RejectsOthers()
    {
        var blankCd = MakeDisc(OpticalDiscType.CdR, "CD-R", hasDisc: true, isCd: true, isBlank: true, isNextSessionAllowed: false);
        var appendableCd = MakeDisc(OpticalDiscType.CdR, "CD-R", hasDisc: true, isCd: true, isBlank: false, isNextSessionAllowed: true);
        var finalizedCd = MakeDisc(OpticalDiscType.CdR, "CD-R", hasDisc: true, isCd: true, isBlank: false, isNextSessionAllowed: false, freeBytes: 0);
        var blankDvd = MakeDisc(OpticalDiscType.DvdR, "DVD-R", hasDisc: true, isCd: false, isBlank: true, isNextSessionAllowed: true, 4_700_000_000L, 4_700_000_000L);

        AudioBurner.ValidateWritableCdMedia(blankCd);
        AudioBurner.ValidateWritableCdMedia(appendableCd);

        Assert.Throws<InvalidOperationException>(() => AudioBurner.ValidateWritableCdMedia(DiscInfoModel.Empty));
        Assert.Throws<InvalidOperationException>(() => AudioBurner.ValidateWritableCdMedia(blankDvd));
        Assert.Throws<InvalidOperationException>(() => AudioBurner.ValidateWritableCdMedia(finalizedCd));
    }

    [Fact]
    public void EstimateTotalSectors_AccountsForPregapMinTrackGapsCrossfadeAndLeadOut()
    {
        // 1 track of 1s -> 150 pregap + 300 min track = 450 sectors
        var shortOne = MakeCompilation(TimeSpan.FromSeconds(1));
        Assert.Equal(450, AudioBurner.EstimateTotalSectors(shortOne, AudioGapMode.DaoGapless, pauseSeconds: 0, crossfadeSeconds: 0));
        Assert.Equal(450 + AudioBurner.NominalLeadOutSectors, AudioBurner.EstimateTotalSectors(shortOne, AudioGapMode.DaoGapless, 0, 0, includeLeadOut: true));

        // 2 tracks of 10s with 2s TaoPause -> 150 + 750 + 150 + 750 = 1800 sectors
        var twoTenSec = MakeCompilation(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        Assert.Equal(1800, AudioBurner.EstimateTotalSectors(twoTenSec, AudioGapMode.TaoPause, pauseSeconds: 2, crossfadeSeconds: 0, useDao: true));

        // 2 tracks of 10s with 3s crossfade -> overlap = 3s -> track1=7s (525) + track2=10s (750) + 150 = 1425 sectors
        Assert.Equal(1425, AudioBurner.EstimateTotalSectors(twoTenSec, AudioGapMode.Crossfade, pauseSeconds: 0, crossfadeSeconds: 3, useDao: true));
    }

    [Fact]
    public void ValidateDiscCapacity_RejectsRedBookOverflowAndOverDiscCapacity()
    {
        // 100 minutes (450,000 audio sectors + 150 pregap = 450,150 > 449,999)
        var overRedBook = MakeCompilation(TimeSpan.FromMinutes(100));
        var hugeDisc = MakeDisc(OpticalDiscType.CdR, "CD-R", true, true, true, true, totalBytes: 2_000_000_000L, freeBytes: 2_000_000_000L);
        var dummyOptions = new AudioBurnOptions
        {
            Drive = null!,
            GapMode = AudioGapMode.DaoGapless
        };

        Assert.Throws<InvalidOperationException>(() =>
            AudioBurner.ValidateDiscCapacity(overRedBook, dummyOptions, hugeDisc, useDao: true));

        // Exactly at 450,000 sectors (449,850 audio + 150 pregap) must also be rejected
        var exact450k = MakeCompilation(TimeSpan.FromSeconds(449_850 / 75.0));
        Assert.Throws<InvalidOperationException>(() =>
            AudioBurner.ValidateDiscCapacity(exact450k, dummyOptions, hugeDisc, useDao: true));

        // 79 min fits on 80 min CD-R (359,845 * 2048 = 736,962,560 bytes)
        var valid79Min = MakeCompilation(TimeSpan.FromMinutes(79));
        var disc80 = MakeDisc(OpticalDiscType.CdR, "CD-R", true, true, true, true, 359_845L * 2048, 359_845L * 2048);
        AudioBurner.ValidateDiscCapacity(valid79Min, dummyOptions, disc80, useDao: true);

        // 81 min exceeds 80 min CD-R
        var over80Min = MakeCompilation(TimeSpan.FromMinutes(81));
        Assert.Throws<InvalidOperationException>(() =>
            AudioBurner.ValidateDiscCapacity(over80Min, dummyOptions, disc80, useDao: true));
    }

    [Fact]
    public void NeedsConversion_RoutesNonRedBookWavAndThrowsForMissingWav()
    {
        string validWav = WriteWavFile("redbook.wav", sampleRate: 44100, channels: 2, bitsPerSample: 16);
        string wav48k = WriteWavFile("48k.wav", sampleRate: 48000, channels: 2, bitsPerSample: 16);
        string wav24b = WriteWavFile("24bit.wav", sampleRate: 44100, channels: 2, bitsPerSample: 24);
        string wavMono = WriteWavFile("mono.wav", sampleRate: 44100, channels: 1, bitsPerSample: 16);
        string missingWav = Path.Combine(_tempDir, "missing.wav");

        var validItem = new AudioTrackItem { FileName = validWav, Duration = TimeSpan.FromSeconds(5) };
        var item48k = new AudioTrackItem { FileName = wav48k, Duration = TimeSpan.FromSeconds(5) };
        var item24b = new AudioTrackItem { FileName = wav24b, Duration = TimeSpan.FromSeconds(5) };
        var itemMono = new AudioTrackItem { FileName = wavMono, Duration = TimeSpan.FromSeconds(5) };
        var missingItem = new AudioTrackItem { FileName = missingWav, Duration = TimeSpan.FromSeconds(5) };

        Assert.False(AudioBurner.NeedsConversion(validItem, useCrossfade: false, useCustomGaps: false, ReplayGainMode.None));
        Assert.True(AudioBurner.NeedsConversion(validItem, useCrossfade: true, useCustomGaps: false, ReplayGainMode.None));
        Assert.True(AudioBurner.NeedsConversion(item48k, useCrossfade: false, useCustomGaps: false, ReplayGainMode.None));
        Assert.True(AudioBurner.NeedsConversion(item24b, useCrossfade: false, useCustomGaps: false, ReplayGainMode.None));
        Assert.True(AudioBurner.NeedsConversion(itemMono, useCrossfade: false, useCustomGaps: false, ReplayGainMode.None));

        Assert.Throws<FileNotFoundException>(() =>
            AudioBurner.NeedsConversion(missingItem, useCrossfade: false, useCustomGaps: false, ReplayGainMode.None));
    }

    [Fact]
    public void EstimateTempWavBytes_SkipsRedBookWavAndDoublesWhenCrossfading()
    {
        string validWav = WriteWavFile("ok.wav", sampleRate: 44100, channels: 2, bitsPerSample: 16);
        string wav48k = WriteWavFile("convert.wav", sampleRate: 48000, channels: 2, bitsPerSample: 16);

        var okComp = new AudioCompilation([new AudioTrackItem { FileName = validWav, Duration = TimeSpan.FromSeconds(10) }]);
        Assert.Equal(0, AudioBurner.EstimateTempWavBytes(okComp, useCrossfade: false, useCustomGaps: false, ReplayGainMode.None));

        var convertComp = new AudioCompilation([new AudioTrackItem { FileName = wav48k, Duration = TimeSpan.FromSeconds(10) }]);
        long single = AudioBurner.EstimateTempWavBytes(convertComp, useCrossfade: false, useCustomGaps: false, ReplayGainMode.None);
        long doubled = AudioBurner.EstimateTempWavBytes(convertComp, useCrossfade: true, useCustomGaps: false, ReplayGainMode.None);

        Assert.Equal(750L * ScsiOpticalDevice.AudioSectorSize + 44, single);
        Assert.Equal(single * 2, doubled);
    }

    [Fact]
    public void TelemetryMappers_ClassifiesMissingFilesAndValidationErrorsWithoutInflatingEncodingOrTool()
    {
        Assert.Equal(TelemetryErrorCategory.Validation, TelemetryMappers.MapExceptionToErrorCategory(new FileNotFoundException("missing.wav")));
        Assert.Equal(TelemetryErrorCategory.Validation, TelemetryMappers.MapExceptionToErrorCategory(new DirectoryNotFoundException("missing dir")));

        Assert.Equal(TelemetryErrorCategory.Validation, TelemetryMappers.MapExceptionToErrorCategory(new InvalidOperationException("No audio tracks in compilation.")));
        Assert.Equal(TelemetryErrorCategory.Validation, TelemetryMappers.MapExceptionToErrorCategory(new InvalidOperationException("No writable CD-R/CD-RW disc detected in the selected drive.")));
        Assert.Equal(TelemetryErrorCategory.Validation, TelemetryMappers.MapExceptionToErrorCategory(new InvalidOperationException("Inserted media (DVD-R) is not a CD. Audio CD burning requires a writable CD-R or CD-RW disc.")));
        Assert.Equal(TelemetryErrorCategory.Validation, TelemetryMappers.MapExceptionToErrorCategory(new InvalidOperationException("The inserted CD is finalized or not writable. Insert a blank or appendable CD-R/CD-RW disc.")));
        Assert.Equal(TelemetryErrorCategory.Validation, TelemetryMappers.MapExceptionToErrorCategory(new InvalidOperationException("Drive 'ASUS' does not support Audio CD burning.")));
        Assert.Equal(TelemetryErrorCategory.Validation, TelemetryMappers.MapExceptionToErrorCategory(new InvalidOperationException("Audio CDs support at most 99 tracks (compilation has 100).")));
        Assert.Equal(TelemetryErrorCategory.Validation, TelemetryMappers.MapExceptionToErrorCategory(new InvalidOperationException("Audio CD exceeds the inserted disc capacity.")));

        // Real encoding/tool errors still map to EncodingOrTool; real I/O errors still map to IoOrMedia
        Assert.Equal(TelemetryErrorCategory.EncodingOrTool, TelemetryMappers.MapExceptionToErrorCategory(new InvalidOperationException("ffmpeg failed")));
        Assert.Equal(TelemetryErrorCategory.IoOrMedia, TelemetryMappers.MapExceptionToErrorCategory(new IOException("SYNCHRONIZE CACHE failed")));
    }

    [Fact]
    public void ResolveEffectiveAudioMode_ReflectsDaoPromotionForTaoPause()
    {
        Assert.Equal(TelemetryAudioMode.Tao, AudioBurner.ResolveEffectiveAudioMode(AudioGapMode.TaoPause, useDao: false));
        Assert.Equal(TelemetryAudioMode.Dao, AudioBurner.ResolveEffectiveAudioMode(AudioGapMode.TaoPause, useDao: true));
        Assert.Equal(TelemetryAudioMode.Dao, AudioBurner.ResolveEffectiveAudioMode(AudioGapMode.DaoGapless, useDao: true));
        Assert.Equal(TelemetryAudioMode.CustomGaps, AudioBurner.ResolveEffectiveAudioMode(AudioGapMode.CustomGaps, useDao: true));
        Assert.Equal(TelemetryAudioMode.Crossfade, AudioBurner.ResolveEffectiveAudioMode(AudioGapMode.Crossfade, useDao: true));
    }

    [Fact]
    public void BuildDaoTracks_CustomGaps_PassesTrack2PreGapAsIndex00AndDoesNotDoubleTrack1()
    {
        var comp = new AudioCompilation();
        comp.Tracks.Add(new AudioTrackItem
        {
            FileName = "t1.wav",
            Title = "One",
            Artist = "Artist",
            Duration = TimeSpan.FromSeconds(10),
            PreGap = TimeSpan.FromSeconds(2),
            PostGap = TimeSpan.FromSeconds(1)
        });
        comp.Tracks.Add(new AudioTrackItem
        {
            FileName = "t2.wav",
            Title = "Two",
            Artist = "Artist",
            Duration = TimeSpan.FromSeconds(10),
            PreGap = TimeSpan.FromSeconds(3),
            PostGap = TimeSpan.Zero
        });
        comp.Tracks.Add(new AudioTrackItem
        {
            FileName = "t3.wav",
            Title = "Three",
            Artist = "Artist",
            Duration = TimeSpan.FromSeconds(10),
            PreGap = TimeSpan.FromSeconds(4),
            PostGap = TimeSpan.Zero
        });

        var daoTracks = AudioBurner.BuildDaoTracks(comp, ["t1.wav", "t2.wav", "t3.wav"], AudioGapMode.CustomGaps, pauseSeconds: 2);

        // Track 1 keeps mandatory 150-sector (2s) pregap without doubling
        Assert.Equal(150, daoTracks[0].PreGapSectors);
        // Track 2+ receive their custom PreGap as Red Book INDEX 00 sectors
        Assert.Equal(225, daoTracks[1].PreGapSectors);
        Assert.Equal(300, daoTracks[2].PreGapSectors);

        // EstimateTotalSectors matches without doubling Track 1's 2s pregap
        // T1 pregap=150, T1 audio+post=11s (825), T2 pregap=225, T2 audio=750, T3 pregap=300, T3 audio=750 => 3000
        long est = AudioBurner.EstimateTotalSectors(comp, AudioGapMode.CustomGaps, pauseSeconds: 2, crossfadeSeconds: 0, useDao: true);
        Assert.Equal(3000, est);

        // Track 1 pregap > 2s (e.g. 5s = 375 sectors) uses 375, not 150 + 375 = 525
        comp.Tracks[0].PreGap = TimeSpan.FromSeconds(5);
        var daoTracksLongT1 = AudioBurner.BuildDaoTracks(comp, ["t1.wav", "t2.wav", "t3.wav"], AudioGapMode.CustomGaps, pauseSeconds: 2);
        Assert.Equal(375, daoTracksLongT1[0].PreGapSectors);
        Assert.Equal(3225, AudioBurner.EstimateTotalSectors(comp, AudioGapMode.CustomGaps, pauseSeconds: 2, crossfadeSeconds: 0, useDao: true));
    }

    [Fact]
    public void NeedsConversion_CustomGaps_OnlyConvertsForPostGapNotPreGap()
    {
        string validWav = WriteWavFile("customgap.wav", sampleRate: 44100, channels: 2, bitsPerSample: 16);
        var preGapOnly = new AudioTrackItem
        {
            FileName = validWav,
            Duration = TimeSpan.FromSeconds(10),
            PreGap = TimeSpan.FromSeconds(3),
            PostGap = TimeSpan.Zero
        };
        var withPostGap = new AudioTrackItem
        {
            FileName = validWav,
            Duration = TimeSpan.FromSeconds(10),
            PreGap = TimeSpan.Zero,
            PostGap = TimeSpan.FromSeconds(1)
        };

        Assert.False(AudioBurner.NeedsConversion(preGapOnly, useCrossfade: false, useCustomGaps: true, ReplayGainMode.None));
        Assert.True(AudioBurner.NeedsConversion(withPostGap, useCrossfade: false, useCustomGaps: true, ReplayGainMode.None));
    }

    [Fact]
    public void ValidateDiscCapacity_ExactEdgeBlankDiscAccountsForTrack1PreGap()
    {
        const long discSectors = 359_845L; // Standard 80-min CD-R FreeSectorsOnMedia starting at LBA 0
        var disc80 = MakeDisc(OpticalDiscType.CdR, "CD-R", true, true, isBlank: true, isNextSessionAllowed: true, discSectors * 2048, discSectors * 2048);
        var dummyOptions = new AudioBurnOptions
        {
            Drive = null!,
            GapMode = AudioGapMode.DaoGapless
        };

        // Exact edge: 359,845 audio sectors (+150 pregap in LBA -150..-1) MUST fit on blank disc
        var exactEdge = MakeCompilation(TimeSpan.FromSeconds(discSectors / 75.0));
        AudioBurner.ValidateDiscCapacity(exactEdge, dummyOptions, disc80, useDao: true);

        // One sector over MUST fail
        var oneOver = MakeCompilation(TimeSpan.FromSeconds((discSectors + 1) / 75.0));
        Assert.Throws<InvalidOperationException>(() =>
            AudioBurner.ValidateDiscCapacity(oneOver, dummyOptions, disc80, useDao: true));
    }

    [Fact]
    public async Task WaitForNextCopyAsync_StopsWithoutCallbackOrWhenCancelled_ProceedsWhenConfirmed()
    {
        var noCallback = new AudioBurnOptions { Drive = null!, Copies = 2, ConfirmNextCopyAsync = null };
        Assert.False(await AudioBurner.WaitForNextCopyAsync(noCallback, nextCopy: 2, totalCopies: 2, CancellationToken.None));

        var declined = new AudioBurnOptions
        {
            Drive = null!,
            Copies = 2,
            ConfirmNextCopyAsync = (_, _, _) => Task.FromResult(false)
        };
        Assert.False(await AudioBurner.WaitForNextCopyAsync(declined, nextCopy: 2, totalCopies: 2, CancellationToken.None));

        int capturedNext = 0, capturedTotal = 0;
        var accepted = new AudioBurnOptions
        {
            Drive = null!,
            Copies = 3,
            ConfirmNextCopyAsync = (n, t, _) =>
            {
                capturedNext = n;
                capturedTotal = t;
                return Task.FromResult(true);
            }
        };
        Assert.True(await AudioBurner.WaitForNextCopyAsync(accepted, nextCopy: 2, totalCopies: 3, CancellationToken.None));
        Assert.Equal(2, capturedNext);
        Assert.Equal(3, capturedTotal);
    }

    [Fact]
    public void TestBurn_SkipsEjectAndRejectsImapiTaoSimulation()
    {
        var normal = new AudioBurnOptions { Drive = null!, EjectAfterBurn = true, TestBurn = false };
        var testBurn = new AudioBurnOptions { Drive = null!, EjectAfterBurn = true, TestBurn = true };

        Assert.True(AudioBurner.ShouldEjectAfterBurn(normal, isCancelled: false));
        Assert.False(AudioBurner.ShouldEjectAfterBurn(normal, isCancelled: true));
        Assert.False(AudioBurner.ShouldEjectAfterBurn(testBurn, isCancelled: false));

        AudioBurner.ValidateImapiTaoTestBurn(testBurn: false);
        Assert.Throws<NotSupportedException>(() => AudioBurner.ValidateImapiTaoTestBurn(testBurn: true));
    }
}
