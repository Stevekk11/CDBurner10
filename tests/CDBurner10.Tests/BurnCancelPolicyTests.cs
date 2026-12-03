using CDBurner10.Core.Burning;

namespace CDBurner10.Tests;

public sealed class BurnCancelPolicyTests
{
    [Theory]
    [InlineData(false, BurnPhase.Burning, false, BurnCancelStage.SafeImmediate)]
    [InlineData(true, BurnPhase.Burning, true, BurnCancelStage.SafeImmediate)]
    [InlineData(true, BurnPhase.Preparing, false, BurnCancelStage.SafeImmediate)]
    [InlineData(true, BurnPhase.Burning, false, BurnCancelStage.ActiveWritingConfirm)]
    [InlineData(true, BurnPhase.ClosingSession, false, BurnCancelStage.FinalizingLocked)]
    public void GetStage_ReturnsExpectedStage(
        bool isBurning,
        BurnPhase phase,
        bool isTestBurn,
        BurnCancelStage expected) =>
        Assert.Equal(expected, BurnCancelPolicy.GetStage(isBurning, phase, isTestBurn));

    [Theory]
    [InlineData(OpticalDiscType.CdRw, true)]
    [InlineData(OpticalDiscType.DvdPlusRw, true)]
    [InlineData(OpticalDiscType.BdRe, true)]
    [InlineData(OpticalDiscType.DvdR, false)]
    [InlineData(OpticalDiscType.None, false)]
    public void IsRewritableMedia_DistinguishesWriteOnceFromRewritable(OpticalDiscType mediaType, bool expected) =>
        Assert.Equal(expected, BurnCancelPolicy.IsRewritableMedia(mediaType));

    [Theory]
    [InlineData(OpticalDiscType.DvdR, "Ruin", "write-once")]
    [InlineData(OpticalDiscType.CdRw, "Rewritable", "erase it afterward")]
    public void BuildConfirmationPrompt_MatchesMediaType(
        OpticalDiscType mediaType,
        string expectedTitleWord,
        string expectedMessageWord)
    {
        var (title, message) = BurnCancelPolicy.BuildConfirmationPrompt(mediaType);
        Assert.Contains(expectedTitleWord, title, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(expectedMessageWord, message, StringComparison.OrdinalIgnoreCase);
    }
}
