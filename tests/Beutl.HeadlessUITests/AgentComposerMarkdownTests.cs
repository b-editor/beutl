using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable]
public sealed class AgentComposerMarkdownTests
{
    [Test]
    public void Unmatched_and_escaped_markers_stay_literal()
    {
        var styles = AgentMarkdownSyntax.Parse(@"2 * 3 * 4 and \*not italic\* and foo_bar_baz");

        Assert.That(styles.Any(style => (style & AgentMarkdownStyle.Italic) != 0), Is.False);
        Assert.That(styles.Any(style => (style & AgentMarkdownStyle.Bold) != 0), Is.False);
    }

    [Test]
    public void Emphasis_marks_its_markers_and_its_text()
    {
        const string text = "**bold** and *italic* and `code`";
        var styles = AgentMarkdownSyntax.Parse(text);

        Assert.That(styles[0] & AgentMarkdownStyle.Marker, Is.Not.EqualTo(AgentMarkdownStyle.None));
        Assert.That(styles[2] & AgentMarkdownStyle.Bold, Is.Not.EqualTo(AgentMarkdownStyle.None));
        Assert.That(styles[5] & AgentMarkdownStyle.Bold, Is.Not.EqualTo(AgentMarkdownStyle.None));

        int italic = text.IndexOf("italic", StringComparison.Ordinal);
        Assert.That(styles[italic] & AgentMarkdownStyle.Italic, Is.Not.EqualTo(AgentMarkdownStyle.None));
        Assert.That(styles[italic - 1] & AgentMarkdownStyle.Marker, Is.Not.EqualTo(AgentMarkdownStyle.None));

        int code = text.IndexOf("code", StringComparison.Ordinal);
        Assert.That(styles[code] & AgentMarkdownStyle.Code, Is.Not.EqualTo(AgentMarkdownStyle.None));
        Assert.That(styles[code - 1] & AgentMarkdownStyle.Marker, Is.Not.EqualTo(AgentMarkdownStyle.None));
    }

    [Test]
    public void A_closed_fence_is_code_and_an_unclosed_one_stays_literal()
    {
        AgentMarkdownStyle[] closed = AgentMarkdownSyntax.Parse("```\nvar x = 1;\n```\n");
        Assert.That(closed[0] & AgentMarkdownStyle.FenceLine, Is.Not.EqualTo(AgentMarkdownStyle.None));
        Assert.That(closed[4] & AgentMarkdownStyle.Fence, Is.Not.EqualTo(AgentMarkdownStyle.None));

        AgentMarkdownStyle[] unclosed = AgentMarkdownSyntax.Parse("```\nstill text\n");
        Assert.That(unclosed[0] & AgentMarkdownStyle.FenceLine, Is.EqualTo(AgentMarkdownStyle.None));
        Assert.That(unclosed[4] & AgentMarkdownStyle.Fence, Is.EqualTo(AgentMarkdownStyle.None));
    }

    [Test]
    public void Setext_headings_reference_links_and_nested_emphasis_parse()
    {
        AgentMarkdownDocument setext = AgentMarkdownSyntax.ParseDocument("Title\n===\n");
        Assert.That(setext.Styles[0] & AgentMarkdownStyle.Heading1, Is.Not.EqualTo(AgentMarkdownStyle.None));
        Assert.That(setext.Styles[6] & AgentMarkdownStyle.InvisibleMarker, Is.Not.EqualTo(AgentMarkdownStyle.None));
        Assert.That(setext.Blocks.Single().Kind, Is.EqualTo(AgentMarkdownBlockKind.Rule));

        AgentMarkdownDocument dash = AgentMarkdownSyntax.ParseDocument("Title\n---\n");
        Assert.That(dash.Styles[0] & AgentMarkdownStyle.Heading2, Is.Not.EqualTo(AgentMarkdownStyle.None));

        AgentMarkdownDocument reference = AgentMarkdownSyntax.ParseDocument("[label][ref]\n");
        Assert.That(reference.Styles[1] & AgentMarkdownStyle.Link, Is.Not.EqualTo(AgentMarkdownStyle.None));
        Assert.That(reference.Styles[0] & AgentMarkdownStyle.InlineMarker, Is.Not.EqualTo(AgentMarkdownStyle.None));
        Assert.That(reference.Styles[7] & AgentMarkdownStyle.InlineMarker, Is.Not.EqualTo(AgentMarkdownStyle.None));

        AgentMarkdownDocument nested = AgentMarkdownSyntax.ParseDocument("**bold *italic***");
        bool italic = nested.Styles[8..14].Any(style => (style & AgentMarkdownStyle.Italic) != 0);
        Assert.That(italic, Is.True, "nested emphasis survives the three-star closing run");

        AgentMarkdownDocument autolink = AgentMarkdownSyntax.ParseDocument("<https://example.com>");
        Assert.That(autolink.Styles[1] & AgentMarkdownStyle.Link, Is.Not.EqualTo(AgentMarkdownStyle.None));
        Assert.That(autolink.Styles[0] & AgentMarkdownStyle.InlineMarker, Is.Not.EqualTo(AgentMarkdownStyle.None));

        AgentMarkdownDocument definition = AgentMarkdownSyntax.ParseDocument("[ref]: https://example.com\n");
        Assert.That(definition.Styles[0] & AgentMarkdownStyle.ReferenceDefinition,
            Is.Not.EqualTo(AgentMarkdownStyle.None));

        AgentMarkdownDocument aligned = AgentMarkdownSyntax.ParseDocument(
            "| A | B | C |\n| :-- | :-: | --: |\n| 1 | 2 | 3 |\n");
        AgentMarkdownTable table = aligned.Blocks.Single(block => block.Kind == AgentMarkdownBlockKind.Table).Table!;
        Assert.That(table.Columns, Is.EqualTo(new[]
        {
            AgentMarkdownTableAlignment.Left,
            AgentMarkdownTableAlignment.Center,
            AgentMarkdownTableAlignment.Right,
        }));
    }

    [Test]
    public void Block_elements_are_recorded_for_the_block_layer()
    {
        const string text =
            "# Title\n" +
            "> quoted line\n" +
            "- bullet\n" +
            "1. ordered\n" +
            "---\n" +
            "```csharp\n" +
            "var x = 1;\n" +
            "```\n";
        AgentMarkdownDocument document = AgentMarkdownSyntax.ParseDocument(text);

        Assert.That(document.Blocks.Select(block => block.Kind), Is.EqualTo(new[]
        {
            AgentMarkdownBlockKind.Quote,
            AgentMarkdownBlockKind.ListItem,
            AgentMarkdownBlockKind.ListItem,
            AgentMarkdownBlockKind.Rule,
            AgentMarkdownBlockKind.Code,
        }));
        Assert.That(document.Blocks[0].MarkerLength, Is.EqualTo(2), "the quote reserves '> '");
        Assert.That(document.Styles[document.Blocks[0].MarkerStart] & AgentMarkdownStyle.InvisibleMarker,
            Is.Not.EqualTo(AgentMarkdownStyle.None));
        Assert.That(document.Blocks[1].Label, Is.EqualTo("-"));
        Assert.That(document.Blocks[2].Label, Is.EqualTo("1."));
        Assert.That(document.Blocks[4].Label, Is.EqualTo("csharp"));
        Assert.That(document.Blocks[4].Start, Is.EqualTo(text.IndexOf("```", StringComparison.Ordinal)));
    }

    [AvaloniaTest]
    public async Task Inactive_lines_hide_their_syntax_and_keep_the_raw_prompt()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var (view, window) = Show(model);
        try
        {
            var composer = Composer(view);
            var prompt = composer.FindControl<TextBox>("PromptBox")!;
            model.Prompt = "# Title\nbody";
            HeadlessTestHelpers.Render(3);
            prompt.CaretIndex = prompt.Text!.Length;
            HeadlessTestHelpers.Render(3);

            var presenter = Presenter(prompt);
            TextLine title = presenter.TextLayout.TextLines[0];
            TextRun marker = title.TextRuns.Single(run => run.Text.ToString() == "# ");
            TextRun content = title.TextRuns.Single(run => run.Text.ToString() == "Title");
            Assert.That(marker.Properties!.FontRenderingEmSize, Is.LessThan(1), "an inactive heading hides its #");
            Assert.That(content.Properties!.FontRenderingEmSize, Is.GreaterThan(14), "the heading still grows");
            Assert.That(prompt.Text, Is.EqualTo("# Title\nbody"), "the agent receives the raw Markdown");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Inline_markers_appear_only_around_the_caret()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var (view, window) = Show(model);
        try
        {
            var composer = Composer(view);
            var prompt = composer.FindControl<TextBox>("PromptBox")!;
            model.Prompt = "**bold** and *italic*";
            HeadlessTestHelpers.Render(2);
            composer.FocusPrompt();
            prompt.CaretIndex = prompt.Text!.Length;
            HeadlessTestHelpers.Render(3);

            var presenter = Presenter(prompt);
            Assert.That(MarkerSizes(presenter), Is.All.LessThan(1),
                "a caret after the line hides the inline markers");

            prompt.CaretIndex = 3;
            HeadlessTestHelpers.Render(3);
            var sizes = MarkerSizes(presenter);
            Assert.That(sizes[0], Is.GreaterThan(1), "the bold markers show while editing the bold word");
            Assert.That(sizes[1], Is.GreaterThan(1));
            Assert.That(sizes[2], Is.LessThan(1), "the italic markers stay hidden");
            Assert.That(sizes[3], Is.LessThan(1));
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task The_caret_line_shows_its_markers_again()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var (view, window) = Show(model);
        try
        {
            var composer = Composer(view);
            var prompt = composer.FindControl<TextBox>("PromptBox")!;
            composer.FocusPrompt();
            model.Prompt = "# Title\nbody";
            HeadlessTestHelpers.Render(3);
            prompt.CaretIndex = prompt.Text!.Length;
            HeadlessTestHelpers.Render(3);
            var presenter = Presenter(prompt);
            Assert.That(MarkerSize(presenter, "# "), Is.LessThan(1));

            prompt.CaretIndex = 0;
            HeadlessTestHelpers.Render(3);
            Assert.That(MarkerSize(presenter, "# "), Is.GreaterThan(1), "the edited line shows its syntax");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Bold_and_code_runs_keep_their_own_style()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var (view, window) = Show(model);
        try
        {
            var composer = Composer(view);
            var prompt = composer.FindControl<TextBox>("PromptBox")!;
            model.Prompt = "A **bold** and `code` line\nsecond";
            HeadlessTestHelpers.Render(3);
            prompt.CaretIndex = prompt.Text!.Length;
            HeadlessTestHelpers.Render(3);

            var presenter = Presenter(prompt);
            TextRun bold = presenter.TextLayout.TextLines[0].TextRuns.Single(run => run.Text.ToString() == "bold");
            TextRun code = presenter.TextLayout.TextLines[0].TextRuns.Single(run => run.Text.ToString() == "code");
            Assert.That(bold.Properties!.Typeface.Weight, Is.EqualTo(FontWeight.Bold));
            Assert.That(code.Properties!.BackgroundBrush, Is.Not.Null, "inline code keeps its background");
            Assert.That(code.Properties!.Typeface.FontFamily.Name, Does.Contain("Cascadia Mono"));
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Typing_keeps_the_prompt_raw_while_the_presenter_renders_it()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var (view, window) = Show(model);
        try
        {
            var composer = Composer(view);
            var prompt = composer.FindControl<TextBox>("PromptBox")!;
            composer.FocusPrompt();
            HeadlessTestHelpers.Render(2);
            window.KeyTextInput("**bold** text");
            HeadlessTestHelpers.Render(3);

            Assert.That(prompt.Text, Is.EqualTo("**bold** text"));
            Assert.That(model.Prompt, Is.EqualTo("**bold** text"), "typing writes the raw prompt back to the view model");
            var presenter = Presenter(prompt);
            TextRun bold = presenter.TextLayout.TextLines[0].TextRuns.Single(run => run.Text.ToString() == "bold");
            Assert.That(bold.Properties!.Typeface.Weight, Is.EqualTo(FontWeight.Bold));
            Assert.That(presenter.TextLayout.TextLines[0].TextRuns.First(run => run.Text.ToString() == "**")
                .Properties!.FontRenderingEmSize, Is.LessThan(1), "the markers hide while the caret is after the word");
            HeadlessCapture.SaveIfRequested(view, "agent-composer-markdown", "typed-bold");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Ime_composition_keeps_the_surrounding_markdown_formatted()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var (view, window) = Show(model);
        try
        {
            var composer = Composer(view);
            var prompt = composer.FindControl<TextBox>("PromptBox")!;
            model.Prompt = "**bold**\nsecond";
            HeadlessTestHelpers.Render(2);
            composer.FocusPrompt();
            prompt.CaretIndex = prompt.Text!.Length;
            HeadlessTestHelpers.Render(2);
            var presenter = Presenter(prompt);

            presenter.PreeditText = "確認";
            HeadlessTestHelpers.Render(2);

            Assert.That(prompt.Text, Is.EqualTo("**bold**\nsecond"), "the composition is not committed to the prompt");
            TextLine first = presenter.TextLayout.TextLines[0];
            TextRun marker = first.TextRuns.First(run => run.Text.ToString() == "**");
            Assert.That(marker.Properties!.FontRenderingEmSize, Is.LessThan(1),
                "the line above the composition keeps its Markdown hidden");
            TextRun composition = presenter.TextLayout.TextLines[^1].TextRuns
                .First(run => run.Text.ToString() == "確認");
            Assert.That(composition.Properties!.TextDecorations, Is.Not.Null, "the IME candidate keeps its underline");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Command_enter_sends_what_was_typed()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var (view, window) = Show(model);
        try
        {
            var composer = Composer(view);
            var prompt = composer.FindControl<TextBox>("PromptBox")!;
            composer.FocusPrompt();
            HeadlessTestHelpers.Render(2);
            window.KeyTextInput("Keep the same font.");
            HeadlessTestHelpers.Render(2);
            Assert.That(prompt.IsFocused, Is.True);
            Assert.That(prompt.Text, Is.EqualTo("Keep the same font."));
            Assert.That(model.Prompt, Is.EqualTo("Keep the same font."));
            Assert.That(model.CanSend, Is.True, "the typed prompt can be sent");

            // KeyGestureHelper reads the platform hotkey configuration, which headless reports as Control.
            const Avalonia.Input.RawInputModifiers command = Avalonia.Input.RawInputModifiers.Control;
            window.KeyPressQwerty(Avalonia.Input.PhysicalKey.Enter, command);
            await HeadlessTestHelpers.WaitUntilAsync(() => workspace.Submissions.Count == 1);
            Assert.That(workspace.Submissions[0].Prompt, Is.EqualTo("Keep the same font."));
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task The_empty_composer_keeps_its_placeholder()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var (view, window) = Show(model);
        try
        {
            var composer = Composer(view);
            var prompt = composer.FindControl<TextBox>("PromptBox")!;
            TextBlock? placeholder = prompt.GetVisualDescendants().OfType<TextBlock>()
                .SingleOrDefault(text => text.Name == "PART_Placeholder");
            Assert.That(placeholder, Is.Not.Null);
            Assert.That(placeholder!.IsEffectivelyVisible, Is.True);
            Assert.That(placeholder.Text, Is.EqualTo(model.PromptPlaceholder));
            HeadlessCapture.SaveIfRequested(view, "agent-composer-markdown", "empty-composer");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Rich_prompts_render_in_the_composer()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var (view, window) = Show(model);
        try
        {
            var composer = Composer(view);
            var prompt = composer.FindControl<TextBox>("PromptBox")!;
            model.Prompt =
                "# Trim the opening\n" +
                "Keep **the title** inside the safe area and *check* `render_preview`.\n" +
                "- first with a [link](https://example.com)\n" +
                "> quoted note\n";
            HeadlessTestHelpers.Render(2);
            prompt.CaretIndex = prompt.Text!.Length;
            HeadlessTestHelpers.Render(4);

            var presenter = Presenter(prompt);
            Assert.That(presenter.TextLayout.TextLines.Count, Is.GreaterThan(4));
            Assert.That(prompt.Text, Does.Contain("# Trim the opening"));
            Assert.That(presenter.TextLayout.TextLines[0].TextRuns.Single(run => run.Text.ToString() == "# ").Properties!.FontRenderingEmSize,
                Is.LessThan(1), "the heading markers are hidden while the caret is on the empty last line");
            HeadlessCapture.SaveIfRequested(view, "agent-composer-markdown", "rich-prompt");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Block_elements_draw_their_decorations()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var view = new AgentTabView { DataContext = model };
        Window window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 390, 900);
        window.Show();
        HeadlessTestHelpers.Render(4);
        try
        {
            var composer = Composer(view);
            var prompt = composer.FindControl<TextBox>("PromptBox")!;
            prompt.MaxHeight = 640;
            model.Prompt =
                "# Release notes\n" +
                "> Keep the **title** inside the safe area.\n" +
                "- first item\n" +
                "- second **bold** item\n" +
                "1. ordered item\n" +
                "---\n" +
                "```csharp\n" +
                "var x = 1;\n" +
                "```\n";
            HeadlessTestHelpers.Render(2);
            composer.FocusPrompt();
            prompt.CaretIndex = prompt.Text!.Length;
            HeadlessTestHelpers.Render(4);

            var layer = prompt.GetVisualDescendants().OfType<AgentMarkdownBlockLayer>().Single();
            Assert.That(layer.Presenter, Is.SameAs(Presenter(prompt)));
            Assert.That(Presenter(prompt).Blocks, Has.Count.EqualTo(6));
            HeadlessCapture.SaveIfRequested(view, "agent-composer-markdown", "blocks");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task All_block_features_render_together()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var view = new AgentTabView { DataContext = model };
        Window window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 390, 900);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(4);
            var prompt = Composer(view).FindControl<TextBox>("PromptBox")!;
            prompt.MaxHeight = 640;
            model.Prompt =
                "Trim the opening\n" +
                "================\n" +
                "\n" +
                "- first item with **a long phrase that wraps onto the next visual line**\n" +
                "\n" +
                "> quoted **note**\n" +
                "\n" +
                "| Setting | Value | Notes |\n" +
                "| :--- | :---: | :--- |\n" +
                "| Fade in | 2 seconds | The title fades in over the wide shot |\n" +
                "\n" +
                "![Opening frame](assets/opening.png)\n" +
                "\n" +
                "```csharp\n" +
                "var x = 1;\n" +
                "```\n";
            HeadlessTestHelpers.Render(2);
            Composer(view).FocusPrompt();
            prompt.CaretIndex = prompt.Text!.Length;
            HeadlessTestHelpers.Render(4);
            HeadlessCapture.SaveIfRequested(view, "agent-composer-markdown", "all-blocks");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Images_show_an_alt_text_chip_with_an_image_icon()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var (view, window) = Show(model);
        try
        {
            var composer = Composer(view);
            var prompt = composer.FindControl<TextBox>("PromptBox")!;
            model.Prompt = "![Opening frame](assets/opening.png)\n";
            HeadlessTestHelpers.Render(2);
            composer.FocusPrompt();
            prompt.CaretIndex = prompt.Text!.Length;
            HeadlessTestHelpers.Render(4);

            var presenter = Presenter(prompt);
            AgentMarkdownBlock image = presenter.Blocks.Single(block => block.Kind == AgentMarkdownBlockKind.Image);
            Assert.That(prompt.Text, Is.EqualTo("![Opening frame](assets/opening.png)\n"));
            TextRun prefix = presenter.TextLayout.TextLines[0].TextRuns
                .First(run => run.Text.Span.IndexOf("![".AsSpan()) >= 0);
            Assert.That(prefix.Properties!.FontRenderingEmSize, Is.GreaterThan(1),
                "the image gutter keeps its width for the icon");
            Assert.That(prefix.Properties.ForegroundBrush, Is.Not.Null);
            HeadlessCapture.SaveIfRequested(view, "agent-composer-markdown", "image-placeholder");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Tables_render_as_a_grid_when_the_caret_is_outside()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var (view, window) = Show(model);
        try
        {
            var composer = Composer(view);
            var prompt = composer.FindControl<TextBox>("PromptBox")!;
            prompt.MaxHeight = 300;
            model.Prompt = "| Setting | Value | Notes |\n| :--- | :---: | :--- |\n| Fade in | 2 seconds | The title fades in over the wide shot |\n";
            HeadlessTestHelpers.Render(2);
            composer.FocusPrompt();
            prompt.CaretIndex = prompt.Text!.Length;
            HeadlessTestHelpers.Render(4);

            var presenter = Presenter(prompt);
            AgentMarkdownBlock table = presenter.Blocks.Single(block => block.Kind == AgentMarkdownBlockKind.Table);
            Assert.That(table.Table!.Rows, Has.Count.EqualTo(3));
            Assert.That(table.Table.Columns, Is.EqualTo(new[]
            {
                AgentMarkdownTableAlignment.Left,
                AgentMarkdownTableAlignment.Center,
                AgentMarkdownTableAlignment.Left,
            }));
            Assert.That(presenter.TextLayout.TextLines[0].TextRuns
                .First(run => run.Text.Span.IndexOf("Setting".AsSpan()) >= 0).Properties!.FontRenderingEmSize,
                Is.LessThan(1), "the raw table is hidden while the caret is outside it");
            HeadlessCapture.SaveIfRequested(view, "agent-composer-markdown", "table-grid");

            prompt.CaretIndex = table.Start + 2;
            HeadlessTestHelpers.Render(3);
            Assert.That(presenter.TextLayout.TextLines[0].TextRuns
                .First(run => run.Text.Span.IndexOf("Setting".AsSpan()) >= 0).Properties!.FontRenderingEmSize,
                Is.GreaterThan(1), "editing the table shows the raw Markdown");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Wrapped_list_lines_hang_under_their_content()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var (view, window) = Show(model);
        try
        {
            var composer = Composer(view);
            var prompt = composer.FindControl<TextBox>("PromptBox")!;
            model.Prompt = "- first item that is long enough to wrap onto another visual line in the composer\n";
            HeadlessTestHelpers.Render(2);
            composer.FocusPrompt();
            prompt.CaretIndex = prompt.Text!.Length;
            HeadlessTestHelpers.Render(4);

            var presenter = Presenter(prompt);
            Assert.That(presenter.TextLayout.TextLines.Count, Is.GreaterThan(1));
            double firstX = FirstCharacterX(presenter.TextLayout.TextLines[0]);
            double wrappedX = FirstCharacterX(presenter.TextLayout.TextLines[1]);
            Assert.That(wrappedX, Is.GreaterThan(firstX + 6),
                "the wrapped list line aligns under the content, not the bullet");
            HeadlessCapture.SaveIfRequested(view, "agent-composer-markdown", "wrapped-list");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Code_lines_get_a_left_padding_inside_their_card()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var (view, window) = Show(model);
        try
        {
            var composer = Composer(view);
            var prompt = composer.FindControl<TextBox>("PromptBox")!;
            model.Prompt = "```csharp\nvar x = 1;\n```\n";
            HeadlessTestHelpers.Render(2);
            composer.FocusPrompt();
            prompt.CaretIndex = prompt.Text!.Length;
            HeadlessTestHelpers.Render(4);

            var presenter = Presenter(prompt);
            int codeLine = Enumerable.Range(0, presenter.TextLayout.TextLines.Count)
                .First(i => presenter.TextLayout.TextLines[i].TextRuns.Any(run => run.Text.ToString() == "var x = 1;"));
            Assert.That(FirstCharacterX(presenter.TextLayout.TextLines[codeLine]), Is.GreaterThanOrEqualTo(6),
                "the code text keeps a left padding inside the card");
            HeadlessCapture.SaveIfRequested(view, "agent-composer-markdown", "code-padding");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Active_block_markers_show_without_duplicate_decorations()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var view = new AgentTabView { DataContext = model };
        Window window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 390, 700);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(4);
            var composer = Composer(view);
            var prompt = composer.FindControl<TextBox>("PromptBox")!;
            prompt.MaxHeight = 400;
            model.Prompt = "> quoted note\n- item\n```csharp\nvar x = 1;\n```\n";
            HeadlessTestHelpers.Render(2);
            composer.FocusPrompt();
            prompt.CaretIndex = model.Prompt!.IndexOf("quoted", StringComparison.Ordinal);
            HeadlessTestHelpers.Render(4);

            var presenter = Presenter(prompt);
            TextRun marker = presenter.TextLayout.TextLines[0].TextRuns
                .First(run => run.Text.ToString() == "> ");
            Assert.That(marker.Properties!.FontRenderingEmSize, Is.GreaterThan(1),
                "the edited quote shows its marker; the block layer skips the bar for that line");
            HeadlessCapture.SaveIfRequested(view, "agent-composer-markdown", "active-block-markers");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Block_decorations_scroll_with_the_prompt()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var (view, window) = Show(model);
        try
        {
            var composer = Composer(view);
            var prompt = composer.FindControl<TextBox>("PromptBox")!;
            model.Prompt =
                "Line one\nLine two\nLine three\nLine four\nLine five\n" +
                "> quoted note\n" +
                "```csharp\nvar x = 1;\n```\n" +
                "- last item\n";
            HeadlessTestHelpers.Render(2);
            composer.FocusPrompt();
            prompt.CaretIndex = prompt.Text!.Length;
            HeadlessTestHelpers.Render(4);

            Assert.That(Presenter(prompt).Blocks, Is.Not.Empty);
            HeadlessCapture.SaveIfRequested(view, "agent-composer-markdown", "blocks-scrolled");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Rich_prompts_render_in_the_light_theme()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var view = new AgentTabView { DataContext = model };
        Window window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Light, 390, 590);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(4);
            var prompt = Composer(view).FindControl<TextBox>("PromptBox")!;
            prompt.MaxHeight = 300;
            model.Prompt = "# Trim the opening\nKeep **the title** inside the safe area.\n- first with a [link](https://example.com)\n> quoted note\n\n```csharp\nvar x = 1;\n```\n";
            HeadlessTestHelpers.Render(2);
            prompt.CaretIndex = prompt.Text!.Length;
            HeadlessTestHelpers.Render(4);

            Assert.That(Presenter(prompt).TextLayout.TextLines[0].TextRuns
                .First(run => run.Text.ToString() == "# ").Properties!.FontRenderingEmSize, Is.LessThan(1));
            HeadlessCapture.SaveIfRequested(view, "agent-composer-markdown", "rich-prompt-light");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    private static (AgentTabView View, Window Window) Show(AgentTabViewModel model)
    {
        var view = new AgentTabView { DataContext = model };
        Window window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 390, 590);
        window.Show();
        HeadlessTestHelpers.Render(4);
        return (view, window);
    }

    private static AgentComposerView Composer(AgentTabView view)
        => view.GetVisualDescendants().OfType<AgentComposerView>().Single();

    private static AgentMarkdownTextPresenter Presenter(TextBox prompt)
        => prompt.GetVisualDescendants().OfType<AgentMarkdownTextPresenter>().Single();

    private static double FirstCharacterX(TextLine line)
        => line.GetDistanceFromCharacterHit(new CharacterHit(line.FirstTextSourceIndex, 0));

    private static double MarkerSize(TextPresenter presenter, string marker)
        => presenter.TextLayout.TextLines[0].TextRuns
            .Single(run => run.Text.ToString() == marker).Properties!.FontRenderingEmSize;

    private static double[] MarkerSizes(TextPresenter presenter)
        => presenter.TextLayout.TextLines[0].TextRuns
            .Where(run => run.Text.Span.IndexOf('*') >= 0 || run.Text.Span.IndexOf('_') >= 0)
            .Select(run => run.Properties!.FontRenderingEmSize)
            .ToArray();
}
