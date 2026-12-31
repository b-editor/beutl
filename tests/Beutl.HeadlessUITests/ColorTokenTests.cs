using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Beutl.Controls.Styling;
using Beutl.Controls.Styling.Themes;
using Beutl.Services;
using FluentAvalonia.Styling;

namespace Beutl.HeadlessUITests;

// The colors of Beutl by what they are for, and the keys of FluentAvalonia and Dock that take them. Dark is the border theme in this app;
// the classic one is read from the file.
[TestFixture]
public sealed partial class ColorTokenTests
{
    private static readonly Uri s_tokens = new("avares://Beutl.Controls/Styling/ColorTokens.axaml");

    private static Application App => Application.Current!;

    private static FluentAvaloniaTheme Fluent => App.Styles.OfType<FluentAvaloniaTheme>().Single();

    private static ResourceDictionary LoadTokens() => (ResourceDictionary)AvaloniaXamlLoader.Load(s_tokens, null)!;

    private static string[] TokensOf(ThemeVariant theme) => [.. ((ResourceDictionary)LoadTokens().ThemeDictionaries[theme]).Keys
        .OfType<string>().Where(key => !key.StartsWith("DataGrid") && key != "MainWindowBackground").Order()];

    [AvaloniaTest]
    public void Every_theme_has_every_token()
    {
        string[] light = TokensOf(ThemeVariant.Default);
        var border = (ResourceDictionary)AvaloniaXamlLoader.Load(BeutlDarkBorderTheme.ResourceUri, null)!;
        Assert.Multiple(() =>
        {
            Assert.That(light, Is.Not.Empty);
            Assert.That(TokensOf(ThemeVariant.Dark), Is.EqualTo(light), "Dark (Classic)");
            Assert.That(TokensOf(FluentAvaloniaTheme.HighContrastTheme), Is.EqualTo(light), "High contrast");
            Assert.That(light.Except(border.Keys.OfType<string>()), Is.Empty, "Dark");
        });
    }

    [AvaloniaTest]
    public void A_key_of_FluentAvalonia_or_Dock_takes_the_brush_of_its_token([Values] bool light)
    {
        ThemeVariant theme = light ? ThemeVariant.Light : ThemeVariant.Dark;
        Assert.Multiple(() =>
        {
            foreach ((string key, string token) in FluentColorResources.Brushes)
            {
                // The border theme has lines between the panels, in place of the gap that this key is for.
                if (!light && key == "DockSurfaceWorkbenchBrush") continue;

                Assert.That(Find(key, theme), Is.Not.Null.And.SameAs(Find(token, theme)), key);
            }

            foreach ((string key, string token) in FluentColorResources.Colors)
                Assert.That(Find(key, theme), Is.EqualTo(Solid(token, theme).Color), key);
        });
    }

    // A key that nothing has would read as a decision and change no pixel.
    [AvaloniaTest]
    public void Every_mapped_key_is_one_that_FluentAvalonia_or_Beutl_has()
    {
        Assert.That(FluentColorResources.Brushes.Keys.Concat(FluentColorResources.Colors.Keys)
            .Where(key => !key.StartsWith("Dock") && !key.StartsWith("GraphEditor") && key != "MainWindowBackground")
            // The theme itself also answers with what the app has.
            .Where(key => !Fluent.Resources.TryGetResource(key, ThemeVariant.Dark, out _)), Is.Empty);
    }

    [AvaloniaTest]
    public void Dark_classic_and_high_contrast_keep_the_brushes_of_FluentAvalonia()
    {
        ResourceDictionary tokens = LoadTokens();
        Assert.Multiple(() =>
        {
            foreach (string key in FluentColorResources.Brushes.Keys.Concat(FluentColorResources.Colors.Keys).Except(["MainWindowBackground"]))
            {
                Assert.That(tokens.TryGetResource(key, ThemeVariant.Dark, out _), Is.False, key);
                Assert.That(tokens.TryGetResource(key, FluentAvaloniaTheme.HighContrastTheme, out _), Is.False, key);
            }
        });
    }

    // A key of FluentAvalonia says where a color lies in Fluent, and has another meaning in the light theme than in the dark one.
    [Test]
    public void The_views_name_the_tokens_and_not_the_keys_of_FluentAvalonia()
    {
        DirectoryInfo? root = new(TestContext.CurrentContext.TestDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Beutl.slnx")))
            root = root.Parent;
        Assert.That(root, Is.Not.Null);

        // These say which color each key takes.
        string[] tables = ["BeutlDarkColors.axaml", "BeutlDarkBorder.axaml", "ColorTokens.axaml", "ControlFills.axaml", "TextOnAccentColors.axaml",
            "ControlFillResources.cs", "FluentColorResources.cs", "ThemeColorTokens.cs", "AccentResolution.cs", "DockFluent.axaml"];
        string[] files = [.. new[] { "Beutl", "Beutl.Controls", "Beutl.Editor.Components", "Beutl.PackageTools.UI" }
            .SelectMany(project => Directory.EnumerateFiles(Path.Combine(root!.FullName, "src", project), "*", SearchOption.AllDirectories))
            .Where(file => Path.GetExtension(file) is ".axaml" or ".cs" && !tables.Contains(Path.GetFileName(file)))
            .Where(file => !file.Split(Path.DirectorySeparatorChar).Any(part => part is "obj" or "bin"))];
        string[] found = [.. files.SelectMany(file => FluentBrush().Matches(File.ReadAllText(file))
            .Select(match => $"{Path.GetFileName(file)}: {match.Value}"))];

        Assert.That(files, Is.Not.Empty);
        Assert.That(found, Is.Empty);
    }

    // Those for what lies on a picture and behind a dialog have no token.
    [GeneratedRegex(@"\b(?!ControlOnImage|SmokeFill)\w*(FillColor|StrokeColor)\w*Brush\b")]
    private static partial Regex FluentBrush();

    // Themes of extensions named the keys of FluentAvalonia before the tokens were there.
    [AvaloniaTest]
    public void A_theme_that_names_only_FluentAvalonias_keys_gives_the_views_its_colors()
    {
        var text = new SolidColorBrush(Colors.Red);
        var panel = new SolidColorBrush(Colors.Green);
        var error = new SolidColorBrush(Colors.Blue);
        var own = new SolidColorBrush(Colors.Magenta);
        var theme = new ResourceDictionary
        {
            ["TextFillColorSecondaryBrush"] = text,
            ["SolidBackgroundFillColorBaseBrush"] = panel,
            ["SystemFillColorCriticalBrush"] = error,
            ["ErrorBrush"] = own,
        };

        IResourceProvider completed = ThemeColorTokens.Complete(theme, ThemeVariant.Dark);

        Assert.Multiple(() =>
        {
            Assert.That(Of("TextSecondaryBrush"), Is.SameAs(text));
            Assert.That(Of("SurfaceWindowBrush"), Is.SameAs(panel));
            Assert.That(Of("SurfacePanelBrush"), Is.SameAs(panel));
            Assert.That(Of("ErrorBrush"), Is.SameAs(own), "A token of the theme wins.");
            Assert.That(Of("TextFillColorSecondaryBrush"), Is.SameAs(text));
            Assert.That(Of("TextPrimaryBrush"), Is.Null, "What the theme leaves out comes from the theme that it is based on.");
        });

        object? Of(string key) => completed.TryGetResource(key, ThemeVariant.Dark, out object? value) ? value : null;
    }

    [AvaloniaTest]
    public void A_theme_with_every_token_is_taken_as_it_is()
    {
        var border = (ResourceDictionary)AvaloniaXamlLoader.Load(BeutlDarkBorderTheme.ResourceUri, null)!;
        Assert.That(ThemeColorTokens.Complete(border, ThemeVariant.Dark), Is.SameAs(border));
    }

    // A theme of an extension can name the color of the selected text on the accent color alone.
    [AvaloniaTest]
    public void The_color_of_the_selected_text_on_the_accent_stands_for_the_color_of_what_lies_on_it()
    {
        var selected = new SolidColorBrush(Colors.Red);
        var primary = new SolidColorBrush(Colors.Green);

        Assert.Multiple(() =>
        {
            Assert.That(OnAccent(new() { ["TextOnAccentFillColorSelectedTextBrush"] = selected }), Is.SameAs(selected));
            Assert.That(OnAccent(new()
            {
                ["TextOnAccentFillColorSelectedTextBrush"] = selected,
                ["TextOnAccentFillColorPrimaryBrush"] = primary,
            }), Is.SameAs(primary));
        });

        static object? OnAccent(ResourceDictionary theme)
            => ThemeColorTokens.Complete(theme, ThemeVariant.Dark).TryGetResource("OnAccentBrush", ThemeVariant.Dark, out object? value)
                ? value : null;
    }

    // Where a theme sets the color of a color key.
    public enum ColorPlace
    {
        Nowhere,
        Root,
        Light,
        LightAndDark,
        DefaultAndDark,
        Dark,
    }

    // A color key reads the token that it stands for, so as that token a brush that reads the key would read its own color. For the
    // variant shown, the key, the brush and the token have the color that the theme sets, or else that of the key in the base theme.
    // A theme with the base variant Default follows the system, which can show it in every variant.
    [AvaloniaTest]
    public void A_brush_of_a_theme_that_reads_a_color_key_takes_the_color_that_the_theme_sets_or_else_the_base_themes(
        [Values] ColorPlace place)
    {
        (string ColorKey, string Token, string BrushKey)[] pairs = [.. ColorKeyPairs()];
        Assert.That(pairs, Is.Not.Empty);

        Assert.Multiple(() =>
        {
            foreach ((ThemeVariant based, ThemeVariant shown) in ((ThemeVariant, ThemeVariant)[])
                     [
                         (ThemeVariant.Light, ThemeVariant.Light),
                         (ThemeVariant.Dark, ThemeVariant.Dark),
                         (ThemeVariant.Default, ThemeVariant.Light),
                         (ThemeVariant.Default, ThemeVariant.Dark),
                         (ThemeVariant.Default, FluentAvaloniaTheme.HighContrastTheme),
                     ])
            {
                using var app = new ExtensionThemeScope(shown);
                // High contrast inherits from the light variant.
                Color? set = shown == ThemeVariant.Dark ? ColorsOf(place).Dark : ColorsOf(place).Light;

                foreach ((string colorKey, string token, string brushKey) in pairs)
                {
                    Color expected = set ?? (Color)Find(colorKey, shown)!;
                    ResourceDictionary theme = Reading(brushKey, colorKey);
                    SetColor(theme, colorKey, place);
                    using (app.Apply(theme, based))
                    {
                        string combination = $"{brushKey} reading {colorKey}, as {token}, in a {based} theme shown {shown}, color set {place}";
                        Assert.That(Find(colorKey, shown), Is.EqualTo(expected), combination);
                        Assert.That(Solid(brushKey, shown).Color, Is.EqualTo(expected), combination);
                        Assert.That(Solid(token, shown).Color, Is.EqualTo(expected), combination);
                    }
                }
            }
        });
    }

    // A dictionary for a variant reads the color keys in that variant alone, so in dark the token is the brush that the theme has for
    // dark, not the one for Default. A token that the theme has for dark stays as well.
    [AvaloniaTest]
    public void A_theme_that_follows_the_system_keeps_what_it_has_for_dark()
    {
        using var app = new ExtensionThemeScope(ThemeVariant.Dark);
        Color fallback = (Color)Find("TextFillColorPrimary", ThemeVariant.Dark)!;
        var own = new SolidColorBrush(Colors.Magenta);
        ResourceDictionary withToken = Reading("TextFillColorPrimaryBrush", "TextFillColorPrimary");
        withToken.ThemeDictionaries[ThemeVariant.Dark] = new ResourceDictionary { ["TextPrimaryBrush"] = own };

        Assert.Multiple(() =>
        {
            using (app.Apply(LoadAsset("ColorKeyThemeDictionaries"), ThemeVariant.Default))
            {
                Assert.That(Solid("TextFillColorPrimaryBrush", ThemeVariant.Dark).Color, Is.EqualTo(fallback));
                Assert.That(Solid("TextPrimaryBrush", ThemeVariant.Dark).Color, Is.EqualTo(fallback));
            }

            using (app.Apply(withToken, ThemeVariant.Default))
                Assert.That(Find("TextPrimaryBrush", ThemeVariant.Dark), Is.SameAs(own));
        });
    }

    [AvaloniaTest]
    public void A_brush_of_a_theme_with_a_color_of_its_own_is_its_token([Values] bool light)
    {
        ThemeVariant variant = light ? ThemeVariant.Light : ThemeVariant.Dark;
        using var app = new ExtensionThemeScope(variant);

        Assert.Multiple(() =>
        {
            foreach ((string colorKey, string token, string brushKey) in ColorKeyPairs())
            {
                var brush = new SolidColorBrush(Colors.Magenta);
                // The color keys of the dark theme do not read the tokens.
                Color expected = light ? Colors.Magenta : (Color)Find(colorKey, variant)!;
                using (app.Apply(new ResourceDictionary { [brushKey] = brush }))
                {
                    string pair = $"{brushKey} as {token}, with {colorKey}";
                    Assert.That(Find(token, variant), Is.SameAs(brush), pair);
                    Assert.That(Find(colorKey, variant), Is.EqualTo(expected), pair);
                }
            }
        });
    }

    // Each color key with the token that answers for it and each brush key that fills that token.
    private static IEnumerable<(string ColorKey, string Token, string BrushKey)> ColorKeyPairs()
        => from color in FluentColorResources.Colors
           from filled in ThemeColorTokens.Keys
           where filled.Token == color.Value
           from brushKey in filled.Keys
           select (color.Key, color.Value, brushKey);

    // A theme that sets `brushKey` to a brush that reads `colorKey`, as a theme file does.
    private static ResourceDictionary Reading(string brushKey, string colorKey)
    {
        ResourceDictionary theme = LoadAsset("ColorKeyBrushes");
        Assert.That(theme.TryGetResource($"Reads.{colorKey}", null, out object? brush), Is.True, $"ColorKeyBrushes.axaml lacks {colorKey}.");
        theme[brushKey] = brush;
        return theme;
    }

    private static ResourceDictionary LoadAsset(string name)
        => (ResourceDictionary)AvaloniaXamlLoader.Load(new Uri($"avares://Beutl.HeadlessUITests/Assets/{name}.axaml"), null)!;

    // The colors that SetColor puts into a theme for light and for dark, or null where it puts none.
    private static (Color? Light, Color? Dark) ColorsOf(ColorPlace place)
    {
        Color light = Color.FromRgb(0xAA, 0x11, 0x11);
        Color dark = Color.FromRgb(0x11, 0xAA, 0x11);
        return place switch
        {
            ColorPlace.Root => (Colors.Magenta, Colors.Magenta),
            ColorPlace.Light => (light, null),
            ColorPlace.LightAndDark or ColorPlace.DefaultAndDark => (light, dark),
            ColorPlace.Dark => (null, dark),
            _ => (null, null),
        };
    }

    private static void SetColor(ResourceDictionary theme, string colorKey, ColorPlace place)
    {
        (Color? light, Color? dark) = ColorsOf(place);
        if (place == ColorPlace.Root)
        {
            theme[colorKey] = light!.Value;
            return;
        }

        if (light is { } inLight)
        {
            ThemeVariant variant = place == ColorPlace.DefaultAndDark ? ThemeVariant.Default : ThemeVariant.Light;
            theme.ThemeDictionaries[variant] = new ResourceDictionary { [colorKey] = inLight };
        }

        if (dark is { } inDark)
            theme.ThemeDictionaries[ThemeVariant.Dark] = new ResourceDictionary { [colorKey] = inDark };
    }

    // 4.5 to 1 is what WCAG asks of a text, and 3 to 1 of a mark. Disabled texts have no limit.
    [AvaloniaTest]
    public void Texts_and_marks_stand_out_from_their_surfaces([Values] bool light)
    {
        ThemeVariant theme = light ? ThemeVariant.Light : ThemeVariant.Dark;
        Color? accent = Fluent.CustomAccentColor;
        Fluent.CustomAccentColor = AccentResolution.DesignAccent;
        try
        {
            Assert.Multiple(() =>
            {
                foreach (string surface in new[] { "SurfacePanelBrush", "SurfacePopupBrush" })
                {
                    Color ground = Solid(surface, theme).Color;
                    foreach (string text in new[] { "TextPrimary", "TextFieldName", "TextSecondary", "AccentText", "Success", "Warning", "Error" })
                        AssertContrast(text, ground, 4.5);
                    foreach (string mark in new[] { "TextFaint", "Animated", "ToolRazor", "ToolSlip", "ToolRoll", "ToolSlide" })
                        AssertContrast(mark, ground, 3);
                }
            });
        }
        finally
        {
            Fluent.CustomAccentColor = accent;
        }

        void AssertContrast(string token, Color ground, double minimum)
        {
            double a = AccentResolution.RelativeLuminance(Solid($"{token}Brush", theme).Color);
            double b = AccentResolution.RelativeLuminance(ground);
            Assert.That((Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05), Is.GreaterThanOrEqualTo(minimum),
                $"{token} {Solid($"{token}Brush", theme).Color} on {ground}");
        }
    }

    private static object? Find(string key, ThemeVariant theme) => App.TryGetResource(key, theme, out object? value) ? value : null;

    private static ISolidColorBrush Solid(string key, ThemeVariant theme) => (ISolidColorBrush)Find(key, theme)!;
}
