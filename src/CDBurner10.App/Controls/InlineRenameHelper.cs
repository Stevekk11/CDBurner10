using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace CDBurner10.App.Controls;

/// <summary>
/// Shared WinUI 3 helpers for Explorer-style inline renaming inside TreeView and ListView templates.
/// </summary>
internal static class InlineRenameHelper
{
    public static readonly TimeSpan ClickRenameDelay = TimeSpan.FromMilliseconds(350);

    public static TextBox? FindRenameTextBox(DependencyObject? root, object targetTag)
    {
        if (root is null)
            return null;

        if (root is TextBox tb && ReferenceEquals(tb.Tag, targetTag) && tb.Visibility == Visibility.Visible)
            return tb;

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var found = FindRenameTextBox(VisualTreeHelper.GetChild(root, i), targetTag);
            if (found is not null)
                return found;
        }

        return null;
    }

    public static void FocusAndSelect(TextBox textBox, bool selectFileStemOnly)
    {
        textBox.Focus(FocusState.Programmatic);
        string text = textBox.Text ?? string.Empty;
        if (selectFileStemOnly)
        {
            int dot = text.LastIndexOf('.');
            if (dot > 0)
            {
                textBox.Select(0, dot);
                return;
            }
        }
        textBox.SelectAll();
    }

    /// <summary>
    /// Handles Enter (commit), Escape (cancel), and prevents navigation keys from bubbling
    /// to parent TreeViewItem / ListViewItem containers while editing inline.
    /// </summary>
    public static void HandleInlineTextBoxKeyDown(
        KeyRoutedEventArgs e,
        Action commitAction,
        Action cancelAction)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            commitAction();
            return;
        }

        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            cancelAction();
            return;
        }

        // Prevent TreeViewItem / ListViewItem from collapsing, expanding, or stealing focus
        // when the caret is at the start/end of the TextBox or Space/Delete is pressed.
        if (e.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down
            or VirtualKey.Space or VirtualKey.Delete or VirtualKey.Back or VirtualKey.Home or VirtualKey.End)
        {
            e.Handled = true;
        }
    }
}
