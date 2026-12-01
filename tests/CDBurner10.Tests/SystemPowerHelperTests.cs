using CDBurner10.Core.Native;

namespace CDBurner10.Tests;

public sealed class SystemPowerHelperTests
{
    [Fact]
    public void PreventSleep_ReturnsDisposableScope_AndIsIdempotentOnDispose()
    {
        using var scope = SystemPowerHelper.PreventSleep("Unit test burn");
        Assert.NotNull(scope);

        scope.Dispose();
        scope.Dispose();
    }

    [Fact]
    public async Task PreventSleep_SupportsNestedScopesAndCrossThreadDispose()
    {
        var outer = SystemPowerHelper.PreventSleep("Outer operation");
        var inner = SystemPowerHelper.PreventSleep(null);

        await Task.Run(() => inner.Dispose());
        outer.Dispose();
    }
}
