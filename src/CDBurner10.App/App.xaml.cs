using System.Diagnostics;
using System.Runtime.InteropServices;
using CDBurner10.Core.Utilities;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using WinRT.Interop;

namespace CDBurner10.App;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        App.LaunchArgs = args;
        Application.Start((p) =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App();
        });
    }
}

public partial class App : Application
{
    private int _showingCrashDialog;

    public static string[] LaunchArgs { get; set; } = [];
    public static MainWindow? MainWindow { get; private set; }

    public App()
    {
        InitializeComponent();
        UnhandledException += App_UnhandledException;
        TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;
        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Services.AppServices.Current.Dialogs = new Views.Dialogs.DialogService();
        MainWindow = new MainWindow();
        MainWindow.Activate();
    }

    private void App_UnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        var ex = e.Exception ?? new Exception(string.IsNullOrWhiteSpace(e.Message) ? "Unknown error" : e.Message);
        DiagnosticLogger.Error("App", $"Unhandled UI exception: {ex}");

        // Prevent WinUI fail-fast so the user can keep working and report the error calmly.
        e.Handled = true;

        var dispatcher = MainWindow?.DispatcherQueue;
        if (dispatcher is not null)
        {
            dispatcher.TryEnqueue(() => _ = ShowUnhandledExceptionDialogAsync(ex));
        }
        else
        {
            ShowFallbackMessageBox(ex);
        }
    }

    private void TaskScheduler_UnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        DiagnosticLogger.Error("App", $"Unobserved task exception: {e.Exception}");
        e.SetObserved();
    }

    private void CurrentDomain_UnhandledException(object sender, System.UnhandledExceptionEventArgs e)
    {
        var ex = e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString() ?? "Unknown error");
        DiagnosticLogger.Error("App", $"AppDomain unhandled exception (terminating={e.IsTerminating}): {ex}");
    }

    private async Task ShowUnhandledExceptionDialogAsync(Exception exception)
    {
        if (Interlocked.CompareExchange(ref _showingCrashDialog, 1, 0) != 0)
            return;

        try
        {
            string appVersion = UpdateCheckService.FormatShortVersion(UpdateCheckService.GetCurrentVersion());
            string osVersion = Environment.OSVersion.VersionString;
            bool isPortable = Services.AppServices.Current.Settings.IsPortableMode;
            string details = CrashReportBuilder.FormatExceptionDetails(exception, appVersion, osVersion, isPortable);
            string issueUrl = CrashReportBuilder.BuildGitHubIssueUrl(exception, appVersion, osVersion, isPortable);

            if (MainWindow?.Content is not FrameworkElement root || root.XamlRoot is null)
            {
                ShowFallbackMessageBox(exception, details, issueUrl);
                return;
            }

            var messageText = new TextBlock
            {
                Text = Loc.T("CDBurner10 ran into an unexpected problem, but we caught it safely so you can keep working. Your files and settings have not been harmed. You can close this message and continue, or report it on GitHub so we can fix it."),
                TextWrapping = TextWrapping.Wrap
            };

            var detailsBox = new TextBox
            {
                Header = Loc.T("Technical details & stack trace"),
                Text = details,
                IsReadOnly = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.NoWrap,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                MinHeight = 140,
                MaxHeight = 260,
                Margin = new Thickness(0, 4, 0, 0)
            };
            ScrollViewer.SetVerticalScrollBarVisibility(detailsBox, ScrollBarVisibility.Auto);
            ScrollViewer.SetHorizontalScrollBarVisibility(detailsBox, ScrollBarVisibility.Auto);

            var feedbackText = new TextBlock
            {
                Text = Loc.T("We also copied the full error details to your clipboard in case GitHub shortens a long stack trace."),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Opacity = 0.78
            };

            var content = new StackPanel { Spacing = 10, MinWidth = 480, MaxWidth = 640 };
            content.Children.Add(messageText);
            content.Children.Add(detailsBox);
            content.Children.Add(feedbackText);

            var dialog = new ContentDialog
            {
                XamlRoot = root.XamlRoot,
                RequestedTheme = root.RequestedTheme,
                Title = Loc.T("Don't worry — an unexpected error occurred"),
                Content = content,
                PrimaryButtonText = Loc.T("Report on GitHub"),
                SecondaryButtonText = Loc.T("Copy Details"),
                CloseButtonText = Loc.T("Continue"),
                DefaultButton = ContentDialogButton.Close,
                CornerRadius = new CornerRadius(8)
            };

            dialog.SecondaryButtonClick += (_, args) =>
            {
                args.Cancel = true;
                TryCopyToClipboard(details);
                feedbackText.Text = Loc.T("Details copied to clipboard.");
            };

            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary)
            {
                TryCopyToClipboard(details);
                Views.SettingsPage.OpenExternalUrl(issueUrl);
            }
        }
        catch (Exception dialogEx)
        {
            DiagnosticLogger.Error("App", $"Failed to display crash dialog: {dialogEx}");
            ShowFallbackMessageBox(exception);
        }
        finally
        {
            Interlocked.Exchange(ref _showingCrashDialog, 0);
        }
    }

    private static void TryCopyToClipboard(string text)
    {
        try
        {
            var dataPackage = new DataPackage();
            dataPackage.SetText(text);
            Clipboard.SetContent(dataPackage);
            Clipboard.Flush();
        }
        catch
        {
            // Clipboard access must never cause a secondary crash.
        }
    }

    private static void ShowFallbackMessageBox(Exception exception, string? details = null, string? issueUrl = null)
    {
        try
        {
            string appVersion = UpdateCheckService.FormatShortVersion(UpdateCheckService.GetCurrentVersion());
            string osVersion = Environment.OSVersion.VersionString;
            bool isPortable = Services.AppServices.Current.Settings.IsPortableMode;
            details ??= CrashReportBuilder.FormatExceptionDetails(exception, appVersion, osVersion, isPortable);
            issueUrl ??= CrashReportBuilder.BuildGitHubIssueUrl(exception, appVersion, osVersion, isPortable);

            string title = Loc.T("Don't worry — an unexpected error occurred");
            string body =
                Loc.T("CDBurner10 ran into an unexpected problem, but we caught it safely so you can keep working. Your files and settings have not been harmed. You can close this message and continue, or report it on GitHub so we can fix it.") +
                "\n\n" +
                (details.Length > 1500 ? details[..1500] + "\n..." : details);

            nint owner = MainWindow is null ? nint.Zero : WindowNative.GetWindowHandle(MainWindow);
            // MB_YESNO | MB_ICONWARNING | MB_DEFBUTTON2 (IDYES = 6)
            int res = MessageBoxW(owner, body, title, 0x00000004u | 0x00000030u | 0x00000100u);
            if (res == 6)
            {
                TryCopyToClipboard(details);
                Process.Start(new ProcessStartInfo(issueUrl) { UseShellExecute = true });
            }
        }
        catch
        {
            // Last-resort safeguard.
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(nint hWnd, string text, string caption, uint type);
}
