using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using Beutl.Controls.Styling;
using Beutl.Testing.Headless;
using SkiaSharp;

namespace Beutl.E2ETests.Controls;

[TestFixture]
public class UiFontsTests
{
    private const string MixedText = "English · Español: áéíóú ñ · 日本語 · 简体中文 华 · 한국어 한글 · ɖ · ×…";
    private static readonly FontWeight[] s_weights =
    [
        FontWeight.Normal,
        FontWeight.Medium,
        FontWeight.SemiBold,
        FontWeight.Bold,
    ];

    [TestCase("en-US", "Noto Sans")]
    [TestCase("es", "Noto Sans")]
    [TestCase("es-MX", "Noto Sans")]
    [TestCase("ja", "Noto Sans JP")]
    [TestCase("ja-JP", "Noto Sans JP")]
    [TestCase("zh-CN", "Noto Sans SC")]
    [TestCase("ko-KR", "Noto Sans KR")]
    [TestCase("de-DE", "Noto Sans")]
    [TestCase("", "Noto Sans")]
    public void Noto_sans_is_first_and_selected_language_is_the_first_cjk_fallback(
        string cultureName,
        string primaryFamily
    )
    {
        var culture = CultureInfo.GetCultureInfo(cultureName);
        FontFamily family = UiFonts.GetFontFamily(culture);
        FontManagerOptions options = UiFonts.CreateFontManagerOptions(culture);
        string[] expected = ExpectedFamilyNames(primaryFamily);

        Assert.Multiple(() =>
        {
            Assert.That(family.Name, Is.EqualTo("Noto Sans"));
            Assert.That(family.FamilyNames, Is.EqualTo(expected));
            Assert.That(new FontFamily(options.DefaultFamilyName!).FamilyNames, Is.EqualTo(expected));
            Assert.That(options.FontFallbacks!.Select(fallback => fallback.FontFamily.Name), Is.EqualTo(expected));
        });
    }

    [AvaloniaTest]
    [TestCase("en-US")]
    [TestCase("ja-JP")]
    [TestCase("zh-CN")]
    [TestCase("ko-KR")]
    public void Shortcut_font_is_scoped_and_keeps_the_bundled_language_order(string cultureName)
    {
        var culture = CultureInfo.GetCultureInfo(cultureName);
        FontFamily family = UiFonts.GetFontFamily(culture);
        FontFamily shortcut = UiFonts.GetShortcutFontFamily(culture);
        string[] expected = OperatingSystem.IsMacOS()
            ? ["Lucida Grande", .. family.FamilyNames]
            : [.. family.FamilyNames];

        Assert.Multiple(() =>
        {
            Assert.That(shortcut.FamilyNames, Is.EqualTo(expected));
            Assert.That(
                UiFonts.CreateFontManagerOptions(culture).FontFallbacks!.Select(fallback => fallback.FontFamily.Name),
                Is.EqualTo(family.FamilyNames)
            );
        });
    }

    [AvaloniaTest]
    [TestCase("en-US", "Noto Sans")]
    [TestCase("es", "Noto Sans")]
    [TestCase("ja-JP", "Noto Sans JP")]
    [TestCase("zh-CN", "Noto Sans SC")]
    [TestCase("ko-KR", "Noto Sans KR")]
    public void Embedded_fonts_resolve_at_each_weight_and_cover_other_languages(
        string cultureName,
        string primaryFamily
    )
    {
        var culture = CultureInfo.GetCultureInfo(cultureName);
        FontManager manager = FontManager.Current;
        FontFamily selectedFamily = UiFonts.GetFontFamily(culture);
        foreach (FontWeight weight in s_weights)
        {
            var requested = new Typeface(selectedFamily, weight: weight);
            Assert.That(manager.TryGetGlyphTypeface(requested, out GlyphTypeface? latin), Is.True);
            GlyphTypeface latinTypeface = latin!;
            var fullPrimary = new Typeface(UiFonts.GetEmbeddedFontFamily(primaryFamily), weight: weight);
            Assert.That(manager.TryGetGlyphTypeface(fullPrimary, out GlyphTypeface? primary), Is.True);
            GlyphTypeface primaryTypeface = primary!;
            Assert.Multiple(() =>
            {
                Assert.That(GetFamilyName(latinTypeface), Is.EqualTo("Noto Sans"));
                Assert.That(latinTypeface.Weight, Is.EqualTo(weight));
                Assert.That(latinTypeface.FontSimulations, Is.EqualTo(FontSimulations.None));
                Assert.That(GetFamilyName(primaryTypeface), Is.EqualTo(primaryFamily));
                Assert.That(primaryTypeface.Weight, Is.EqualTo(weight));
                Assert.That(primaryTypeface.FontSimulations, Is.EqualTo(FontSimulations.None));
            });

            // Each of these characters is absent from the other three bundled families.
            foreach (
                (char character, string expected) in new[]
                {
                    ('ɖ', "Noto Sans"),
                    ('华', "Noto Sans SC"),
                    ('한', "Noto Sans KR"),
                }
            )
            {
                Assert.That(
                    manager.TryMatchCharacter(
                        character,
                        FontStyle.Normal,
                        weight,
                        FontStretch.Normal,
                        new FontFamily("Monospace"),
                        culture,
                        out Typeface fallback
                    ),
                    Is.True
                );
                Assert.That(fallback.FontFamily.Name, Is.EqualTo(expected));
                Assert.That(manager.TryGetGlyphTypeface(fallback, out GlyphTypeface? glyphTypeface), Is.True);
                Assert.That(glyphTypeface!.Weight, Is.EqualTo(weight));
                Assert.That(glyphTypeface.CharacterToGlyphMap.TryGetGlyph(character, out ushort glyph), Is.True);
                Assert.That(glyph, Is.Not.Zero);
            }
        }
    }

    // A glyph typeface can report a weight that Skia does not draw.
    [AvaloniaTest]
    [TestCase("Noto Sans", "Ag")]
    [TestCase("Noto Sans JP", "日本")]
    [TestCase("Noto Sans SC", "华语")]
    [TestCase("Noto Sans KR", "한글")]
    public void Each_weight_is_drawn_bolder_than_the_one_before(string familyName, string text)
    {
        FontFamily family = UiFonts.GetEmbeddedFontFamily(familyName);

        foreach (FontStyle style in new[] { FontStyle.Normal, FontStyle.Italic })
        {
            long[] ink = [.. s_weights.Select(weight => MeasureInk(text, new Typeface(family, style, weight)))];
            Assert.That(ink, Is.Ordered.Ascending.And.Unique, style.ToString());
        }
    }

    [AvaloniaTest]
    [TestCase("en-US")]
    [TestCase("ja-JP")]
    [TestCase("zh-CN")]
    [TestCase("ko-KR")]
    public void Noto_sans_priority_uses_latin_glyphs_for_punctuation_and_english(string cultureName)
    {
        var culture = CultureInfo.GetCultureInfo(cultureName);
        FontFamily family = UiFonts.GetFontFamily(culture);
        FontFamily latin = UiFonts.GetEmbeddedFontFamily("Noto Sans");

        foreach (FontWeight weight in s_weights)
        {
            var uiTypeface = new Typeface(family, weight: weight);
            var latinTypeface = new Typeface(latin, weight: weight);
            using var uiLayout = new TextLayout("English áéíóú", uiTypeface, 24, Brushes.Black);
            using var latinLayout = new TextLayout("English áéíóú", latinTypeface, 24, Brushes.Black);
            Assert.Multiple(() =>
            {
                Assert.That(GetGlyphAdvances("×…", uiTypeface), Is.EqualTo(GetGlyphAdvances("×…", latinTypeface)));
                Assert.That(
                    GetGlyphAdvances("English áéíóú", uiTypeface),
                    Is.EqualTo(GetGlyphAdvances("English áéíóú", latinTypeface))
                );
                Assert.That(uiLayout.Height, Is.EqualTo(latinLayout.Height));
            });
        }
    }

    [AvaloniaTest]
    [TestCase("en-US")]
    [TestCase("es")]
    [TestCase("ja-JP")]
    [TestCase("zh-CN")]
    [TestCase("ko-KR")]
    public void Shared_font_resources_render_mixed_language_controls_without_missing_glyphs(string cultureName)
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultureName);
            var fontResources = (ResourceDictionary)
                AvaloniaXamlLoader.Load(new Uri("avares://Beutl.Controls/Styling/Fonts.axaml"))!;
            var family = (FontFamily)fontResources["BeutlUIFontFamily"]!;
            var panel = new StackPanel { Margin = new Thickness(24), Spacing = 12 };
            panel.Children.Add(
                new TextBlock
                {
                    Text = CultureInfo.CurrentUICulture.NativeName,
                    FontFamily = family,
                    FontSize = 24,
                    FontWeight = FontWeight.SemiBold,
                }
            );
            panel.Children.Add(
                new TextBlock
                {
                    Text = "設定…    2×",
                    FontFamily = family,
                    FontSize = 32,
                    Margin = new Thickness(0, 4, 0, 8),
                }
            );
            TextBlock[] samples = s_weights
                .Select(weight => new TextBlock
                {
                    Text = MixedText,
                    FontFamily = family,
                    FontSize = 18,
                    FontWeight = weight,
                    TextWrapping = TextWrapping.Wrap,
                })
                .ToArray();
            foreach (TextBlock sample in samples)
                panel.Children.Add(sample);
            var window = new Window
            {
                Width = 780,
                Height = 460,
                Content = panel,
                RequestedThemeVariant = ThemeVariant.Dark,
            };
            window.Resources.MergedDictionaries.Add(fontResources);
            using var host = new ControlHost(window);
            HeadlessTestHelpers.Render(3);
            Assert.That(family, Is.EqualTo(UiFonts.GetFontFamily(CultureInfo.CurrentUICulture)));
            foreach (TextBlock sample in samples)
            {
                ShapedTextRun[] runs = sample
                    .TextLayout!.TextLines.SelectMany(line => line.TextRuns)
                    .OfType<ShapedTextRun>()
                    .ToArray();
                Assert.That(runs, Is.Not.Empty);
                Assert.That(
                    runs.SelectMany(run => run.GlyphRun.GlyphInfos).All(glyph => glyph.GlyphIndex != 0),
                    Is.True,
                    "Mixed-language text must not render .notdef."
                );
                Assert.That(
                    runs.Select(run => GetFamilyName(run.GlyphRun.GlyphTypeface)).Distinct(),
                    Is.SubsetOf(family.FamilyNames)
                );
            }

            if (Environment.GetEnvironmentVariable("BEUTL_UI_FONTS_CAPTURE_DIR") is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
                using var frame = window.CaptureRenderedFrame();
                Assert.That(frame, Is.Not.Null);
                frame!.Save(Path.Combine(directory, $"{cultureName}.png"), PngBitmapEncoderOptions.Default);
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    private static string[] ExpectedFamilyNames(string primaryFamily)
    {
        string[] all = ["Noto Sans", "Noto Sans JP", "Noto Sans SC", "Noto Sans KR"];
        return primaryFamily == "Noto Sans"
            ? all
            :
            [
                .. all.Where(name => name == "Noto Sans" || name == primaryFamily),
                .. all.Where(name => name != "Noto Sans" && name != primaryFamily),
            ];
    }

    private static long MeasureInk(string text, Typeface typeface)
    {
        using var bitmap = new RenderTargetBitmap(new PixelSize(200, 120));
        using (DrawingContext context = bitmap.CreateDrawingContext())
        {
            using var layout = new TextLayout(text, typeface, 64, Brushes.Black);
            layout.Draw(context, default);
        }

        using var stream = new MemoryStream();
        bitmap.Save(stream, PngBitmapEncoderOptions.Default);
        using SKBitmap pixels = SKBitmap.Decode(stream.ToArray());
        return pixels.Pixels.Sum(pixel => (long)pixel.Alpha);
    }

    private static double[] GetGlyphAdvances(string value, Typeface typeface)
    {
        using var layout = new TextLayout(value, typeface, 24, Brushes.Black);
        return layout
            .TextLines.SelectMany(line => line.TextRuns)
            .OfType<ShapedTextRun>()
            .SelectMany(run => run.GlyphRun.GlyphInfos)
            .Select(info => info.GlyphAdvance)
            .ToArray();
    }

    private static string GetFamilyName(GlyphTypeface typeface) =>
        string.IsNullOrEmpty(typeface.TypographicFamilyName) ? typeface.FamilyName : typeface.TypographicFamilyName;
}
