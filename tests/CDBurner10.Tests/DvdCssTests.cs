using CDBurner10.Core.Burning;
using CDBurner10.Core.Ripping;

namespace CDBurner10.Tests;

public sealed class DvdCssTests
{
    [Fact]
    public void DvdCssReader_IsBundledWithTheApplication()
    {
        Assert.True(DvdCssReader.IsAvailable);
        Assert.Equal("libdvdcss-2.dll", DvdCssReader.DllName);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(2048, 1)]
    [InlineData(2049, 2)]
    public void DvdCssReader_ComputesSectorCount(long bytes, long expectedSectors) =>
        Assert.Equal(expectedSectors, DvdCssReader.GetSectorCount(bytes));
}
