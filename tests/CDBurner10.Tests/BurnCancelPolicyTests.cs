using CDBurner10.Core.Burning;

namespace CDBurner10.Tests;

public sealed class BurnCancelPolicyTests
{
    [Theory]
    [InlineData(false, BurnPhase.Burning, false, BurnCancelStage.SafeImmediate)]
    [InlineData(true, BurnPhase.Burning, true, BurnCancelStage.SafeImmediate)]
    [InlineData(true, BurnPhase.Preparing, false, BurnCancelStage.SafeImmediate)]
    [InlineData(true, BurnPhase.Converting, false, BurnCancelStage.SafeImmediate)]
    [InlineData(true, BurnPhase.Verifying, false, BurnCancelStage.SafeImmediate)]
    [InlineData(true, BurnPhase.Burning, false, BurnCancelStage.ActiveWritingConfirm)]
    [InlineData(true, BurnPhase.ClosingSession, false, BurnCancelStage.FinalizingLocked)]
    public void GetStage_ReturnsExpectedStage(
        bool isBurning,
        BurnPhase phase,
        bool isTestBurn,
        BurnCancelStage expected)
    {
        Assert.Equal(expected, BurnCancelPolicy.GetStage(isBurning, phase, isTestBurn));
    }

    [Theory]
    [InlineData(OpticalDiscType.CdRw, true)]
    [InlineData(OpticalDiscType.DvdRw, true)]
    [InlineData(OpticalDiscType.DvdPlusRw, true)]
    [InlineData(OpticalDiscType.DvdRam, true)]
    [InlineData(OpticalDiscType.BdRe, true)]
    [InlineData(OpticalDiscType.CdR, false)]
    [InlineData(OpticalDiscType.DvdR, false)]
    [InlineData(OpticalDiscType.DvdPlusR, false)]
    [InlineData(OpticalDiscType.BdR, false)]
    [InlineData(OpticalDiscType.None, false)]
    public void IsRewritableMedia_DistinguishesWriteOnceFromRewritable(OpticalDiscType mediaType, bool expected)
    {
        Assert.Equal(expected, BurnCancelPolicy.IsRewritableMedia(mediaType));
    }

    [Fact]
    public void BuildConfirmationPrompt_WriteOnce_WarnsDiscWillBeRuined()
    {
        var (title, message) = BurnCancelPolicy.BuildConfirmationPrompt(OpticalDiscType.DvdR);
        Assert.Contains("Ruin", title, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("write-once", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ruin the disc", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildConfirmationPrompt_Rewritable_MentionsErasingAfterward()
    {
        var (title, message) = BurnCancelPolicy.BuildConfirmationPrompt(OpticalDiscType.CdRw);
        Assert.Contains("Rewritable", title, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("rewritable", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("erase it afterward", message, StringComparison.OrdinalIgnoreCase);
    }
}
