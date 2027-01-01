using CDBurner10.Core.Audio;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Native;

namespace CDBurner10.Tests;

public sealed class CdTextTests
{
    [Fact]
    public void BuildCdTextPacks_IncludesTitlesPerformersSizeInfo_AndRoundTripsWithParser()
    {
        var tracks = new List<ScsiOpticalDevice.DaoAudioTrack>
        {
            new("t1.wav", "Bohemian Rhapsody", "Queen", 0),
            new("t2.wav", "Hotel California", "Eagles", 150),
            new("t3.wav", "Stairway to Heaven", "Led Zeppelin", 150)
        };

        byte[] packs = ScsiOpticalDevice.BuildCdTextPacks("Classic Rock Mix", "Various Artists", tracks);

        Assert.NotEmpty(packs);
        Assert.Equal(0, packs.Length % 18);
        int packCount = packs.Length / 18;
        Assert.True(packCount >= 5); // at least title + performer + 3x 0x8F

        // Verify sequence numbers and CRC-16-CCITT on every 18-byte pack
        int titlePacks = 0;
        int performerPacks = 0;
        int sizeInfoPacks = 0;
        for (int i = 0; i < packCount; i++)
        {
            var p = packs.AsSpan(i * 18, 18);
            Assert.Equal((byte)i, p[2]); // Monotonic sequence number
            AssertValidPackCrc(p);

            switch (p[0])
            {
                case 0x80: titlePacks++; break;
                case 0x81: performerPacks++; break;
                case 0x8F: sizeInfoPacks++; break;
            }
        }

        Assert.True(titlePacks > 0);
        Assert.True(performerPacks > 0);
        Assert.Equal(3, sizeInfoPacks);

        // Verify mandatory 3-pack 0x8F Size Information block at the end
        var sizeInfo = new byte[36];
        for (int k = 0; k < 3; k++)
        {
            var p = packs.AsSpan((packCount - 3 + k) * 18, 18);
            Assert.Equal(0x8F, p[0]);
            Assert.Equal((byte)k, p[1]); // ID2 = 0, 1, 2
            Assert.Equal(0x00, p[3]);    // Block 0, charPos 0
            p.Slice(4, 12).CopyTo(sizeInfo.AsSpan(k * 12, 12));
        }

        Assert.Equal(0x00, sizeInfo[0]); // ISO 8859-1
        Assert.Equal(1, sizeInfo[1]);    // First track
        Assert.Equal(3, sizeInfo[2]);    // Last track
        Assert.Equal(0x00, sizeInfo[3]); // Copyright
        Assert.Equal((byte)titlePacks, sizeInfo[4]);
        Assert.Equal((byte)performerPacks, sizeInfo[5]);
        Assert.Equal(3, sizeInfo[4 + 15]);
        Assert.Equal((byte)(packCount - 1), sizeInfo[20]); // Last sequence number
        Assert.Equal(0x09, sizeInfo[28]);                  // English language code

        // Round-trip through CdAudioDevice.ParseCdTextBuffer (4-byte READ TOC header + packs)
        var tocBuf = new byte[4 + packs.Length];
        int dataLen = packs.Length + 2;
        tocBuf[0] = (byte)(dataLen >> 8);
        tocBuf[1] = (byte)(dataLen & 0xFF);
        Buffer.BlockCopy(packs, 0, tocBuf, 4, packs.Length);

        var parsed = CdAudioDevice.ParseCdTextBuffer(tocBuf);
        Assert.Equal("Classic Rock Mix", parsed["TITLE0"]);
        Assert.Equal("Bohemian Rhapsody", parsed["TITLE1"]);
        Assert.Equal("Hotel California", parsed["TITLE2"]);
        Assert.Equal("Stairway to Heaven", parsed["TITLE3"]);
        Assert.Equal("Various Artists", parsed["PERFORMER0"]);
        Assert.Equal("Queen", parsed["PERFORMER1"]);
        Assert.Equal("Eagles", parsed["PERFORMER2"]);
        Assert.Equal("Led Zeppelin", parsed["PERFORMER3"]);
    }

    [Fact]
    public void BuildCdTextPacks_EmptyMetadata_ReturnsEmpty()
    {
        var tracks = new List<ScsiOpticalDevice.DaoAudioTrack>
        {
            new("t1.wav", "", "", 0),
            new("t2.wav", "   ", "", 0)
        };

        byte[] packs = ScsiOpticalDevice.BuildCdTextPacks("", "", tracks);
        Assert.Empty(packs);
    }

    [Theory]
    [InlineData(4, 1)]
    [InlineData(5, 5)]
    [InlineData(6, 3)]
    [InlineData(7, 7)]
    [InlineData(8, 2)]
    public void BuildCdTextSubChannels_Packs6BitRwSymbols_AndCyclesCleanly(int packCount, int expectedFrames)
    {
        var packs = new byte[packCount * 18];
        for (int i = 0; i < packs.Length; i++)
            packs[i] = (byte)((i * 37 + 11) & 0xFF);

        byte[][] frames = ScsiOpticalDevice.BuildCdTextSubChannels(packs);
        Assert.Equal(expectedFrames, frames.Length);

        // Verify every frame is 96 bytes with P/Q bits (0xC0) zeroed and unpacks back to the cyclic 18-byte packs
        int packIdx = 0;
        foreach (var frame in frames)
        {
            Assert.Equal(96, frame.Length);
            Assert.All(frame, b => Assert.Equal(0, b & 0xC0));

            var unpacked72 = new byte[72];
            int dst = 0;
            for (int i = 0; i < 96; i += 4)
            {
                unpacked72[dst] = (byte)(((frame[i] << 2) & 0xFC) | ((frame[i + 1] >> 4) & 0x03));
                unpacked72[dst + 1] = (byte)(((frame[i + 1] << 4) & 0xF0) | ((frame[i + 2] >> 2) & 0x0F));
                unpacked72[dst + 2] = (byte)(((frame[i + 2] << 6) & 0xC0) | (frame[i + 3] & 0x3F));
                dst += 3;
            }

            for (int j = 0; j < 4; j++)
            {
                var expectedPack = packs.AsSpan(packIdx * 18, 18).ToArray();
                var actualPack = unpacked72.AsSpan(j * 18, 18).ToArray();
                Assert.Equal(expectedPack, actualPack);
                packIdx = (packIdx + 1) % packCount;
            }
        }

        // Cyclic sequence must end aligned on pack 0
        Assert.Equal(0, packIdx);
    }

    [Fact]
    public void ParseLeadInFromDiscInfo_ComputesAtipLengthAndFallbacks()
    {
        var discInfo = new byte[34];
        discInfo[17] = 97;
        discInfo[18] = 26;
        discInfo[19] = 66;

        var (min, sec, frame, len) = ScsiOpticalDevice.ParseLeadInFromDiscInfo(discInfo);
        Assert.Equal((byte)97, min);
        Assert.Equal((byte)26, sec);
        Assert.Equal((byte)66, frame);
        Assert.Equal(450000 - ((97 * 60 + 26) * 75 + 66), len);

        var (_, _, _, fallbackLen) = ScsiOpticalDevice.ParseLeadInFromDiscInfo(new byte[34]);
        Assert.Equal(4500, fallbackLen);
    }

    [Fact]
    public void BuildSaoCueSheet_SetsLeadInDataForm0x41ForCdText_AndIncludesPreGaps()
    {
        var tracks = new List<(int Sectors, int PreGap)>
        {
            (1000, 0),
            (1200, 150) // 2-second inter-track pause
        };

        byte[] cueWithCdText = ScsiOpticalDevice.BuildSaoCueSheet(tracks, includeCdText: true, (97, 26, 66));
        // Lead-in entry
        Assert.Equal(0x01, cueWithCdText[0]);
        Assert.Equal(0x00, cueWithCdText[1]);
        Assert.Equal(0x00, cueWithCdText[2]);
        Assert.Equal(0x41, cueWithCdText[3]); // R-W subchannel CD-Text in Lead-In
        Assert.Equal(97, cueWithCdText[5]);
        Assert.Equal(26, cueWithCdText[6]);
        Assert.Equal(66, cueWithCdText[7]);

        byte[] cueNoCdText = ScsiOpticalDevice.BuildSaoCueSheet(tracks, includeCdText: false);
        Assert.Equal(0x01, cueNoCdText[3]); // Standard Lead-In without host R-W
        Assert.Equal(0, cueNoCdText[5]);
        Assert.Equal(0, cueNoCdText[6]);
        Assert.Equal(0, cueNoCdText[7]);

        // Entries: Lead-in (0), T1 I0 (1), T1 I1 (2), T2 I0 (3), T2 I1 (4), Lead-out (5) = 6 entries * 8 bytes
        Assert.Equal(48, cueWithCdText.Length);
        // Track 2 Index 00 at 150 + 1000 = 1150 sectors = 00:15:25
        Assert.Equal(0x02, cueWithCdText[3 * 8 + 1]);
        Assert.Equal(0x00, cueWithCdText[3 * 8 + 2]);
        // Track 2 Index 01 at 1150 + 150 = 1300 sectors = 00:17:25
        Assert.Equal(0x02, cueWithCdText[4 * 8 + 1]);
        Assert.Equal(0x01, cueWithCdText[4 * 8 + 2]);
    }

    [Fact]
    public void AudioBurner_ShouldUseDao_PromotesTaoPauseWhenCdTextAndFinalizeEnabled()
    {
        var comp = new AudioCompilation { Title = "My Album", Artist = "My Artist" };
        comp.Tracks.Add(new AudioTrackItem { FileName = "a.wav", Title = "Song A", Artist = "Artist A" });
        comp.Tracks.Add(new AudioTrackItem { FileName = "b.wav", Title = "Song B", Artist = "Artist B" });

        Assert.True(AudioBurner.ShouldUseDao(
            comp, AudioGapMode.TaoPause, enableCdText: true, finalizeDisc: true, driveLetter: "D", isBlankOrUnknownDisc: true));

        var daoTracks = AudioBurner.BuildDaoTracks(comp, ["a.wav", "b.wav"], AudioGapMode.TaoPause, pauseSeconds: 2);
        Assert.Equal(0, daoTracks[0].PreGapSectors);
        Assert.Equal(150, daoTracks[1].PreGapSectors); // 2s * 75 sectors/sec

        Assert.False(AudioBurner.ShouldUseDao(
            comp, AudioGapMode.TaoPause, enableCdText: false, finalizeDisc: true, driveLetter: "D", isBlankOrUnknownDisc: true));

        Assert.False(AudioBurner.ShouldUseDao(
            comp, AudioGapMode.TaoPause, enableCdText: true, finalizeDisc: false, driveLetter: "D", isBlankOrUnknownDisc: true));
    }

    private static void AssertValidPackCrc(ReadOnlySpan<byte> pack18)
    {
        ushort crc = 0;
        for (int i = 0; i < 16; i++)
        {
            crc ^= (ushort)(pack18[i] << 8);
            for (int b = 0; b < 8; b++)
            {
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
            }
        }
        ushort expected = (ushort)~crc;
        ushort actual = (ushort)((pack18[16] << 8) | pack18[17]);
        Assert.Equal(expected, actual);
    }
}
