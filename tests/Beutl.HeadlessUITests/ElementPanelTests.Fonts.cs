using System.Text;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Media;
using Beutl.Testing.Headless;
using Microsoft.Extensions.DependencyInjection;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

// The fields for what the font of a text has to choose from: its weight, its other axes and its OpenType features. The font
// "Beutl Test Axes" has the axes wght (100 to 900), wdth (50 to 200) and GRAD, which it hides, and the features liga, palt,
// ss01 and tnum.
public sealed partial class ElementPanelTests
{
    private static readonly FontFamily s_axesFont = new("Beutl Test Axes");
    private static readonly FontFamily s_plainFont = new("Roboto");

    [AvaloniaTest]
    public async Task A_font_shows_the_fields_for_what_it_has_and_the_fields_above_stay()
    {
        using Panel_ panel = await OpenTextAsync(s_plainFont);
        var text = (TextBlock)panel.Object;
        string[] before = FieldNames(panel);
        Assert.Multiple(() =>
        {
            Assert.That(panel.View.GetVisualDescendants().OfType<FontAxesEditor>(), Is.Empty);
            Assert.That(panel.Field(text.FontWeight), Is.InstanceOf<EnumEditor>(), "Its weights have names alone.");
        });

        text.FontFamily.Value = s_axesFont;
        HeadlessTestHelpers.Render(4);

        FontAxisEditorViewModel width = Axes(panel).Fields.Cast<FontAxisEditorViewModel>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(width.HeaderWithoutUnit, Is.EqualTo(GraphicsStrings.FontAxis_Width), "The hidden axis has no field.");
            Assert.That(width.Value.Value, Is.EqualTo(100));
            Assert.That(panel.Field(text.FontWeight), Is.InstanceOf<NumberSliderEditor<int>>());
            Assert.That(FieldNames(panel).Take(before.Length - 1), Is.EqualTo(before.SkipLast(1)));
            Assert.That(text.FontVariations, Is.Empty, "Showing a text does not change it.");
        });

        var replaced = (NumberSliderEditor<int>)panel.Field(text.FontWeight);
        text.FontFamily.Value = s_plainFont;
        HeadlessTestHelpers.Render(4);
        Assert.Multiple(() =>
        {
            Assert.That(FieldNames(panel), Is.EqualTo(before));
            Assert.That(panel.Field(text.FontWeight), Is.InstanceOf<EnumEditor>());
        });

        replaced.Maximum = 1;
        text.FontFamily.Value = s_axesFont;
        HeadlessTestHelpers.Render(4);
        Assert.Multiple(() =>
        {
            Assert.That(((NumberSliderEditor<int>)panel.Field(text.FontWeight)).Maximum, Is.EqualTo(900));
            Assert.That(replaced.Maximum, Is.EqualTo(1), "Nothing holds on to a number that has gone.");
        });
    }

    [AvaloniaTest]
    public async Task An_axis_joins_the_text_with_the_first_edit_and_stops_at_its_ends()
    {
        using Panel_ panel = await OpenTextAsync(s_axesFont);
        var text = (TextBlock)panel.Object;
        PropertyEditorViewModel width = WidthField(panel);

        panel.Type(width, "150");
        Assert.Multiple(() =>
        {
            Assert.That(text.FontVariations.Select(item => (item.Axis.Value, item.Value.Value)), Is.EqualTo(new[] { ("wdth", 150f) }));
            Assert.That(WidthField(panel), Is.SameAs(width), "The field that was edited stays.");
        });

        panel.Type(width, "900");
        Assert.That(text.FontVariations[0].Value.Value, Is.EqualTo(200));

        panel.History.Undo();
        panel.History.Undo();
        HeadlessTestHelpers.Render(2);
        Assert.That(text.FontVariations, Is.Empty);

        panel.Type(WidthField(panel), "75");
        Assert.That(text.FontVariations.Single().Value.Value, Is.EqualTo(75), "The field works again after the undo.");

        WidthField(panel).Reset();
        Assert.That(text.FontVariations.Single().Value.Value, Is.EqualTo(100), "It goes back to where the font starts, not to 0.");
    }

    [AvaloniaTest]
    public async Task An_axis_and_the_weight_take_keyframes()
    {
        using Panel_ panel = await OpenTextAsync(s_axesFont);
        var text = (TextBlock)panel.Object;

        WidthField(panel).StartAnimation(panel.Clock.CurrentTime.Value);
        panel.Editor(text.FontWeight).StartAnimation(panel.Clock.CurrentTime.Value);

        Assert.Multiple(() =>
        {
            Assert.That(text.FontVariations.Single().Value.GetPropertyAnimation(), Is.InstanceOf<KeyFrameAnimation<float>>());
            Assert.That(((KeyFrameAnimation<FontWeight>)text.FontWeight.GetPropertyAnimation()!).KeyFrames, Has.Count.EqualTo(1));
        });

        panel.Clock.Seek(MediaTime.FromSeconds(1));
        HeadlessTestHelpers.Render(3);
        panel.Type(text.FontWeight, "900");
        panel.Clock.Seek(MediaTime.FromSeconds(0.5));
        HeadlessTestHelpers.Render(3);
        Assert.That(panel.Field(text.FontWeight).GetVisualDescendants().OfType<TextBox>().First().Text, Is.EqualTo("650"));
    }

    [AvaloniaTest]
    public async Task The_weight_of_a_variable_font_is_typed_or_chosen_by_name()
    {
        using Panel_ panel = await OpenTextAsync(s_axesFont);
        var text = (TextBlock)panel.Object;

        panel.Type(text.FontWeight, "640");
        Assert.That((int)text.FontWeight.Value, Is.EqualTo(640));
        panel.Type(text.FontWeight, "2000");
        Assert.That((int)text.FontWeight.Value, Is.EqualTo(900), "The axis ends there.");

        Button arrow = panel.Field(text.FontWeight).GetVisualDescendants().OfType<Button>()
            .Single(button => button.Content is FluentIcons.Avalonia.Fluent.FluentIcon { Icon: FluentIcons.Common.Icon.ChevronDown });
        HeadlessTestHelpers.Click(arrow);
        HeadlessTestHelpers.Render(3);
        ToggleButton[] names = [.. OpenList(panel).GetVisualDescendants().OfType<ToggleButton>()];
        Assert.Multiple(() =>
        {
            Assert.That(names.Select(row => row.Tag), Is.EqualTo(new object[] { 100, 200, 300, 350, 400, 500, 600, 700, 800, 900 }),
                "950 lies past the end of the axis.");
            Assert.That(names.Where(row => row.IsChecked == true).Select(row => row.Tag), Is.EqualTo(new object[] { 900 }));
        });

        HeadlessTestHelpers.Click(names.Single(row => Equals(row.Tag, 700)));
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(text.FontWeight.Value, Is.EqualTo(FontWeight.Bold));
            Assert.That(panel.History.HasPendingOperations, Is.False);
            Assert.That(panel.View.GetVisualDescendants().OfType<FontWeightField>().Single().IsEffectivelyVisible, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task The_names_of_the_weights_still_choose_one_of_a_plain_font()
    {
        using Panel_ panel = await OpenTextAsync(s_plainFont);
        var text = (TextBlock)panel.Object;
        text.FontWeight.Value = (FontWeight)437;
        panel.History.Commit("test setup");
        HeadlessTestHelpers.Render(3);
        ComboBox choice = panel.Field(text.FontWeight).GetVisualDescendants().OfType<ComboBox>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(((EnumItem)choice.SelectedItem!).Value, Is.EqualTo(FontWeight.Regular), "The nearest one with a name.");
            Assert.That((int)text.FontWeight.Value, Is.EqualTo(437), "Showing it is no edit.");
        });

        choice.SelectedItem = choice.Items.Cast<EnumItem>().Single(item => item.Value is FontWeight.Medium);
        HeadlessTestHelpers.Render(2);
        Assert.That(text.FontWeight.Value, Is.EqualTo(FontWeight.Medium));
        panel.History.Undo();
        Assert.That((int)text.FontWeight.Value, Is.EqualTo(437));
    }

    [AvaloniaTest]
    public async Task The_features_of_the_font_are_turned_on_and_off_in_a_list_that_stays_open()
    {
        using Panel_ panel = await OpenTextAsync(s_axesFont);
        var text = (TextBlock)panel.Object;
        var field = (FontFeaturesEditor)panel.Field(text.FontFeatures);
        Assert.That(field.Text, Is.EqualTo(StatusStrings.None));

        HeadlessTestHelpers.Click(field);
        HeadlessTestHelpers.Render(3);
        Control list = OpenList(panel);
        Assert.That(Rows().Select(row => (row.Content, row.IsChecked)), Is.EqualTo(new (object?, bool?)[]
        {
            (GraphicsStrings.FontFeature_ProportionalMetrics, false),
            (GraphicsStrings.FontFeature_TabularFigures, false),
            (GraphicsStrings.FontFeature_StandardLigatures, true),
            // The font has its own name for the set, in more than one language.
            (System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ja" ? "\u4E38" : "Round", false),
        }));

        ToggleButton[] rows = Rows();
        HeadlessTestHelpers.Click(rows[1]);
        HeadlessTestHelpers.Click(rows[2]);
        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(text.FontFeatures.Value, Is.EqualTo(new FontFeatures([new("tnum", 1), new("liga", 0)])));
            Assert.That(Rows(), Is.EqualTo(rows), "The list stays as it is under the pointer.");
            Assert.That(field.Text, Does.Contain(GraphicsStrings.FontFeature_TabularFigures)
                .And.Contain($"{GraphicsStrings.FontFeature_StandardLigatures}: {Strings.Off}"));
        });

        HeadlessTestHelpers.Click(rows[2]);
        Assert.That(text.FontFeatures.Value, Is.EqualTo(new FontFeatures([new("tnum", 1)])), "What is so by itself is not saved.");
        panel.History.Undo();
        panel.History.Undo();
        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(text.FontFeatures.Value, Is.EqualTo(new FontFeatures([new("tnum", 1)])));
            Assert.That(rows[1].IsChecked, Is.True, "An undo shows in the open list.");
        });

        ToggleButton[] Rows() => [.. list.GetVisualDescendants().OfType<ToggleButton>()];
    }

    [AvaloniaTest]
    public async Task A_feature_that_is_set_stays_in_the_list_of_a_font_without_it()
    {
        using Panel_ panel = await OpenTextAsync(s_axesFont);
        var text = (TextBlock)panel.Object;
        text.FontFeatures.Value = new FontFeatures([new("zero", 1), new("HOPE", 1)]);
        HeadlessTestHelpers.Render(2);

        var editor = (FontFeaturesEditorViewModel)panel.Editor(text.FontFeatures);
        Assert.That(editor.Groups.Value.SelectMany(group => group.Rows).Where(row => row.IsOn && !row.Choice.IsOnByDefault).Select(row => row.Name),
            Is.EqualTo(new[] { GraphicsStrings.FontFeature_SlashedZero, "HOPE" }));
    }

    [AvaloniaTest]
    public async Task A_feature_that_is_set_for_columns_alone_can_be_taken_away()
    {
        using Panel_ panel = await OpenTextAsync(s_axesFont);
        var text = (TextBlock)panel.Object;
        var editor = (FontFeaturesEditorViewModel)panel.Editor(text.FontFeatures);
        Assert.That(Tags(), Does.Contain("palt").And.Not.Contain("vpal"), "The one for a row stands for both.");

        text.FontFeatures.Value = new FontFeatures([new("vpal", 1)]);
        HeadlessTestHelpers.Render(2);
        Assert.That(Tags(), Does.Contain("palt").And.Contain("vpal"));

        editor.Groups.Value.SelectMany(group => group.Rows).Single(row => row.Choice.Tag == "vpal").IsOn = false;
        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(text.FontFeatures.Value, Is.EqualTo(FontFeatures.Empty));
            Assert.That(Tags(), Does.Not.Contain("vpal"));
        });

        string[] Tags() => [.. editor.Groups.Value.SelectMany(group => group.Rows).Select(row => row.Choice.Tag)];
    }

    [AvaloniaTest]
    public async Task Another_font_with_the_same_features_shows_its_own_names_for_them()
    {
        using Panel_ panel = await OpenTextAsync(s_axesFont);
        var text = (TextBlock)panel.Object;
        text.FontFeatures.Value = new FontFeatures([new("ss01", 1)]);
        using (var other = new MemoryStream(RenameAxesFont()))
            panel.EditorContext.GetRequiredService<FontManager>().AddFont(other);
        HeadlessTestHelpers.Settle();
        HeadlessTestHelpers.Render(4);

        text.FontFamily.Value = new FontFamily("Beutl Test Cube");
        HeadlessTestHelpers.Render(4);

        var editor = (FontFeaturesEditorViewModel)panel.Editor(text.FontFeatures);
        Assert.Multiple(() =>
        {
            Assert.That(editor.Groups.Value.SelectMany(group => group.Rows).Single(row => row.Choice.Tag == "ss01").Name,
                Is.EqualTo("Boxed").Or.EqualTo("\u89D2"));
            Assert.That(editor.Summary.Value, Is.EqualTo("Boxed").Or.EqualTo("\u89D2"));
        });
    }

    // The test font under another name, and with other names for its set.
    private static byte[] RenameAxesFont()
    {
        using Stream stream = typeof(ElementPanelTests).Assembly.GetManifestResourceStream("FontWithAxes.ttf")!;
        var font = new byte[stream.Length];
        stream.ReadExactly(font);
        foreach ((string from, string to) in new[]
            { ("Beutl Test Axes", "Beutl Test Cube"), ("BeutlTestAxes", "BeutlTestCube"), ("Round", "Boxed"), ("\u4E38", "\u89D2") })
        {
            Encoding names = Encoding.BigEndianUnicode;
            names.GetBytes(to).CopyTo(font, font.AsSpan().IndexOf(names.GetBytes(from)));
        }
        return font;
    }

    [AvaloniaTest]
    public async Task Several_texts_take_an_axis_and_a_feature_together()
    {
        using Panel_ panel = await Panel_.OpenAsync(CreateText, CreateText);
        AddFont(panel);

        panel.Type(WidthField(panel), "150");
        ((FontFeaturesEditorViewModel)panel.Editor(((TextBlock)panel.Object).FontFeatures)).Groups.Value
            .SelectMany(group => group.Rows).Single(row => row.Choice.Tag == "tnum").IsOn = true;

        Assert.Multiple(() =>
        {
            foreach (TextBlock text in panel.Elements.Select(element => element.Objects[0]).Cast<TextBlock>())
            {
                Assert.That(text.FontVariations.Select(item => (item.Axis.Value, item.Value.Value)), Is.EqualTo(new[] { ("wdth", 150f) }));
                Assert.That(text.FontFeatures.Value.Find("tnum"), Is.EqualTo(1));
            }
        });

        static TextBlock CreateText() => new() { Text = { Value = "00:12.34" }, FontFamily = { Value = s_axesFont } };
    }

    [AvaloniaTest]
    public async Task Several_texts_keep_the_other_features_each_of_them_sets()
    {
        using Panel_ panel = await Panel_.OpenAsync(
            () => CreateText([new("zero", 1)]), () => CreateText([new("liga", 0), new("pnum", 1)]));
        AddFont(panel);

        ((FontFeaturesEditorViewModel)panel.Editor(((TextBlock)panel.Object).FontFeatures)).Groups.Value
            .SelectMany(group => group.Rows).Single(row => row.Choice.Tag == "tnum").IsOn = true;
        Assert.That(Features(), Is.EqualTo(new FontFeatures[] { new([new("zero", 1), new("tnum", 1)]), new([new("liga", 0), new("tnum", 1)]) }),
            "Figures of one width take the place of proportional ones.");

        panel.History.Undo();
        Assert.That(Features(), Is.EqualTo(new FontFeatures[] { new([new("zero", 1)]), new([new("liga", 0), new("pnum", 1)]) }));

        FontFeatures?[] Features()
            => [.. panel.Elements.Select(element => element.Objects[0]).Cast<TextBlock>().Select(text => text.FontFeatures.Value)];

        static TextBlock CreateText(FontFeature[] features)
            => new() { FontFamily = { Value = s_axesFont }, FontFeatures = { Value = new FontFeatures(features) } };
    }

    [AvaloniaTest]
    public async Task The_window_of_a_movement_has_the_weight_as_a_number_too()
    {
        using Panel_ panel = await OpenTextAsync(s_axesFont);
        var text = (TextBlock)panel.Object;
        text.FontWeight.SetPropertyAnimation(new KeyFrameAnimation<FontWeight>
        {
            KeyFrames =
            {
                new KeyFrame<FontWeight> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = FontWeight.Regular } },
                new KeyFrame<FontWeight> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = (FontWeight)437 } },
            },
        });
        panel.History.Commit("test setup");
        panel.Clock.Seek(MediaTime.FromSeconds(0.5));
        HeadlessTestHelpers.Render(4);

        HeadlessTestHelpers.Click(panel.Field(text.FontWeight).GetVisualDescendants().OfType<MovementButton>().Single());
        HeadlessTestHelpers.Render(4);
        Assert.That(Shown<MovementView>(panel)!.GetVisualDescendants().OfType<NumberSliderEditor<int>>().Select(editor => editor.Text),
            Is.EqualTo(new[] { "400", "437" }));
    }

    [AvaloniaTest]
    public async Task Features_that_a_scene_gives_to_its_texts_can_be_any()
    {
        using Panel_ panel = await OpenTextAsync(s_axesFont);
        var text = (TextBlock)panel.Object;
        panel.Editor(text.FontFeatures).LinkToNewSceneInput();
        HeadlessTestHelpers.Render(4);

        var editor = (FontFeaturesEditorViewModel)panel.View.GetVisualDescendants().OfType<FontFeaturesEditor>()
            .Single(field => field.IsEffectivelyVisible).DataContext!;
        editor.Groups.Value.SelectMany(group => group.Rows).Single(row => row.Choice.Tag == "zero").IsOn = true;

        Assert.That(text.FontFeatures.Evaluate(new EvaluationContext(MediaTime.Zero)), Is.EqualTo(new FontFeatures([new("zero", 1)])));
    }

    [AvaloniaTest]
    public async Task The_fields_follow_a_font_that_the_scene_gives_to_its_texts()
    {
        using Panel_ panel = await OpenTextAsync(s_plainFont);
        var text = (TextBlock)panel.Object;
        panel.Editor(text.FontFamily).LinkToNewSceneInput();
        HeadlessTestHelpers.Render(4);
        var weight = (FontWeightEditorViewModel)panel.Editor(text.FontWeight);
        Assert.That(weight.Axis.Value, Is.Null);

        var given = (IProperty<FontFamily>)PropertyLinks.FindEdited(text.FontFamily)!;
        Assert.That(given, Is.Not.SameAs(text.FontFamily));
        given.Value = s_axesFont;
        HeadlessTestHelpers.Render(4);
        Assert.That(weight.Axis.Value?.Maximum, Is.EqualTo(900));
        Assert.That(Axes(panel).Fields, Is.Not.Empty);
    }

    [AvaloniaTest]
    public async Task The_fields_of_a_font_stand_on_the_lines_of_the_panel()
    {
        using Panel_ panel = await OpenTextAsync(s_axesFont);

        Assert.That(OffTheLines(panel.View), Is.Empty);
    }

    private static async Task<Panel_> OpenTextAsync(FontFamily font)
    {
        Panel_ panel = await Panel_.OpenAsync(() => new TextBlock { Text = { Value = "00:12.34" }, FontFamily = { Value = font } });
        AddFont(panel);
        return panel;
    }

    private static void AddFont(Panel_ panel)
    {
        FontManager fonts = panel.EditorContext.GetRequiredService<FontManager>();
        foreach (string name in new[] { "FontWithAxes.ttf", "ProjectFontSecondFixture.ttf" })
        {
            using Stream stream = typeof(ElementPanelTests).Assembly.GetManifestResourceStream(name)!;
            fonts.AddFont(stream);
        }

        HeadlessTestHelpers.Settle();
        HeadlessTestHelpers.Render(4);
    }

    private static FontAxesEditorViewModel Axes(Panel_ panel)
        => ((FieldsSectionViewModel)panel.Sections[0]).Fields.OfType<FontAxesEditorViewModel>().Single();

    private static PropertyEditorViewModel WidthField(Panel_ panel) => (PropertyEditorViewModel)Axes(panel).Fields[0];

    private static string[] FieldNames(Panel_ panel)
        => [.. ((FieldsSectionViewModel)panel.Sections[0]).Fields.Cast<PropertyEditorViewModel>().Select(field => field.HeaderWithoutUnit)];

    private static Control OpenList(Panel_ panel)
        => panel.Window.GetVisualDescendants().OfType<FlyoutPresenter>().LastOrDefault()
            ?? (Control)OverlayLayer.GetOverlayLayer(panel.Window)!.GetVisualDescendants().OfType<FlyoutPresenter>().Last();
}
