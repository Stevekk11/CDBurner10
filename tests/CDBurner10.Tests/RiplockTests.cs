using System.Buffers.Binary;
using System.Text;
using CDBurner10.Core.Native;
using CDBurner10.Core.Settings;

namespace CDBurner10.Tests;

public sealed class RiplockTests
{
    private static byte[] BuildModeSense10Page30(byte pageByte, byte byte2, byte byte3, byte[] maskOverrides)
    {
        // 8-byte MODE SENSE (10) header + 2-byte page header + 14-byte payload = 24 bytes
        var buf = new byte[24];
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(0, 2), (ushort)(buf.Length - 2));
        buf[8] = pageByte;
        buf[9] = 14; // 14-byte Mode Page 0x30 payload per GH24NSD1 report
        buf[10] = 0x11;
        buf[11] = 0x11;
        buf[12] = byte2;
        buf[13] = byte3;
        if (maskOverrides.Length > 0)
            Buffer.BlockCopy(maskOverrides, 0, buf, 10, Math.Min(maskOverrides.Length, 14));
        return buf;
    }

    [Fact]
    public void AppSettings_UnlockDvdRiplock_DefaultsToTrue()
    {
        var settings = new AppSettings();
        Assert.True(settings.UnlockDvdRiplock);
    }

    [Theory]
    [InlineData("HL-DT-ST", true)]
    [InlineData("hl-dt-st", true)]
    [InlineData("PIONEER ", false)]
    [InlineData("MATSHITA", false)]
    public void IsHlDtStVendor_IdentifiesExpectedVendor(string vendorField, bool expected)
    {
        var inq = new byte[36];
        Encoding.ASCII.GetBytes(vendorField.PadRight(8)).CopyTo(inq, 8);
        Assert.Equal(expected, ScsiOpticalDevice.IsHlDtStVendor(inq));
    }

    [Fact]
    public void BuildRiplockModeSelectBuffer_UnlocksAndRestoresPage30()
    {
        byte[] current = BuildModeSense10Page30(0xB0, 0x00, 0x00, []); // 0x30 | PS(0x80)
        byte[] changeable = BuildModeSense10Page30(0x30, 0x00, 0x00,
            [0x00, 0x00, 0xFF, 0xFF, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);

        byte[]? unlockBuf = ScsiOpticalDevice.BuildRiplockModeSelectBuffer(
            current, changeable, unlock: true, out bool alreadyUnlock);

        Assert.NotNull(unlockBuf);
        Assert.False(alreadyUnlock);
        Assert.Equal(24, unlockBuf!.Length);
        Assert.Equal(0x30, unlockBuf[8]);  // PS bit cleared for MODE SELECT
        Assert.Equal(14, unlockBuf[9]);
        Assert.Equal(0x01, unlockBuf[13]); // payload byte 3 set to 0x01

        // Passing the unlocked payload back is idempotent
        byte[] unlockedCurrent = BuildModeSense10Page30(0x30, 0x00, 0x01, []);
        byte[]? noopBuf = ScsiOpticalDevice.BuildRiplockModeSelectBuffer(
            unlockedCurrent, changeable, unlock: true, out bool alreadyTrue);
        Assert.NotNull(noopBuf);
        Assert.True(alreadyTrue);

        // Restoring resets payload byte 3 back to 0x00
        byte[]? restoreBuf = ScsiOpticalDevice.BuildRiplockModeSelectBuffer(
            unlockedCurrent, changeable, unlock: false, out bool alreadyFalse);
        Assert.NotNull(restoreBuf);
        Assert.False(alreadyFalse);
        Assert.Equal(0x00, restoreBuf![13]);
    }

    [Fact]
    public void BuildRiplockModeSelectBuffer_ReturnsNullWhenByte3NotChangeable()
    {
        byte[] current = BuildModeSense10Page30(0x30, 0x00, 0x00, []);
        byte[] nonWritableMask = BuildModeSense10Page30(0x30, 0x00, 0x00, new byte[14]);

        Assert.Null(ScsiOpticalDevice.BuildRiplockModeSelectBuffer(
            current, nonWritableMask, unlock: true, out _));
    }

    [Fact]
    public void ParseRiplockState_DetectsActiveUnlockedAndUnknown()
    {
        byte[] mask = BuildModeSense10Page30(0x30, 0x00, 0x00,
            [0x00, 0x00, 0xFF, 0xFF, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        byte[] locked = BuildModeSense10Page30(0xB0, 0x00, 0x00, []);
        byte[] unlocked = BuildModeSense10Page30(0xB0, 0x00, 0x01, []);
        byte[] nonWritableMask = BuildModeSense10Page30(0x30, 0x00, 0x00, new byte[14]);

        Assert.Equal(RiplockState.Active, ScsiOpticalDevice.ParseRiplockState(locked, mask));
        Assert.Equal(RiplockState.Unlocked, ScsiOpticalDevice.ParseRiplockState(unlocked, mask));
        Assert.Equal(RiplockState.Unknown, ScsiOpticalDevice.ParseRiplockState(locked, nonWritableMask));
    }

    private static byte[] BuildPhysicalFormatInfo(int layers)
    {
        var buf = new byte[24];
        buf[0] = 0x08;
        buf[1] = 0x02;
        buf[4] = 0x01; // DVD-ROM BookType=0, ver=1
        buf[5] = 0x02;
        buf[6] = (byte)(((layers - 1) & 0x03) << 5 | 0x01);
        return buf;
    }

    private static byte[] BuildDiscInfo51(int discStatus, int lastSessionStatus)
    {
        var buf = new byte[34];
        buf[0] = 0x00;
        buf[1] = 0x20;
        buf[2] = (byte)((discStatus & 0x03) | ((lastSessionStatus & 0x03) << 2));
        return buf;
    }

    [Fact]
    public void IsFinalizedSingleLayerDvdMedia_IncludesFinalizedSingleLayerAndExcludesUnfinalizedAndDualLayer()
    {
        byte[] singleLayer = BuildPhysicalFormatInfo(1);
        byte[] dualLayer = BuildPhysicalFormatInfo(2);
        byte[] finalizedInfo = BuildDiscInfo51(discStatus: 2, lastSessionStatus: 3);
        byte[] unfinalizedInfo = BuildDiscInfo51(discStatus: 1, lastSessionStatus: 1);
        byte[] blankInfo = BuildDiscInfo51(discStatus: 0, lastSessionStatus: 0);

        // Finalized single-layer pressed DVD-ROM and finalized writable DVDs qualify
        Assert.True(ScsiOpticalDevice.IsFinalizedSingleLayerDvdMedia(0x0010, singleLayer, finalizedInfo));
        Assert.True(ScsiOpticalDevice.IsFinalizedSingleLayerDvdMedia(0x0011, singleLayer, finalizedInfo)); // DVD-R
        Assert.True(ScsiOpticalDevice.IsFinalizedSingleLayerDvdMedia(0x001B, singleLayer, finalizedInfo)); // DVD+R
        Assert.True(ScsiOpticalDevice.IsFinalizedSingleLayerDvdMedia(0x0014, singleLayer, finalizedInfo)); // DVD-RW
        Assert.True(ScsiOpticalDevice.IsFinalizedSingleLayerDvdMedia(0x001A, singleLayer, finalizedInfo)); // DVD+RW

        // Unfinalized / incomplete / blank DVDs are strictly excluded
        Assert.False(ScsiOpticalDevice.IsFinalizedSingleLayerDvdMedia(0x0011, singleLayer, unfinalizedInfo));
        Assert.False(ScsiOpticalDevice.IsFinalizedSingleLayerDvdMedia(0x001B, singleLayer, unfinalizedInfo));
        Assert.False(ScsiOpticalDevice.IsFinalizedSingleLayerDvdMedia(0x0014, singleLayer, unfinalizedInfo));
        Assert.False(ScsiOpticalDevice.IsFinalizedSingleLayerDvdMedia(0x0011, singleLayer, blankInfo));
        Assert.False(ScsiOpticalDevice.IsFinalizedSingleLayerDvdMedia(0x0011, singleLayer, [])); // Missing 0x51 on writable

        // Dual-layer DVDs, CDs, and Blu-rays are excluded
        Assert.False(ScsiOpticalDevice.IsFinalizedSingleLayerDvdMedia(0x0010, dualLayer, finalizedInfo));
        Assert.False(ScsiOpticalDevice.IsFinalizedSingleLayerDvdMedia(0x0015, dualLayer, finalizedInfo)); // DVD-R DL
        Assert.False(ScsiOpticalDevice.IsFinalizedSingleLayerDvdMedia(0x002B, dualLayer, finalizedInfo)); // DVD+R DL
        Assert.False(ScsiOpticalDevice.IsFinalizedSingleLayerDvdMedia(0x0008, [], finalizedInfo));        // CD-ROM
        Assert.False(ScsiOpticalDevice.IsFinalizedSingleLayerDvdMedia(0x0040, singleLayer, finalizedInfo)); // BD-ROM

        // DVD-ROM capacity fallback when format 0x00 is unavailable
        Assert.True(ScsiOpticalDevice.IsFinalizedSingleLayerDvdMedia(0x0010, [], finalizedInfo, totalSectors: 2_165_648));
        Assert.False(ScsiOpticalDevice.IsFinalizedSingleLayerDvdMedia(0x0010, [], finalizedInfo, totalSectors: 2_554_437));
    }

    [Theory]
    [InlineData(0, 22160, true, false, 16620)]   // Finalized SL DVD + Maximum on 16x drive -> 12x
    [InlineData(0, 0, true, false, 16620)]       // Finalized SL DVD + Maximum when drive max unknown -> 12x
    [InlineData(0, 11080, true, false, 0)]       // Finalized SL DVD on 8x slim drive -> leave 0 (already <= 12x)
    [InlineData(22160, 22160, true, false, 16620)] // Finalized SL DVD explicit 16x -> capped at 12x
    [InlineData(11080, 22160, true, false, 11080)] // Finalized SL DVD explicit 8x -> preserved
    [InlineData(0, 22160, false, false, 0)]      // Dual-layer / CD / BD / unfinalized -> uncapped
    [InlineData(22160, 22160, false, false, 22160)]
    [InlineData(0, 22160, true, true, 0)]        // Explicit unfinalized-DVD exclusion -> uncapped
    [InlineData(22160, 22160, true, true, 22160)]
    public void ResolveEffectiveReadSpeedKBps_Applies12xCapOnlyToIncludedFinalizedSingleLayerDvd(
        int requested,
        int driveMax,
        bool isFinalizedSingleLayerDvd,
        bool excludeCap,
        int expected)
    {
        Assert.Equal(
            expected,
            ScsiOpticalDevice.ResolveEffectiveReadSpeedKBps(
                requested,
                driveMax,
                isFinalizedSingleLayerDvd,
                excludeCap));
    }
}
