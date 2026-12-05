using CDBurner10.Core.Burning;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CDBurner10.App.Services;

/// <summary>
/// Coordinates 3-stage burn cancellation (safe immediate, active-writing modal confirmation,
/// and lead-out/finalizing lock) across burn pages, dialogs, and the main window close button.
/// </summary>
public sealed class BurnCancelCoordinator
{
    public static BurnCancelCoordinator? ActiveWindowBurn { get; private set; }

    private bool _isBurning;
    private bool _isTestBurn;
    private bool _cancelRequested;
    private bool _isConfirming;
    private OpticalDiscType _mediaType;
    private Button? _cancelButton;
    private Func<XamlRoot?>? _getXamlRoot;
    private Action? _executeCancel;
    private Func<string, string, CancellationToken, Task<bool>>? _customConfirmAsync;
    private CancellationTokenSource? _confirmDismissCts;

    public bool IsBurning => _isBurning;
    public BurnPhase CurrentPhase { get; private set; } = BurnPhase.Preparing;
    public BurnCancelStage CurrentStage => BurnCancelPolicy.GetStage(_isBurning, CurrentPhase, _isTestBurn);

    public void BeginSession(
        DriveModel? drive,
        bool isTestBurn,
        Button? cancelButton,
        Func<XamlRoot?> getXamlRoot,
        Action executeCancel,
        Func<string, string, CancellationToken, Task<bool>>? customConfirmAsync = null,
        bool registerForWindowClose = true)
    {
        _mediaType = BurnCancelPolicy.ResolveMediaTypeBeforeBurn(drive);
        _isBurning = true;
        _isTestBurn = isTestBurn;
        _cancelRequested = false;
        _isConfirming = false;
        CurrentPhase = BurnPhase.Preparing;

        _cancelButton = cancelButton;
        _getXamlRoot = getXamlRoot;
        _executeCancel = executeCancel;
        _customConfirmAsync = customConfirmAsync;

        if (_cancelButton is not null)
            _cancelButton.IsEnabled = true;

        if (registerForWindowClose)
            ActiveWindowBurn = this;
    }

    public void ReportProgress(BurnProgress progress)
    {
        CurrentPhase = progress.Phase;

        if (CurrentStage == BurnCancelStage.FinalizingLocked)
        {
            if (_cancelButton is not null)
                _cancelButton.IsEnabled = false;

            DismissPendingConfirmation();
        }
    }

    public void EndSession()
    {
        _isBurning = false;
        DismissPendingConfirmation();

        if (ReferenceEquals(ActiveWindowBurn, this))
            ActiveWindowBurn = null;
    }

    public async Task<bool> RequestCancelAsync()
    {
        if (!_isBurning || _cancelRequested)
            return false;

        var stage = CurrentStage;
        if (stage == BurnCancelStage.FinalizingLocked)
            return false;

        if (stage == BurnCancelStage.SafeImmediate)
        {
            ExecuteImmediateCancel();
            return true;
        }

        if (_isConfirming)
            return false;

        _isConfirming = true;
        _confirmDismissCts?.Dispose();
        _confirmDismissCts = new CancellationTokenSource();
        var dismissToken = _confirmDismissCts.Token;

        try
        {
            var (title, message) = BuildLocalizedConfirmationPrompt(_mediaType);
            bool confirmed;

            if (_customConfirmAsync is not null)
            {
                confirmed = await _customConfirmAsync(title, message, dismissToken);
            }
            else
            {
                confirmed = await ShowContentDialogConfirmAsync(title, message, dismissToken);
            }

            if (!confirmed || !_isBurning || _cancelRequested)
                return false;

            // Do not abort if the drive entered lead-out/finalization while the prompt was open.
            if (CurrentStage == BurnCancelStage.FinalizingLocked)
                return false;

            ExecuteImmediateCancel();
            return true;
        }
        finally
        {
            _isConfirming = false;
            _confirmDismissCts?.Dispose();
            _confirmDismissCts = null;
        }
    }

    /// <summary>
    /// Handles a MainWindow close (X button) request during an active page burn.
    /// Returns true if the close was intercepted and cancelled.
    /// </summary>
    public static bool TryInterceptWindowClose(AppWindowClosingEventArgs args)
    {
        var active = ActiveWindowBurn;
        if (active is null || !active._isBurning)
            return false;

        switch (active.CurrentStage)
        {
            case BurnCancelStage.FinalizingLocked:
                args.Cancel = true;
                return true;

            case BurnCancelStage.ActiveWritingConfirm:
                args.Cancel = true;
                _ = active.RequestCancelAsync();
                return true;

            default:
                active.ExecuteImmediateCancel();
                return false;
        }
    }

    private void ExecuteImmediateCancel()
    {
        _cancelRequested = true;
        if (_cancelButton is not null)
            _cancelButton.IsEnabled = false;
        _executeCancel?.Invoke();
    }

    private void DismissPendingConfirmation()
    {
        try { _confirmDismissCts?.Cancel(); } catch { }
    }

    private static (string Title, string Message) BuildLocalizedConfirmationPrompt(OpticalDiscType mediaType)
    {
        string mediaDesc = mediaType == OpticalDiscType.None
            ? Loc.T("disc")
            : BurningEngine.GetDiscDescription(mediaType);

        if (BurnCancelPolicy.IsRewritableMedia(mediaType))
        {
            return (
                Loc.T("Stop Burning Rewritable Disc?"),
                Loc.F("The drive is actively writing to this {0} (rewritable media). Canceling now will leave the disc incomplete, and you will need to erase it afterward before reusing it.\n\nStop burning anyway?", mediaDesc));
        }

        return (
            Loc.T("Canceling Will Ruin This Disc"),
            Loc.F("The drive is actively writing to this {0} (write-once media). Canceling now will ruin the disc and leave it unreadable.\n\nStop burning anyway?", mediaDesc));
    }

    private async Task<bool> ShowContentDialogConfirmAsync(string title, string message, CancellationToken dismissToken)
    {
        var xamlRoot = _getXamlRoot?.Invoke();
        if (xamlRoot is null)
            return false;

        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 420
            },
            PrimaryButtonText = Loc.T("Continue Burning"),
            CloseButtonText = Loc.T("Stop Burning"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot
        };
        LocalizationService.Current.TranslateTree(dialog);
        dialog.Opened += (_, _) => LocalizationService.Current.TranslateTree(dialog);

        using var reg = dismissToken.Register(() =>
        {
            dialog.DispatcherQueue?.TryEnqueue(() =>
            {
                try { dialog.Hide(); } catch { }
            });
        });

        try
        {
            var result = await dialog.ShowAsync();
            return !dismissToken.IsCancellationRequested && result != ContentDialogResult.Primary;
        }
        catch
        {
            return false;
        }
    }
}
