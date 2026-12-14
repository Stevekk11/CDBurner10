namespace CDBurner10.Core.Burning;

/// <summary>
/// Cancellation behavior stage for an active or pending disc burn.
/// </summary>
public enum BurnCancelStage
{
    /// <summary>
    /// No laser is active (configuring session, preparing image, converting tracks, or verifying).
    /// Cancel exits immediately without a destructive-media warning.
    /// </summary>
    SafeImmediate,

    /// <summary>
    /// The drive laser is actively writing lead-in or user data ("coaster" zone).
    /// Cancel/close must be intercepted with a modal confirmation.
    /// </summary>
    ActiveWritingConfirm,

    /// <summary>
    /// The drive is writing lead-out / closing the session / writing TOC.
    /// Cancel and close must be completely disabled to avoid ruining an almost-complete disc
    /// or hanging on firmware that ignores abort commands during finalization.
    /// </summary>
    FinalizingLocked
}

/// <summary>
/// Pure policy helpers for 3-stage burn cancellation and media-type-aware warnings.
/// </summary>
public static class BurnCancelPolicy
{
    public static BurnCancelStage GetStage(bool isBurning, BurnPhase currentPhase, bool isTestBurn = false)
    {
        if (!isBurning || isTestBurn)
            return BurnCancelStage.SafeImmediate;

        return currentPhase switch
        {
            BurnPhase.ClosingSession => BurnCancelStage.FinalizingLocked,
            BurnPhase.Burning => BurnCancelStage.ActiveWritingConfirm,
            _ => BurnCancelStage.SafeImmediate
        };
    }

    /// <summary>
    /// Reads the inserted disc's physical media type (ATIP/ADIP/LPP) prior to starting a burn.
    /// </summary>
    public static OpticalDiscType ResolveMediaTypeBeforeBurn(DriveModel? drive)
    {
        if (drive is null)
            return OpticalDiscType.None;

        try
        {
            var cached = drive.GetDiscInfo(refresh: false).DiscType;
            if (cached != OpticalDiscType.None)
                return cached;

            return drive.GetDiscInfo(refresh: true).DiscType;
        }
        catch
        {
            return OpticalDiscType.None;
        }
    }

    public static bool IsRewritableMedia(OpticalDiscType mediaType) =>
        mediaType != OpticalDiscType.None && BurningEngine.IsDiscErasable(mediaType);

    public static (string Title, string Message) BuildConfirmationPrompt(OpticalDiscType mediaType)
    {
        string mediaDesc = mediaType == OpticalDiscType.None
            ? "disc"
            : BurningEngine.GetDiscDescription(mediaType);

        if (IsRewritableMedia(mediaType))
        {
            return (
                "Stop Burning Rewritable Disc?",
                $"The drive is actively writing to this {mediaDesc} (rewritable media). Canceling now will leave the disc incomplete, and you will need to erase it afterward before reusing it.\n\nStop burning anyway?");
        }

        return (
            "Canceling Will Ruin This Disc",
            $"The drive is actively writing to this {mediaDesc} (write-once media). Canceling now will ruin the disc and leave it unreadable.\n\nStop burning anyway?");
    }
}
