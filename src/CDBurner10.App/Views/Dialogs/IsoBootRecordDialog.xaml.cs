using CDBurner10.App.Converters;
using CDBurner10.App.Services;
using CDBurner10.Core.Iso;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CDBurner10.App.Views.Dialogs;

public sealed partial class IsoBootRecordDialog : ContentDialog
{
    private sealed record BootEntryRow(IsoBootEntry Entry, string Header, string Details);

    private readonly IsoEditorSession _session;

    public bool Changed { get; private set; }

    public IsoBootRecordDialog(IsoEditorSession session)
    {
        InitializeComponent();
        _session = session;
        RefreshUi();
    }

    private void RefreshUi()
    {
        var entries = _session.BootCatalog?.Entries ?? [];
        var rows = entries.Select(e =>
        {
            string tag = e.IsDefault ? $" [{Loc.T("Default")}]" : string.Empty;
            string header = $"#{e.Index + 1} • {e.PlatformDisplay}{tag}";
            string details = $"{e.EmulationDisplay} • {FormatHelper.FormatBytes(e.SizeBytes)} • LBA {e.LoadRba}";
            return new BootEntryRow(e, header, details);
        }).ToList();

        BootEntriesList.ItemsSource = rows;
        NoBootEntriesText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BootEntriesList.Visibility = rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (rows.Count > 0)
            BootEntriesList.SelectedIndex = 0;

        ExtractBootButton.IsEnabled = rows.Count > 0 && _session.HasSourceImage;

        if (_session.HasMultipleBootEntries)
        {
            MultiBootInfoBar.Message = Loc.F(
                "This ISO has {0} El Torito boot entries. Windows IMAPI2FS supports one boot image per saved ISO, so only the primary boot entry will be written on save.",
                _session.BootCatalog!.BootableCount);
            MultiBootInfoBar.IsOpen = true;
        }
        else
        {
            MultiBootInfoBar.IsOpen = false;
        }

        var boot = _session.Burner.BootImage;
        if (boot.Enabled)
        {
            ActiveBootSummaryText.Text = _session.BootImagePreservedFromSource
                ? Loc.F("Preserved from source ISO ({0})", boot.EmulationType)
                : Loc.F("{0} ({1})", boot.FileName, boot.EmulationType);
            RemoveBootButton.IsEnabled = true;
        }
        else
        {
            ActiveBootSummaryText.Text = Loc.T("No boot image will be written when saving.");
            RemoveBootButton.IsEnabled = false;
        }
    }

    private void BootEntriesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ExtractBootButton.IsEnabled = BootEntriesList.SelectedItem is BootEntryRow && _session.HasSourceImage;
    }

    private async void ExtractBootButton_Click(object sender, RoutedEventArgs e)
    {
        if (BootEntriesList.SelectedItem is not BootEntryRow row) return;

        var dest = await FilePickerHelper.PickSaveFileAsync(
            $"boot_{row.Entry.Index + 1}",
            new Dictionary<string, IList<string>> { [Loc.T("Boot Image")] = [".img", ".ima", ".bin"] });
        if (string.IsNullOrWhiteSpace(dest)) return;

        try
        {
            await _session.ExtractBootImageAsync(row.Entry, dest);
            StatusInfoBar.Severity = InfoBarSeverity.Success;
            StatusInfoBar.Title = Loc.T("Boot Image Extracted");
            StatusInfoBar.Message = Loc.F("Saved to '{0}'.", Path.GetFileName(dest));
            StatusInfoBar.IsOpen = true;
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = Loc.T("Extract Failed");
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
    }

    private async void ReplaceBootButton_Click(object sender, RoutedEventArgs e)
    {
        var path = await FilePickerHelper.PickSingleFileAsync([".ima", ".img", ".bin", ".bif"]);
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            _session.SetBootImageFromFile(path);
            Changed = true;
            RefreshUi();
            StatusInfoBar.Severity = InfoBarSeverity.Success;
            StatusInfoBar.Title = Loc.T("Boot Image Updated");
            StatusInfoBar.Message = Loc.F("Using '{0}' on next save.", Path.GetFileName(path));
            StatusInfoBar.IsOpen = true;
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = Loc.T("Boot Image Error");
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
    }

    private void RemoveBootButton_Click(object sender, RoutedEventArgs e)
    {
        _session.ClearBootImage();
        Changed = true;
        RefreshUi();
    }
}
