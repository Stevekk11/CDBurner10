using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CDBurner10.App.Controls;

/// <summary>
/// Inline modal confirmation overlay for ContentDialogs (where WinUI 3 forbids a nested ContentDialog).
/// </summary>
public sealed partial class BurnCancelConfirmOverlay : UserControl
{
    private TaskCompletionSource<bool>? _pendingTcs;

    public BurnCancelConfirmOverlay()
    {
        InitializeComponent();
    }

    public Task<bool> ShowConfirmAsync(string title, string message, CancellationToken dismissToken)
    {
        _pendingTcs?.TrySetResult(false);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingTcs = tcs;

        TitleText.Text = title;
        MessageText.Text = message;
        Visibility = Visibility.Visible;
        ContinueButton.Focus(FocusState.Programmatic);

        var reg = dismissToken.Register(() =>
        {
            DispatcherQueue?.TryEnqueue(() =>
            {
                if (ReferenceEquals(_pendingTcs, tcs))
                {
                    Visibility = Visibility.Collapsed;
                    _pendingTcs = null;
                    tcs.TrySetResult(false);
                }
            });
        });

        _ = tcs.Task.ContinueWith(_ => reg.Dispose(), TaskScheduler.Default);
        return tcs.Task;
    }

    private void ContinueButton_Click(object sender, RoutedEventArgs e)
    {
        Visibility = Visibility.Collapsed;
        var tcs = _pendingTcs;
        _pendingTcs = null;
        tcs?.TrySetResult(false);
    }

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        Visibility = Visibility.Collapsed;
        var tcs = _pendingTcs;
        _pendingTcs = null;
        tcs?.TrySetResult(true);
    }
}
