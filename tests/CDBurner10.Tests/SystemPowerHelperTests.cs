using CDBurner10.Core.Native;

namespace CDBurner10.Tests;

public sealed class SystemPowerHelperTests
{
    [Fact]
    public async Task PreventSleep_SupportsIdempotentNestedAndCrossThreadDispose()
    {
        using var outer = SystemPowerHelper.PreventSleep("Outer operation");
        var inner = SystemPowerHelper.PreventSleep(null);
        Assert.NotNull(outer);

        await Task.Run(() =>
        {
            inner.Dispose();
            inner.Dispose();
        });
    }
}
