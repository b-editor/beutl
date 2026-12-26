using System.Globalization;
using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls.Styling;
using Beutl.Editor.Components.TerminalTab.Views;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using RoyalTerminal.Avalonia.Controls;
using BundledFonts = Beutl.Media.BundledFonts;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class UIFontResourceTests
{
    // The helper app that links UiFonts.cs.
    private const string HelperAssembly = "Beutl.ExceptionHandler";

    [TestCase("en")]
    [TestCase("ja")]
    [TestCase("zh")]
    [TestCase("ko")]
    public void UI_prioritizes_noto_sans_and_engine_keeps_language_order(string cultureName)
    {
        var culture = CultureInfo.GetCultureInfo(cultureName);
        string[] uiFamilies = [.. UiFonts.GetFontFamily(culture).FamilyNames];
        string[] engineFamilies = [.. BundledFonts.GetUiFamilyNames(culture)];
        Assert.Multiple(() =>
        {
            Assert.That(uiFamilies[0], Is.EqualTo("Noto Sans"));
            Assert.That(uiFamilies.Skip(1), Is.EqualTo(engineFamilies.Where(name => name != "Noto Sans")));
            Assert.That(UiFonts.BundledFontsAssemblyName, Is.EqualTo(BundledFonts.AssemblyName));
        });
    }

    [AvaloniaTest]
    [TestCase("ja-JP", "Noto Sans JP")]
    [TestCase("zh-CN", "Noto Sans SC")]
    [TestCase("ko-KR", "Noto Sans KR")]
    public void Helper_startup_applies_parent_language_before_resolving_fonts(string cultureName, string expectedFamily)
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        CultureInfo? previousDefault = CultureInfo.DefaultThreadCurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            Type helperFonts = Assembly.Load(HelperAssembly).GetType(typeof(UiFonts).FullName!)!;
            MethodInfo applyCulture = helperFonts.GetMethod(
                "ApplyCultureArgument",
                BindingFlags.Static | BindingFlags.NonPublic
            )!;
            string[] args = ["--title", "Localized title", UiFonts.UiCultureArgument, cultureName, "--progress"];
            var remainingArgs = (string[])applyCulture.Invoke(null, [args])!;
            MethodInfo createOptions = helperFonts.GetMethod(
                nameof(UiFonts.CreateFontManagerOptions),
                BindingFlags.Static | BindingFlags.NonPublic
            )!;
            var options = (FontManagerOptions)createOptions.Invoke(null, [CultureInfo.CurrentUICulture])!;
            var resources = (ResourceDictionary)
                AvaloniaXamlLoader.Load(new Uri($"avares://{HelperAssembly}/Styling/Fonts.axaml"))!;

            Assert.Multiple(() =>
            {
                Assert.That(CultureInfo.CurrentUICulture.Name, Is.EqualTo(cultureName));
                Assert.That(CultureInfo.DefaultThreadCurrentUICulture!.Name, Is.EqualTo(cultureName));
                Assert.That(remainingArgs, Is.EqualTo(new[] { "--title", "Localized title", "--progress" }));
                Assert.That(new FontFamily(options.DefaultFamilyName!).Name, Is.EqualTo("Noto Sans"));
                Assert.That(((FontFamily)resources["BeutlUIFontFamily"]!).Name, Is.EqualTo("Noto Sans"));
                Assert.That(((FontFamily)resources["BeutlUIFontFamily"]!).FamilyNames[1], Is.EqualTo(expectedFamily));
            });
        }
        finally
        {
            CultureInfo.DefaultThreadCurrentUICulture = previousDefault;
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [AvaloniaTest]
    public void Helper_dialog_font_resources_resolve_their_linked_assets()
    {
        var resources = (ResourceDictionary)
            AvaloniaXamlLoader.Load(new Uri($"avares://{HelperAssembly}/Styling/Fonts.axaml"))!;
        var family = (FontFamily)resources["BeutlUIFontFamily"]!;
        Assert.That(family.FamilyNames, Is.EqualTo(UiFonts.DefaultFontFamily.FamilyNames));

        foreach (FontFamily embedded in family.FamilyNames.Select(UiFonts.GetEmbeddedFontFamily))
        {
            foreach (
                FontWeight weight in new[]
                {
                    FontWeight.Normal,
                    FontWeight.Medium,
                    FontWeight.SemiBold,
                    FontWeight.Bold,
                }
            )
            {
                Assert.That(
                    FontManager.Current.TryGetGlyphTypeface(
                        new Typeface(embedded, weight: weight),
                        out GlyphTypeface? typeface
                    ),
                    Is.True
                );
                Assert.That(typeface!.Weight, Is.EqualTo(weight));
            }
        }
    }

    [AvaloniaTest]
    public void ContentControlThemeFontFamily_uses_localized_noto_sans_with_other_languages()
    {
        object? resource = Application.Current!.FindResource("ContentControlThemeFontFamily");

        var fontFamily = resource as FontFamily;

        Assert.That(fontFamily, Is.Not.Null);

        string[] familyNames = fontFamily!.FamilyNames.Select(static name => name.ToString()).ToArray();
        Assert.That(familyNames, Is.EqualTo(UiFonts.DefaultFontFamily.FamilyNames));
    }

    [AvaloniaTest]
    [TestCase("ja-JP")]
    [TestCase("en-US")]
    [TestCase("zh-CN")]
    [TestCase("ko-KR")]
    public void Missing_macOS_keyboard_glyphs_use_a_monochrome_font(string cultureName)
    {
        if (!OperatingSystem.IsMacOS())
            Assert.Ignore("macOS uses symbolic shortcut labels and provides Lucida Grande.");

        var family = UiFonts.GetShortcutFontFamily(CultureInfo.GetCultureInfo(cultureName));
        Assert.That(GetShapedFontFamilies("↩⇞⇟⇥⌃⌥⌫⎋", family), Is.Not.Empty.And.All.EqualTo("Lucida Grande"));
    }

    [AvaloniaTest]
    [TestCase("😀")]
    [TestCase("⌚")]
    [TestCase("\u21A9\uFE0F")]
    [TestCase("\u23CF\uFE0F")]
    public void macOS_keyboard_fallback_keeps_emoji_in_an_emoji_font(string emoji)
    {
        if (!OperatingSystem.IsMacOS())
            Assert.Ignore("The keyboard-symbol fallback is only configured on macOS.");

        Assert.That(GetShapedFontFamilies(emoji, UiFonts.DefaultFontFamily), Is.Not.Empty.And.All.Contains("Emoji"));
    }

    [AvaloniaTest]
    public void Terminal_font_resolves_to_a_fixed_pitch_face()
    {
        using var view = new TerminalTabView();
        var terminal = view.FindControl<TerminalControl>("Terminal")!;
        var face = terminal.Renderer!.GlyphCache.GetTypeface(bold: false, italic: false);
        Assert.That(face.IsFixedPitch, Is.True, $"resolved to '{face.FamilyName}'");
    }

    private static string[] GetShapedFontFamilies(string value, FontFamily family)
    {
        var text = new TextBlock
        {
            Text = value,
            FontFamily = family,
            FontSize = 24,
        };
        text.Measure(Size.Infinity);
        text.Arrange(new Rect(text.DesiredSize));
        return text
            .TextLayout.TextLines.SelectMany(line => line.TextRuns)
            .OfType<ShapedTextRun>()
            .Select(run => run.GlyphRun.GlyphTypeface.FamilyName)
            .ToArray();
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Menu_shortcuts_and_explicit_shortcut_labels_use_the_shared_font(bool light)
    {
        using var theme = ThemeVariantScope.Use(light ? ThemeVariant.Light : ThemeVariant.Dark);
        var anchor = new Button { Content = "Menu" };
        var label = new TextBlock { Text = "↩⇥⌃⌥", Classes = { "shortcut" } };
        var window = new Window
        {
            Content = new StackPanel { Children = { anchor, label } },
            Width = 320,
            Height = 220,
        };
        var flyout = new FAMenuFlyout();
        FAMenuFlyoutItem[] items =
        [
            new FAMenuFlyoutItem { Text = "Rename", InputGesture = new KeyGesture(Key.Enter) },
            new FAToggleMenuFlyoutItem { Text = "Toggle", InputGesture = new KeyGesture(Key.Enter) },
            new FARadioMenuFlyoutItem { Text = "Radio", InputGesture = new KeyGesture(Key.Enter) },
        ];
        foreach (FAMenuFlyoutItem item in items)
            flyout.Items.Add(item);
        try
        {
            window.Show();
            flyout.ShowAt(anchor);
            HeadlessTestHelpers.Render(3);
            var family = (FontFamily)Application.Current!.FindResource("BeutlShortcutFontFamily")!;
            Assert.That(label.FontFamily, Is.EqualTo(family));
            foreach (FAMenuFlyoutItem item in items)
            {
                var hint = item.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Single(text => text.Name == "KeyboardAcceleratorTextBlock");
                Assert.That(hint.FontFamily, Is.EqualTo(family));
                if (OperatingSystem.IsMacOS())
                {
                    // Headless uses textual key names; probe the actual macOS Return glyph in this template.
                    hint.Text = "↩";
                    HeadlessTestHelpers.Render();
                    Assert.That(
                        GetShapedFontFamilies(hint.Text, hint.FontFamily),
                        Is.Not.Empty.And.All.EqualTo("Lucida Grande")
                    );
                }
            }
        }
        finally
        {
            flyout.Hide();
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    [TestCase("Noto Sans")]
    [TestCase("Noto Sans JP")]
    [TestCase("Noto Sans SC")]
    [TestCase("Noto Sans KR")]
    public void UIFont_is_registered_with_the_rendering_engine(string familyName)
    {
        var family = new Beutl.Media.FontFamily(familyName);
        Beutl.Media.Typeface[] typefaces = [.. TestShell.FontManager.GetTypefaces(family)];

        Assert.Multiple(() =>
        {
            Assert.That(typefaces.Select(typeface => typeface.Weight), Does.Contain(Beutl.Media.FontWeight.Regular));
            Assert.That(typefaces.Select(typeface => typeface.Weight), Does.Contain(Beutl.Media.FontWeight.Medium));
            Assert.That(typefaces.Select(typeface => typeface.Weight), Does.Contain(Beutl.Media.FontWeight.SemiBold));
            Assert.That(typefaces.Select(typeface => typeface.Weight), Does.Contain(Beutl.Media.FontWeight.Bold));
        });
    }

    [AvaloniaTest]
    public void NotoColorEmoji_is_bundled_and_registered_with_the_rendering_engine()
    {
        var uri = new Uri("resm:Fonts/NotoColorEmoji/NotoColorEmoji.ttf?assembly=Beutl.BundledFonts");
        Assert.Multiple(() =>
        {
            Assert.That(AssetLoader.Exists(uri), Is.True);
            Assert.That(TestShell.FontManager.IsRegistered(new Beutl.Media.FontFamily("Noto Color Emoji")), Is.True);
        });
    }

    [AvaloniaTest]
    [TestCase("ja-JP", "Noto Sans JP", Beutl.Media.FontWeight.Regular)]
    [TestCase("zh-CN", "Noto Sans SC", Beutl.Media.FontWeight.Regular)]
    [TestCase("ko-KR", "Noto Sans KR", Beutl.Media.FontWeight.Regular)]
    [TestCase("en-US", "Noto Sans JP", Beutl.Media.FontWeight.Regular)]
    [TestCase("zh-CN", "Noto Sans SC", Beutl.Media.FontWeight.SemiBold)]
    [TestCase("ko-KR", "Noto Sans KR", Beutl.Media.FontWeight.SemiBold)]
    public void Text_fallback_uses_the_UI_language_order(
        string cultureName,
        string expectedFamily,
        Beutl.Media.FontWeight weight
    )
    {
        using (
            Stream font = typeof(UIFontResourceTests).Assembly.GetManifestResourceStream(
                "ProjectFontSecondFixture.ttf"
            )!
        )
            TestShell.FontManager.AddFont(font);
        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultureName);
            App.RegisterBundledEngineFonts(TestShell.FontManager);
            using var text = new Beutl.Media.TextFormatting.FormattedText(TestShell.FontManager)
            {
                Font = new Beutl.Media.FontFamily("Roboto"),
                Text = "骨",
                Size = 64f,
                Weight = weight,
            };
            using var expected = new Beutl.Media.TextFormatting.FormattedText(TestShell.FontManager)
            {
                Font = new Beutl.Media.FontFamily(expectedFamily),
                Text = "骨",
                Size = 64f,
                Weight = weight,
            };
            Assert.Multiple(() =>
            {
                Assert.That(text.ToGeometries().Length, Is.EqualTo(1));
                Assert.That(text.ToGeometries()[0].Bounds, Is.EqualTo(expected.ToGeometries()[0].Bounds));
                Assert.That(text.ToGeometries()[0].Bounds.IsEmpty, Is.False);
            });
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
            App.RegisterBundledEngineFonts(TestShell.FontManager);
        }
    }

    // The app (App.RegisterBundledEngineFonts) and the standalone MCP server (AddAgentToolkitServer) give text in
    // a Latin-only font the same CJK, emoji and ZWJ fallback (#2724).
    [AvaloniaTest]
    public void App_and_standalone_MCP_server_set_up_the_same_text_fallback()
    {
        using (
            Stream font = typeof(UIFontResourceTests).Assembly.GetManifestResourceStream(
                "ProjectFontSecondFixture.ttf"
            )!
        )
            TestShell.FontManager.AddFont(font);
        (Beutl.Media.FontFamily[] Families, Beutl.Media.FontFamily? Emoji) previous =
            TestShell.FontManager.GetFallbackFamilies();
        string profile = Directory.CreateTempSubdirectory("beutl-bundled-fonts-").FullName;
        try
        {
            TestShell.FontManager.SetFallbackFonts([], null);
            using SkiaSharp.SKBitmap withoutFallback = DrawLatinOnlyFallbackText(TestShell.FontManager);

            App.RegisterBundledEngineFonts(TestShell.FontManager);
            (Beutl.Media.FontFamily[] Families, Beutl.Media.FontFamily? Emoji) app =
                TestShell.FontManager.GetFallbackFamilies();
            using SkiaSharp.SKBitmap appText = DrawLatinOnlyFallbackText(TestShell.FontManager);

            TestShell.FontManager.SetFallbackFonts([], null);
            Microsoft.Extensions.DependencyInjection.ServiceCollection services = new();
            Beutl.AgentToolkit.AgentToolkitMcpServer.AddAgentToolkitServer(services, profile);
            using ServiceProvider provider = services.BuildServiceProvider();
            var standaloneFonts = provider.GetRequiredService<Beutl.Media.FontManager>();
            using (
                Stream font = typeof(UIFontResourceTests).Assembly.GetManifestResourceStream(
                    "ProjectFontSecondFixture.ttf"
                )!
            )
                standaloneFonts.AddFont(font);
            (Beutl.Media.FontFamily[] Families, Beutl.Media.FontFamily? Emoji) standalone =
                standaloneFonts.GetFallbackFamilies();
            using SkiaSharp.SKBitmap standaloneText = DrawLatinOnlyFallbackText(standaloneFonts);

            Assert.Multiple(() =>
            {
                Assert.That(
                    app.Families.Select(family => family.Name),
                    Is.EqualTo(BundledFonts.GetUiFamilyNames(CultureInfo.CurrentUICulture))
                );
                Assert.That(app.Emoji, Is.EqualTo(new Beutl.Media.FontFamily("Noto Color Emoji")));
                Assert.That(standaloneFonts, Is.Not.SameAs(TestShell.FontManager));
                Assert.That(TestShell.FontManager.GetFallbackFamilies().Families, Is.Empty);
                Assert.That(standalone.Families, Is.EqualTo(app.Families));
                Assert.That(standalone.Emoji, Is.EqualTo(app.Emoji));
                Assert.That(standaloneText.Bytes, Is.EqualTo(appText.Bytes));
                Assert.That(appText.Bytes, Is.Not.EqualTo(withoutFallback.Bytes));
            });
        }
        finally
        {
            TestShell.FontManager.SetFallbackFonts(previous.Families, previous.Emoji);
            Directory.Delete(profile, true);
        }
    }

    private static SkiaSharp.SKBitmap DrawLatinOnlyFallbackText(Beutl.Media.FontManager fonts)
    {
        using var text = new Beutl.Media.TextFormatting.FormattedText(fonts)
        {
            Font = new Beutl.Media.FontFamily("Roboto"),
            // Latin, CJK, an emoji and a ZWJ family sequence.
            Text = "Ag \u6F22\u5B57 \U0001F600 \U0001F468\u200D\U0001F469\u200D\U0001F467",
            Size = 48f,
        };
        using var surface = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(720, 120));
        surface.Canvas.Clear(SkiaSharp.SKColors.White);
        using var paint = new SkiaSharp.SKPaint { Color = SkiaSharp.SKColors.Black, IsAntialias = true };
        // Owned by the text.
        SkiaSharp.SKTextBlob? blob = text.GetTextBlob();
        Assert.That(blob, Is.Not.Null);
        surface.Canvas.DrawText(blob, 16, 80, paint);
        using SkiaSharp.SKImage image = surface.Snapshot();
        return SkiaSharp.SKBitmap.FromImage(image);
    }
}
