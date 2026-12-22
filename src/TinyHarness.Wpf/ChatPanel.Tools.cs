using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TinyHarness.Core;
using TinyHarness.Wpf.Localization;

namespace TinyHarness.Wpf;

public partial class ChatPanel
{
    private bool updatingReference;
    private (string Text, int Caret)? dismissedReference;
    private List<Rect> referenceBounds = [];
    private IReadOnlyList<SkillInfo>? skillChoices;

    private readonly record struct ToolReference(int Start, int Length, SkillReference? Skill = null)
    {
        internal int End => Start + Length;
    }

    private sealed record SkillChoice(SkillInfo Info)
    {
        public string Name => Info.Id;
        public string Description => Info.Title + "\n" + Info.Description;
        public bool IsSkill => true;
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
        if (skillChoices is null && activeOption is { Capabilities.Tools: true })
        {
            try { skillChoices = hub.ListSkills(activeId); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
            {
                SetNotice(UiText.Get("Skill.CatalogUnavailable"));
                skillChoices = [];
            }
        }
        var old = ToolsListBox.SelectedItem;
        var candidates = (skillChoices ?? []).Where(info => info.Id.StartsWith(reference.Prefix, StringComparison.OrdinalIgnoreCase))
            .Select(info => (object)new SkillChoice(info)).Concat(hub.ListTools().Where(tool => tool.Name.All(IsReferenceCharacter) &&
                tool.Name.StartsWith(reference.Prefix, StringComparison.OrdinalIgnoreCase))).ToArray();
        ToolsListBox.ItemsSource = candidates;
        ToolsListBox.SelectedItem = candidates.FirstOrDefault(item => Equals(item, old)) ?? candidates.FirstOrDefault();
        ToolsEmptyText.Visibility = Visible(candidates.Length == 0);
        if (!ToolsPopup.IsOpen) ModelPickerToggle.IsChecked = false;
        ToolsPopup.IsOpen = true;
    }

    private void ToolsPopup_Closed(object? sender, EventArgs e) => skillChoices = null;

    private (int Start, int Length, string Prefix)? FindToolReference()
    {
        var text = InputTextBox.Text;
        int caret = InputTextBox.CaretIndex, start = caret;
        while (start > 0 && IsReferenceCharacter(text[start - 1])) start--;
        if (start == 0 || text[start - 1] != '@' || (start > 1 && !char.IsWhiteSpace(text[start - 2]))) return null;
        var end = caret;
        while (end < text.Length && IsReferenceCharacter(text[end])) end++;
        return (start - 1, end - start + 1, text[start..caret]);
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
            case Key.Tab when ToolsListBox.SelectedItem is null: return false;
            case Key.Enter:
            case Key.Tab:
                if (ToolsListBox.SelectedItem is { } selected) InsertReference(selected);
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
        if (e.OriginalSource is not DependencyObject source || ItemsControl.ContainerFromElement(ToolsListBox, source) is not ListBoxItem { Content: { } candidate }) return;
        InsertReference(candidate);
        e.Handled = true;
    }

    private void InsertReference(object candidate)
    {
        if (FindToolReference() is not { } reference) return;
        var (name, skill) = candidate switch
        {
            ToolDefinition tool => (tool.Name, (SkillReference?)null),
            SkillChoice choice => (choice.Name, choice.Info.Reference),
            _ => ((string?)null, (SkillReference?)null)
        };
        if (name is null) return;
        updatingReference = true;
        try
        {
            var token = "@" + name;
            var end = reference.Start + reference.Length;
            var suffix = end == InputTextBox.Text.Length || !char.IsWhiteSpace(InputTextBox.Text[end]) ? " " : "";
            InputTextBox.Select(reference.Start, reference.Length);
            InputTextBox.SelectedText = token + suffix;
            ActiveDraft.ToolReferences.RemoveAll(value => value.Start == reference.Start);
            ActiveDraft.ToolReferences.Add(new(reference.Start, token.Length, skill));
            ToolReferenceHighlights.InvalidateArrange();
            InputTextBox.CaretIndex = Math.Min(reference.Start + token.Length + 1, InputTextBox.Text.Length);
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
