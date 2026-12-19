using System.Buffers.Binary;
using System.Text;
using CDBurner10.Core.Native;

namespace CDBurner10.Tests;

public sealed class DiscMediaIdParserTests
{
    [Fact]
    public void ParseCdAtip_Ritek97m15s17f_MatchesManufacturerAndTimes()
    {
        var buf = new byte[20];
        BinaryPrimitives.WriteUInt16BigEndian(buf, 18);
        buf[8] = 97;
        buf[9] = 15;
        buf[10] = 17;
        buf[12] = 79;
        buf[13] = 59;
        buf[14] = 70;

        var info = DiscMediaIdParser.ParseCdAtip(buf);

        Assert.NotNull(info);
        Assert.Equal("ATIP", info.Format);
        Assert.Equal("97m15s17f", info.DiscId);
        Assert.Equal("Ritek Co.", info.Manufacturer);
        Assert.Equal("97m15s17f", info.StartTimeOfLeadIn);
        Assert.Equal("79m59s70f", info.LastPossibleStartTimeOfLeadOut);
    }

    [Theory]
    [InlineData(97, 24, 1, "Taiyo Yuden Co., Ltd.")]
    [InlineData(97, 26, 66, "CMC Magnetics Corp.")]
    [InlineData(97, 27, 28, "Princo Corp.")]
    [InlineData(97, 34, 23, "Mitsubishi Chemical Corp.")]
    public void LookupCdAtipManufacturer_KnownCodes_ResolveExpectedPlant(byte m, byte s, byte f, string expected)
    {
        Assert.Equal(expected, DiscMediaIdParser.LookupCdAtipManufacturer(m, s, f));
    }

    [Fact]
    public void ParseDvdPlusAdip_ValidBuffer_ParsesMidAndManufacturer()
    {
        var buf = new byte[68];
        BinaryPrimitives.WriteUInt16BigEndian(buf, 66);
        int p = 4;
        Encoding.ASCII.GetBytes("MCC\0\0\0\0\0").CopyTo(buf, p + 19);
        Encoding.ASCII.GetBytes("004").CopyTo(buf, p + 27);
        buf[p + 30] = 0;

        var info = DiscMediaIdParser.ParseDvdPlusAdip(buf);

        Assert.NotNull(info);
        Assert.Equal("ADIP", info.Format);
        Assert.Equal("MCC-004-00", info.DiscId);
        Assert.Equal("Mitsubishi Chemical Corp.", info.Manufacturer);
        Assert.Null(info.StartTimeOfLeadIn);
        Assert.Null(info.LastPossibleStartTimeOfLeadOut);
    }

    [Fact]
    public void ParseDvdMinusPrePit_Field3AndField4_StitchesMidAndManufacturer()
    {
        var buf = new byte[68];
        BinaryPrimitives.WriteUInt16BigEndian(buf, 66);
        int p = 4;
        buf[p + 0] = 0x01;
        buf[p + 8] = 0x02;
        buf[p + 16] = 0x03;
        Encoding.ASCII.GetBytes("MCC 03").CopyTo(buf, p + 17);
        buf[p + 24] = 0x04;
        Encoding.ASCII.GetBytes("RG20\0\0").CopyTo(buf, p + 25);

        var info = DiscMediaIdParser.ParseDvdMinusPrePit(buf);

        Assert.NotNull(info);
        Assert.Equal("Pre-pit", info.Format);
        Assert.Equal("MCC 03RG20", info.DiscId);
        Assert.Equal("Mitsubishi Chemical Corp.", info.Manufacturer);
    }

    [Fact]
    public void ParseBdDiscInfo_ValidDiHeader_ParsesMidAndManufacturer()
    {
        var buf = new byte[120];
        BinaryPrimitives.WriteUInt16BigEndian(buf, 114);
        int p = 4;
        buf[p + 0] = (byte)'D';
        buf[p + 1] = (byte)'I';
        Encoding.ASCII.GetBytes("VERBAT").CopyTo(buf, p + 100);
        Encoding.ASCII.GetBytes("IMe").CopyTo(buf, p + 106);
        buf[p + 109] = 0;

        var info = DiscMediaIdParser.ParseBdDiscInfo(buf);

        Assert.NotNull(info);
        Assert.Equal("DI", info.Format);
        Assert.Equal("VERBAT-IMe-00", info.DiscId);
        Assert.Equal("Verbatim", info.Manufacturer);
    }

    [Fact]
    public void Parsers_EmptyOrInvalidBuffers_ReturnNull()
    {
        Assert.Null(DiscMediaIdParser.ParseCdAtip(new byte[4]));
        Assert.Null(DiscMediaIdParser.ParseCdAtip(new byte[20]));
        Assert.Null(DiscMediaIdParser.ParseDvdPlusAdip(new byte[40]));
        Assert.Null(DiscMediaIdParser.ParseDvdMinusPrePit(new byte[40]));
        Assert.Null(DiscMediaIdParser.ParseBdDiscInfo(new byte[120]));
    }
}
