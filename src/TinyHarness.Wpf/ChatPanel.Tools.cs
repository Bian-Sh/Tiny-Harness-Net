using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TinyHarness.Core;

namespace TinyHarness.Wpf;

public partial class ChatPanel
{
    private bool updatingReference;
    private (string Text, int Caret)? dismissedReference;

    private void Reference_Click(object sender, RoutedEventArgs e)
    {
        if (IsWechat || current.IsBusy) return;
        var pos = InputTextBox.SelectionStart;
        var token = pos == 0 || char.IsWhiteSpace(InputTextBox.Text[pos - 1]) ? "@" : " @";
        InputTextBox.SelectedText = token;
        InputTextBox.CaretIndex = pos + token.Length;
        if (Window.GetWindow(this)?.IsActive == true) InputTextBox.Focus();
        dismissedReference = null;
        RefreshTools();
    }

    private void RefreshTools()
    {
        if (!ReferenceButton.IsEnabled || FindToolReference() is not { } reference || dismissedReference == (InputTextBox.Text, InputTextBox.CaretIndex))
        {
            ToolsPopup.IsOpen = false;
            return;
        }
        var old = ToolsListBox.SelectedItem as ToolDefinition;
        var candidates = hub.ListTools().Where(tool => tool.Name.All(IsReferenceCharacter) &&
            tool.Name.StartsWith(reference.Prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
        ToolsListBox.ItemsSource = candidates;
        ToolsListBox.SelectedItem = candidates.FirstOrDefault(item => item == old) ?? candidates.FirstOrDefault();
        ToolsEmptyText.Visibility = Visible(candidates.Length == 0);
        if (!ToolsPopup.IsOpen) ModelPickerToggle.IsChecked = false;
        ToolsPopup.IsOpen = true;
    }

    private (int Start, string Prefix)? FindToolReference()
    {
        var text = InputTextBox.Text;
        int caret = InputTextBox.CaretIndex, start = caret;
        while (start > 0 && IsReferenceCharacter(text[start - 1])) start--;
        if (start == 0 || text[start - 1] != '@' || (start > 1 && !char.IsWhiteSpace(text[start - 2]))) return null;
        return (start - 1, text[start..caret]);
    }

    private static bool IsReferenceCharacter(char value) => char.IsLetterOrDigit(value) || value is '_' or '-' or '.';

    private bool HandleToolsKey(KeyEventArgs e)
    {
        if (!ToolsPopup.IsOpen || e.KeyboardDevice.Modifiers != ModifierKeys.None) return false;
        switch (e.Key)
        {
            case Key.Up:
            case Key.Down:
                if (ToolsListBox.Items.Count is var count and > 0)
                {
                    ToolsListBox.SelectedIndex = (ToolsListBox.SelectedIndex + (e.Key == Key.Down ? 1 : -1) + count) % count;
                    ToolsListBox.ScrollIntoView(ToolsListBox.SelectedItem);
                }
                break;
            case Key.Tab when ToolsListBox.SelectedItem is not ToolDefinition: return false;
            case Key.Enter:
            case Key.Tab:
                if (ToolsListBox.SelectedItem is ToolDefinition selected) InsertReference(selected);
                break;
            case Key.Escape:
                dismissedReference = (InputTextBox.Text, InputTextBox.CaretIndex);
                ToolsPopup.IsOpen = false;
                if (Window.GetWindow(this)?.IsActive == true) InputTextBox.Focus();
                break;
            default: return false;
        }
        return e.Handled = true;
    }

    private void ToolsPopup_KeyDown(object sender, KeyEventArgs e) => HandleToolsKey(e);

    private void ToolsList_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source || ItemsControl.ContainerFromElement(ToolsListBox, source) is not ListBoxItem { Content: ToolDefinition tool }) return;
        InsertReference(tool);
        e.Handled = true;
    }

    private void InsertReference(ToolDefinition tool)
    {
        if (FindToolReference() is not { } reference) return;
        updatingReference = true;
        try
        {
            var text = "@" + tool.Name + " ";
            InputTextBox.Select(reference.Start, InputTextBox.CaretIndex - reference.Start);
            InputTextBox.SelectedText = text;
            InputTextBox.CaretIndex = reference.Start + text.Length;
            ToolsPopup.IsOpen = false;
            if (Window.GetWindow(this)?.IsActive == true) InputTextBox.Focus();
        }
        finally { updatingReference = false; }
    }
}
