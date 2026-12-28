using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Language;
using Beutl.Media.TextFormatting;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// The text of a text block. Its menu gives what is selected a reading, which is a tag in the text.
internal sealed class FormattedTextEditor : StringEditor
{
    private readonly FATextCommandBarFlyout _menu = new();
    private readonly FACommandBarSeparator _separator = new();
    private readonly FACommandBarButton _add = new() { Label = GraphicsStrings.TextBlock_AddRuby };
    private readonly FACommandBarButton _change = new() { Label = GraphicsStrings.TextBlock_ChangeRuby };
    private readonly FACommandBarButton _remove = new() { Label = GraphicsStrings.TextBlock_RemoveRuby };

    public FormattedTextEditor()
    {
        // The menu puts its own commands in when it opens.
        _menu.Opening += (_, _) => AddCommands();
        // The menu gives the focus back when it closes, which would close the window.
        _add.Click += (_, _) => Dispatcher.UIThread.Post(() => EnterReading(null));
        _change.Click += (_, _) => Dispatcher.UIThread.Post(() => EnterReading(FindRuby()));
        _remove.Click += (_, _) =>
        {
            if (FindRuby() is { } ruby) Replace(ruby.Remove(Text), ruby.Start, ruby.Start + (ruby.BaseEnd - ruby.BaseStart));
        };
    }

    internal override FlyoutBase? TextMenu => _menu;

    // The one that is open to enter a reading.
    internal Flyout? ReadingWindow { get; private set; }

    private void AddCommands()
    {
        _menu.SecondaryCommands.Add(_separator);
        if (FindRuby() is not null)
        {
            _menu.SecondaryCommands.Add(_change);
            _menu.SecondaryCommands.Add(_remove);
            return;
        }

        (int start, int end) = GetSelection();
        _add.IsEnabled = RubyTag.Add(Text, start, end, "a") is not null;
        _menu.SecondaryCommands.Add(_add);
    }

    private RubyTag? FindRuby()
    {
        (int start, int end) = GetSelection();
        return RubyTag.Find(Text, start, end);
    }

    private (int Start, int End) GetSelection()
    {
        if (InnerTextBox is not { } box) return default;

        int start = Math.Clamp(Math.Min(box.SelectionStart, box.SelectionEnd), 0, Text.Length);
        int end = Math.Clamp(Math.Max(box.SelectionStart, box.SelectionEnd), 0, Text.Length);
        return (start, end);
    }

    private void EnterReading(RubyTag? ruby)
    {
        if (InnerTextBox is not { } box || ReadingWindow is not null) return;

        string text = Text;
        (int start, int end) = GetSelection();
        bool isCanceled = false;
        var field = new StringEditor
        {
            EditorStyle = PropertyEditorStyle.Field,
            Header = GraphicsStrings.TextBlock_Ruby,
            Text = ruby?.Reading ?? string.Empty,
            Width = 248,
        };
        var window = new Flyout
        {
            Content = field,
            FlyoutPresenterTheme = this.FindResource("PropertyFieldFlyoutPresenter") as ControlTheme,
            Placement = PlacementMode.BottomEdgeAlignedLeft,
        };
        // What the reading is for stays in view.
        box.ClearSelectionOnLostFocus = false;
        window.Opened += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (field.FindDescendantOfType<TextBox>() is not { } input) return;

            input.Focus();
            input.SelectAll();
        });
        field.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is not (Key.Enter or Key.Escape)) return;

            e.Handled = true;
            isCanceled = e.Key == Key.Escape;
            window.Hide();
        }, RoutingStrategies.Tunnel);
        // As in any field, what was typed also counts when something else is clicked.
        window.Closed += (_, _) =>
        {
            ReadingWindow = null;
            box.ClearValue(TextBox.ClearSelectionOnLostFocusProperty);
            // The text can have followed the playhead or an undo.
            if (isCanceled || Text != text) return;

            string reading = RubyTag.Clean(field.Text);
            if (reading.Length == 0)
            {
                if (ruby is { } removed) Replace(removed.Remove(text), removed.Start, removed.Start + (removed.BaseEnd - removed.BaseStart));
            }
            else if ((ruby is { } changed ? changed.WithReading(text, reading) : RubyTag.Add(text, start, end, reading)) is { } result)
            {
                Replace(result.Text, result.Tag.BaseStart, result.Tag.BaseEnd);
            }
        };
        ReadingWindow = window;
        window.ShowAt(box);
    }

    // Selects what the reading is for, so that it can be changed at once.
    private void Replace(string text, int start, int end)
    {
        if (InnerTextBox is not { } box) return;

        if (text != Text) RaiseEvent(new PropertyEditorValueChangedEventArgs<string>(text, Text, ValueConfirmedEvent));

        box.Focus();
        if (box.Text != text) return;

        box.SelectionStart = start;
        box.SelectionEnd = end;
    }
}
