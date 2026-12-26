using System.Buffers.Binary;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.TextFormatting;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Language;
using Beutl.Media;
using Beutl.Testing.Headless;

namespace Beutl.E2ETests.Controls;

[TestFixture]
public class FontFamilyPickerTests
{
    private const string PinnedItemsKey = "FontManager.PinnedItems";

    private static readonly FontFamily[] s_families =
    [
        new("Noto Sans"),
        new("Noto Sans Arabic"),
        new("Noto Sans JP"),
        new("Noto Serif"),
        new("DejaVu Sans"),
        new("Sans"),
        new("Beta Mono"),
    ];

    private static readonly string s_ellipsis = char.ConvertFromUtf32(0x2026);

    private string? _pinnedItems;

    [SetUp]
    public void ClearPinnedFonts()
    {
        _pinnedItems = Preferences.Default.Get(PinnedItemsKey, "[]");
        Preferences.Default.Set(PinnedItemsKey, "[]");
    }

    [TearDown]
    public void RestorePinnedFonts()
    {
        Preferences.Default.Set(PinnedItemsKey, _pinnedItems ?? "[]");
    }

    [Test]
    public void A_search_lists_the_best_matches_first_and_highlights_the_first()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);

        viewModel.SearchText.Value = "sans";

        Assert.Multiple(() =>
        {
            Assert.That(
                Names(viewModel),
                Is.EqualTo(new[] { "Sans", "DejaVu Sans", "Noto Sans", "Noto Sans Arabic", "Noto Sans JP" })
            );
            Assert.That(viewModel.SelectedItem.Value?.DisplayName, Is.EqualTo("Sans"));
        });
    }

    [Test]
    public void The_fonts_macOS_keeps_for_its_own_UI_come_last()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(
            TestFonts.Manager,
            [new FontFamily(".SF NS"), new FontFamily(".LastResort"), .. s_families],
            TimeSpan.Zero
        );

        string[] names = [.. viewModel.Items.Select(item => ((FontFamily)item.UserData).Name)];

        Assert.That(names[^2..], Is.EquivalentTo(new[] { ".SF NS", ".LastResort" }));
    }

    [Test]
    public void Pinned_fonts_come_first_but_a_search_puts_better_matches_above_them()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        viewModel.Pin(Item(viewModel, "Noto Sans JP"));

        Assert.That(Names(viewModel)[0], Is.EqualTo("Noto Sans JP"));

        viewModel.SearchText.Value = "noto sans";

        Assert.That(Names(viewModel), Is.EqualTo(new[] { "Noto Sans", "Noto Sans JP", "Noto Sans Arabic" }));
    }

    [Test]
    public void Clearing_a_search_that_matched_nothing_highlights_the_font_again()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        viewModel.SelectedItem.Value = Item(viewModel, "Noto Serif");

        viewModel.SearchText.Value = "zzz";
        Assert.That(viewModel.SelectedItem.Value, Is.Null);

        viewModel.SearchText.Value = "";
        Assert.That(viewModel.SelectedItem.Value?.DisplayName, Is.EqualTo("Noto Serif"));
    }

    [Test]
    public void Pinning_keeps_the_highlighted_font()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        viewModel.SelectedItem.Value = Item(viewModel, "Noto Serif");

        viewModel.Pin(Item(viewModel, "Beta Mono"));

        Assert.That(viewModel.SelectedItem.Value?.DisplayName, Is.EqualTo("Noto Serif"));
    }

    // The delayed search hands its result to the UI thread, so it needs the dispatcher's context.
    [AvaloniaTest]
    public void The_headless_application_uses_the_test_owned_font_catalog()
    {
        Assert.That(((TestApp)Application.Current!).Fonts, Is.SameAs(TestFonts.Manager));
    }

    [AvaloniaTest]
    public void Independent_font_scopes_keep_their_collections_and_open_pickers_alive()
    {
        var configuration = new Beutl.Configuration.FontConfig();
        configuration.FontDirectories.Clear();
        var first = new FontManager(configuration);
        var second = new FontManager(configuration);
        using (Stream stream = typeof(FontFamilyPickerTests).Assembly.GetManifestResourceStream("BeutlTestBlocks.ttf")!)
            first.AddFont(stream);
        using (Stream stream = typeof(FontFamilyPickerTests).Assembly.GetManifestResourceStream("BeutlTestBlocks.ttf")!)
            second.AddFont(stream);
        var family = new FontFamily("Beutl Test Blocks");
        using var firstPicker = PickerHost.Open(new FontFamilyPickerFlyoutViewModel(first, [family], TimeSpan.Zero));
        var firstText = NameText(firstPicker.List.GetRealizedContainers().Single());
        var key = firstText.FontFamily.Key;
        using var secondPicker = PickerHost.Open(new FontFamilyPickerFlyoutViewModel(second, [family], TimeSpan.Zero));
        var secondText = NameText(secondPicker.List.GetRealizedContainers().Single());
        first.ClearProjectFonts();
        var revised = BeutlFontFamilyToAvaloniaConverter.ToAvalonia(family, first);
        firstText.InvalidateMeasure();
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(key, Is.Not.Null);
            Assert.That(secondText.FontFamily.Key, Is.Not.EqualTo(key));
            Assert.That(revised.Key, Is.EqualTo(key));
            Assert.That(firstText.FontFamily.Key, Is.EqualTo(key));
            Assert.That(firstText.DesiredSize.Width, Is.GreaterThan(0));
        });
        HeadlessCapture.SaveIfRequested(firstText, nameof(FontFamilyPickerTests), "first-font-scope");
        HeadlessCapture.SaveIfRequested(secondText, nameof(FontFamilyPickerTests), "second-font-scope");
    }

    [AvaloniaTest]
    public void A_search_waits_for_typing_to_pause_unless_flushed()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.FromHours(1));

        viewModel.SearchText.Value = "beta";
        Assert.That(viewModel.Items, Has.Count.EqualTo(s_families.Length));

        viewModel.FlushSearch();
        Assert.Multiple(() =>
        {
            Assert.That(Names(viewModel), Is.EqualTo(new[] { "Beta Mono" }));
            Assert.That(viewModel.SelectedItem.Value?.DisplayName, Is.EqualTo("Beta Mono"));
        });
    }

    [AvaloniaTest]
    public void Pinning_while_a_search_waits_highlights_the_best_match_of_the_search()
    {
        // Pinning rebuilds the list, which applies the query still waiting out the typing pause.
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.FromHours(1));
        viewModel.SelectedItem.Value = Item(viewModel, "Noto Serif");

        viewModel.SearchText.Value = "beta";
        viewModel.Pin(Item(viewModel, "Noto Sans"));

        Assert.Multiple(() =>
        {
            Assert.That(Names(viewModel), Is.EqualTo(new[] { "Beta Mono" }));
            Assert.That(viewModel.SelectedItem.Value?.DisplayName, Is.EqualTo("Beta Mono"));
        });
    }

    [AvaloniaTest]
    public void The_search_box_has_focus_when_the_picker_opens()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        viewModel.SelectedItem.Value = Item(viewModel, "Noto Serif");
        using var picker = PickerHost.Open(viewModel);

        Assert.Multiple(() =>
        {
            Assert.That(picker.SearchBox.IsEffectivelyVisible, Is.True);
            Assert.That(picker.FocusedElement, Is.SameAs(picker.SearchBox));
            Assert.That((picker.List.SelectedItem as PinnableLibraryItem)?.DisplayName, Is.EqualTo("Noto Serif"));
        });
    }

    [AvaloniaTest]
    public void Arrow_keys_in_the_search_box_move_the_highlight_and_keep_the_focus()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        using var picker = PickerHost.Open(viewModel);

        picker.Type("noto");
        Assert.That(picker.HighlightedName, Is.EqualTo("Noto Sans"));

        picker.Press(Key.Down, PhysicalKey.ArrowDown);
        picker.Press(Key.Down, PhysicalKey.ArrowDown);
        picker.Press(Key.Up, PhysicalKey.ArrowUp);

        Assert.Multiple(() =>
        {
            Assert.That(picker.HighlightedName, Is.EqualTo("Noto Sans Arabic"));
            Assert.That(picker.FocusedElement, Is.SameAs(picker.SearchBox));
            Assert.That(picker.SearchBox.Text, Is.EqualTo("noto"));
        });
    }

    [AvaloniaTest]
    public void Enter_right_after_typing_confirms_the_best_match_for_the_typed_text()
    {
        // The search would wait for an hour; Enter must not act on the list from before the typing.
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.FromHours(1));
        viewModel.SelectedItem.Value = Item(viewModel, "Noto Serif");
        using var picker = PickerHost.Open(viewModel);
        bool confirmed = false;
        picker.Flyout.Confirmed += (_, _) => confirmed = true;

        picker.Type("beta");
        picker.Press(Key.Enter, PhysicalKey.Enter);

        Assert.Multiple(() =>
        {
            Assert.That(confirmed, Is.True);
            Assert.That(viewModel.SelectedItem.Value?.DisplayName, Is.EqualTo("Beta Mono"));
            Assert.That(picker.Flyout.IsOpen, Is.False);
        });
    }

    [AvaloniaTest]
    public void The_checkmark_right_after_typing_confirms_the_best_match_for_the_typed_text()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.FromHours(1));
        viewModel.SelectedItem.Value = Item(viewModel, "Noto Serif");
        using var picker = PickerHost.Open(viewModel);
        bool confirmed = false;
        picker.Flyout.Confirmed += (_, _) => confirmed = true;

        picker.Type("beta");
        picker.Find<Button>("AcceptButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Render();

        Assert.Multiple(() =>
        {
            Assert.That(confirmed, Is.True);
            Assert.That(viewModel.SelectedItem.Value?.DisplayName, Is.EqualTo("Beta Mono"));
            Assert.That(picker.Flyout.IsOpen, Is.False);
        });
    }

    [AvaloniaTest]
    public void A_search_without_matches_says_so()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        using var picker = PickerHost.Open(viewModel);
        TextBlock message = picker.Find<TextBlock>("PART_NoResultsTextBlock");
        Assert.That(message.IsEffectivelyVisible, Is.False);

        picker.Type("zzz");
        Assert.Multiple(() =>
        {
            Assert.That(message.IsEffectivelyVisible, Is.True);
            Assert.That(message.Text, Is.EqualTo(Strings.FontFamilyPicker_NoResults));
        });

        picker.Presenter.SearchText = "";
        HeadlessTestHelpers.Render();
        Assert.That(message.IsEffectivelyVisible, Is.False);
    }

    [AvaloniaTest]
    public void The_picker_has_no_button_to_list_more_fonts()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        using var host = PickerHost.Open(viewModel);

        Assert.That(host.Find<ToggleButton>("ShowAllButton").IsEffectivelyVisible, Is.False);
    }

    [AvaloniaTest]
    public void Escape_in_the_search_box_cancels_the_picker()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        using var picker = PickerHost.Open(viewModel);
        bool dismissed = false;
        picker.Flyout.Dismissed += (_, _) => dismissed = true;

        picker.Type("noto");
        picker.Press(Key.Escape, PhysicalKey.Escape);

        Assert.Multiple(() =>
        {
            Assert.That(dismissed, Is.True);
            Assert.That(picker.Flyout.IsOpen, Is.False);
        });
    }

    [AvaloniaTest]
    public void Typing_while_the_list_has_focus_continues_in_the_search_box()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        using var picker = PickerHost.Open(viewModel);
        picker.List.Focus();
        HeadlessTestHelpers.Render();

        picker.Type("b");
        picker.Type("eta");

        Assert.Multiple(() =>
        {
            Assert.That(picker.FocusedElement, Is.SameAs(picker.SearchBox));
            Assert.That(picker.SearchBox.Text, Is.EqualTo("beta"));
            Assert.That(Names(viewModel), Is.EqualTo(new[] { "Beta Mono" }));
        });
    }

    [AvaloniaTest]
    public void A_space_typed_on_the_list_separates_the_next_word_of_the_search()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        using var picker = PickerHost.Open(viewModel);
        picker.Type("noto");
        picker.List.Focus();
        HeadlessTestHelpers.Render();

        picker.Type(" ");
        picker.Type("arabic");

        Assert.Multiple(() =>
        {
            Assert.That(picker.SearchBox.Text, Is.EqualTo("noto arabic"));
            Assert.That(Names(viewModel), Is.EqualTo(new[] { "Noto Sans Arabic" }));
        });
    }

    [AvaloniaTest]
    public void A_space_typed_on_the_list_without_a_search_stays_with_the_list()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        using var picker = PickerHost.Open(viewModel);
        picker.List.Focus();
        HeadlessTestHelpers.Render();
        object? focused = picker.FocusedElement;

        picker.Type(" ");

        Assert.Multiple(() =>
        {
            Assert.That(picker.SearchBox.Text, Is.Null.Or.Empty);
            Assert.That(picker.FocusedElement, Is.SameAs(focused));
        });
    }

    [AvaloniaTest]
    public void Hiding_the_search_box_clears_the_search()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        using var picker = PickerHost.Open(viewModel);
        picker.Type("beta");

        picker.Presenter.ShowSearchBox = false;
        HeadlessTestHelpers.Render();

        Assert.Multiple(() =>
        {
            Assert.That(picker.Presenter.SearchText, Is.Null.Or.Empty);
            Assert.That(viewModel.Items, Has.Count.EqualTo(s_families.Length));
        });
    }

    [AvaloniaTest]
    public void Each_font_name_is_shown_in_its_own_typeface()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        using var picker = PickerHost.Open(viewModel);
        HeadlessCapture.SaveIfRequested(picker.List, nameof(FontFamilyPickerTests), "font-names");

        Control[] rows = [.. picker.List.GetRealizedContainers()];

        Assert.Multiple(() =>
        {
            Assert.That(rows, Has.Length.GreaterThan(1));
            Assert.That(
                rows.Select(row => NameText(row).FontFamily.Name),
                Is.EqualTo(rows.Select(row => FontOf(row).Name))
            );
        });
    }

    [AvaloniaTest]
    public void Fonts_only_Beutl_reads_show_their_names_in_their_own_typefaces()
    {
        // No OS has the test fonts, so Beutl reads them from the project as it reads a material package's fonts. Their
        // printable ASCII glyphs are blocks, which a capture cannot mistake for the UI font. The light font has no
        // typographic family name, so a font stack names its family "Beutl Test Blocks Light", and Avalonia looks
        // that name up without "Light".
        using var fonts = ProjectFonts.Load("BeutlTestBlocks.ttf", "BeutlTestBlocksLight.ttf");
        FontFamily[] families =
        [
            .. TestFonts.Manager.FontFamilies.Where(family =>
                family.Name.StartsWith("Beutl Test Blocks", StringComparison.Ordinal)
            ),
        ];
        var viewModel = new FontFamilyPickerFlyoutViewModel(
            TestFonts.Manager,
            [.. families, TestFonts.Manager.DefaultTypeface.FontFamily],
            TimeSpan.Zero
        );
        using var picker = PickerHost.Open(viewModel);
        HeadlessCapture.SaveIfRequested(picker.List, nameof(FontFamilyPickerTests), "fonts-only-beutl-reads");

        Assert.That(families, Is.Not.Empty);
        Assert.Multiple(() =>
        {
            foreach (FontFamily family in families)
            {
                TextBlock name = NameText(picker.List.GetRealizedContainers().Single(row => FontOf(row) == family));
                // A trimmed name ends in an ellipsis, which the UI font draws when the font has none.
                string[] faces =
                [
                    .. name
                        .TextLayout.TextLines.SelectMany(line => line.TextRuns)
                        .OfType<ShapedTextRun>()
                        .Where(run => run.Text.ToString() != s_ellipsis)
                        .Select(run => run.GlyphRun.GlyphTypeface.FamilyName),
                ];
                Assert.That(faces, Is.Not.Empty.And.All.EqualTo(family.Name), family.Name);
            }
        });
    }

    [AvaloniaTest]
    public void A_font_neither_the_OS_nor_Beutl_has_keeps_its_plain_name()
    {
        // A plain name draws in the default font, while a font collection that cannot find the family throws when
        // the text is laid out.
        var family = new FontFamily("Beutl Test Missing Font");
        using var picker = PickerHost.Open(
            new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, [family], TimeSpan.Zero)
        );

        Assert.That(NameText(picker.List.GetRealizedContainers().Single()).FontFamily.Key, Is.Null);
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Project_font_revisions_share_one_registration_and_a_bounded_copy_budget(bool uniqueFonts)
    {
        var configuration = new Beutl.Configuration.FontConfig();
        configuration.FontDirectories.Clear();
        var fonts = new FontManager(configuration);
        using Stream input = typeof(FontFamilyPickerTests).Assembly.GetManifestResourceStream("BeutlTestBlocks.ttf")!;
        using var buffer = new MemoryStream();
        input.CopyTo(buffer);
        byte[] data = buffer.ToArray();
        string root = Directory.CreateTempSubdirectory("beutl-picker-revisions-").FullName;
        string directory = Directory.CreateDirectory(Path.Combine(root, "resources", "fonts")).FullName;
        var project = new Project { Uri = new Uri(Path.Combine(root, "project.bep")) };
        var family = new FontFamily("Beutl Test Blocks");
        var collection = BeutlFontCollection.GetOrRegister(Avalonia.Media.FontManager.Current, fonts, data.Length * 2L);
        var copies = new Avalonia.Media.GlyphTypeface[2];
        try
        {
            for (int i = 0; i < 40; i++)
            {
                byte[] revision = WithFontRevision(data, (uint)(uniqueFonts ? i : i % 2) + 0x10000);
                File.WriteAllBytes(Path.Combine(directory, "font.ttf"), revision);
                fonts.LoadProjectFonts(project);
                Assert.That(
                    BeutlFontCollection.GetOrRegister(Avalonia.Media.FontManager.Current, fonts),
                    Is.SameAs(collection)
                );
                Assert.That(
                    collection.TryGetGlyphTypeface(
                        family.Name,
                        Avalonia.Media.FontStyle.Normal,
                        Avalonia.Media.FontWeight.Normal,
                        Avalonia.Media.FontStretch.Normal,
                        out var face
                    ),
                    Is.True
                );
                if (i < 2)
                    copies[i] = face!;
                else if (!uniqueFonts)
                    Assert.That(face, Is.SameAs(copies[i % 2]));
                Assert.That(collection.CopiedFontCount, Is.EqualTo(Math.Min(i + 1, 2)));
                Assert.That(collection.CopiedBytes, Is.EqualTo(data.Length * (long)Math.Min(i + 1, 2)));
                fonts.ClearProjectFonts(project);
            }
            Assert.That(copies[0], Is.Not.SameAs(copies[1]));
            Assert.That(copies[0].PlatformTypeface.TryGetStream(out Stream? retained), Is.True);
            using (retained)
                Assert.That(retained!.ReadByte(), Is.Not.EqualTo(-1));
            using var picker = PickerHost.Open(new FontFamilyPickerFlyoutViewModel(fonts, [family], TimeSpan.Zero));
            HeadlessTestHelpers.Render();
        }
        finally
        {
            fonts.ClearProjectFonts(project);
            Directory.Delete(root, recursive: true);
        }
    }

    private static byte[] WithFontRevision(byte[] original, uint revision)
    {
        byte[] data = original.ToArray();
        int count = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4));
        for (int i = 0; i < count; i++)
        {
            int table = 12 + i * 16;
            if (BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(table)) != 0x68656164)
                continue;
            int offset = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(table + 8));
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(offset + 4), revision);
            return data;
        }
        throw new InvalidDataException("Font has no head table.");
    }

    [AvaloniaTest]
    public void A_family_past_the_copy_budget_is_not_copied()
    {
        // Every family the picker names keeps its copy as long as the app runs, so the copies stop at a budget.
        using var fonts = ProjectFonts.Load("BeutlTestBlocks.ttf", "BeutlTestBlocksLight.ttf");
        using var collection = new BeutlFontCollection(TestFonts.Manager, maxCopiedBytes: 1);

        Lookup(collection, "Beutl Test Blocks");
        long copied = collection.CopiedBytes;
        Lookup(collection, "Beutl Test Blocks Light");

        Assert.Multiple(() =>
        {
            Assert.That(copied, Is.GreaterThan(0));
            Assert.That(collection.CopiedBytes, Is.EqualTo(copied));
        });

        static void Lookup(BeutlFontCollection collection, string familyName) =>
            collection.TryGetGlyphTypeface(
                familyName,
                Avalonia.Media.FontStyle.Normal,
                Avalonia.Media.FontWeight.Normal,
                Avalonia.Media.FontStretch.Normal,
                out _
            );
    }

    [AvaloniaTest]
    public void The_tooltip_spells_the_font_name_in_the_UI_typeface()
    {
        // A symbol font draws its own name as symbols.
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        using var picker = PickerHost.Open(viewModel);
        Control row = picker.List.GetRealizedContainers().First();
        TextBlock name = NameText(row);

        ToolTip.SetIsOpen(name, true);
        HeadlessTestHelpers.Render();
        TextBlock? tip = picker
            .Window.GetVisualDescendants()
            .OfType<ToolTip>()
            .SingleOrDefault()
            ?.GetVisualDescendants()
            .OfType<TextBlock>()
            .SingleOrDefault();

        Assert.Multiple(() =>
        {
            Assert.That(tip?.Text, Is.EqualTo(FontOf(row).Name));
            Assert.That(tip?.FontFamily, Is.EqualTo(name.FindResource("ContentControlThemeFontFamily")));
        });
    }

    [AvaloniaTest]
    public void A_trimmed_name_ends_in_an_ellipsis_even_when_its_font_has_none()
    {
        // The light test font has no ellipsis, and the row is too narrow for its name.
        using var fonts = ProjectFonts.Load("BeutlTestBlocks.ttf", "BeutlTestBlocksLight.ttf");
        var light = new FontFamily("Beutl Test Blocks Light");
        Assume.That(
            TestFonts.Manager.IsRegistered(light),
            Is.True,
            "Needs a font stack that gives the light font a family of its own."
        );
        using var picker = PickerHost.Open(
            new FontFamilyPickerFlyoutViewModel(
                TestFonts.Manager,
                [new FontFamily("Beutl Test Blocks"), light],
                TimeSpan.Zero
            )
        );

        TextBlock name = NameText(picker.List.GetRealizedContainers().Single(row => FontOf(row) == light));
        ShapedTextRun ellipsis = name.TextLayout.TextLines.Single().TextRuns.OfType<ShapedTextRun>().Last();

        Assert.Multiple(() =>
        {
            Assert.That(ellipsis.Text.ToString(), Is.EqualTo(s_ellipsis));
            Assert.That(
                ellipsis.GlyphRun.GlyphInfos.Select(info => info.GlyphIndex),
                Has.None.EqualTo(0),
                "Glyph 0 is the box a font draws for a missing glyph."
            );
        });
    }

    [AvaloniaTest]
    public void The_editor_confirms_the_font_found_by_name()
    {
        FontFamily target = TestFonts.Manager.DefaultTypeface.FontFamily;
        FontFamily initial = TestFonts.Manager.FontFamilies.First(family => family != target);
        var editor = new FontFamilyEditor { Header = "Font", Value = initial };
        using var host = new EditorTestHost<FontFamilyEditor>(editor, 600, 500);
        var confirmed = new List<FontFamily>();
        editor.ValueConfirmed += (_, e) => confirmed.Add(((PropertyEditorValueChangedEventArgs<FontFamily>)e).NewValue);
        DropDownButton button = host.Require<DropDownButton>("PART_InnerButton");

        OpenPicker(button);
        host.Window.KeyTextInput(target.Name);
        HeadlessTestHelpers.Settle();
        host.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        HeadlessTestHelpers.Render();

        Assert.Multiple(() =>
        {
            Assert.That(editor.Value, Is.EqualTo(target));
            Assert.That(confirmed, Is.EqualTo(new[] { target }));
            Assert.That(button.Content, Is.EqualTo(FontFamilyNames.GetDisplayName(TestFonts.Manager, target)));
        });
    }

    [AvaloniaTest]
    public void Confirming_a_search_without_matches_keeps_the_previewed_font()
    {
        FontFamily initial = TestFonts
            .Manager.FontFamilies.OrderBy(family => FontFamilyNames.GetDisplayName(TestFonts.Manager, family))
            .First();
        var editor = new FontFamilyEditor { Header = "Font", Value = initial };
        using var host = new EditorTestHost<FontFamilyEditor>(editor, 600, 500);
        var previewed = new List<FontFamily>();
        var confirmed = new List<FontFamily>();
        editor.ValueChanged += (_, e) => previewed.Add(((PropertyEditorValueChangedEventArgs<FontFamily>)e).NewValue);
        editor.ValueConfirmed += (_, e) => confirmed.Add(((PropertyEditorValueChangedEventArgs<FontFamily>)e).NewValue);

        OpenPicker(host.Require<DropDownButton>("PART_InnerButton"));
        host.Window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
        HeadlessTestHelpers.Settle();
        Assume.That(previewed, Has.Count.EqualTo(1), "Needs a second installed font to preview.");
        host.Window.KeyTextInput("qqqqqqqqqqqqqqqqqqqq");
        HeadlessTestHelpers.Settle();
        host.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        HeadlessTestHelpers.Render();

        Assert.Multiple(() =>
        {
            Assert.That(editor.Value, Is.EqualTo(previewed[0]));
            Assert.That(confirmed, Is.EqualTo(new[] { previewed[0] }));
        });
    }

    // Pinning rebuilds the list, and its rows come back holding other fonts, the clicked row among them. The click
    // checks its own button whether or not the pin is saved, so the items show that it was.
    [AvaloniaTest]
    public void Pinning_a_font_shows_a_pin_on_that_font_alone()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        using var picker = PickerHost.Open(viewModel);

        picker.ClickPin("Noto Sans Arabic");
        HeadlessCapture.SaveIfRequested(picker.List, nameof(FontFamilyPickerTests), "pinned");

        Assert.Multiple(() =>
        {
            Assert.That(PinnedNames(viewModel), Is.EqualTo(new[] { "Noto Sans Arabic" }));
            Assert.That(picker.FontsShownPinned, Is.EqualTo(new[] { "Noto Sans Arabic" }));
        });
    }

    [AvaloniaTest]
    public void Unpinning_a_font_keeps_the_pins_of_the_others()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        foreach (string name in new[] { "Beta Mono", "DejaVu Sans", "Noto Sans", "Noto Sans Arabic" })
        {
            viewModel.Pin(Item(viewModel, name));
        }

        using var picker = PickerHost.Open(viewModel);

        picker.ClickPin("Noto Sans Arabic");

        Assert.Multiple(() =>
        {
            Assert.That(PinnedNames(viewModel), Is.EqualTo(new[] { "Beta Mono", "DejaVu Sans", "Noto Sans" }));
            Assert.That(picker.FontsShownPinned, Is.EqualTo(new[] { "Beta Mono", "DejaVu Sans", "Noto Sans" }));
        });
    }

    private static void OpenPicker(DropDownButton button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Render(3);
    }

    private static string[] Names(FontFamilyPickerFlyoutViewModel viewModel)
    {
        return [.. viewModel.Items.Select(item => item.DisplayName)];
    }

    private static PinnableLibraryItem Item(FontFamilyPickerFlyoutViewModel viewModel, string name)
    {
        return viewModel.Items.Single(item => item.DisplayName == name);
    }

    private static string[] PinnedNames(FontFamilyPickerFlyoutViewModel viewModel)
    {
        return [.. viewModel.Items.Where(item => item.IsPinned).Select(item => item.DisplayName)];
    }

    private static FontFamily FontOf(Control row)
    {
        return (FontFamily)((PinnableLibraryItem)row.DataContext!).UserData;
    }

    // The row also holds the pin button, so find the text by the name it shows.
    private static TextBlock NameText(Control row)
    {
        string name = ((PinnableLibraryItem)row.DataContext!).DisplayName;
        return row.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == name);
    }

    // Test fonts among the fonts a project bundles, which Beutl reads itself.
    private sealed class ProjectFonts : IDisposable
    {
        private readonly Project _project;
        private readonly string _root;

        private ProjectFonts(Project project, string root)
        {
            _project = project;
            _root = root;
        }

        public static ProjectFonts Load(params string[] resources)
        {
            string root = Path.Combine(
                BeutlHomeIsolation.CurrentHome!,
                "project-fonts-" + Guid.NewGuid().ToString("N")
            );
            string directory = Directory.CreateDirectory(Path.Combine(root, "resources", "fonts")).FullName;
            foreach (string resource in resources)
            {
                using Stream input = typeof(FontFamilyPickerTests).Assembly.GetManifestResourceStream(resource)!;
                using Stream output = File.Create(Path.Combine(directory, resource));
                input.CopyTo(output);
            }

            var project = new Project { Uri = new Uri(Path.Combine(root, "project.bep")) };
            TestFonts.Manager.LoadProjectFonts(project);
            return new ProjectFonts(project, root);
        }

        public void Dispose()
        {
            TestFonts.Manager.ClearProjectFonts(_project);
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class PickerHost : IDisposable
    {
        private readonly ControlHost _host;

        private PickerHost(ControlHost host, SearchablePickerFlyout flyout)
        {
            _host = host;
            Flyout = flyout;
            Presenter = Window.GetVisualDescendants().OfType<LibraryItemPickerFlyoutPresenter>().Single();
            SearchBox = Find<TextBox>("SearchTextBox");
            List = Find<ListBox>("PART_ListBox");
        }

        public Window Window => _host.Window;

        public SearchablePickerFlyout Flyout { get; }

        public LibraryItemPickerFlyoutPresenter Presenter { get; }

        public TextBox SearchBox { get; }

        public ListBox List { get; }

        public object? FocusedElement => Window.FocusManager?.GetFocusedElement();

        public string? HighlightedName => (List.SelectedItem as PinnableLibraryItem)?.DisplayName;

        // The fonts whose rows show a checked pin, top to bottom.
        public string[] FontsShownPinned =>
            [
                .. List.GetRealizedContainers()
                    .OrderBy(List.IndexFromContainer)
                    .Where(row => PinOf(row).IsChecked == true)
                    .Select(row => ((PinnableLibraryItem)row.DataContext!).DisplayName),
            ];

        public static PickerHost Open(FontFamilyPickerFlyoutViewModel viewModel)
        {
            var anchor = new Button { Content = "Font" };
            var host = new ControlHost(anchor, 600, 500);
            HeadlessTestHelpers.Render();
            SearchablePickerFlyout flyout = FontFamilyEditor.CreatePicker(viewModel);
            flyout.ShowAt(anchor);
            HeadlessTestHelpers.Render(3);
            return new PickerHost(host, flyout);
        }

        public T Find<T>(string name)
            where T : Control
        {
            return Presenter.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);
        }

        public void Type(string text)
        {
            Window.KeyTextInput(text);
            HeadlessTestHelpers.Render();
        }

        public void Press(Key key, PhysicalKey physicalKey)
        {
            Window.KeyPress(key, RawInputModifiers.None, physicalKey, null);
            HeadlessTestHelpers.Render();
        }

        // Clicks the pin of a font's row with the pointer, which shows the pin once it is over the row.
        public void ClickPin(string name)
        {
            Control row = List.GetRealizedContainers()
                .Single(row => ((PinnableLibraryItem)row.DataContext!).DisplayName == name);
            Window.MouseMove(HeadlessTestHelpers.Center(row, Window));
            HeadlessTestHelpers.Render();
            HeadlessTestHelpers.Click(PinOf(row));
        }

        private static ToggleButton PinOf(Control row)
        {
            return row.GetVisualDescendants().OfType<ToggleButton>().Single(button => button.Name == "ToggleButton");
        }

        public void Dispose()
        {
            Flyout.Hide();
            _host.Dispose();
        }
    }
}
