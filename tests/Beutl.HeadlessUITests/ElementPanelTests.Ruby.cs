using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Language;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

// The menu of a text while it is edited, which gives what is selected a reading.
public sealed partial class ElementPanelTests
{
    [AvaloniaTest]
    public async Task A_reading_is_given_to_the_selected_text()
    {
        using Panel_ panel = await Panel_.OpenAsync(CreateRubyText);
        var text = (TextBlock)panel.Object;
        TextBox box = SelectText(panel, 4, 7);

        Assert.That(OpenTextMenu(box), Is.EqualTo(new[] { (GraphicsStrings.TextBlock_AddRuby, true) }));
        Choose(box, GraphicsStrings.TextBlock_AddRuby);
        EnterReading(panel, "はっぴょうかい", Key.Enter);

        Assert.Multiple(() =>
        {
            Assert.That(text.Text.Value, Is.EqualTo("新製品の<ruby=はっぴょうかい>発表会</ruby>から"));
            Assert.That(box.SelectedText, Is.EqualTo("発表会"));
            Assert.That(box.IsFocused, Is.True);
            Assert.That(panel.History.HasPendingOperations, Is.False);
        });

        panel.History.Undo();
        HeadlessTestHelpers.Render(3);
        Assert.That(text.Text.Value, Is.EqualTo("新製品の発表会から"), "It is one step.");
    }

    [AvaloniaTest]
    public async Task A_reading_is_changed_and_removed_from_within_it()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new TextBlock { Text = { Value = "新製品の<ruby=はぴょう>発表</ruby>会" } });
        var text = (TextBlock)panel.Object;
        TextBox box = SelectText(panel, 17, 17);

        Assert.That(OpenTextMenu(box), Is.EqualTo(new[] { (GraphicsStrings.TextBlock_ChangeRuby, true), (GraphicsStrings.TextBlock_RemoveRuby, true) }));
        Choose(box, GraphicsStrings.TextBlock_ChangeRuby);
        Assert.That(ReadingField(panel).Text, Is.EqualTo("はぴょう"));
        EnterReading(panel, "はっぴょう", Key.Enter);
        Assert.That(text.Text.Value, Is.EqualTo("新製品の<ruby=はっぴょう>発表</ruby>会"));

        OpenTextMenu(box);
        Choose(box, GraphicsStrings.TextBlock_RemoveRuby);
        Assert.That(text.Text.Value, Is.EqualTo("新製品の発表会"));
        Assert.That(box.SelectedText, Is.EqualTo("発表"));

        // A reading of which nothing is left takes the tag away as well.
        OpenTextMenu(box);
        Choose(box, GraphicsStrings.TextBlock_AddRuby);
        EnterReading(panel, "はっぴょう", Key.Enter);
        OpenTextMenu(box);
        Choose(box, GraphicsStrings.TextBlock_ChangeRuby);
        EnterReading(panel, "<>", Key.Enter);
        Assert.That(text.Text.Value, Is.EqualTo("新製品の発表会"));
    }

    [AvaloniaTest]
    public async Task Escape_leaves_the_text_without_a_reading_and_a_click_elsewhere_does_not()
    {
        using Panel_ panel = await Panel_.OpenAsync(CreateRubyText);
        var text = (TextBlock)panel.Object;
        TextBox box = SelectText(panel, 4, 7);

        OpenTextMenu(box);
        Choose(box, GraphicsStrings.TextBlock_AddRuby);
        EnterReading(panel, "はっぴょうかい", Key.Escape);
        Assert.That(text.Text.Value, Is.EqualTo("新製品の発表会から"));

        SelectText(panel, 4, 7);
        OpenTextMenu(box);
        Choose(box, GraphicsStrings.TextBlock_AddRuby);
        ReadingField(panel).Text = "はっぴょうかい";
        RubyEditor(panel).ReadingWindow!.Hide();
        HeadlessTestHelpers.Render(3);
        Assert.That(text.Text.Value, Is.EqualTo("新製品の<ruby=はっぴょうかい>発表会</ruby>から"));
    }

    [AvaloniaTest]
    public async Task What_cannot_have_a_reading_turns_the_command_off()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new TextBlock { Text = { Value = "新製品の\n<b>発表会</b>から" } });

        Assert.Multiple(() =>
        {
            foreach ((int start, int end) in new[] { (2, 2), (2, 7), (6, 9) })
                Assert.That(OpenTextMenu(SelectText(panel, start, end)), Is.EqualTo(new[] { (GraphicsStrings.TextBlock_AddRuby, false) }));
        });
    }

    private static TextBlock CreateRubyText() => new() { Text = { Value = "新製品の発表会から" } };

    private static FormattedTextEditor RubyEditor(Panel_ panel) => (FormattedTextEditor)panel.Field(((TextBlock)panel.Object).Text);

    private static TextBox SelectText(Panel_ panel, int start, int end)
    {
        TextBox box = RubyEditor(panel).GetVisualDescendants().OfType<TextBox>().Single();
        box.Focus();
        (box.SelectionStart, box.SelectionEnd) = (start, end);
        HeadlessTestHelpers.Render(2);
        return box;
    }

    // What the menu has after the commands of any text box.
    private static (string?, bool)[] OpenTextMenu(TextBox box)
    {
        box.RaiseEvent(new ContextRequestedEventArgs());
        HeadlessTestHelpers.Render(3);
        var menu = (FATextCommandBarFlyout)box.ContextFlyout!;
        Assert.That(menu.IsOpen, Is.True);
        (string?, bool)[] commands = [.. menu.SecondaryCommands.SkipWhile(command => command is not FACommandBarSeparator).Skip(1)
            .Cast<FACommandBarButton>().Select(command => (command.Label, command.IsEnabled))];
        return commands;
    }

    private static void Choose(TextBox box, string label)
    {
        var menu = (FATextCommandBarFlyout)box.ContextFlyout!;
        menu.SecondaryCommands.OfType<FACommandBarButton>().Single(command => command.Label == label)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        menu.Hide();
        HeadlessTestHelpers.Render(4);
    }

    private static TextBox ReadingField(Panel_ panel)
        => ((Control)RubyEditor(panel).ReadingWindow!.Content!).GetVisualDescendants().OfType<TextBox>().Single();

    private static void EnterReading(Panel_ panel, string reading, Key key)
    {
        TextBox field = ReadingField(panel);
        Assert.That(field.IsFocused, Is.True);
        field.Text = reading;
        field.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });
        HeadlessTestHelpers.Render(4);
        Assert.That(RubyEditor(panel).ReadingWindow, Is.Null);
    }
}
