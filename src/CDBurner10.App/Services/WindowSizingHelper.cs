using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace CDBurner10.App.Services;

internal static class WindowSizingHelper
{
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    /// <summary>
    /// Resizes an AppWindow from logical DIPs into physical pixels using the window's DPI,
    /// clamping to the target monitor's work area so high-DPI displays neither shrink nor clip the window.
    /// </summary>
    public static void ResizeForDpi(AppWindow appWindow, nint hwnd, WindowId windowId, int logicalWidth, int logicalHeight)
    {
        uint dpi = hwnd != nint.Zero ? GetDpiForWindow(hwnd) : 96;
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;

        int targetWidth = (int)Math.Round(logicalWidth * scale);
        int targetHeight = (int)Math.Round(logicalHeight * scale);

        var workArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary)?.WorkArea ?? default;
        if (workArea.Width > 0 && workArea.Height > 0)
        {
            int margin = (int)Math.Round(24 * scale);
            int maxWidth = Math.Max((int)Math.Round(480 * scale), workArea.Width - margin);
            int maxHeight = Math.Max((int)Math.Round(360 * scale), workArea.Height - margin);
            targetWidth = Math.Min(targetWidth, Math.Min(maxWidth, workArea.Width));
            targetHeight = Math.Min(targetHeight, Math.Min(maxHeight, workArea.Height));
        }

        appWindow.Resize(new SizeInt32(targetWidth, targetHeight));
    }
}
