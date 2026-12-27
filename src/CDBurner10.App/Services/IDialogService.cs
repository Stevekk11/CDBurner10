using CDBurner10.Core.Burning;
using CDBurner10.Core.Iso;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CDBurner10.App.Services;

public sealed record FileFilterResult(string Pattern, bool Include, bool ApplyToBrowser);

/// <summary>
/// Clean contract for all WinUI 3 ContentDialogs owned by ui-dialogs.
/// ui-dialogs implements this interface (e.g. DialogService) and assigns AppServices.Current.Dialogs.
/// </summary>
public interface IDialogService
{
    Task ShowMessageAsync(XamlRoot xamlRoot, string title, string message);
    Task<bool> ConfirmAsync(XamlRoot xamlRoot, string title, string message, string primaryText = "OK", string closeText = "Cancel");
    Task<string?> PromptTextAsync(XamlRoot xamlRoot, string title, string label, string initialValue = "");

    // Data Compilation Dialogs
    Task ShowBurnDataDialogAsync(XamlRoot xamlRoot, DataCompilation compilation, DriveModel? preferredDrive, bool autoStart = false);
    Task<bool> ShowFileSystemDialogAsync(XamlRoot xamlRoot, GenericDataBurner burner);
    Task<bool> ShowBootOptionsDialogAsync(XamlRoot xamlRoot, GenericDataBurner burner);
    Task<bool> ShowDiscLabelDialogAsync(XamlRoot xamlRoot, GenericDataBurner burner);
    Task<FileFilterResult?> ShowFileFilterDialogAsync(XamlRoot xamlRoot, string currentPattern, bool include, bool applyToBrowser);
    Task<int?> ShowImportSessionDialogAsync(XamlRoot xamlRoot, DriveModel? drive);
    Task ShowDiscSpanningDialogAsync(XamlRoot xamlRoot, DataCompilation compilation, DriveModel? preferredDrive);
    Task<bool> ShowItemPropertiesDialogAsync(XamlRoot xamlRoot, VirtualItem item);
    Task ShowFileAddErrorsDialogAsync(XamlRoot xamlRoot, IReadOnlyList<ItemAddError> errors);

    // Audio Compilation Dialogs
    Task ShowBurnAudioDialogAsync(XamlRoot xamlRoot, AudioCompilation compilation, DriveModel? preferredDrive);
    Task<bool> ShowCdTextAndGapsDialogAsync(XamlRoot xamlRoot, AudioCompilation compilation, AudioTrackItem? selectedTrack);
    Task<IReadOnlyList<string>?> ShowSplitCueDialogAsync(XamlRoot xamlRoot);
    Task<IReadOnlyList<string>?> ShowRipAudioCdDialogAsync(XamlRoot xamlRoot, DriveModel? drive);

    // ISO Editor Dialogs
    Task<bool> ShowIsoBootRecordDialogAsync(XamlRoot xamlRoot, IsoEditorSession session);

#if ENABLE_TELEMETRY
    Task<bool> ShowTelemetryConsentDialogAsync(XamlRoot xamlRoot);
#endif
}

/// <summary>
/// Built-in lightweight fallback implementation so DataCompilationPage and AudioCompilationPage
/// work cleanly even before ui-dialogs registers its rich ContentDialog suite.
/// </summary>
public class DefaultDialogService : IDialogService
{
    protected static ElementTheme GetActiveTheme(XamlRoot? xamlRoot) =>
        (xamlRoot?.Content as FrameworkElement)?.ActualTheme switch
        {
            ElementTheme.Dark => ElementTheme.Dark,
            ElementTheme.Light => ElementTheme.Light,
            _ => ElementTheme.Default
        };

    protected static T PrepareDialog<T>(T dialog, XamlRoot? xamlRoot) where T : ContentDialog
    {
        dialog.XamlRoot = xamlRoot;
        dialog.RequestedTheme = GetActiveTheme(xamlRoot);
        dialog.CornerRadius = new CornerRadius(8);
        LocalizationService.Current.TranslateTree(dialog);
        dialog.Opened += (_, _) => LocalizationService.Current.TranslateTree(dialog);
        return dialog;
    }

    public virtual async Task ShowMessageAsync(XamlRoot xamlRoot, string title, string message)
    {
        var dialog = PrepareDialog(new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = Loc.T("OK")
        }, xamlRoot);
        await dialog.ShowAsync();
    }

    public virtual async Task<bool> ConfirmAsync(XamlRoot xamlRoot, string title, string message, string primaryText = "OK", string closeText = "Cancel")
    {
        var dialog = PrepareDialog(new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = Loc.T(primaryText),
            CloseButtonText = Loc.T(closeText),
            DefaultButton = ContentDialogButton.Primary
        }, xamlRoot);
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    public virtual async Task<string?> PromptTextAsync(XamlRoot xamlRoot, string title, string label, string initialValue = "")
    {
        var box = new TextBox { Header = label, Text = initialValue };
        var dialog = PrepareDialog(new ContentDialog
        {
            Title = title,
            Content = box,
            PrimaryButtonText = Loc.T("OK"),
            CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Primary
        }, xamlRoot);
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? box.Text : null;
    }

    public virtual Task ShowBurnDataDialogAsync(XamlRoot xamlRoot, DataCompilation compilation, DriveModel? preferredDrive, bool autoStart = false) =>
        ShowMessageAsync(xamlRoot, Loc.T("Burn Data Disc"), Loc.T("Burn Data Disc dialog is not registered yet."));

    public virtual Task<bool> ShowFileSystemDialogAsync(XamlRoot xamlRoot, GenericDataBurner burner) =>
        Task.FromResult(false);

    public virtual Task<bool> ShowBootOptionsDialogAsync(XamlRoot xamlRoot, GenericDataBurner burner) =>
        Task.FromResult(false);

    public virtual async Task<bool> ShowDiscLabelDialogAsync(XamlRoot xamlRoot, GenericDataBurner burner)
    {
        var name = await PromptTextAsync(xamlRoot, Loc.T("Disc Label"), Loc.T("Volume Label"), burner.VolumeName);
        if (name is null) return false;
        burner.VolumeName = name;
        return true;
    }

    public virtual async Task<FileFilterResult?> ShowFileFilterDialogAsync(XamlRoot xamlRoot, string currentPattern, bool include, bool applyToBrowser)
    {
        var pattern = await PromptTextAsync(xamlRoot, Loc.T("File Filter"), Loc.T("Wildcard pattern (e.g. *.jpg;*.png)"), currentPattern);
        return pattern is null ? null : new FileFilterResult(pattern, include, applyToBrowser);
    }

    public virtual Task<int?> ShowImportSessionDialogAsync(XamlRoot xamlRoot, DriveModel? drive) =>
        Task.FromResult<int?>(null);

    public virtual Task ShowDiscSpanningDialogAsync(XamlRoot xamlRoot, DataCompilation compilation, DriveModel? preferredDrive) =>
        ShowMessageAsync(xamlRoot, Loc.T("Disc Spanning"), Loc.T("Disc Spanning dialog is not registered yet."));

    public virtual Task<bool> ShowItemPropertiesDialogAsync(XamlRoot xamlRoot, VirtualItem item) =>
        Task.FromResult(false);

    public virtual Task ShowFileAddErrorsDialogAsync(XamlRoot xamlRoot, IReadOnlyList<ItemAddError> errors)
    {
        var summary = string.Join("\n", errors.Take(10).Select(e => $"• {e.FilePath}: {e.Message}"));
        if (errors.Count > 10) summary += "\n" + Loc.F("...and {0} more.", errors.Count - 10);
        return ShowMessageAsync(xamlRoot, Loc.F("Could not add {0} item(s)", errors.Count), summary);
    }

    public virtual Task ShowBurnAudioDialogAsync(XamlRoot xamlRoot, AudioCompilation compilation, DriveModel? preferredDrive) =>
        ShowMessageAsync(xamlRoot, Loc.T("Burn Audio CD"), Loc.T("Burn Audio CD dialog is not registered yet."));

    public virtual Task<bool> ShowCdTextAndGapsDialogAsync(XamlRoot xamlRoot, AudioCompilation compilation, AudioTrackItem? selectedTrack) =>
        Task.FromResult(false);

    public virtual Task<IReadOnlyList<string>?> ShowSplitCueDialogAsync(XamlRoot xamlRoot) =>
        Task.FromResult<IReadOnlyList<string>?>(null);

    public virtual Task<IReadOnlyList<string>?> ShowRipAudioCdDialogAsync(XamlRoot xamlRoot, DriveModel? drive) =>
        Task.FromResult<IReadOnlyList<string>?>(null);

    public virtual Task<bool> ShowIsoBootRecordDialogAsync(XamlRoot xamlRoot, IsoEditorSession session) =>
        Task.FromResult(false);

#if ENABLE_TELEMETRY
    public virtual Task<bool> ShowTelemetryConsentDialogAsync(XamlRoot xamlRoot) =>
        Task.FromResult(false);
#endif
}
