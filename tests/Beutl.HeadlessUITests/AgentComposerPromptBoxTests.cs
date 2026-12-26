using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Language;
using Beutl.Testing.Headless;
using LiveMarkdown.Avalonia;
using Moq;
using CodeBlock = LiveMarkdown.Avalonia.CodeBlock;

namespace Beutl.HeadlessUITests;

// The composer edits raw Markdown in a TextBox and shows it formatted. These drive the real Agent tab
// with the keyboard, mouse and IME, and check what the prompt shows, where the caret goes, and what is
// sent.
[TestFixture]
[NonParallelizable]
public sealed class AgentComposerPromptBoxTests
{
    private const string RichPrompt =
        "# Trim the opening\n"
        + "Keep **the title** inside the *safe area* and check `render_preview` with ~~old~~ new [docs](https://example.com).\n"
        + "- first item with **a long phrase that wraps onto the next visual line** in the composer\n"
        + "  - nested item\n"
        + "- [ ] open task\n"
        + "- [x] done task\n"
        + "1. ordered item\n"
        + "> quoted **note** that is long enough to wrap onto a second visual line here\n"
        + "> > nested quote\n"
        + "\n"
        + "---\n"
        + "| Setting | Value | Notes |\n"
        + "| :--- | :---: | ---: |\n"
        + "| Fade in | 2 s | The title fades in over the wide shot |\n"
        + "\n"
        + "```csharp\n"
        + "var x = 1; // comment\n"
        + "Console.WriteLine(\"hi\");\n"
        + "```\n";

    [AvaloniaTest]
    public async Task An_unfocused_prompt_shows_its_markdown_formatted_and_keeps_it_raw()
    {
        await using var host = await Host.ShowAsync();
        host.SetPrompt(RichPrompt, focus: false);

        AgentComposerDisplay display = host.Display;
        Assert.That(display.Revealed, Is.All.False, "nothing shows its syntax while the prompt is not being edited");
        Assert.That(display.Hidden, Is.Not.Empty);
        Assert.That(host.Prompt.Text, Is.EqualTo(RichPrompt));
        Assert.That(host.Model.Prompt, Is.EqualTo(RichPrompt), "the agent receives the raw Markdown");

        IReadOnlyList<TextRun> runs = host.Runs();
        Assert.That(runs.OfType<AgentComposerTableRun>(), Has.Exactly(1).Items, "the table is a grid");
        Assert.That(
            runs.OfType<AgentComposerBulletRun>(),
            Has.Exactly(2).Items,
            "a task item draws its box in place of a bullet"
        );
        Assert.That(
            runs.OfType<AgentComposerTaskRun>().Select(run => run.IsChecked),
            Is.EqualTo(new[] { false, true })
        );
        Assert.That(
            TextRun(host, "Trim").Properties!.FontRenderingEmSize,
            Is.EqualTo(24).Within(0.01),
            "a level 1 heading takes the timeline's size"
        );
        Assert.That(TextRun(host, "the title").Properties!.Typeface.Weight, Is.EqualTo(FontWeight.Bold));
        Assert.That(TextRun(host, "render_preview").Properties!.Typeface.GlyphTypeface.Metrics.IsFixedPitch, Is.True);
        Assert.That(
            runs.OfType<ShapedTextRun>().Any(run => run.Text.Span.IndexOf("**".AsSpan()) >= 0),
            Is.False,
            "no emphasis syntax is drawn"
        );
        HeadlessCapture.SaveIfRequested(host.View, "agent-composer-markdown", "unfocused-dark");
    }

    // The bitmap read from another application's clipboard is a new one that only the composer holds.
    [AvaloniaTest]
    public async Task A_pasted_image_from_another_application_is_released_once_it_is_attached()
    {
        await using var host = await Host.ShowAsync();
        Bitmap bitmap = new RenderTargetBitmap(new PixelSize(4, 4));
        using var data = new DataTransfer();
        data.Add(DataTransferItem.Create(DataFormat.Bitmap, bitmap));
        var clipboard = new Mock<IClipboard>();
        clipboard.Setup(x => x.TryGetDataAsync()).ReturnsAsync(data);

        host.Prompt.RaiseEvent(new PastingFromClipboardEventArgs(TextBox.PastingFromClipboardEvent, clipboard.Object));
        await HeadlessTestHelpers.WaitUntilAsync(() => host.Model.Attachments.Count == 1);
        HeadlessTestHelpers.Settle();

        Assert.That(() => _ = bitmap.PixelSize, Throws.InstanceOf<ObjectDisposedException>());
    }

    [AvaloniaTest]
    public async Task Syntax_shows_where_the_caret_is_and_nowhere_else()
    {
        await using var host = await Host.ShowAsync();
        const string text = "# Heading\n- item **bold** end";
        host.SetPrompt(text, caret: text.IndexOf("bold", StringComparison.Ordinal) + 2);
        Assert.That(
            host.ShownSyntax(),
            Is.EqualTo(new[] { "**", "**" }),
            "the bold span the caret is in shows its delimiters"
        );

        host.MoveCaret(text.IndexOf("item", StringComparison.Ordinal));
        Assert.That(host.ShownSyntax(), Is.Empty, "a bullet stays drawn while the caret is at its item's text");

        host.MoveCaret(text.IndexOf('-'));
        Assert.That(
            host.ShownSyntax(),
            Is.EqualTo(new[] { "- " }),
            "the bullet's source shows once the caret is on it"
        );

        host.MoveCaret(3);
        Assert.That(
            host.ShownSyntax(),
            Is.EqualTo(new[] { "# " }),
            "a heading shows its prefix while its line is edited"
        );

        Assert.That(host.Composer.FindControl<Button>("AddButton")!.Focus(), Is.True);
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Prompt.IsEditing, Is.False);
        Assert.That(host.ShownSyntax(), Is.Empty, "leaving the prompt hides all syntax");
    }

    // What is hidden is not laid out, but what has changed in it is still rendered, which makes the text's layout then.
    [AvaloniaTest]
    public async Task A_prompt_that_loses_the_focus_as_it_is_hidden_can_be_rendered()
    {
        await using var host = await Host.ShowAsync();
        host.SetPrompt("- a **cut**", caret: 6);
        Assert.That(host.ShownSyntax(), Is.Not.Empty);
        host.Composer.IsVisible = false;
        HeadlessTestHelpers.Render(3);
        host.Composer.IsVisible = true;
        HeadlessTestHelpers.Render(3);
        Assert.That(host.ShownSyntax(), Is.Empty);
    }

    [AvaloniaTest]
    public async Task Arrow_keys_step_over_hidden_syntax_and_every_press_moves_something()
    {
        await using var host = await Host.ShowAsync();
        const string text = "Use **bold**, `code` and [a link](https://example.com) here";
        host.SetPrompt(text, caret: text.Length);

        foreach (PhysicalKey key in new[] { PhysicalKey.ArrowLeft, PhysicalKey.ArrowRight })
        {
            for (int press = 0; press < text.Length; press++)
            {
                int caret = host.Prompt.CaretIndex;
                if (
                    (key == PhysicalKey.ArrowLeft && caret == 0)
                    || (key == PhysicalKey.ArrowRight && caret == text.Length)
                )
                    break;

                Point before = host.CaretPoint();
                string[] shown = host.ShownSyntax();
                host.Window.KeyPressQwerty(key, RawInputModifiers.None);
                HeadlessTestHelpers.Render(2);

                Assert.That(host.Prompt.CaretIndex, Is.Not.EqualTo(caret), $"{key} from {caret} moved the caret");
                Assert.That(
                    host.CaretIsInsideHiddenSyntax(),
                    Is.False,
                    $"{key} from {caret} stopped inside hidden syntax"
                );
                Assert.That(
                    host.CaretPoint() != before || !host.ShownSyntax().SequenceEqual(shown),
                    Is.True,
                    $"{key} from {caret} changed neither the caret's place nor what shows"
                );
            }
        }

        Assert.That(host.Prompt.CaretIndex, Is.EqualTo(text.Length));
    }

    [AvaloniaTest]
    public async Task Up_and_down_keep_the_caret_out_of_hidden_syntax()
    {
        await using var host = await Host.ShowAsync();
        const string text = "# Heading text\n**bold** words and more\n- item **x** here\n> quoted line\nplain line";
        host.SetPrompt(text, caret: text.Length);
        int lines = text.Count(c => c == '\n') + 1;

        var visited = new List<int>();
        foreach (PhysicalKey key in new[] { PhysicalKey.ArrowUp, PhysicalKey.ArrowDown })
        {
            for (int press = 0; press < lines; press++)
            {
                host.Window.KeyPressQwerty(key, RawInputModifiers.None);
                HeadlessTestHelpers.Render(2);
                visited.Add(host.Prompt.CaretIndex);
                Assert.That(
                    host.CaretIsInsideHiddenSyntax(),
                    Is.False,
                    $"{key} put the caret at {host.Prompt.CaretIndex}, inside hidden syntax"
                );
            }
        }

        Assert.That(
            visited.Select(caret => text[..caret].Count(c => c == '\n')).Distinct().Count(),
            Is.EqualTo(lines),
            "the caret visited every line"
        );
    }

    [AvaloniaTest]
    public async Task A_click_lands_where_it_points_and_shows_syntax_once_released()
    {
        await using var host = await Host.ShowAsync();
        const string text = "Keep **the title** inside the safe area";
        host.SetPrompt(text, focus: false);
        int target = text.IndexOf("title", StringComparison.Ordinal) + 2;
        Point point = host.WindowPointOf(target);
        host.WaitForHitTest(point);
        AgentComposerDisplay before = host.Display;

        host.Window.MouseDown(point, MouseButton.Left);
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Prompt.IsFocused, Is.True);
        Assert.That(host.Prompt.CaretIndex, Is.EqualTo(target), "the caret lands on the character under the pointer");
        Assert.That(host.ShownSyntax(), Is.Empty, "the text does not move while the button is down");
        Assert.That(host.Display.Hidden.Count, Is.EqualTo(before.Hidden.Count));

        host.Window.MouseUp(point, MouseButton.Left);
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Prompt.CaretIndex, Is.EqualTo(target));
        Assert.That(
            host.ShownSyntax(),
            Is.EqualTo(new[] { "**", "**" }),
            "the clicked span shows its syntax after the click"
        );
    }

    [AvaloniaTest]
    public async Task Dragging_a_selection_keeps_the_text_still_until_release()
    {
        await using var host = await Host.ShowAsync();
        const string text = "one two **three** four five";
        host.SetPrompt(text, caret: text.Length);
        int from = text.IndexOf("two", StringComparison.Ordinal) + 1;
        int to = text.IndexOf("four", StringComparison.Ordinal) + 2;
        Point start = host.WindowPointOf(from);
        Point end = host.WindowPointOf(to);
        host.WaitForHitTest(start);

        host.Window.MouseDown(start, MouseButton.Left);
        foreach (double step in new[] { 0.25, 0.5, 0.75, 1 })
        {
            host.Window.MouseMove(
                new Point(start.X + (end.X - start.X) * step, start.Y),
                RawInputModifiers.LeftMouseButton
            );
            HeadlessTestHelpers.Render(2);
            Assert.That(host.ShownSyntax(), Is.Empty, "crossing the bold span does not show its syntax mid-drag");
        }

        Assert.That((host.Prompt.SelectionStart, host.Prompt.SelectionEnd), Is.EqualTo((from, to)));
        host.Window.MouseUp(end, MouseButton.Left);
        HeadlessTestHelpers.Render(2);
        Assert.That(
            (host.Prompt.SelectionStart, host.Prompt.SelectionEnd),
            Is.EqualTo((from, to)),
            "releasing keeps the selection"
        );
    }

    [AvaloniaTest]
    public async Task An_ime_composition_keeps_the_formatting_and_the_syntax_that_shows()
    {
        await using var host = await Host.ShowAsync();
        host.SetPrompt("**bold** and\nsecond ", caret: "**bold** and\nsecond ".Length);
        string[] shown = host.ShownSyntax();

        host.Presenter.PreeditText = "確認";
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Prompt.Text, Is.EqualTo("**bold** and\nsecond "), "the composition is not committed yet");
        Assert.That(host.ShownSyntax(), Is.EqualTo(shown));
        Assert.That(
            TextRun(host, "bold").Properties!.Typeface.Weight,
            Is.EqualTo(FontWeight.Bold),
            "the rest of the prompt stays formatted while composing"
        );
        Assert.That(TextRun(host, "確認").Properties!.TextDecorations, Is.Not.Null, "the composition is underlined");

        host.Presenter.PreeditText = null;
        host.Window.KeyTextInput("確認");
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Model.Prompt, Is.EqualTo("**bold** and\nsecond 確認"));
    }

    [AvaloniaTest]
    public async Task A_wrapping_composition_at_an_items_text_hangs_under_the_text()
    {
        await using var host = await Host.ShowAsync();
        host.SetPrompt("- x", caret: 2);
        double contentX = host.Presenter.TextLayout.TextLines[0].GetDistanceFromCharacterHit(new CharacterHit(2));

        host.Presenter.PreeditText = string.Concat(Enumerable.Repeat("確認する", 20));
        HeadlessTestHelpers.Render(2);
        IReadOnlyList<TextLine> lines = host.Presenter.TextLayout.TextLines;
        Assert.That(lines, Has.Count.GreaterThan(1), "the composition wraps");
        Assert.That(
            lines[1].Start,
            Is.EqualTo(contentX).Within(0.5),
            "the wrapped composition hangs under the item's text, where the composition starts"
        );
        host.Presenter.PreeditText = null;
    }

    [AvaloniaTest]
    public async Task Backspace_at_an_items_text_removes_its_whole_bullet()
    {
        await using var host = await Host.ShowAsync();
        host.SetPrompt("- item", caret: 2);
        Assert.That(host.ShownSyntax(), Is.Empty);

        host.Window.KeyPressQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Prompt.Text, Is.EqualTo("item"), "the bullet goes in one keystroke, as it was drawn");
        Assert.That(host.Prompt.CaretIndex, Is.EqualTo(0));

        host.Prompt.Undo();
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Prompt.Text, Is.EqualTo("- item"));
    }

    [AvaloniaTest]
    public async Task Clicking_a_task_box_toggles_it_as_one_undoable_edit()
    {
        await using var host = await Host.ShowAsync();
        host.SetPrompt("- [ ] open task\nmore", caret: "- [ ] open task\nmore".Length);
        AgentComposerHiddenSyntax task = host.Display.Hidden.Single(hidden => hidden.Run is AgentComposerTaskRun);
        Point point = host.WindowPoint(
            host.Presenter.TextLayout.HitTestTextRange(task.Start, task.Run.Length).First().Center
        );
        host.WaitForHitTest(point);

        host.Window.MouseDown(point, MouseButton.Left);
        host.Window.MouseUp(point, MouseButton.Left);
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Model.Prompt, Is.EqualTo("- [x] open task\nmore"));
        Assert.That(host.Prompt.CaretIndex, Is.EqualTo("- [ ] open task\nmore".Length), "the caret stays where it was");
        Assert.That(host.Runs().OfType<AgentComposerTaskRun>().Single().IsChecked, Is.True);

        host.Prompt.Undo();
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Model.Prompt, Is.EqualTo("- [ ] open task\nmore"));
    }

    [AvaloniaTest]
    public async Task Clicking_a_task_box_keeps_the_selection()
    {
        await using var host = await Host.ShowAsync();
        const string prompt = "- [ ] open task\nmore";
        int more = prompt.IndexOf("more", StringComparison.Ordinal);
        host.SetPrompt(prompt);
        host.Prompt.SelectionStart = more;
        host.Prompt.SelectionEnd = prompt.Length;
        HeadlessTestHelpers.Render(2);
        AgentComposerHiddenSyntax task = host.Display.Hidden.Single(hidden => hidden.Run is AgentComposerTaskRun);
        Point point = host.WindowPoint(
            host.Presenter.TextLayout.HitTestTextRange(task.Start, task.Run.Length).First().Center
        );
        host.WaitForHitTest(point);

        host.Window.MouseDown(point, MouseButton.Left);
        host.Window.MouseUp(point, MouseButton.Left);
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Model.Prompt, Is.EqualTo("- [x] open task\nmore"));
        Assert.That(
            (host.Prompt.SelectionStart, host.Prompt.SelectionEnd),
            Is.EqualTo((more, prompt.Length)),
            "the selected text stays selected"
        );
    }

    [AvaloniaTest]
    public async Task A_task_box_takes_its_bullets_place_in_the_composer_and_the_sent_bubble()
    {
        await using var host = await Host.ShowAsync();
        const string prompt = "- plain item\n- [ ] open task\n- [x] done task";
        host.SetPrompt(prompt, focus: false);

        TextLayout layout = host.Presenter.TextLayout;
        double X(int index) => layout.HitTestTextPosition(host.Display.ToDisplay(index)).X;
        Assert.That(
            host.Runs().OfType<AgentComposerBulletRun>(),
            Has.Exactly(1).Items,
            "only the plain item draws a bullet"
        );
        AgentComposerHiddenSyntax[] tasks = host
            .Display.Hidden.Where(hidden => hidden.Run is AgentComposerTaskRun)
            .ToArray();
        Assert.That(tasks, Has.Length.EqualTo(2));
        foreach (AgentComposerHiddenSyntax task in tasks)
        {
            Assert.That(X(task.Marker.Start), Is.EqualTo(X(0)).Within(0.5), "the box is in the bullet's column");
            Assert.That(
                X(task.Marker.End),
                Is.EqualTo(X(prompt.IndexOf("plain", StringComparison.Ordinal))).Within(0.5),
                "the box fills that column, so the task's text column is the plain item's"
            );
        }

        HeadlessCapture.SaveIfRequested(host.View, "agent-composer-markdown", "task-bullets-composer");

        await host.Model.SendAsync();
        AgentMarkdownRenderer bubble = await host.WaitForRendererAsync<AgentUserItem>();
        MarkdownListMarker[] bullets = bubble
            .GetVisualDescendants()
            .OfType<MarkdownListMarker>()
            .Where(marker => marker.Classes.Contains("ListBlockBullet"))
            .ToArray();
        CheckBox[] boxes = bubble
            .GetVisualDescendants()
            .OfType<CheckBox>()
            .Where(box => box.Classes.Contains("TaskList"))
            .ToArray();
        Assert.That(
            bullets.Select(bullet => bullet.Opacity),
            Is.EqualTo(new[] { 1.0, 0.0, 0.0 }),
            "the bubble draws no bullet for a task item either"
        );
        Assert.That(boxes.Select(box => box.IsChecked), Is.EqualTo(new bool?[] { false, true }));
        Assert.That(
            boxes.Select(box => box.CornerRadius),
            Is.All.EqualTo(new CornerRadius(3)),
            "boxes are rounded squares like the composer's, not circles that read as bullets"
        );
        foreach ((CheckBox box, MarkdownListMarker bullet) in boxes.Zip(bullets.Skip(1)))
        {
            MarkdownTextBlock paragraph = box.FindAncestorOfType<MarkdownTextBlock>()!;
            TextBlock glyph = Glyphs(bullet);
            double boxLeft = box.TranslatePoint(default, bubble)!.Value.X;
            double bulletCenter = glyph.TranslatePoint(default, bubble)!.Value.X + glyph.Bounds.Width / 2;
            double textLeft = paragraph.TranslatePoint(default, bubble)!.Value.X;
            Assert.That(
                bulletCenter,
                Is.InRange(boxLeft, boxLeft + box.Bounds.Width),
                "the box is drawn where its bullet would be"
            );
            Assert.That(
                boxLeft + box.Bounds.Width,
                Is.LessThanOrEqualTo(textLeft),
                "the box takes no width from the item's text"
            );
            Assert.That(
                paragraph.ClipToBounds,
                Is.False,
                "the paragraph does not cut off the box it holds outside itself"
            );
        }

        // Laid out is not drawn: the checked box's fill has to reach the frame, once the timeline has faded in in place
        // of the empty state.
        AgentTimelineView timeline = host.View.GetVisualDescendants().OfType<AgentTimelineView>().Single();
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                return timeline.Opacity == 1;
            },
            message: "The timeline did not fade in."
        );
        Point fill = boxes[1].TranslatePoint(new Point(boxes[1].Bounds.Width / 2, 3), host.Window)!.Value;
        using (var frame = host.Window.CaptureRenderedFrame()!)
        {
            Assert.That(
                HeadlessTestHelpers.ReadPixel(frame, new PixelPoint((int)fill.X, (int)fill.Y)),
                Is.EqualTo((30, 144, 255)),
                "the checked box shows its DodgerBlue fill"
            );
        }

        HeadlessCapture.SaveIfRequested(host.View, "agent-composer-markdown", "task-bullets-bubble");
    }

    [AvaloniaTest]
    public async Task Bullets_and_numbers_in_the_sent_bubble_sit_on_their_items_text()
    {
        await using var host = await Host.ShowAsync();
        host.Model.Prompt = "- one\n  - nested\n- [ ] task\n\n1. first\n2. second";
        await host.Model.SendAsync();
        AgentMarkdownRenderer bubble = await host.WaitForRendererAsync<AgentUserItem>();

        MarkdownListMarker[] markers = bubble.GetVisualDescendants().OfType<MarkdownListMarker>().ToArray();
        Assert.That(
            markers.Select(marker => Glyphs(marker).Text),
            Is.EquivalentTo(new[] { "●", "○", "●", "1.", "2." })
        );
        var shifts = new List<double>();
        foreach (MarkdownListMarker marker in markers)
        {
            AssertOnItsItemsBaseline(marker, bubble);
            TextBlock glyph = Glyphs(marker);
            Assert.That(
                glyph.RenderTransform,
                Is.TypeOf<TranslateTransform>(),
                $"'{glyph.Text}' is lined up with its item's text"
            );
            shifts.Add(((TranslateTransform)glyph.RenderTransform!).Y);
        }

        // How far LiveMarkdown sets the markers above their items' text depends on the fonts: more than 1 px on
        // macOS, about 0.7 px for a bullet on Linux. Some marker still misses its baseline by more than the
        // tolerance above without the shift, so the baselines line up because of it.
        Assert.That(shifts.Max(), Is.GreaterThan(0.5), "LiveMarkdown sets a marker higher than its item's text");

        HeadlessCapture.SaveIfRequested(host.View, "agent-composer-markdown", "list-markers-bubble");
    }

    [AvaloniaTest]
    public async Task An_ordered_task_item_keeps_its_number_and_a_bullet_task_item_its_bullet_column()
    {
        await using var host = await Host.ShowAsync();
        // The task list is on its own, so no other item's bullet gives it its column.
        host.Model.Prompt = "1. [ ] first\n2. [x] second\n\nPlain:\n\n- plain item\n\nTasks:\n\n- [ ] task item";
        await host.Model.SendAsync();
        AgentMarkdownRenderer bubble = await host.WaitForRendererAsync<AgentUserItem>();

        MarkdownListMarker[] markers = bubble.GetVisualDescendants().OfType<MarkdownListMarker>().ToArray();
        CheckBox[] boxes = bubble.GetVisualDescendants().OfType<CheckBox>().ToArray();
        Assert.That(markers.Select(marker => Glyphs(marker).Text), Is.EqualTo(new[] { "1.", "2.", "●", "●" }));
        Assert.That(boxes, Has.Length.EqualTo(3));
        foreach ((MarkdownListMarker marker, CheckBox box) in markers.Take(2).Zip(boxes))
        {
            TextBlock number = Glyphs(marker);
            Assert.That(number.IsEffectivelyVisible, Is.True, $"'{number.Text}' is shown");
            Assert.That(marker.Opacity, Is.EqualTo(1), $"'{number.Text}' is drawn");
            double numberRight = number.TranslatePoint(new Point(number.Bounds.Width, 0), bubble)!.Value.X;
            Assert.That(number.Bounds.Width, Is.GreaterThan(0));
            Assert.That(
                box.TranslatePoint(default, bubble)!.Value.X,
                Is.GreaterThanOrEqualTo(numberRight),
                "the box is not moved into the number's column"
            );
        }

        MarkdownListMarker plain = markers[2];
        MarkdownListMarker task = markers[3];
        double TextLeft(MarkdownListMarker marker)
        {
            var grid = (Panel)marker.GetVisualParent()!;
            Control item = grid.Children.Single(child =>
                Grid.GetRow(child) == Grid.GetRow(marker) && Grid.GetColumn(child) == 1
            );
            return item.GetVisualDescendants()
                .OfType<MarkdownTextBlock>()
                .First()
                .TranslatePoint(default, bubble)!
                .Value.X;
        }

        Assert.That(task.Opacity, Is.Zero, "the box takes the bullet's place");
        Assert.That(task.Bounds.Width, Is.EqualTo(plain.Bounds.Width).Within(0.5), "the bullet keeps its column");
        Assert.That(
            TextLeft(task),
            Is.EqualTo(TextLeft(plain)).Within(0.5),
            "a task's text starts where an item's does"
        );
    }

    [AvaloniaTest]
    public async Task Bullets_show_a_glyph_for_their_level_and_numbers_stay_numbers()
    {
        await using var host = await Host.ShowAsync();
        host.Model.Prompt =
            "- zero\n  - one\n    - two\n      - three\n        - four\n\nBetween:\n\n"
            + "1. first\n   - bullet in a number\n2. second\n\nBetween:\n\n- bullet\n  1. number in a bullet\n\n"
            + "Between:\n\n3. third\n4. [ ] fourth";
        await host.Model.SendAsync();
        AgentMarkdownRenderer bubble = await host.WaitForRendererAsync<AgentUserItem>();

        MarkdownListMarker[] markers = bubble.GetVisualDescendants().OfType<MarkdownListMarker>().ToArray();
        Assert.That(
            markers.Select(marker => Glyphs(marker).Text),
            Is.EqualTo(new[] { "●", "○", "■", "□", "●", "1.", "○", "2.", "●", "1.", "3.", "4." })
        );
        Assert.That(markers.Select(marker => Glyphs(marker).IsEffectivelyVisible), Is.All.True);
    }

    [AvaloniaTest]
    public async Task A_streamed_list_ends_with_the_markers_of_the_same_text_shown_at_once()
    {
        await using var host = await Host.ShowAsync();
        // The first item is a plain bullet until its box has arrived, and "title" is a paragraph until it is
        // underlined into a heading.
        string[] chunks =
        [
            "- [",
            " ] open task",
            "\n- plain item",
            "\n- [x] done task",
            "\n- title",
            "\n  ---",
            "\n\n1. first\n2. [ ] second",
        ];
        var shown = new TaskCompletionSource[chunks.Length];
        for (int index = 0; index < chunks.Length; index++)
            shown[index] = new TaskCompletionSource();
        host.Workspace.Bridge.Script = async (request, ct) =>
        {
            var (thread, turn, _, _) = request;
            for (int index = 0; index < chunks.Length; index++)
            {
                host.Workspace.Bridge.Emit(
                    new AgentAssistantTextDelta(thread, turn, DateTimeOffset.UtcNow, chunks[index])
                );
                await shown[index].Task.WaitAsync(ct);
            }
        };
        host.Model.Prompt = string.Concat(chunks);
        Task send = host.Model.SendAsync();
        AgentMarkdownRenderer reply = await host.WaitForRendererAsync<AgentAssistantItem>();

        static MarkdownListMarker[] Markers(Visual visual) =>
            visual.GetVisualDescendants().OfType<MarkdownListMarker>().ToArray();
        Func<bool>[] arrived =
        [
            () => Markers(reply).Length == 1,
            () => reply.GetVisualDescendants().OfType<CheckBox>().Any(),
            () => Markers(reply).Length == 2,
            () => Markers(reply).Length == 3,
            () => Markers(reply).Length == 4,
            () => reply.GetVisualDescendants().OfType<MarkdownHeading>().Any(),
            () => Markers(reply).Length == 6,
        ];
        AgentMarkdownRenderer? bubble = null;
        for (int index = 0; index < chunks.Length; index++)
        {
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return arrived[index]();
                },
                message: $"'{chunks[index]}' did not arrive."
            );
            if (index == 0)
                Assert.That(
                    Markers(reply).Single().Opacity,
                    Is.EqualTo(1),
                    "the item is a plain bullet before its box arrives"
                );

            if (index == chunks.Length - 1)
            {
                // Compared before the turn ends, while the reply is still the renderer that the chunks went to.
                bubble = await host.WaitForRendererAsync<AgentUserItem>();
                HeadlessTestHelpers.Render(3);
                Assert.That(ListState(reply), Is.EqualTo(ListState(bubble)));
            }

            shown[index].SetResult();
        }

        await send;
        Assert.That(
            Markers(bubble!).Select(marker => marker.Opacity),
            Is.EqualTo(new[] { 0.0, 1.0, 0.0, 1.0, 1.0, 1.0 })
        );
        Assert.That(
            Markers(bubble!).Select(marker => Glyphs(marker).Text),
            Is.EqualTo(new[] { "●", "●", "●", "●", "1.", "2." })
        );
        Assert.That(
            Glyphs(Markers(bubble!)[1]).RenderTransform,
            Is.TypeOf<TranslateTransform>(),
            "an item's bullet is lined up"
        );
        Assert.That(Glyphs(Markers(bubble!)[3]).RenderTransform, Is.Null, "a heading's bullet is left where it is");

        // What a list draws of its markers and task boxes.
        static string[] ListState(AgentMarkdownRenderer renderer) =>
            [
                .. Markers(renderer)
                    .Select(marker =>
                        FormattableString.Invariant(
                            $"{Classes(marker)} {marker.Opacity} {Glyphs(marker).Text} {(Glyphs(marker).RenderTransform as TranslateTransform)?.Y:0.###}"
                        )
                    ),
                .. renderer.GetVisualDescendants().OfType<CheckBox>().Select(box => $"box {Classes(box)} {box.Margin}"),
                .. renderer.GetVisualDescendants().OfType<MarkdownTextBlock>().Select(text => $"text {Classes(text)}"),
            ];

        static string Classes(Control control) =>
            string.Join('.', control.Classes.Where(name => !name.StartsWith(':')).Order());
    }

    [AvaloniaTest]
    public void A_bullet_or_number_moved_past_its_marker_is_drawn_whole()
    {
        var renderer = new AgentMarkdownRenderer { StaticMarkdown = "- one\n\n1. first" };
        var window = new Window { Width = 390, Height = 300 };
        window.Styles.Add(
            new StyleInclude((Uri?)null)
            {
                Source = new Uri("avares://Beutl.Editor.Components/AgentTab/Views/AgentMarkdownStyles.axaml"),
            }
        );
        // Tall lines move the glyphs far down, whatever the fonts of the machine.
        window.Styles.Add(
            new Style(selector => selector.OfType<MarkdownTextBlock>())
            {
                Setters = { new Setter(TextBlock.LineHeightProperty, 60d) },
            }
        );
        window.Content = renderer;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            MarkdownListMarker[] markers = renderer.GetVisualDescendants().OfType<MarkdownListMarker>().ToArray();
            Assert.That(markers.Select(marker => Glyphs(marker).Text), Is.EqualTo(new[] { "●", "1." }));
            foreach (MarkdownListMarker marker in markers)
            {
                TextBlock glyph = Glyphs(marker);
                Rect DrawnIn(Visual visual) => new(glyph.TranslatePoint(default, visual)!.Value, glyph.Bounds.Size);
                Assert.That(
                    DrawnIn(marker).Bottom,
                    Is.GreaterThan(marker.Bounds.Height),
                    "the glyph is moved past its marker"
                );
                foreach (
                    Visual ancestor in glyph
                        .GetVisualAncestors()
                        .TakeWhile(visual => visual != renderer)
                        .Append(renderer)
                )
                {
                    if (ancestor.ClipToBounds)
                    {
                        Assert.That(
                            new Rect(ancestor.Bounds.Size).Contains(DrawnIn(ancestor)),
                            Is.True,
                            $"'{glyph.Text}' is not cut off by its {ancestor.GetType().Name}"
                        );
                    }
                }
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public void A_list_is_lined_up_on_its_first_layout()
    {
        var renderer = new AgentMarkdownRenderer { StaticMarkdown = "- one\n\n1. first" };
        Window window = MarkdownWindow(renderer);
        try
        {
            // Show lays the window out, as for the first frame. What that queued, such as Loaded, has not run.
            window.Show();
            MarkdownListMarker[] markers = renderer.GetVisualDescendants().OfType<MarkdownListMarker>().ToArray();
            Assert.That(markers.Select(marker => Glyphs(marker).Text), Is.EqualTo(new[] { "●", "1." }));
            Assert.That(markers.Select(marker => Glyphs(marker).RenderTransform), Is.All.TypeOf<TranslateTransform>());
            foreach (MarkdownListMarker marker in markers)
                AssertOnItsItemsBaseline(marker, renderer);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // A floating Agent tab's window is hidden while another scene is shown, and its reply goes on growing.
    [AvaloniaTest]
    public async Task A_marker_added_while_the_window_is_hidden_is_lined_up_when_it_shows()
    {
        var markdown = new ObservableStringBuilder();
        var renderer = new AgentMarkdownRenderer { MarkdownBuilder = markdown };
        Window window = MarkdownWindow(renderer);
        MarkdownListMarker[] Markers() => renderer.GetVisualDescendants().OfType<MarkdownListMarker>().ToArray();
        try
        {
            window.Show();
            markdown.Append("1. first\n   - one\n");
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return Markers().Length == 2;
            });
            window.Hide();
            markdown.Append("   - two\n2. second\n");
            // Without a render tick, so the new markers are loaded before anything lays them out.
            await HeadlessTestHelpers.WaitUntilAsync(() => Markers().Length == 4);
            window.Show();
            HeadlessTestHelpers.Render(2);

            Assert.That(
                Markers().Select(marker => Glyphs(marker).Text),
                Is.EquivalentTo(new[] { "1.", "○", "○", "2." })
            );
            foreach (MarkdownListMarker marker in Markers())
                AssertOnItsItemsBaseline(marker, renderer);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task A_sent_tables_cells_start_at_the_top_of_their_row()
    {
        await using var host = await Host.ShowAsync();
        host.Model.Prompt =
            "+------+---------+-------+\n"
            + "| Name | Notes   | Value |\n"
            + "+======+=========+=======+\n"
            + "| Fade | First.  | 2 s   |\n"
            + "|      |         |       |\n"
            + "|      | Second. |       |\n"
            + "+------+---------+-------+";
        await host.Model.SendAsync();
        AgentMarkdownRenderer bubble = await host.WaitForRendererAsync<AgentUserItem>();

        double Top(string text) =>
            bubble
                .GetVisualDescendants()
                .OfType<MarkdownTextBlock>()
                .Single(block => block.Inlines?.Text == text)
                .TranslatePoint(default, bubble)!
                .Value.Y;
        Assert.That(Top("Second."), Is.GreaterThan(Top("First.")), "the row is as tall as two paragraphs");
        Assert.That(new[] { Top("Fade"), Top("2 s") }, Is.All.EqualTo(Top("First.")).Within(0.5));
    }

    [AvaloniaTest]
    public async Task Enter_in_a_list_starts_the_next_item_and_ends_the_list_on_an_empty_one()
    {
        // Enter sends by default, so Shift+Enter is the line break here.
        await using var host = await Host.ShowAsync();
        string newLine = host.Prompt.NewLine;
        host.SetPrompt("Steps:");
        foreach (string text in new[] { newLine, "- ", "first", newLine, "second", newLine, newLine })
        {
            if (text == newLine)
                host.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Shift);
            else
                host.Window.KeyTextInput(text);
            HeadlessTestHelpers.Render(2);
            if (text == "- ")
            {
                Assert.That(
                    host.Runs().OfType<AgentComposerBulletRun>(),
                    Has.Exactly(1).Items,
                    "'- ' after a paragraph draws as a bullet as soon as its space is typed"
                );
                AgentComposerBulletRun bullet = host.Runs().OfType<AgentComposerBulletRun>().Single();
                Assert.That(
                    host.CaretPoint().X,
                    Is.EqualTo(bullet.Size.Width).Within(0.5),
                    "the caret waits after the bullet, where the item's text goes, not before it"
                );
                HeadlessCapture.SaveIfRequested(host.View, "agent-composer-markdown", "list-marker-typed");
            }
            else if (text == "second")
            {
                HeadlessCapture.SaveIfRequested(host.View, "agent-composer-markdown", "list-continued");
            }
        }

        Assert.That(
            host.Prompt.Text,
            Is.EqualTo($"Steps:{newLine}- first{newLine}- second{newLine}{newLine}"),
            "each line break started the next item, and the one in the empty item ended the list with a blank line"
        );
        Assert.That(host.Prompt.CaretIndex, Is.EqualTo(host.Prompt.Text!.Length));
        Assert.That(host.Model.Prompt, Is.EqualTo(host.Prompt.Text), "nothing was sent");

        host.SetPrompt("1. one");
        host.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Shift);
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Prompt.Text, Is.EqualTo($"1. one{newLine}2. "));
        Assert.That(
            host.Runs().OfType<AgentComposerNumberRun>(),
            Has.Exactly(2).Items,
            "the next number draws at once"
        );
    }

    [AvaloniaTest]
    public async Task Tab_and_shift_tab_indent_a_list_item_instead_of_leaving_the_prompt()
    {
        await using var host = await Host.ShowAsync();
        AgentPermissionMode mode = host.Model.SelectedPermissionMode.Mode;
        host.SetPrompt("- first\n- second");

        host.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Prompt.Text, Is.EqualTo("- first\n  - second"), "Tab nests the item under the one before it");
        Assert.That(host.Prompt.IsFocused, Is.True, "Tab stays in the prompt");
        Assert.That(host.Prompt.CaretIndex, Is.EqualTo(host.Prompt.Text!.Length));
        HeadlessCapture.SaveIfRequested(host.View, "agent-composer-markdown", "list-tab");

        host.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.Shift);
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Prompt.Text, Is.EqualTo("- first\n- second"), "Shift+Tab moves it back out");
        Assert.That(host.Model.SelectedPermissionMode.Mode, Is.EqualTo(mode), "and does not cycle the permission mode");

        // Outside a list, Shift+Tab still cycles the permission mode.
        host.SetPrompt("plain text");
        host.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.Shift);
        await HeadlessTestHelpers.WaitUntilAsync(() => host.Model.SelectedPermissionMode.Mode != mode);
        Assert.That(host.Prompt.Text, Is.EqualTo("plain text"));
    }

    [AvaloniaTest]
    public async Task Tab_writes_the_message_that_the_agent_expects()
    {
        await using var host = await Host.ShowAsync();
        host.Workspace.SuggestNextMessage = true;
        host.Workspace.Bridge.Script = (request, _) =>
        {
            host.Workspace.Bridge.Emit(
                new AgentNextMessagePredicted(
                    request.ThreadId,
                    request.TurnId,
                    DateTimeOffset.UtcNow,
                    "Now add the credits"
                )
            );
            return Task.CompletedTask;
        };
        host.Model.Prompt = "Cut the intro";
        await host.Model.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => host.Model.PredictedMessage is not null);
        Control[] parts = [.. host.Prompt.GetVisualDescendants().OfType<Control>()];
        var placeholder = (TextBlock)parts.Single(part => part.Name == "PART_Placeholder");
        Control key = parts.Single(part => part.Name == "PART_PlaceholderKey");
        Assert.That(placeholder.Text, Is.EqualTo("Now add the credits"));
        Assert.That(
            (host.Prompt.IsFocused, key.IsEffectivelyVisible),
            Is.EqualTo((false, false)),
            "Tab would not get to the prompt"
        );

        host.Composer.FocusPrompt();
        HeadlessTestHelpers.Render(2);
        Assert.That(key.IsEffectivelyVisible, Is.True);
        Assert.That(
            AutomationProperties.GetHelpText(host.Prompt),
            Is.EqualTo(string.Format(AgentStrings.PredictedMessageHelp, "Now add the credits"))
        );
        HeadlessCapture.SaveIfRequested(host.View, "agent-composer-markdown", "predicted");
        host.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        HeadlessTestHelpers.Render(2);
        Assert.That(
            (host.Model.IsRunning, host.Model.Prompt),
            Is.EqualTo((false, (string?)null)),
            "only what is written is sent"
        );

        host.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        HeadlessTestHelpers.Render(2);
        Assert.That(
            (host.Model.Prompt, host.Prompt.CaretIndex, host.Prompt.IsFocused),
            Is.EqualTo(("Now add the credits", 19, true))
        );
        Assert.That((key.IsEffectivelyVisible, host.Model.IsRunning), Is.EqualTo((false, false)));
        host.Prompt.Undo();
        HeadlessTestHelpers.Render(2);
        Assert.That(
            (host.Model.Prompt, placeholder.IsEffectivelyVisible, key.IsEffectivelyVisible),
            Is.EqualTo(((string?)null, true, true))
        );

        // With something written, or nothing expected, Tab moves on as before.
        host.Window.KeyTextInput("No");
        host.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        HeadlessTestHelpers.Render(2);
        Assert.That((host.Model.Prompt, host.Prompt.IsFocused), Is.EqualTo(("No", false)));
        host.SetPrompt("");
        host.Workspace.SuggestNextMessage = false;
        HeadlessTestHelpers.Render(2);
        Assert.That((placeholder.Text, key.IsEffectivelyVisible), Is.EqualTo((AgentStrings.Prompt, false)));
        host.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        HeadlessTestHelpers.Render(2);
        Assert.That((host.Prompt.Text, host.Prompt.IsFocused), Is.EqualTo(("", false)));
    }

    [AvaloniaTest]
    public async Task A_quote_continues_nests_and_ends_like_a_list()
    {
        await using var host = await Host.ShowAsync();
        string newLine = host.Prompt.NewLine;
        AgentPermissionMode mode = host.Model.SelectedPermissionMode.Mode;
        host.SetPrompt(string.Empty);

        host.Window.KeyTextInput("> ");
        HeadlessTestHelpers.Render(2);
        Assert.That(
            host.Display.Hidden.Select(hidden => hidden.Marker.Kind),
            Is.EqualTo(new[] { AgentComposerMarkerKind.Quote }),
            "'> ' draws as a quote as soon as its space is typed"
        );

        host.Window.KeyTextInput("quoted");
        host.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Shift);
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Prompt.Text, Is.EqualTo($"> quoted{newLine}> "), "the next line stays in the quote");

        host.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        host.Window.KeyTextInput("inner");
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Prompt.Text, Is.EqualTo($"> quoted{newLine}> > inner"), "Tab nests the line one quote deeper");
        HeadlessCapture.SaveIfRequested(host.View, "agent-composer-markdown", "quote-nested");

        host.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.Shift);
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Prompt.Text, Is.EqualTo($"> quoted{newLine}> inner"), "Shift+Tab takes it back out");
        Assert.That(host.Model.SelectedPermissionMode.Mode, Is.EqualTo(mode), "without cycling the permission mode");

        host.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Shift);
        host.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Shift);
        HeadlessTestHelpers.Render(2);
        Assert.That(
            host.Prompt.Text,
            Is.EqualTo($"> quoted{newLine}> inner{newLine}{newLine}"),
            "Enter on an empty quote line ends the quote with a blank line"
        );
        Assert.That(host.Prompt.CaretIndex, Is.EqualTo(host.Prompt.Text!.Length));
    }

    [AvaloniaTest]
    public async Task A_table_being_typed_stays_source_until_the_caret_leaves_it()
    {
        await using var host = await Host.ShowAsync();
        host.SetPrompt(string.Empty);
        const string table = "| table | column1 | column2 |\n| --- | --- | --- |\n| aaa | bbb";
        var shownAsGrid = new List<string>();
        foreach (char key in table)
        {
            if (key == '\n')
                host.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Shift);
            else
                host.Window.KeyTextInput(key.ToString());
            HeadlessTestHelpers.Render(2);
            if (host.Runs().OfType<AgentComposerTableRun>().Any())
                shownAsGrid.Add(host.Prompt.Text!.Replace(host.Prompt.NewLine, "⏎"));
        }

        Assert.That(shownAsGrid, Is.Empty, "the table never turns into a grid under the caret");
        HeadlessCapture.SaveIfRequested(host.View, "agent-composer-markdown", "table-being-typed");
        host.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Shift);
        host.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Shift);
        host.Window.KeyTextInput("Thanks");
        HeadlessTestHelpers.Render(2);
        Assert.That(
            host.Runs().OfType<AgentComposerTableRun>(),
            Has.Exactly(1).Items,
            "it draws once the caret moves on"
        );
    }

    [AvaloniaTest]
    public async Task A_table_shows_as_a_grid_until_a_cell_is_clicked()
    {
        await using var host = await Host.ShowAsync();
        const string text = "Intro\n\n| A | B |\n|---|---|\n| one | two |\n";
        host.SetPrompt(text, caret: 0);
        AgentComposerHiddenSyntax table = host.Display.Hidden.Single(hidden => hidden.Run is AgentComposerTableRun);
        Rect bounds = host.Presenter.TextLayout.HitTestTextRange(table.Start, table.Run.Length).First();
        Assert.That(
            table.Run.Size.Height,
            Is.GreaterThan(host.Presenter.TextLayout.TextLines[0].Height * 2),
            "the grid's rows take the height of a table"
        );
        HeadlessCapture.SaveIfRequested(host.View, "agent-composer-markdown", "table-grid");

        Point point = host.WindowPoint(
            new Point(bounds.X + table.Run.Size.Width * 0.75, bounds.Y + table.Run.Size.Height - 10)
        );
        host.WaitForHitTest(point);
        host.Window.MouseDown(point, MouseButton.Left);
        host.Window.MouseUp(point, MouseButton.Left);
        HeadlessTestHelpers.Render(2);
        Assert.That(
            host.Prompt.CaretIndex,
            Is.EqualTo(text.IndexOf("two", StringComparison.Ordinal)),
            "the caret goes to the clicked cell's text"
        );
        Assert.That(
            host.Runs().OfType<AgentComposerTableRun>(),
            Is.Empty,
            "the table shows its source while it is edited"
        );
        HeadlessCapture.SaveIfRequested(host.View, "agent-composer-markdown", "table-source");
    }

    [AvaloniaTest]
    public async Task A_table_grid_draws_each_cell_without_its_inline_syntax()
    {
        await using var host = await Host.ShowAsync();
        // Links keep the font, so a cell is as wide as its text alone only when the link syntax is hidden.
        const string linked =
            "| Name | Page |\n| --- | --- |\n"
            + "| [one](https://example.com/a/rather/long/path/one) | [two](https://example.com/a/rather/long/path/two) |\n"
            + "| [three](https://example.com/a/rather/long/path/three) | four |";
        const string plain = "| Name | Page |\n| --- | --- |\n| one | two |\n| three | four |";

        host.SetPrompt(linked, focus: false);
        double linkedWidth = host.Runs().OfType<AgentComposerTableRun>().Single().Size.Width;
        host.SetPrompt(plain, focus: false);
        double plainWidth = host.Runs().OfType<AgentComposerTableRun>().Single().Size.Width;

        Assert.That(linkedWidth, Is.EqualTo(plainWidth).Within(0.5), "every cell, in every row, hides its link syntax");
    }

    [AvaloniaTest]
    public async Task Typing_shapes_again_only_the_line_typed_in()
    {
        await using var host = await Host.ShowAsync();
        // A long prompt with inline syntax on every line; the caret is at its end.
        string text =
            string.Concat(Enumerable.Range(0, 30).Select(i => $"Line {i} with **bold** and `code`.\n")) + "Question: ";
        host.SetPrompt(text);
        TextRun above = TextRun(host, "Line 0 with");
        TextRun typedIn = TextRun(host, "Question");

        host.Window.KeyTextInput("x");
        HeadlessTestHelpers.Render(2);

        Assert.That(host.Prompt.Text, Does.EndWith("Question: x"));
        Assert.That(TextRun(host, "Line 0 with"), Is.SameAs(above), "the lines above keep the runs shaped for them");
        Assert.That(TextRun(host, "Question"), Is.Not.SameAs(typedIn), "the line typed in is shaped again");
    }

    [AvaloniaTest]
    public async Task Typing_in_plain_text_shapes_again_only_the_line_typed_in()
    {
        await using var host = await Host.ShowAsync();
        // Lines without syntax are one stretch of text in one style, which typing at its end makes longer.
        string text =
            string.Concat(Enumerable.Range(0, 30).Select(i => $"Plain line {i} of a pasted log\n")) + "Question: ";
        host.SetPrompt(text);
        TextRun above = TextRun(host, "Plain line 0 ");
        TextRun typedIn = TextRun(host, "Question");

        host.Window.KeyTextInput("x");
        HeadlessTestHelpers.Render(2);

        Assert.That(host.Prompt.Text, Does.EndWith("Question: x"));
        Assert.That(TextRun(host, "Plain line 0 "), Is.SameAs(above), "the lines above keep the runs shaped for them");
        Assert.That(TextRun(host, "Question"), Is.Not.SameAs(typedIn), "the line typed in is shaped again");
    }

    [AvaloniaTest]
    public async Task Closing_a_fence_turns_the_lines_above_it_into_code()
    {
        await using var host = await Host.ShowAsync();
        host.SetPrompt("Intro\n\n```\nlet first = 1;\n");
        Assert.That(
            TextRun(host, "let first").Properties!.Typeface.GlyphTypeface.Metrics.IsFixedPitch,
            Is.False,
            "a fence that is not closed yet shows its lines as typed"
        );

        host.Window.KeyTextInput("```");
        HeadlessTestHelpers.Render(2);

        Assert.That(
            TextRun(host, "let first").Properties!.Typeface.GlyphTypeface.Metrics.IsFixedPitch,
            Is.True,
            "a line above the edit is laid out again when its style changes"
        );
    }

    [AvaloniaTest]
    public async Task A_tenth_item_widens_the_number_column_above_it()
    {
        await using var host = await Host.ShowAsync();
        host.SetPrompt(string.Concat(Enumerable.Range(1, 9).Select(i => $"{i}. item {i}\n")));
        double before = host.Runs().OfType<AgentComposerNumberRun>().First().Size.Width;

        host.Window.KeyTextInput("10. item 10");
        HeadlessTestHelpers.Render(2);

        Assert.That(host.Runs().OfType<AgentComposerNumberRun>(), Has.Exactly(10).Items);
        Assert.That(
            host.Runs().OfType<AgentComposerNumberRun>().First().Size.Width,
            Is.GreaterThan(before),
            "the first item's number takes the list's wider column"
        );
    }

    [AvaloniaTest]
    public async Task Selected_text_takes_the_selection_color_until_the_selection_collapses()
    {
        await using var host = await Host.ShowAsync();
        const string text = "Select this word please";
        host.SetPrompt(text);
        IBrush? selection = host.Presenter.SelectionForegroundBrush;
        Assert.That(selection, Is.Not.Null, "the composer draws selected text in its own color");

        int start = text.IndexOf("word", StringComparison.Ordinal);
        host.Prompt.SelectionStart = start;
        host.Prompt.SelectionEnd = start + "word".Length;
        HeadlessTestHelpers.Render(2);
        Assert.That(TextRun(host, "word").Properties!.ForegroundBrush, Is.SameAs(selection));
        Assert.That(TextRun(host, "please").Properties!.ForegroundBrush, Is.Not.SameAs(selection));

        host.MoveCaret(start);
        Assert.That(
            TextRun(host, "word").Properties!.ForegroundBrush,
            Is.Not.SameAs(selection),
            "the text takes its own color back"
        );
    }

    [AvaloniaTest]
    public async Task Typing_markdown_keeps_the_prompt_raw_and_command_enter_sends_it()
    {
        await using var host = await Host.ShowAsync();
        host.Composer.FocusPrompt();
        HeadlessTestHelpers.Render(2);
        host.Window.KeyTextInput("Set **2 seconds** on `FadeIn` ");
        HeadlessTestHelpers.Render(2);

        Assert.That(host.Model.Prompt, Is.EqualTo("Set **2 seconds** on `FadeIn` "));
        Assert.That(TextRun(host, "2 seconds").Properties!.Typeface.Weight, Is.EqualTo(FontWeight.Bold));
        Assert.That(host.ShownSyntax(), Is.Empty, "the syntax hides once the caret has moved past it");

        // KeyGestureHelper reads the platform hotkey configuration, which headless reports as Control.
        host.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Control);
        await HeadlessTestHelpers.WaitUntilAsync(() => host.Workspace.Submissions.Count == 1);
        Assert.That(
            host.Workspace.Submissions[0].Prompt,
            Is.EqualTo("Set **2 seconds** on `FadeIn`"),
            "the raw Markdown is sent, trimmed as every prompt is"
        );
    }

    [AvaloniaTest]
    public async Task The_sent_prompt_renders_as_markdown_in_its_bubble()
    {
        await using var host = await Host.ShowAsync();
        const string prompt = "# Release notes\nKeep **the title** and `FadeIn`.\n- one\n- two";
        host.Model.Prompt = prompt;
        await host.Model.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => host.Model.Timeline.OfType<AgentUserItem>().Any());
        AgentMarkdownRenderer bubble = await host.WaitForRendererAsync<AgentUserItem>();

        MarkdownTextBlock[] blocks = bubble
            .GetVisualDescendants()
            .OfType<MarkdownTextBlock>()
            .Where(block => block.IsEffectivelyVisible)
            .ToArray();
        string shown = string.Join("\n", blocks.Select(block => block.Inlines?.Text));
        Assert.That(shown, Does.Contain("Release notes").And.Contain("the title").And.Contain("FadeIn"));
        Assert.That(shown, Does.Not.Contain("**").And.Not.Contain("# "), "the bubble shows the prompt formatted");
        Assert.That(
            blocks.SelectMany(block => block.Inlines!.OfType<Span>()).Any(span => span.Classes.Contains("Bold")),
            Is.True
        );
        Assert.That(
            host.Model.Timeline.OfType<AgentUserItem>().Single().Text,
            Is.EqualTo(prompt),
            "copying keeps the raw prompt"
        );
        HeadlessCapture.SaveIfRequested(host.View, "agent-composer-markdown", "sent-bubble");
    }

    [AvaloniaTest]
    public async Task A_short_sent_prompt_keeps_a_bubble_as_narrow_as_its_text()
    {
        await using var host = await Host.ShowAsync();
        host.Model.Prompt = "Hi **there**";
        await host.Model.SendAsync();
        AgentMarkdownRenderer markdown = await host.WaitForRendererAsync<AgentUserItem>();
        Border bubble = markdown.GetVisualAncestors().OfType<Border>().First(border => border.Name == "SentUserBubble");

        Assert.That(
            bubble.Bounds.Width,
            Is.LessThan(host.View.Bounds.Width / 2),
            "the bubble hugs a short prompt and stays on the right"
        );
        Assert.That(
            bubble.TranslatePoint(new Point(bubble.Bounds.Width, 0), host.View)!.Value.X,
            Is.GreaterThan(host.View.Bounds.Width - 40)
        );
        HeadlessCapture.SaveIfRequested(host.View, "agent-composer-markdown", "sent-bubble-short");
    }

    [AvaloniaTest]
    public async Task Code_looks_the_same_in_the_composer_and_in_the_sent_bubble()
    {
        foreach (ThemeVariant variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
        {
            await using var host = await Host.ShowAsync(variant);
            const string prompt = "```csharp\nvar total = 1;\n```";
            host.SetPrompt(prompt, focus: false);
            TextRun composerKeyword = TextRun(host, "var");
            Assert.That(
                composerKeyword.Properties!.Typeface.FontFamily,
                Is.EqualTo(AgentComposerTypography.CodeFontFamily)
            );

            await host.Model.SendAsync();
            AgentMarkdownRenderer bubble = await host.WaitForRendererAsync<AgentUserItem>();
            CodeBlock code = await WaitForAsync(() =>
                bubble.GetVisualDescendants().OfType<CodeBlock>().FirstOrDefault()
            );
            Assert.That(
                code.FontFamily,
                Is.EqualTo(AgentComposerTypography.CodeFontFamily),
                $"{variant}: same fixed-pitch font"
            );
            Assert.That(
                code.ColorTheme,
                Is.EqualTo(AgentComposerCodeHighlighter.ThemeFor(variant)),
                $"{variant}: same colors"
            );

            Run timelineKeyword = await WaitForAsync(() =>
                code
                    .Inlines.SelectMany(inline =>
                        inline is Span span ? span.Inlines.OfType<Run>()
                        : inline is Run run ? [run]
                        : []
                    )
                    .FirstOrDefault(run => run.Text == "var" && run.Foreground is not null)
            );
            Assert.That(
                ((ISolidColorBrush)composerKeyword.Properties.ForegroundBrush!).Color,
                Is.EqualTo(((ISolidColorBrush)timelineKeyword.Foreground!).Color),
                $"{variant}: the keyword has one color"
            );

            // The inlines are there whether or not anything presents them: the block has to lay its code out.
            HeadlessTestHelpers.Render();
            MarkdownTextBlock shown = code.CodeTextBlock;
            var frame = (Control)code.GetVisualChildren().Single();
            Assert.That(
                shown.GetVisualAncestors(),
                Does.Contain(frame),
                $"{variant}: the code is in the block's frame"
            );
            Assert.That(shown.Bounds.Height, Is.GreaterThan(0), $"{variant}: the code is laid out");
            Assert.That(
                new Rect(frame.Bounds.Size).Contains(
                    new Rect(shown.TranslatePoint(default, frame)!.Value, shown.Bounds.Size)
                ),
                Is.True,
                $"{variant}: the frame holds the code"
            );
            var sent = shown
                .FindAncestorOfType<AgentMarkdownRenderer>()!
                .GetVisualAncestors()
                .OfType<Border>()
                .First(border => border.Name == "SentUserBubble");
            Assert.That(
                new Rect(sent.Bounds.Size).Contains(
                    new Rect(shown.TranslatePoint(default, sent)!.Value, shown.Bounds.Size)
                ),
                Is.True,
                $"{variant}: the code is in the bubble"
            );
            Assert.That(
                shown.FontFamily,
                Is.EqualTo(AgentComposerTypography.CodeFontFamily),
                $"{variant}: fixed pitch"
            );
            Assert.That(shown.LineHeight, Is.EqualTo(18), $"{variant}: the composer's code lines");
        }
    }

    [AvaloniaTest]
    public async Task Wrapped_list_and_quote_lines_hang_under_their_text()
    {
        await using var host = await Host.ShowAsync();
        const string text =
            "- first item that is long enough to wrap onto another visual line in the composer\n"
            + "> quoted text that is long enough to wrap onto another visual line in the composer too";
        host.SetPrompt(text, focus: false);

        TextLayout layout = host.Presenter.TextLayout;
        foreach (
            int content in new[]
            {
                text.IndexOf("first", StringComparison.Ordinal),
                text.IndexOf("quoted", StringComparison.Ordinal),
            }
        )
        {
            int first = layout.GetLineIndexFromCharacterIndex(content, false);
            TextLine line = layout.TextLines[first];
            TextLine wrapped = layout.TextLines[first + 1];
            double contentX = line.GetDistanceFromCharacterHit(new CharacterHit(content));
            Assert.That(wrapped.FirstTextSourceIndex, Is.GreaterThan(content), "the line wraps");
            Assert.That(
                wrapped.Start,
                Is.EqualTo(contentX).Within(0.5),
                "the wrapped line starts under the text, not the marker"
            );
        }

        HeadlessCapture.SaveIfRequested(host.View, "agent-composer-markdown", "hanging-lines");
    }

    [AvaloniaTest]
    public async Task The_empty_composer_keeps_its_placeholder()
    {
        await using var host = await Host.ShowAsync();
        TextBlock placeholder = host
            .Prompt.GetVisualDescendants()
            .OfType<TextBlock>()
            .Single(text => text.Name == "PART_Placeholder");
        Assert.That(placeholder.IsEffectivelyVisible, Is.True);
        Assert.That(placeholder.Text, Is.EqualTo(host.Model.PromptPlaceholder));
        Assert.That(host.Presenter.Display, Is.Null);
    }

    [AvaloniaTest]
    public async Task Rich_prompts_render_in_both_themes()
    {
        foreach (ThemeVariant variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
        {
            await using var host = await Host.ShowAsync(variant);
            host.SetPrompt(RichPrompt, focus: false);
            Assert.That(host.Display.Hidden, Is.Not.Empty);
            HeadlessCapture.SaveIfRequested(host.View, "agent-composer-markdown", $"rich-{variant}");

            host.SetPrompt(RichPrompt, caret: RichPrompt.IndexOf("the title", StringComparison.Ordinal) + 3);
            Assert.That(host.ShownSyntax(), Is.EqualTo(new[] { "**", "**" }));
            HeadlessCapture.SaveIfRequested(host.View, "agent-composer-markdown", $"rich-caret-in-bold-{variant}");
        }
    }

    [AvaloniaTest]
    public async Task The_prompt_shows_the_text_cursor_and_the_rest_of_the_composer_does_not()
    {
        await using var host = await Host.ShowAsync();
        host.SetPrompt("Hello", focus: true);
        HeadlessTestHelpers.Render(3);

        Point overText = host.WindowPointOf(2);
        host.Window.MouseMove(overText);
        HeadlessTestHelpers.Render(2);
        Assert.That(CursorAt(host.Window, overText), Is.EqualTo("Ibeam"), "over the text");

        Point rightOfText = host
            .Prompt.TranslatePoint(new Point(host.Prompt.Bounds.Width - 10, 16), host.Window)!
            .Value;
        host.Window.MouseMove(rightOfText);
        HeadlessTestHelpers.Render(2);
        Assert.That(CursorAt(host.Window, rightOfText), Is.EqualTo("Ibeam"), "over the empty room of the prompt");

        Point toolbar = HeadlessTestHelpers.Center(host.Composer.FindControl<Button>("AddButton")!, host.Window);
        host.Window.MouseMove(toolbar);
        HeadlessTestHelpers.Render(2);
        Assert.That(CursorAt(host.Window, toolbar), Is.Null.Or.EqualTo("Arrow"), "a composer button keeps the arrow");
    }

    // The cursor a point shows: the first one set on it or above it.
    private static string? CursorAt(Window window, Point point) =>
        (window.InputHitTest(point) as Visual)
            ?.GetSelfAndVisualAncestors()
            .OfType<InputElement>()
            .Select(element => element.Cursor)
            .FirstOrDefault(cursor => cursor is not null)
            ?.ToString();

    // The bullet or number a marker draws, the text block of its template.
    private static TextBlock Glyphs(MarkdownListMarker marker) =>
        marker.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Name == "PART_Marker");

    // A marker's bullet or number is drawn on the baseline of its item's first line.
    private static void AssertOnItsItemsBaseline(MarkdownListMarker marker, Visual relativeTo)
    {
        var grid = (Panel)marker.GetVisualParent()!;
        Control content = grid.Children.Single(child =>
            Grid.GetRow(child) == Grid.GetRow(marker) && Grid.GetColumn(child) == 1
        );
        MarkdownTextBlock text = content.GetVisualDescendants().OfType<MarkdownTextBlock>().First();
        TextBlock glyph = Glyphs(marker);
        double Baseline(TextBlock block) =>
            block
                .TranslatePoint(new Point(0, block.Padding.Top + block.TextLayout.TextLines[0].Baseline), relativeTo)!
                .Value.Y;
        Assert.That(
            Baseline(glyph),
            Is.EqualTo(Baseline(text)).Within(0.5),
            $"'{glyph.Text}' sits on its item's baseline"
        );
    }

    // A window with the Agent tab's Markdown styles, added before the renderer, which takes its theme from them
    // as it joins the window.
    private static Window MarkdownWindow(AgentMarkdownRenderer renderer)
    {
        var window = new Window { Width = 390, Height = 300 };
        window.Styles.Add(
            new StyleInclude((Uri?)null)
            {
                Source = new Uri("avares://Beutl.Editor.Components/AgentTab/Views/AgentMarkdownStyles.axaml"),
            }
        );
        window.Content = renderer;
        return window;
    }

    private static TextRun TextRun(Host host, string text)
    {
        // Shaped runs hold the drawn text; the composer's own runs stand in for hidden syntax.
        TextRun? run = host.Runs()
            .OfType<ShapedTextRun>()
            .FirstOrDefault(shaped => shaped.Text.Span.IndexOf(text.AsSpan()) >= 0);
        Assert.That(run, Is.Not.Null, $"a run shows '{text}'");
        return run!;
    }

    private static async Task<T> WaitForAsync<T>(Func<T?> find)
        where T : class
    {
        T? found = null;
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return (found = find()) is not null;
        });
        return found!;
    }

    private sealed class Host : IAsyncDisposable
    {
        private Host(
            AgentTabTestWorkspace workspace,
            AgentTabViewModel model,
            AgentTabView view,
            Window window,
            AgentComposerView composer,
            AgentComposerPromptBox prompt
        )
        {
            Workspace = workspace;
            Model = model;
            View = view;
            Window = window;
            Composer = composer;
            Prompt = prompt;
        }

        public AgentTabTestWorkspace Workspace { get; }

        public AgentTabViewModel Model { get; }

        public AgentTabView View { get; }

        public Window Window { get; }

        public AgentComposerView Composer { get; }

        public AgentComposerPromptBox Prompt { get; }

        public AgentComposerTextPresenter Presenter => Prompt.MarkdownPresenter!;

        public AgentComposerDisplay Display =>
            Presenter.Display ?? throw new AssertionException("the prompt shows nothing");

        public static async Task<Host> ShowAsync(ThemeVariant? variant = null)
        {
            var workspace = new AgentTabTestWorkspace();
            AgentTabViewModel model = workspace.CreateWorkspace(workspace.Editor);
            await model.InitializeAsync();
            var view = new AgentTabView { DataContext = model };
            Window window = AgentTabViewTests.CreateDockWindow(view, variant ?? ThemeVariant.Dark, 390, 900);
            window.Show();
            HeadlessTestHelpers.Render(4);
            AgentComposerView composer = view.GetVisualDescendants().OfType<AgentComposerView>().Single();
            AgentComposerPromptBox prompt = composer.FindControl<AgentComposerPromptBox>("PromptBox")!;
            prompt.MaxHeight = 640;
            HeadlessTestHelpers.Render(2);
            return new Host(workspace, model, view, window, composer, prompt);
        }

        public void SetPrompt(string text, int? caret = null, bool focus = true)
        {
            Model.Prompt = text;
            HeadlessTestHelpers.Render(2);
            if (focus)
            {
                Composer.FocusPrompt();
                MoveCaret(caret ?? text.Length);
            }

            HeadlessTestHelpers.Render(3);
        }

        public void MoveCaret(int caret)
        {
            Prompt.SelectionStart = caret;
            Prompt.SelectionEnd = caret;
            Prompt.CaretIndex = caret;
            HeadlessTestHelpers.Render(2);
        }

        public IReadOnlyList<TextRun> Runs() =>
            Presenter.TextLayout.TextLines.SelectMany(line => line.TextRuns).ToArray();

        public string[] ShownSyntax()
        {
            AgentComposerDisplay display = Display;
            return display
                .Document.Markers.Where((_, index) => display.Revealed[index])
                .Select(marker => display.Document.Text[marker.Start..marker.End])
                .ToArray();
        }

        public bool CaretIsInsideHiddenSyntax()
        {
            int caret = Prompt.CaretIndex;
            return Display.Hidden.Any(hidden => caret > hidden.Marker.Start && caret < hidden.Marker.End);
        }

        public Point CaretPoint()
        {
            Rect caret = Presenter.TextLayout.HitTestTextPosition(Display.ToDisplay(Prompt.CaretIndex));
            return caret.Position;
        }

        // The middle of the left edge of a character, in window coordinates.
        public Point WindowPointOf(int index)
        {
            Rect character = Presenter.TextLayout.HitTestTextPosition(Display.ToDisplay(index));
            return WindowPoint(new Point(character.X + 1, character.Y + character.Height / 2));
        }

        public Point WindowPoint(Point presenterPoint) => Presenter.TranslatePoint(presenterPoint, Window)!.Value;

        // A hit test answers only from a rendered frame; tick until the point reaches the prompt.
        public void WaitForHitTest(Point point)
        {
            for (int tick = 0; tick < 20; tick++)
            {
                if (Window.InputHitTest(point) is Visual hit && (hit == Prompt || Prompt.IsVisualAncestorOf(hit)))
                    return;
                HeadlessTestHelpers.Render();
            }

            Assert.Fail($"{point} does not reach the prompt");
        }

        public async Task<AgentMarkdownRenderer> WaitForRendererAsync<TItem>()
        {
            AgentMarkdownRenderer? renderer = null;
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                renderer = View.GetVisualDescendants()
                    .OfType<AgentMarkdownRenderer>()
                    .FirstOrDefault(markdown => markdown.DataContext is TItem && markdown.DocumentUpdate is not null);
                return renderer is not null;
            });
            HeadlessTestHelpers.Render(3);
            return renderer!;
        }

        public async ValueTask DisposeAsync()
        {
            Window.Close();
            HeadlessTestHelpers.Settle();
            Model.Dispose();
            await Workspace.DisposeAsync();
        }
    }
}
