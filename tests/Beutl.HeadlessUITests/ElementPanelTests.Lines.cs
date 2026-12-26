using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Collections;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Primitives;
using Beutl.Media;
using Beutl.PropertyAdapters;
using Beutl.Services;
using Beutl.Testing.Headless;
using FluentAvalonia.Styling;
using FluentIcons.Avalonia.Fluent;
using Point = Avalonia.Point;
using Rect = Avalonia.Rect;
using Thickness = Avalonia.Thickness;

namespace Beutl.HeadlessUITests;

// Where the parts of the panel stand: names, values and icons share a few vertical lines, from the head to the innermost row.
public sealed partial class ElementPanelTests
{
    // Between a box and the edge of the panel, as in the other tabs, and between a box and what is in it.
    private const double Edge = 8;
    private const double Inset = 11;
    private const double Gap = 8;

    private static IEnumerable<TestCaseData> FilledObjects()
    {
        yield return Object("effects in a group", () =>
            new RectShape
            {
                FilterEffect =
                {
                    Value = new FilterEffectGroup
                    {
                        Children =
                        {
                            new DropShadow(),
                            new FilterEffectGroup { Children = { new DropShadow() } },
                        },
                    },
                },
            }
        );
        yield return Object("a moving color", () =>
        {
            var shadow = new DropShadow();
            ((IAnimatablePropertyAdapter)PropertyAdapterFactory.CreateAdapter(shadow.Color, shadow)).Animation =
                new KeyFrameAnimation<Color> { KeyFrames = { new KeyFrame<Color> { Value = { Value = Colors.Red } } } };
            return new RectShape
            {
                FilterEffect = { Value = shadow },
                Pen = { Value = new Pen { Thickness = { Value = 4 } } },
            };
        });
        yield return Object("objects of a scene", () => new Scene3D { Objects = { new Cube3D(), new Sphere3D() } });
        yield return Object("segments of a path", () =>
            new GeometryShape
            {
                Data =
                {
                    Value = new PathGeometry
                    {
                        Figures = { new PathFigure { Segments = { new LineSegment(), new CubicBezierSegment() } } },
                    },
                },
            }
        );
        yield return Object("pins of a puppet", () =>
            new RectShape { FilterEffect = { Value = new Puppet { Pins = { new PuppetPin(), new PuppetPin() } } } }
        );
        yield return Object("effects of a sound", () =>
            new SourceSound
            {
                Effect =
                {
                    Value = new AudioEffectGroup { Children = { new CompressorEffect(), new EqualizerEffect() } },
                },
            }
        );

        static TestCaseData Object(string name, Func<EngineObject> create) =>
            new TestCaseData(create).SetArgDisplayNames(name);
    }

    [AvaloniaTest]
    [TestCaseSource(nameof(FilledObjects))]
    public async Task Everything_stands_on_the_lines_of_the_panel_with_every_heading_open(Func<EngineObject> create)
    {
        using Panel_ panel = await Panel_.OpenAsync(create);
        panel.Window.Height = 3000;
        Assert.That(OpenHeadings(panel.View), Is.Positive);
        Assert.That(OffTheLines(panel.View), Is.Empty);
    }

    // An editor made for the list, or one nested in it, would keep the look it has there.
    [AvaloniaTest]
    [TestCase(KnownLibraryItemFormats.Drawable)]
    [TestCase(KnownLibraryItemFormats.Sound)]
    [TestCase(KnownLibraryItemFormats.FilterEffect)]
    [TestCase(KnownLibraryItemFormats.AudioEffect)]
    public async Task Every_editor_the_panel_can_show_is_a_field(string format)
    {
        Type[] types =
        [
            .. TestShell
                .Library.GetTypesFromFormat(format)
                .Distinct()
                .Where(type => !type.IsAbstract && type.GetConstructor(Type.EmptyTypes) is not null),
        ];
        bool isEffect = format is KnownLibraryItemFormats.FilterEffect or KnownLibraryItemFormats.AudioEffect;
        var old = new List<string>();
        var heavy = new List<string>();
        foreach (Type[] chunk in types.Chunk(isEffect ? 8 : 1))
        {
            using Panel_ panel = await Panel_.OpenAsync(() => Create(chunk));
            OpenHeadings(panel.View);
            old.AddRange(
                panel
                    .View.GetVisualDescendants()
                    .OfType<PropertyEditor>()
                    .Where(editor => editor.IsEffectivelyVisible && editor.EditorStyle != PropertyEditorStyle.Field)
                    .Select(editor =>
                        $"{string.Join(", ", chunk.Select(type => type.Name))}: {editor.GetType().Name} {editor.Header}"
                    )
            );
            heavy.AddRange(HeavyTexts(panel.View));
        }

        Assert.Multiple(() =>
        {
            Assert.That(types, Is.Not.Empty);
            Assert.That(old, Is.Empty);
            Assert.That(heavy, Is.Empty, "Every text has the same weight.");
        });

        EngineObject Create(Type[] chunk)
        {
            if (!isEffect)
                return (EngineObject)Activator.CreateInstance(chunk[0])!;
            if (format == KnownLibraryItemFormats.AudioEffect)
                return new SourceSound { Effect = { Value = Fill(new AudioEffectGroup(), group => group.Children) } };

            return new RectShape { FilterEffect = { Value = Fill(new FilterEffectGroup(), group => group.Children) } };

            TGroup Fill<TGroup, TEffect>(TGroup group, Func<TGroup, IList<TEffect>> children)
            {
                foreach (Type type in chunk)
                    children(group).Add((TEffect)Activator.CreateInstance(type)!);
                return group;
            }
        }
    }

    [AvaloniaTest]
    public async Task Fields_of_an_effect_in_a_group_keep_the_second_column()
    {
        var inner = new DropShadow();
        using Panel_ panel = await Panel_.OpenAsync(() =>
            new RectShape
            {
                FilterEffect =
                {
                    Value = new FilterEffectGroup { Children = { new FilterEffectGroup { Children = { inner } } } },
                },
            }
        );
        OpenHeadings(panel.View);
        var shape = (RectShape)panel.Object;
        Assert.Multiple(() =>
        {
            Assert.That(Left(Editor(panel.View, inner.Position)), Is.EqualTo(Left(panel.Field(shape.Width)) + Inset));
            Assert.That(Left(Editor(panel.View, inner.Sigma)), Is.EqualTo(Left(panel.Field(shape.Height))));
        });

        double Left(Control field) => field.TranslatePoint(default, panel.View)!.Value.X;
    }

    // So that the lines of the head and of the tab beside it meet.
    [AvaloniaTest]
    public async Task The_time_line_lies_where_the_bar_at_the_top_of_another_tab_ends()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        var bar = new ToolTabBar();
        var window = new Window { Content = new StackPanel { Children = { bar } } };
        window.Show();
        HeadlessTestHelpers.Render(2);
        ElementTimeLine line = panel.View.GetVisualDescendants().OfType<ElementTimeLine>().Single();
        Assert.That(
            line.TranslatePoint(new Point(0, line.Bounds.Height / 2), panel.View)!.Value.Y,
            Is.EqualTo(bar.Bounds.Height - bar.BorderThickness.Bottom / 2)
        );
        window.Close();
    }

    [AvaloniaTest]
    public async Task The_windows_of_the_fields_leave_as_much_room_around_them_as_the_panel()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        // The windows need more room than the panel.
        panel.Window.Width = 1200;
        panel.View.Width = 400;
        panel.View.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
        var shape = (RectShape)panel.Object;
        Animate(shape.Width, (0, 10), (1, 60), (2, 90));
        HeadlessTestHelpers.Render(3);
        var heavy = new List<string>();
        Assert.Multiple(() =>
        {
            Assert.That(
                new[] { Room<PenField>(), Room<OriginButton>(), Room<MovementButton>() },
                Is.All.EqualTo(new Thickness(Edge))
            );
            Assert.That(heavy, Is.Empty, "Every text has the same weight.");
        });

        // What the window that opener opens leaves around everything in it.
        Thickness Room<T>()
            where T : Control
        {
            T opener = panel.View.GetVisualDescendants().OfType<T>().First(control => control.IsEffectivelyVisible);
            HeadlessTestHelpers.Click(opener);
            HeadlessTestHelpers.Render(4);
            FlyoutPresenter window = panel.Window.GetVisualDescendants().OfType<FlyoutPresenter>().Single();
            heavy.AddRange(HeavyTexts(window));
            Rect inside = new Rect(window.Bounds.Size).Deflate(window.BorderThickness);
            Rect[] parts =
            [
                .. window
                    .GetVisualDescendants()
                    .OfType<Control>()
                    .Where(control =>
                        control is Button or Border { Name: "FieldBorder" }
                        && control.IsEffectivelyVisible
                        && control.FindAncestorOfType<ScrollBar>() is null
                    )
                    .Select(control =>
                        new Rect(control.Bounds.Size).TransformToAABB(control.TransformToVisual(window)!.Value)
                    ),
            ];
            Rect all = parts.Aggregate((one, other) => one.Union(other));
            panel.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            HeadlessTestHelpers.Render(4);
            return new Thickness(
                all.Left - inside.Left,
                all.Top - inside.Top,
                inside.Right - all.Right,
                inside.Bottom - all.Bottom
            );
        }
    }

    [AvaloniaTest]
    public async Task The_titles_and_the_list_of_all_properties_are_as_light_as_the_names()
    {
        using (Panel_ several = await Panel_.OpenAsync(() => new RectShape(), () => new RectShape()))
            Assert.That(HeavyTexts(several.View), Is.Empty);

        using Panel_ panel = await Panel_.OpenAsync(() =>
            new RectShape { FilterEffect = { Value = new FilterEffectGroup { Children = { new ColorGrading() } } } }
        );
        panel.Element.Objects.Add(new EllipseShape());
        HeadlessTestHelpers.Render(4);
        OpenHeadings(panel.View);
        Assert.That(HeavyTexts(panel.View), Is.Empty);

        panel.Tab.ShowsAllProperties.Value = true;
        HeadlessTestHelpers.Render(4);
        OpenHeadings(panel.View);
        Assert.That(HeavyTexts(panel.View), Is.Empty);
    }

    // The secondary text of the dark theme is too dim for a name on the fill of its field.
    [AvaloniaTest]
    public async Task Names_stand_out_more_than_other_secondary_text_in_the_dark_theme_alone()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        Avalonia.Controls.TextBlock name = panel
            .Field(((RectShape)panel.Object).Width)
            .GetVisualDescendants()
            .OfType<Avalonia.Controls.TextBlock>()
            .First(text => text.Name == "PART_HeaderTextBlock");
        Assert.Multiple(() =>
        {
            foreach (
                ThemeVariant theme in new[]
                {
                    ThemeVariant.Light,
                    FluentAvaloniaTheme.HighContrastTheme,
                    ThemeVariant.Dark,
                }
            )
            {
                using ThemeVariantScope scope = ThemeVariantScope.Use(theme);
                HeadlessTestHelpers.Render(2);
                double shown = Luminance(name.Foreground);
                double secondary = Luminance(Text("Secondary"));
                if (theme == ThemeVariant.Dark)
                    Assert.That(
                        shown,
                        Is.GreaterThan(secondary + 10).And.LessThan(Luminance(Text("Primary")) - 10),
                        "Values stay the strongest."
                    );
                else
                    Assert.That(shown, Is.EqualTo(secondary), $"{theme}");

                object? Text(string rank) => panel.View.FindResource(theme, $"TextFillColor{rank}Brush");
            }
        });

        static double Luminance(object? brush)
        {
            Avalonia.Media.Color color = ((Avalonia.Media.ISolidColorBrush)brush!).Color;
            return color.A / 255d * (0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B);
        }
    }

    [AvaloniaTest]
    public async Task The_items_of_a_list_are_named_by_what_they_are()
    {
        var cube = new Cube3D();
        using Panel_ panel = await Panel_.OpenAsync(() => new Scene3D { Objects = { cube, new Sphere3D() } });
        OpenHeadings(panel.View);
        Assert.That(
            Names(),
            Is.EqualTo(
                new[]
                {
                    TypeDisplayHelpers.GetLocalizedName(typeof(Cube3D)),
                    TypeDisplayHelpers.GetLocalizedName(typeof(Sphere3D)),
                }
            )
        );

        cube.Name.Value = "Box";
        HeadlessTestHelpers.Render(2);
        Assert.That(Names().First(), Is.EqualTo("Box"));

        IEnumerable<object?> Names() =>
            panel
                .View.GetVisualDescendants()
                .OfType<CoreObjectListItemEditor>()
                .Select(row => row.FindControl<ToggleButton>("reorderHandle")!.Content);
    }

    [AvaloniaTest]
    public async Task A_dash_of_a_stroke_is_a_field_named_by_its_place_with_a_button_that_deletes_it()
    {
        var pen = new Pen
        {
            DashArray =
            {
                Value = new CoreList<float> { 4, 2.5f },
            },
        };
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape { Pen = { Value = pen } });
        HeadlessTestHelpers.Click(
            panel.View.GetVisualDescendants().OfType<PenField>().Single(field => field.IsEffectivelyVisible)
        );
        HeadlessTestHelpers.Render(4);
        Visual window = TopLevel.GetTopLevel(panel.View)!.GetVisualDescendants().OfType<OverlayPopupHost>().Single();
        OpenHeadings(window);
        Assert.That(Rows().Select(Describe), Is.EqualTo(new[] { "1: 4", "2: 2.5" }));

        HeadlessTestHelpers.Click(Rows()[0].GetVisualDescendants().OfType<Button>().Last());
        HeadlessTestHelpers.Render(4);
        Assert.Multiple(() =>
        {
            Assert.That(pen.DashArray.Value, Is.EqualTo(new[] { 2.5f }));
            Assert.That(Rows().Select(Describe), Is.EqualTo(new[] { "1: 2.5" }));
        });

        FieldListItem[] Rows() => [.. window.GetVisualDescendants().OfType<FieldListItem>()];

        string Describe(FieldListItem row)
        {
            PropertyEditor field = row.GetVisualDescendants().OfType<PropertyEditor>().Single();
            Assert.That(field.EditorStyle, Is.EqualTo(PropertyEditorStyle.Field));
            return $"{field.Header}: {field.GetVisualDescendants().OfType<TextBox>().Single().Text}";
        }
    }

    // Opens every heading, and those that come to light. Returns how many there were.
    private static int OpenHeadings(Visual root)
    {
        var opened = new HashSet<ToggleButton>();
        while (true)
        {
            ToggleButton[] shut =
            [
                .. root.GetVisualDescendants()
                    .OfType<ToggleButton>()
                    .Where(button =>
                        button.IsEffectivelyVisible
                        && button.IsChecked == false
                        && !opened.Contains(button)
                        && button.GetVisualDescendants().OfType<FluentIcon>().Any(icon => icon.Name == "Chevron")
                    ),
            ];
            if (shut.Length == 0)
                return opened.Count;

            foreach (ToggleButton button in shut)
            {
                opened.Add(button);
                button.IsChecked = true;
            }

            HeadlessTestHelpers.Render(4);
        }
    }

    // The texts that are not as light as the values are.
    private static IEnumerable<string> HeavyTexts(Visual root) =>
        root.GetVisualDescendants()
            .Where(visual => visual.IsEffectivelyVisible)
            .SelectMany(visual =>
                visual switch
                {
                    Avalonia.Controls.TextBlock { Inlines: { Count: > 0 } inlines } => inlines
                        .OfType<Avalonia.Controls.Documents.Run>()
                        .Select(run => (run.Text, run.FontWeight)),
                    Avalonia.Controls.TextBlock block => [(block.Text, block.FontWeight)],
                    TextPresenter presenter =>
                    [
                        (
                            presenter.Text,
                            presenter.GetValue(Avalonia.Controls.Documents.TextElement.FontWeightProperty)
                        ),
                    ],
                    _ => [],
                }
            )
            .Where(text => !string.IsNullOrEmpty(text.Text) && text.FontWeight != Avalonia.Media.FontWeight.Normal)
            .Select(text => text.Text!);

    // The texts and icons that neither start, end nor have their middle where those of the panel do.
    private static string[] OffTheLines(Control panel)
    {
        double column = (panel.Bounds.Width - 2 * Edge - Gap) / 2;
        double[] starts = [Edge, Edge + column + Gap];
        double[] ends = [Edge + column, panel.Bounds.Width - Edge];
        var off = new List<string>();
        foreach (Control control in panel.GetVisualDescendants().OfType<Control>())
        {
            if (!control.IsEffectivelyVisible || control.Bounds.Width <= 0 || HasPlaceOfItsOwn(control))
                continue;

            // Rows inside others start further in, but only in the first column.
            double[] from = [starts[0] + PropertyFieldPanel.GetIndent(control), starts[1]];
            (double start, double end)? text = control switch
            {
                Avalonia.Controls.TextBlock block when (block.Text ?? block.Inlines?.Text) is { Length: > 0 } => (
                    block.Padding.Left,
                    block.Padding.Left + block.TextLayout.Width
                ),
                TextPresenter { Text.Length: > 0 } presenter => (0, presenter.TextLayout.Width),
                _ => null,
            };
            if (text is { } shown)
            {
                double first = X(control, shown.start);
                double last = X(control, shown.end);
                // A title starts at the edge of the fields, a text in one at its inset, behind a grip or an arrow, or behind both, and
                // the name of the element behind its tile. Values end at the other edge, or before an icon.
                if (!IsAt(first, from, 0, Inset, 27, 28, 43) && !IsAt(last, ends, -12.5, -34.5))
                    off.Add(
                        $"{(control as Avalonia.Controls.TextBlock)?.Text ?? ((TextPresenter)control).Text} {first:0.#}..{last:0.#}"
                    );
            }
            else if (control is FluentIcon or OriginGlyph or Border { Name: "Swatch" or "swatch" })
            {
                double middle = X(control, control.Bounds.Width / 2);
                // A grip or an arrow, and the arrow after a grip; and the icons and colors that end a row, one after the other.
                if (!IsAt(middle, from, 13, 15, 31) && !IsAt(middle, ends, -18, -46, -74, -102))
                    off.Add(
                        $"{(control as FluentIcon)?.Icon.ToString() ?? control.Name ?? control.GetType().Name} {middle:0.#}"
                    );
            }
        }

        return [.. off];

        // At half the height, about which an arrow turns.
        double X(Control control, double x) =>
            control.TranslatePoint(new Point(x, control.Bounds.Height / 2), panel)!.Value.X;

        static bool IsAt(double x, double[] edges, params double[] offsets) =>
            edges.Any(edge => offsets.Any(offset => Math.Abs(edge + offset - x) <= 0.61));
    }

    // The tile of the head, the text in the middle of a button, one of several choices, the numbers of a field with more than one,
    // which have tests of their own, and a number whose unit ends the line.
    private static bool HasPlaceOfItsOwn(Control control) =>
        control.Name == "tileIcon"
        || control.FindAncestorOfType<Button>() is { Name: "ungroupButton" }
        || control.FindAncestorOfType<RadioButton>() is not null
        || control is TextPresenter && control.FindAncestorOfType<PropertyEditor>()?.UnitSymbol is not null
        || control.FindAncestorOfType<VectorEditorBase>() is { IsUniformValue: false }
            && control.Name != "PART_HeaderTextBlock";

    private static Control Editor(Visual root, IProperty property) =>
        root.GetVisualDescendants()
            .OfType<PropertyEditor>()
            .First(editor =>
                editor.IsEffectivelyVisible
                && (
                    editor.DataContext as Beutl.Editor.PropertyEditors.PropertyEditorViewModel
                )?.EngineProperties.Contains(property) == true
            );
}
