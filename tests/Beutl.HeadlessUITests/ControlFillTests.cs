using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Beutl.Configuration;
using Beutl.Controls.Styling;
using FluentAvalonia.Styling;

namespace Beutl.HeadlessUITests;

// The boxes, buttons and switches of every screen take the faint fills of the fields in the property panel. Dark is the border
// theme here, whose own keys would win over these.
[TestFixture]
public sealed class ControlFillTests
{
    private static FluentAvaloniaTheme Fluent => Application.Current!.Styles.OfType<FluentAvaloniaTheme>().Single();

    [AvaloniaTest]
    public void Every_key_is_one_that_FluentAvalonia_has_and_gives_the_brush_of_a_field([Values] bool light)
    {
        ThemeVariant theme = light ? ThemeVariant.Light : ThemeVariant.Dark;
        Application app = Application.Current!;
        Assert.Multiple(() =>
        {
            foreach ((string key, string brush) in ControlFillResources.Brushes)
            {
                Assert.That(Fluent.Resources.TryGetResource(key, theme, out _), Is.True, $"FluentAvalonia has no {key}.");
                Assert.That(app.TryGetResource(brush, theme, out object? expected), Is.True, brush);
                Assert.That(app.TryGetResource(key, theme, out object? actual), Is.True, key);
                Assert.That(actual, Is.SameAs(expected), key);
            }
        });
    }

    // The rest of the theme has the same steps, so a field beside a list or in a menu has the fill of what is around it.
    [AvaloniaTest]
    public void In_the_dark_mode_a_field_and_a_button_have_one_fill()
    {
        Assert.Multiple(() =>
        {
            foreach (string box in new[] { "PropertyField", "PropertyHeading" })
            {
                Assert.That(Dark($"{box}Background"), Is.EqualTo(Dark("ControlFillColorDefaultBrush")));
                Assert.That(Dark($"{box}BackgroundPointerOver"), Is.EqualTo(Dark("ControlFillColorSecondaryBrush")));
                Assert.That(Dark($"{box}BackgroundDisabled"), Is.EqualTo(Dark("ControlFillColorTertiaryBrush")));
            }

            Assert.That(Dark("ButtonBackgroundDisabled").A, Is.LessThan(Dark("ButtonBackground").A));
            Assert.That(Dark("PropertyHeadingBackgroundPressed"), Is.EqualTo(Dark("ControlFillColorTertiaryBrush")));
            Assert.That(Dark("SwitchOffBackground").A, Is.GreaterThan(Dark("PropertyHeadingBackgroundPointerOver").A),
                "What is switched off shows on a field and beside a button.");
        });
    }

    // The slider in a field lies over the fill of the field and adds what is missing to that under the pointer.
    [AvaloniaTest]
    public void In_the_dark_mode_a_slider_makes_its_field_as_strong_as_any_other_under_the_pointer()
    {
        double rest = Dark("PropertyFieldBackground").A / 255d;
        double added = Dark("ValueSliderFieldPointerOver").A / 255d;
        Assert.That(1 - ((1 - rest) * (1 - added)), Is.EqualTo(Dark("PropertyFieldBackgroundPointerOver").A / 255d).Within(0.003));
    }

    private static Color Dark(string key)
    {
        Assert.That(Application.Current!.TryGetResource(key, ThemeVariant.Dark, out object? value), Is.True, key);
        return ((ISolidColorBrush)value!).Color;
    }

    // A theme of an extension can give the track of a slider another brush than what is switched off.
    [AvaloniaTest]
    public void A_slider_takes_the_track_brush_of_a_theme_and_a_switch_its_off_brush([Values] bool light)
    {
        ThemeVariant variant = light ? ThemeVariant.Light : ThemeVariant.Dark;
        using var app = new ExtensionThemeScope(variant);
        var off = new SolidColorBrush(Colors.Red);
        var track = new SolidColorBrush(Colors.Blue);
        object? fallback = Find("FillOffBrush");
        string[] sliders = ["SliderTrackFill", "SliderTrackFillPointerOver", "SliderTrackFillPressed"];
        string[] switches =
        [
            "SwitchOffBackground",
            .. ControlFillResources.Brushes.Where(pair => pair.Value == "SwitchOffBackground").Select(pair => pair.Key),
        ];

        Assert.Multiple(() =>
        {
            using (app.Apply(new ResourceDictionary { ["SwitchOffBackground"] = off, ["SliderTrackBackground"] = track }))
            {
                AssertBrush(sliders, track);
                AssertBrush(switches, off);
            }

            // Without a track of its own, a slider takes FillOffBrush, which the theme's switch brush fills.
            using (app.Apply(new ResourceDictionary { ["SwitchOffBackground"] = off }))
            {
                AssertBrush([.. sliders, "FillOffBrush"], off);
                AssertBrush(switches, off);
            }

            using (app.Apply(new ResourceDictionary()))
            {
                AssertBrush(sliders, fallback);
                AssertBrush(switches, fallback);
            }
        });

        object? Find(string key) => Application.Current!.TryGetResource(key, variant, out object? value) ? value : null;

        void AssertBrush(string[] keys, object? expected)
        {
            foreach (string key in keys)
                Assert.That(Find(key), Is.Not.Null.And.SameAs(expected), key);
        }
    }

    // A theme of an extension can give the headings and buttons other brushes than the fields.
    [AvaloniaTest]
    public void A_heading_and_a_button_take_the_heading_brushes_of_a_theme_and_a_field_its_field_brushes([Values] bool light)
    {
        ThemeVariant variant = light ? ThemeVariant.Light : ThemeVariant.Dark;
        using var app = new ExtensionThemeScope(variant);
        string[] states = ["", "PointerOver", "Pressed", "Disabled"];
        // A field has no pressed look of its own, and what is pressed or disabled takes FillPressedBrush from the disabled field.
        var fields = new Dictionary<string, SolidColorBrush>
        {
            [""] = new(Colors.Red),
            ["PointerOver"] = new(Colors.OrangeRed),
            ["Disabled"] = new(Colors.DarkRed),
        };
        var headings = states.ToDictionary(state => state, _ => new SolidColorBrush(Colors.Blue));
        (string Key, string State)[] buttons =
        [
            ("ExpanderHeaderBackground", ""),
            .. from button in (string[])["Button", "RepeatButton", "ToggleButton", "SplitButton"]
               from state in states
               select ($"{button}Background{state}", state),
        ];
        (string Token, string State)[] tokens = [("FillRestBrush", ""), ("FillHoverBrush", "PointerOver"), ("FillPressedBrush", "Disabled")];
        (string Key, string State)[] boxes =
        [
            .. from pair in ControlFillResources.Brushes
               from token in tokens
               where pair.Value == token.Token
               select (pair.Key, token.State),
        ];
        var fallbacks = tokens.ToDictionary(pair => pair.State, pair => Find(pair.Token));
        Assert.That(buttons, Has.Length.EqualTo(17));
        Assert.That(boxes, Is.Not.Empty);

        ResourceDictionary Theme(bool withHeadings)
        {
            var theme = new ResourceDictionary();
            foreach ((string state, SolidColorBrush brush) in fields)
                theme[$"PropertyFieldBackground{state}"] = brush;
            if (withHeadings)
            {
                foreach ((string state, SolidColorBrush brush) in headings)
                    theme[$"PropertyHeadingBackground{state}"] = brush;
            }

            return theme;
        }

        static string Filled(string state) => state == "Pressed" ? "Disabled" : state;

        Assert.Multiple(() =>
        {
            using (app.Apply(Theme(withHeadings: true)))
            {
                AssertBrushes(buttons, state => headings[state]);
                AssertBrushes(boxes, state => fields[state]);
            }

            // Without headings of its own, a button takes the tokens, which the theme's field brushes fill.
            using (app.Apply(Theme(withHeadings: false)))
            {
                AssertBrushes(buttons, state => fields[Filled(state)]);
                AssertBrushes(boxes, state => fields[state]);
            }

            using (app.Apply(new ResourceDictionary()))
            {
                AssertBrushes(buttons, state => fallbacks[Filled(state)]);
                AssertBrushes(boxes, state => fallbacks[state]);
            }
        });

        object? Find(string key) => Application.Current!.TryGetResource(key, variant, out object? value) ? value : null;

        void AssertBrushes((string Key, string State)[] keys, Func<string, object?> expected)
        {
            foreach ((string key, string state) in keys)
                Assert.That(Find(key), Is.Not.Null.And.SameAs(expected(state)), key);
        }
    }

    // It draws borders, which are all that shows a box there. Only the outline of the box being edited is not its own.
    [AvaloniaTest]
    public void High_contrast_keeps_the_brushes_of_FluentAvalonia()
    {
        ThemeVariant theme = FluentAvaloniaTheme.HighContrastTheme;
        Assert.Multiple(() =>
        {
            foreach (string key in ControlFillResources.Brushes.Keys.Except(["TextControlBorderBrushFocused"]))
            {
                Fluent.TryGetResource(key, theme, out object? expected);
                Application.Current!.TryGetResource(key, theme, out object? actual);
                Assert.That(actual, Is.Not.Null.And.SameAs(expected), key);
            }
        });
    }

    // They include only a part of Beutl's styles.
    [AvaloniaTest]
    public void The_package_tools_have_the_same_fills()
    {
        var tools = new PackageTools.UI.App(new GlobalConfiguration());
        tools.Initialize();
        Assert.Multiple(() =>
        {
            foreach ((string key, string brush) in ControlFillResources.Brushes)
            {
                Assert.That(tools.Resources.TryGetResource(key, ThemeVariant.Dark, out object? actual), Is.True, key);
                // The fills take the brushes of the running app, which is that of the tests here.
                Assert.That(tools.TryGetResource(brush, ThemeVariant.Dark, out _), Is.True, brush);
                Application.Current!.TryGetResource(brush, ThemeVariant.Dark, out object? expected);
                Assert.That(actual, Is.SameAs(expected), key);
            }

            // What makes the rows of a list and a progress ring readable in high contrast.
            Assert.That(tools.TryGetResource("FilledRowHighlight", FluentAvaloniaTheme.HighContrastTheme, out _), Is.True);
            Assert.That(
                Flatten(tools.Styles).OfType<Style>().SelectMany(style => style.Setters).OfType<Setter>().Select(setter => setter.Property),
                Is.SupersetOf(new AvaloniaProperty[] { HighContrast.RowHighlightProperty, HighContrast.ForegroundProperty }));
        });

        static IEnumerable<IStyle> Flatten(IEnumerable<IStyle> styles)
            => styles.SelectMany(style => style is Styles nested ? Flatten(nested) : [style]);
    }
}
