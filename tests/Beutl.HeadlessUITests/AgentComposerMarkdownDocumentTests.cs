using Beutl.Editor.Components.AgentTab.Views;

namespace Beutl.HeadlessUITests;

// How the composer maps a raw Markdown prompt onto the syntax it hides, the styles it shows and the
// blocks it draws. The document parses with the timeline renderer's extensions, so these also pin that
// the composer formats what a sent prompt renders.
[TestFixture]
public sealed class AgentComposerMarkdownDocumentTests
{
    [Test]
    public void Inline_syntax_hides_its_delimiters_and_styles_the_text_between()
    {
        const string text = "**bold** *it* `co de` ~~st~~ [label](https://example.com) <https://beutl.example> \\*lit";
        var document = AgentComposerMarkdownDocument.Parse(text);

        Assert.That(
            Hidden(document, text),
            Is.EqualTo(
                new[] { "**", "**", "*", "*", "`", "`", "~~", "~~", "[", "](https://example.com)", "<", ">", "\\" }
            )
        );
        Assert.That(StyleAt(document, text, "bold"), Is.EqualTo(AgentComposerStyle.Bold));
        Assert.That(StyleAt(document, text, "it"), Is.EqualTo(AgentComposerStyle.Italic));
        Assert.That(StyleAt(document, text, "co de"), Is.EqualTo(AgentComposerStyle.InlineCode));
        Assert.That(StyleAt(document, text, "st"), Is.EqualTo(AgentComposerStyle.Strikethrough));
        Assert.That(StyleAt(document, text, "label"), Is.EqualTo(AgentComposerStyle.Link));
        Assert.That(StyleAt(document, text, "beutl.example"), Is.EqualTo(AgentComposerStyle.Link));

        AgentComposerMarker bold = document.Markers[0];
        Assert.That(bold.Kind, Is.EqualTo(AgentComposerMarkerKind.Inline));
        Assert.That(
            (bold.RevealStart, bold.RevealEnd),
            Is.EqualTo((0, 8)),
            "the delimiters show from before the opening one to after the closing one"
        );
        Assert.That(
            document.Markers.Where(marker => marker.Kind == AgentComposerMarkerKind.CodeDelimiter),
            Has.Exactly(2).Items
        );
        Assert.That(document.Blocks.Single().Kind, Is.EqualTo(AgentComposerBlockKind.InlineCode));
    }

    [Test]
    public void Plain_prompt_text_keeps_every_character()
    {
        const string text = "Rename foo_bar_baz, match *.cs and *.json, and keep 5 * 3 as is.";
        var document = AgentComposerMarkdownDocument.Parse(text);

        Assert.That(document.Markers, Is.Empty);
        Assert.That(document.Styles, Is.All.EqualTo(AgentComposerStyle.None));
    }

    [Test]
    public void Headings_hide_their_prefix_closing_sequence_and_setext_underline()
    {
        const string text = "# Title ##\n\nSub\n---\n## C#";
        var document = AgentComposerMarkdownDocument.Parse(text);

        Assert.That(Hidden(document, text), Is.EqualTo(new[] { "# ", " ##", "---", "## " }));
        Assert.That(document.Markers.All(marker => marker.Kind == AgentComposerMarkerKind.Heading), Is.True);
        Assert.That(
            document.Markers[0].RevealEnd,
            Is.EqualTo(text.IndexOf('\n')),
            "a heading prefix shows while the caret is anywhere on its line"
        );
        Assert.That(document.HeadingLevels[text.IndexOf("Title", StringComparison.Ordinal)], Is.EqualTo(1));
        Assert.That(document.HeadingLevels[text.IndexOf("Sub", StringComparison.Ordinal)], Is.EqualTo(2));
        Assert.That(
            document.HeadingLevels[text.IndexOf("C#", StringComparison.Ordinal) + 1],
            Is.EqualTo(2),
            "a '#' inside the heading text is not a closing sequence"
        );
    }

    [Test]
    public void Lists_hide_markers_in_list_columns_and_number_like_the_renderer()
    {
        const string text = "- top\n  - nested\n\n3. first\n7. second\n\n- [ ] open\n- [x] done\n-\n";
        var document = AgentComposerMarkdownDocument.Parse(text);
        var bullets = document.Markers.Where(marker => marker.Kind == AgentComposerMarkerKind.Bullet).ToArray();
        var numbers = document.Markers.Where(marker => marker.Kind == AgentComposerMarkerKind.Number).ToArray();
        var tasks = document.Markers.Where(marker => marker.Kind == AgentComposerMarkerKind.Task).ToArray();

        Assert.That(
            bullets.Select(marker => text[marker.Start..marker.End]),
            Is.EqualTo(new[] { "- ", "  - ", "- ", "- ", "-" })
        );
        Assert.That(bullets[1].Columns, Is.EqualTo(2), "a nested item's indentation is part of its marker");
        Assert.That(bullets[1].Level, Is.EqualTo(1), "the nested bullet takes the renderer's second shape");
        Assert.That(
            bullets[0].RevealEnd,
            Is.EqualTo(bullets[0].End - 1),
            "a bullet stays drawn while the caret is at its item's text"
        );
        Assert.That(
            (bullets[4].RevealStart, bullets[4].RevealEnd),
            Is.EqualTo((text.LastIndexOf('-'), text.LastIndexOf('-') + 1)),
            "an item with no text yet shows its marker while the caret is on its line"
        );

        Assert.That(
            numbers.Select(marker => marker.Label),
            Is.EqualTo(new[] { "1.", "2." }),
            "the renderer numbers every list from 1"
        );
        Assert.That(numbers.Select(marker => marker.Group).Distinct(), Has.Exactly(1).Items);

        Assert.That(tasks.Select(marker => marker.IsChecked), Is.EqualTo(new[] { false, true }));
        Assert.That(tasks.Select(marker => text[marker.Start..marker.End]), Is.EqualTo(new[] { "[ ]", "[x]" }));
        Assert.That(
            bullets.Select(marker => marker.IsTaskBullet),
            Is.EqualTo(new[] { false, false, true, true, false }),
            "a task box that opens an item takes its bullet's place"
        );
        Assert.That(tasks.Select(marker => marker.IsTaskBullet), Is.All.True);
    }

    [Test]
    public void A_task_box_takes_its_bullets_place_only_when_it_opens_an_unordered_item()
    {
        const string text = "- [ ] open task\n- [x]\n\n1. [ ] numbered\n\n-\n  [ ] below\n";
        var document = AgentComposerMarkdownDocument.Parse(text);
        var markers = document
            .Markers.Where(marker =>
                marker.Kind
                    is AgentComposerMarkerKind.Bullet
                        or AgentComposerMarkerKind.Number
                        or AgentComposerMarkerKind.Task
            )
            .ToArray();

        Assert.That(
            markers.Select(marker => (marker.Kind, text[marker.Start..marker.End], marker.IsTaskBullet)),
            Is.EqualTo(
                new[]
                {
                    (AgentComposerMarkerKind.Bullet, "- ", true),
                    (AgentComposerMarkerKind.Task, "[ ]", true),
                    (AgentComposerMarkerKind.Bullet, "- ", true),
                    (AgentComposerMarkerKind.Task, "[x]", true),
                    (AgentComposerMarkerKind.Number, "1. ", false),
                    (AgentComposerMarkerKind.Task, "[ ]", false),
                    (AgentComposerMarkerKind.Bullet, "-", false),
                    (AgentComposerMarkerKind.Task, "[ ]", false),
                }
            ),
            "an ordered item keeps its number, and a box below its bullet's line leaves the bullet drawn"
        );

        Assert.That(
            (markers[0].RevealStart, markers[0].RevealEnd),
            Is.EqualTo((0, 4)),
            "the bullet shows with its box while the caret is on either"
        );
        Assert.That(
            (markers[1].RevealStart, markers[1].RevealEnd),
            Is.EqualTo((markers[0].RevealStart, markers[0].RevealEnd))
        );
        int empty = text.IndexOf("- [x]", StringComparison.Ordinal);
        Assert.That(
            (markers[2].RevealStart, markers[2].RevealEnd),
            Is.EqualTo((empty, empty + 5)),
            "an item with only a box shows both while the caret is on its line"
        );
        Assert.That(
            (markers[3].RevealStart, markers[3].RevealEnd),
            Is.EqualTo((markers[2].RevealStart, markers[2].RevealEnd))
        );

        Assert.That(
            document.HangingContentStarts[0],
            Is.EqualTo(5),
            "wrapped lines hang past the box, under the item's text, as the renderer lays the item out"
        );
    }

    [Test]
    public void A_marker_draws_as_soon_as_a_space_follows_it()
    {
        foreach (string text in new[] { "- ", "* ", "1. ", "  - " })
        {
            AgentComposerMarker marker = AgentComposerMarkdownDocument.Parse(text).Markers.Single();
            Assert.That(marker.IsRevealedBy(text.Length), Is.False, $"'{text}' draws with the caret after it");
            Assert.That(marker.IsRevealedBy(marker.End - 1), Is.True, $"'{text}' shows while the caret is on it");
        }

        Assert.That(
            AgentComposerMarkdownDocument.Parse("-").Markers.Single().IsRevealedBy(1),
            Is.True,
            "a marker with nothing after it is still being typed"
        );
        AgentComposerMarker box = AgentComposerMarkdownDocument
            .Parse("- [ ] ")
            .Markers.Single(marker => marker.Kind == AgentComposerMarkerKind.Task);
        Assert.That(box.IsRevealedBy(6), Is.False, "a task box draws once a space follows it too");
    }

    [Test]
    public void A_marker_typed_after_a_paragraph_is_the_item_it_becomes()
    {
        var bullet = AgentComposerMarkdownDocument.Parse("Steps:\n- ");
        Assert.That(
            bullet.Markers.Select(marker => (marker.Kind, marker.Start, marker.End)),
            Is.EqualTo(new[] { (AgentComposerMarkerKind.Bullet, 7, 9) }),
            "Markdig reads '- ' after a paragraph as a heading underline until the item has text"
        );
        Assert.That(bullet.Markers[0].IsRevealedBy(9), Is.False);
        Assert.That(bullet.HeadingLevels[0], Is.Zero, "the line above stays a paragraph");

        var dash = AgentComposerMarkdownDocument.Parse("Steps:\n-");
        Assert.That(dash.HeadingLevels[0], Is.Zero, "not even while the dash is typed");
        Assert.That(dash.Markers, Is.Empty, "the dash shows as typed until its space");

        Assert.That(
            AgentComposerMarkdownDocument.Parse("Steps:\n* ").Markers.Single().Kind,
            Is.EqualTo(AgentComposerMarkerKind.Bullet)
        );
        Assert.That(AgentComposerMarkdownDocument.Parse("Steps:\n1. ").Markers.Single().Label, Is.EqualTo("1."));
        Assert.That(
            AgentComposerMarkdownDocument.Parse("Steps:\n2. ").Markers,
            Is.Empty,
            "a list that follows a paragraph has to start at 1, so '2. ' never becomes one"
        );

        AgentComposerMarker nested = AgentComposerMarkdownDocument.Parse("- a\n  - ").Markers.Last();
        Assert.That(
            (nested.Start, nested.End, nested.Columns, nested.Level),
            Is.EqualTo((4, 8, 2, 1)),
            "a nested item takes the columns and bullet it has once it has text"
        );
        Assert.That(
            AgentComposerMarkdownDocument
                .Parse("```\n- \n```")
                .Markers.Where(marker => marker.Kind == AgentComposerMarkerKind.Bullet),
            Is.Empty,
            "code is not a list"
        );
        Assert.That(
            AgentComposerMarkdownDocument.Parse("Title\n---").HeadingLevels[0],
            Is.EqualTo(2),
            "a real underline still makes a heading"
        );
    }

    [TestCase("- item", "- ")]
    [TestCase("  * nested", "  * ")]
    [TestCase("3. third", "4. ")]
    [TestCase("9) ninth", "10) ")]
    [TestCase("1.  wide", "2.  ")]
    [TestCase("- [x] done", "- [ ] ")]
    [TestCase("> - quoted", "> - ")]
    [TestCase("3. - [x] inner", "   - [ ] ")]
    public void Enter_in_a_list_item_starts_the_next_item(string text, string prefix)
    {
        AgentComposerListEnter? enter = AgentComposerListEnter.For(
            AgentComposerMarkdownDocument.Parse(text),
            text.Length
        );
        Assert.That(enter, Is.EqualTo(new AgentComposerListEnter.Continue(prefix)));
    }

    // Ending a list or a quote leaves a blank line: text typed on the line right under it would still
    // belong to its last item or quote.
    [TestCase("- ", 0, 2, "", true)]
    [TestCase("Steps:\n- ", 7, 9, "", true)]
    [TestCase("- [ ] ", 0, 6, "", true)]
    [TestCase("> - ", 2, 4, "", false)]
    [TestCase("- a\n  - ", 4, 8, "- ", false)]
    [TestCase("1. a\n   - ", 5, 10, "2. ", false)]
    [TestCase("> ", 0, 2, "", true)]
    [TestCase("> a\n> ", 4, 6, "", true)]
    [TestCase("> > ", 0, 4, "> ", false)]
    [TestCase("> - a\n>   - ", 6, 12, "> - ", false)]
    [TestCase("> - a\n>   - b\n>   - ", 14, 20, "> - ", false)]
    [TestCase("- a\n\n>   - ", 7, 11, "", false)]
    [TestCase("- a\n\npara\n  - ", 10, 14, "", true)]
    [TestCase("- parent\n  continued\n    - ", 21, 27, "- ", false)]
    [TestCase("- a\n  - b\n    text in b\n      - ", 24, 32, "  - ", false)]
    public void Enter_in_an_item_with_no_text_ends_the_list_or_moves_the_item_out(
        string text,
        int start,
        int end,
        string replacement,
        bool breaksLine
    )
    {
        AgentComposerListEnter? enter = AgentComposerListEnter.For(
            AgentComposerMarkdownDocument.Parse(text),
            text.Length
        );
        Assert.That(enter, Is.EqualTo(new AgentComposerListEnter.Replace(start, end, replacement, breaksLine)));
    }

    [TestCase("> quoted", "> ")]
    [TestCase("> > inner", "> > ")]
    [TestCase(">tight", "> ")]
    public void Enter_in_a_quote_starts_the_next_line_in_the_same_quote(string text, string prefix)
    {
        AgentComposerListEnter? enter = AgentComposerListEnter.For(
            AgentComposerMarkdownDocument.Parse(text),
            text.Length
        );
        Assert.That(enter, Is.EqualTo(new AgentComposerListEnter.Continue(prefix)));
    }

    [Test]
    public void A_quote_marker_draws_as_soon_as_its_space_is_typed()
    {
        Assert.That(AgentComposerMarkdownDocument.Parse("> ").Markers.Single().IsRevealedBy(2), Is.False);
        Assert.That(
            AgentComposerMarkdownDocument.Parse(">").Markers.Single().IsRevealedBy(1),
            Is.True,
            "a '>' with nothing after it is still being typed"
        );
        Assert.That(
            AgentComposerMarkdownDocument.Parse("> > ").Markers.Select(marker => marker.IsRevealedBy(4)),
            Is.All.False
        );
        Assert.That(
            AgentComposerListEnter.For(AgentComposerMarkdownDocument.Parse("```\n> code\n```"), 10),
            Is.Null,
            "a line in code only looks quoted"
        );
    }

    [TestCase("- item", 1)]
    [TestCase("plain text", 10)]
    [TestCase("- a\n  lazy", 10)]
    [TestCase("- [ ] task", 3)]
    public void Enter_outside_an_items_text_breaks_the_line_as_usual(string text, int caret) =>
        Assert.That(AgentComposerListEnter.For(AgentComposerMarkdownDocument.Parse(text), caret), Is.Null);

    [TestCase("- a\n- b", 7, false, "- a\n  - b", 9)]
    [TestCase("1. a\n2. b", 9, false, "1. a\n   2. b", 12)]
    [TestCase("- a\n- b\n  - c", 7, false, "- a\n  - b\n    - c", 9)]
    [TestCase("> - a\n> - b", 11, false, "> - a\n>   - b", 13)]
    [TestCase("- a\n  - b", 9, true, "- a\n- b", 7)]
    [TestCase("- a\n  - b\n    - c", 9, true, "- a\n- b\n  - c", 7)]
    [TestCase("1. a\n   - b", 12, true, "1. a\n- b", 9)]
    [TestCase("- a\n- b\n\n  - c", 7, false, "- a\n  - b\n\n    - c", 9)]
    [TestCase("- a\n- b\n\n  more b\n- c", 7, false, "- a\n  - b\n\n    more b\n- c", 9)]
    [TestCase("- a\n  - b\n\n    - c", 9, true, "- a\n- b\n\n  - c", 7)]
    [TestCase("- a\n- b\n\n para", 7, false, "- a\n  - b\n\n para", 9)]
    [TestCase("> - a\n> - b\n>\n>   - c", 11, false, "> - a\n>   - b\n>\n>     - c", 13)]
    [TestCase("> - a\n> - b\n\n  outside", 11, false, "> - a\n>   - b\n\n  outside", 13)]
    public void Tab_nests_a_list_item_and_shift_tab_moves_it_out(
        string text,
        int caret,
        bool outdent,
        string expected,
        int expectedCaret
    )
    {
        AgentComposerListIndent indent = AgentComposerListIndent
            .For(AgentComposerMarkdownDocument.Parse(text), caret, caret, outdent)!
            .Value;
        Assert.That(
            text[..indent.Start] + indent.Text + text[indent.End..],
            Is.EqualTo(expected),
            "the item moves with the lines nested under it"
        );
        Assert.That(indent.SelectionStart, Is.EqualTo(expectedCaret), "the caret stays on the same character");
    }

    [Test]
    public void Tab_on_a_selection_moves_every_line_it_covers()
    {
        const string text = "- a\n- b\n  - c\n- d";
        AgentComposerListIndent indent = AgentComposerListIndent
            .For(AgentComposerMarkdownDocument.Parse(text), text.IndexOf('b'), text.IndexOf('d') + 1, outdent: false)!
            .Value;
        Assert.That(text[..indent.Start] + indent.Text + text[indent.End..], Is.EqualTo("- a\n  - b\n    - c\n  - d"));
        Assert.That(
            (indent.SelectionStart, indent.SelectionEnd),
            Is.EqualTo((8, 23)),
            "the selection stays on the same text"
        );
    }

    [TestCase("- a", 3, false)]
    [TestCase("- a\n  - b", 9, false)]
    [TestCase("- a", 3, true)]
    public void A_list_item_that_cannot_move_still_takes_tab(string text, int caret, bool outdent)
    {
        AgentComposerListIndent? indent = AgentComposerListIndent.For(
            AgentComposerMarkdownDocument.Parse(text),
            caret,
            caret,
            outdent
        );
        Assert.That(
            indent?.Changes,
            Is.False,
            "a first item has nothing to nest under, and a top-level item nowhere to go"
        );
    }

    [TestCase("> a", 3, false, "> > a", 5)]
    [TestCase("> > a", 5, true, "> a", 3)]
    [TestCase("> a\n> b", 3, false, "> > a\n> b", 5)]
    public void Tab_nests_a_quoted_line_one_quote_deeper_and_shift_tab_takes_it_out(
        string text,
        int caret,
        bool outdent,
        string expected,
        int expectedCaret
    )
    {
        AgentComposerListIndent indent = AgentComposerListIndent
            .For(AgentComposerMarkdownDocument.Parse(text), caret, caret, outdent)!
            .Value;
        Assert.That(text[..indent.Start] + indent.Text + text[indent.End..], Is.EqualTo(expected));
        Assert.That(indent.SelectionStart, Is.EqualTo(expectedCaret));
    }

    [Test]
    public void Shift_tab_leaves_a_line_in_a_single_quote_in_it()
    {
        AgentComposerListIndent? indent = AgentComposerListIndent.For(
            AgentComposerMarkdownDocument.Parse("> a"),
            3,
            3,
            outdent: true
        );
        Assert.That(indent?.Changes, Is.False, "like a top-level list item, it takes the key and stays");
    }

    [TestCase("plain text", 5)]
    [TestCase("- a\n  lazy", 10)]
    public void Tab_outside_a_list_item_is_left_to_the_composer(string text, int caret) =>
        Assert.That(
            AgentComposerListIndent.For(AgentComposerMarkdownDocument.Parse(text), caret, caret, outdent: false),
            Is.Null
        );

    [Test]
    public void Quotes_mark_each_quoted_line_at_its_level_but_not_lazy_lines()
    {
        const string text = "> first\n> > nested\nlazy line\n\n> second";
        var document = AgentComposerMarkdownDocument.Parse(text);
        var quotes = document.Markers.Where(marker => marker.Kind == AgentComposerMarkerKind.Quote).ToArray();

        Assert.That(
            quotes.Select(marker => (marker.Start, marker.Level)),
            Is.EqualTo(new[] { (0, 1), (8, 1), (10, 2), (text.LastIndexOf('>'), 1) })
        );
        Assert.That(document.Blocks.Count(block => block.Kind == AgentComposerBlockKind.Quote), Is.EqualTo(3));
    }

    [Test]
    public void A_setext_underline_in_a_quote_leaves_the_quote_marker_to_the_quote()
    {
        const string text = "> foo\n> ---\nbar";
        var document = AgentComposerMarkdownDocument.Parse(text);

        Assert.That(Hidden(document, text), Is.EqualTo(new[] { "> ", "> ", "---" }));
        Assert.That(
            document.Markers.Select(marker => marker.Kind),
            Is.EqualTo(
                new[] { AgentComposerMarkerKind.Quote, AgentComposerMarkerKind.Quote, AgentComposerMarkerKind.Heading }
            )
        );
        Assert.That(document.HeadingLevels[2], Is.EqualTo(2));
    }

    [Test]
    public void An_indented_code_block_starts_its_card_at_the_code()
    {
        const string text = ">     let x = 1;\n>     let y = 2;\n";
        var document = AgentComposerMarkdownDocument.Parse(text);
        AgentComposerBlock code = document.Blocks.Single(block => block.Kind == AgentComposerBlockKind.Code);

        Assert.That(
            code.Start,
            Is.EqualTo(text.IndexOf("let x", StringComparison.Ordinal)),
            "the card does not reach back over the quote marker"
        );
        Assert.That(StyleAt(document, text, "let y = 2;"), Is.EqualTo(AgentComposerStyle.CodeBlock));
    }

    [Test]
    public void A_closed_fence_is_code_and_a_fence_running_to_the_end_stays_text()
    {
        const string closed = "```csharp\nvar x = 1;\n```\nafter";
        var document = AgentComposerMarkdownDocument.Parse(closed);
        Assert.That(
            document.Markers.Select(marker => marker.Kind),
            Is.EqualTo(new[] { AgentComposerMarkerKind.FenceOpen, AgentComposerMarkerKind.FenceClose })
        );
        Assert.That(document.Markers[0].Label, Is.EqualTo("csharp"));
        Assert.That(
            document.Markers[0].RevealEnd,
            Is.EqualTo(closed.IndexOf("\nafter", StringComparison.Ordinal)),
            "both fences show while the caret is anywhere in the block"
        );
        Assert.That(StyleAt(document, closed, "var x"), Is.EqualTo(AgentComposerStyle.CodeBlock));
        Assert.That(document.CodeSections.Single().Language, Is.EqualTo("csharp"));

        const string typing = "# Title\n```csharp\nvar x = 1;\n- item";
        var runaway = AgentComposerMarkdownDocument.Parse(typing);
        Assert.That(
            runaway.Markers.Any(marker => marker.Kind is AgentComposerMarkerKind.FenceOpen),
            Is.False,
            "a fence still being typed does not turn the rest of the prompt into code"
        );
        Assert.That(runaway.Markers.Count(marker => marker.Kind == AgentComposerMarkerKind.Bullet), Is.EqualTo(1));
        Assert.That(runaway.HeadingLevels[2], Is.EqualTo(1));

        const string quoted = "> ```\n> code\n\nafter";
        var inQuote = AgentComposerMarkdownDocument.Parse(quoted);
        Assert.That(
            StyleAt(inQuote, quoted, "code"),
            Is.EqualTo(AgentComposerStyle.CodeBlock),
            "a fence the quote closes is code, as the renderer shows it"
        );
    }

    [Test]
    public void A_pipe_table_is_one_marker_with_its_cells_and_alignments()
    {
        const string text = "| A | B |\n|:--|--:|\n| **1** | 2 |\n";
        var document = AgentComposerMarkdownDocument.Parse(text);
        AgentComposerMarker table = document.Markers.First();

        Assert.That(table.Kind, Is.EqualTo(AgentComposerMarkerKind.Table));
        Assert.That(table.End, Is.EqualTo(text.Length - 1), "the table stops before its last newline");
        Assert.That(
            table.Table!.Columns,
            Is.EqualTo(new[] { AgentComposerColumnAlignment.Left, AgentComposerColumnAlignment.Right })
        );
        Assert.That(table.Table.Rows.Select(row => row.IsHeader), Is.EqualTo(new[] { true, false }));
        Assert.That(
            table.Table.Rows[1].Cells.Select(cell => text[cell.Start..cell.End]),
            Is.EqualTo(new[] { "**1**", "2" })
        );
        Assert.That(
            document.Markers.Count(marker => marker.Kind == AgentComposerMarkerKind.Inline),
            Is.EqualTo(2),
            "cells keep their inline syntax for when the table shows its source"
        );
        Assert.That(
            document.Styles[0] & AgentComposerStyle.Muted,
            Is.EqualTo(AgentComposerStyle.Muted),
            "pipes are muted"
        );

        // Markdig ends a pipe table at a line without pipes by making it all a paragraph, and so does
        // the timeline; the composer follows it.
        var paragraph = AgentComposerMarkdownDocument.Parse("| A |\n|---|\n| 1 |\nnext line");
        Assert.That(paragraph.Markers, Is.Empty);
    }

    [Test]
    public void A_table_being_typed_keeps_showing_its_source()
    {
        // While a row is typed, the caret is often just past what Markdig counts as the table: after a
        // trailing space, or on a new line whose row has no cell yet.
        const string table = "| a | b |\n| --- | --- |\n| 1 | 2";
        foreach (string text in new[] { table, table + " ", table + "\n", table + "\n|", table + "\n| " })
        {
            AgentComposerMarker marker = AgentComposerMarkdownDocument
                .Parse(text)
                .Markers.Single(marker => marker.Kind == AgentComposerMarkerKind.Table);
            Assert.That(
                marker.IsRevealedBy(text.Length),
                Is.True,
                $"the caret at the end of '{text.Replace("\n", "⏎")}'"
            );
        }

        const string after = table + "\n\nNext";
        Assert.That(
            AgentComposerMarkdownDocument
                .Parse(after)
                .Markers.Single(marker => marker.Kind == AgentComposerMarkerKind.Table)
                .IsRevealedBy(after.Length),
            Is.False,
            "text below the table draws it as a grid"
        );
    }

    [Test]
    public void Images_show_their_alt_text_and_reference_definitions_stay_visible()
    {
        const string text = "![Opening *frame*](assets/opening.png)\n\n[ref]: https://example.com";
        var document = AgentComposerMarkdownDocument.Parse(text);

        Assert.That(Hidden(document, text), Is.EqualTo(new[] { "![", "*", "*", "](assets/opening.png)" }));
        Assert.That(
            StyleAt(document, text, "Opening"),
            Is.EqualTo(AgentComposerStyle.None),
            "the timeline shows an image as its plain alt text"
        );
        Assert.That(StyleAt(document, text, "[ref]: https"), Is.EqualTo(AgentComposerStyle.Muted));
    }

    [Test]
    public void Wrapped_lines_hang_under_list_quote_and_code_content()
    {
        const string text = "- item\n  continued\n> quote\n```\n    indented code\n```";
        var document = AgentComposerMarkdownDocument.Parse(text);

        Assert.That(document.HangingContentStarts[0], Is.EqualTo(2));
        Assert.That(document.HangingContentStarts[7], Is.EqualTo(9));
        Assert.That(document.HangingContentStarts[text.IndexOf('>')], Is.EqualTo(text.IndexOf('>') + 2));
        int code = text.IndexOf("    indented", StringComparison.Ordinal);
        Assert.That(document.HangingContentStarts[code], Is.EqualTo(code + 4));
    }

    private static string[] Hidden(AgentComposerMarkdownDocument document, string text) =>
        document.Markers.Select(marker => text[marker.Start..marker.End]).ToArray();

    private static AgentComposerStyle StyleAt(AgentComposerMarkdownDocument document, string text, string fragment)
    {
        int start = text.IndexOf(fragment, StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThanOrEqualTo(0), fragment);
        AgentComposerStyle style = document.Styles[start];
        for (int i = start; i < start + fragment.Length; i++)
        {
            if (!char.IsWhiteSpace(text[i]))
                Assert.That(document.Styles[i], Is.EqualTo(style), $"'{fragment}' has one style");
        }

        return style;
    }
}
