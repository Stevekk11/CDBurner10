using CDBurner10.Core.Burning;

namespace CDBurner10.Tests;

public sealed class DriveModelTests
{
    [Theory]
    [InlineData(1764, OpticalDiscType.CdRom, 10.0)]
    [InlineData(11080, OpticalDiscType.DvdRom, 8.0)]
    [InlineData(27000, OpticalDiscType.BdRom, 6.0)]
    public void CalculateSpeedMultiplier_UsesExpectedBase1xForMedia(
        int speedKBps,
        OpticalDiscType mediaType,
        double expectedMultiplier)
    {
        double actual = DriveModel.CalculateSpeedMultiplier(speedKBps, mediaType);
        Assert.InRange(actual, expectedMultiplier - 0.1, expectedMultiplier + 0.1);
    }

    [Fact]
    public void FormatReadSpeed_FormatsMultiplierAndMaximum()
    {
        Assert.Equal("Maximum", DriveModel.FormatReadSpeed(0));
        Assert.Equal($"8x ({11080:N0} KB/s)", DriveModel.FormatReadSpeed(11080, OpticalDiscType.DvdRom));
        Assert.Equal($"48x ({8467:N0} KB/s)", DriveModel.FormatReadSpeed(8467));
    }
}
