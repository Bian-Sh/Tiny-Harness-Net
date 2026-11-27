using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TinyHarness.Core;

namespace TinyHarness.Wpf;

public partial class ChatPanel
{
    private bool updatingReference;
    private (string Text, int Caret)? dismissedReference;
    private List<Rect> referenceBounds = [];

    private readonly record struct ToolReference(int Start, int Length)
    {
        internal int End => Start + Length;
    }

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
            var token = "@" + tool.Name;
            InputTextBox.Select(reference.Start, InputTextBox.CaretIndex - reference.Start);
            InputTextBox.SelectedText = token + " ";
            ActiveDraft.ToolReferences.Add(new(reference.Start, token.Length));
            InputTextBox.CaretIndex = reference.Start + token.Length + 1;
            ToolsPopup.IsOpen = false;
            if (Window.GetWindow(this)?.IsActive == true) InputTextBox.Focus();
        }
        finally { updatingReference = false; }
    }

    private static void TrackToolReferenceEdits(List<ToolReference> references, string text, ICollection<TextChange> changes)
    {
        if (references.Count == 0) return;
        // WPF 按编辑后的坐标依次报告变更，前一处编辑的位移必须先反映到引用上。
        foreach (var change in changes)
        {
            for (var i = references.Count - 1; i >= 0; i--)
            {
                var reference = references[i];
                if (change.Offset + change.RemovedLength <= reference.Start)
                    references[i] = reference with { Start = reference.Start + change.AddedLength - change.RemovedLength };
                else if (change.Offset < reference.End)
                    references.RemoveAt(i);
            }
        }
        references.RemoveAll(reference => reference.End > text.Length ||
            (reference.Start > 0 && !char.IsWhiteSpace(text[reference.Start - 1])) ||
            (reference.End < text.Length && IsReferenceCharacter(text[reference.End])));
    }

    private void ToolReferenceHighlights_LayoutUpdated(object? sender, EventArgs e)
    {
        if (activeId == Guid.Empty || !InputTextBox.IsVisible) return;
        var references = ActiveDraft.ToolReferences;
        if (references.Count == 0 && referenceBounds.Count == 0) return;

        var bounds = new List<Rect>();
        var viewport = new Rect(InputTextBox.RenderSize);
        if (references.Count > 0 && InputTextBox.GetFirstVisibleLineIndex() is var first && first >= 0 &&
            InputTextBox.GetLastVisibleLineIndex() is var last && last >= first)
        {
            var start = InputTextBox.GetCharacterIndexFromLineIndex(first);
            var end = InputTextBox.GetCharacterIndexFromLineIndex(last) + InputTextBox.GetLineLength(last);
            foreach (var reference in references)
            {
                var line = Rect.Empty;
                for (var i = Math.Max(reference.Start, start); i < Math.Min(reference.End, end); i++)
                {
                    var leading = InputTextBox.GetRectFromCharacterIndex(i);
                    var trailing = InputTextBox.GetRectFromCharacterIndex(i, trailingEdge: true);
                    if (leading.IsEmpty || trailing.IsEmpty || leading.Height <= 0) continue;
                    if (!line.IsEmpty && Math.Abs(line.Top - leading.Top) >= .5)
                    {
                        AddLine(line);
                        line = Rect.Empty;
                    }
                    line.Union(new Rect(Math.Min(leading.X, trailing.X), leading.Y, Math.Abs(leading.X - trailing.X), leading.Height));
                }
                AddLine(line);
            }
        }
        if (referenceBounds.SequenceEqual(bounds)) return;
        referenceBounds = bounds;
        ToolReferenceHighlights.Children.Clear();
        foreach (var rect in bounds)
        {
            var highlight = new Border { Width = rect.Width, Height = rect.Height, CornerRadius = new(3), BorderThickness = new(.6) };
            highlight.SetResourceReference(Border.BackgroundProperty, "TinyHarness.Hover");
            highlight.SetResourceReference(Border.BorderBrushProperty, "TinyHarness.Border");
            Canvas.SetLeft(highlight, rect.X);
            Canvas.SetTop(highlight, rect.Y);
            ToolReferenceHighlights.Children.Add(highlight);
        }

        void AddLine(Rect line)
        {
            if (line.IsEmpty) return;
            line.Inflate(2, 1);
            line.Intersect(viewport);
            if (line.Width > 0 && line.Height > 0) bounds.Add(line);
        }
    }
}
