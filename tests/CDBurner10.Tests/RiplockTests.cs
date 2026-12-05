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
}
