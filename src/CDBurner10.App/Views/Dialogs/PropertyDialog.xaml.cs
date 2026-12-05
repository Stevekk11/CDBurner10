using CDBurner10.App.Converters;
using CDBurner10.App.Services;
using CDBurner10.Core.Burning;
using Microsoft.UI.Xaml.Controls;

namespace CDBurner10.App.Views.Dialogs;

public sealed partial class PropertyDialog : ContentDialog
{
    private readonly VirtualItem _item;

    public PropertyDialog(VirtualItem item)
    {
        InitializeComponent();
        _item = item;

        NameBox.Text = item.Name;
        TypeText.Text = item.IsFolder ? Loc.T("Virtual Folder") : Loc.T("File");
        VirtualPathText.Text = item.FullVirtualPath;

        if (item is VirtualFile vf)
        {
            SourcePathText.Text = string.IsNullOrWhiteSpace(vf.SourcePath) ? Loc.T("(Imported from disc)") : vf.SourcePath;
            SizeText.Text = Loc.F("{0} ({1:N0} bytes)", FormatHelper.FormatBytes(vf.FileSizeBytes), vf.FileSizeBytes);
        }
        else if (item is VirtualFolder vd)
        {
            SourcePathText.Text = string.IsNullOrWhiteSpace(vd.SourcePath) ? Loc.T("(Virtual folder)") : vd.SourcePath;
            SizeText.Text = Loc.F("{0} ({1} files, {2} folders)", FormatHelper.FormatBytes(vd.TotalSizeBytes), vd.FileCount, vd.FolderCount);
        }

        HiddenCheckBox.IsChecked = item.IsHidden;
        ModifiedDatePicker.Date = new DateTimeOffset(item.ModificationDate);
    }

    private void ContentDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var newName = NameBox.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(newName))
        {
            _item.Name = newName;
        }
        _item.IsHidden = HiddenCheckBox.IsChecked == true;
        if (ModifiedDatePicker.Date.HasValue)
        {
            var d = ModifiedDatePicker.Date.Value.DateTime;
            _item.ModificationDate = new DateTime(d.Year, d.Month, d.Day,
                _item.ModificationDate.Hour, _item.ModificationDate.Minute, _item.ModificationDate.Second);
        }
    }
}
