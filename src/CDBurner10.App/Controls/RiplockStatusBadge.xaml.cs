using CDBurner10.App.Services;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Native;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace CDBurner10.App.Controls;

public sealed partial class RiplockStatusBadge : UserControl
{
    private static readonly SolidColorBrush RiplockOffGreenBrush = new(Color.FromArgb(255, 16, 124, 16));
    private static readonly SolidColorBrush RiplockOnRedBrush = new(Color.FromArgb(255, 196, 43, 28));

    private int _generation;

    public RiplockStatusBadge()
    {
        InitializeComponent();
    }

    public void Reset()
    {
        Interlocked.Increment(ref _generation);
        Visibility = Visibility.Collapsed;
    }

    public void SetState(RiplockState state)
    {
        switch (state)
        {
            case RiplockState.Unlocked:
                PillBorder.Background = RiplockOffGreenBrush;
                StatusText.Text = Loc.T("Riplock: Off");
                Visibility = Visibility.Visible;
                break;
            case RiplockState.Active:
                PillBorder.Background = RiplockOnRedBrush;
                StatusText.Text = Loc.T("Riplock: On");
                Visibility = Visibility.Visible;
                break;
            default:
                Visibility = Visibility.Collapsed;
                break;
        }
    }

    public async Task RefreshForReadAsync(string? driveLetter)
    {
        int gen = Interlocked.Increment(ref _generation);
        if (string.IsNullOrWhiteSpace(driveLetter))
        {
            Visibility = Visibility.Collapsed;
            return;
        }

        RiplockState state = await Task.Run(() => DriveModel.RefreshRiplockStateForRead(driveLetter));
        if (Volatile.Read(ref _generation) != gen)
            return;

        SetState(state);
    }
}
