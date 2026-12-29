using Avalonia;
using Avalonia.Animation;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless.NUnit;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Testing.Headless;
using Beutl.Views;
using Beutl.Views.Export;
using Dock.Avalonia.Controls;
using FluentAvalonia.Styling;
using FluentIcons.Avalonia.Fluent;
using LiveMarkdown.Avalonia;

namespace Beutl.HeadlessUITests;

// FluentAvalonia's high contrast theme gives its text and state colors only through brushes. A color key such as
// TextFillColorPrimary is red there, which light and dark do not show.
[TestFixture]
public class HighContrastTextTests
{
    private static readonly string[] s_primary =
    [
        "DockThemeForegroundBrush",
        "DockTabSelectedForegroundBrush",
        "DockTabActiveForegroundBrush",
        "DockDocumentTabSelectedForegroundBrush",
        "DockDocumentTabPointerOverForegroundBrush",
        "DockDocumentTabClosePointerOverForegroundBrush",
    ];

    private static readonly string[] s_secondary =
    [
        "DockTabForegroundBrush",
        "DockDocumentTabCloseSelectedForegroundBrush",
    ];

    [AvaloniaTest]
    public async Task Dock_tab_titles_follow_the_theme_as_it_changes()
    {
        await TestReset.ResetShellAsync();
        await TestShell.OpenNewSceneEditorAsync("high-contrast-dock-tabs");
        using ThemeVariantScope scope = ThemeVariantScope.Use(FluentAvaloniaTheme.HighContrastTheme);
        var view = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1200, Height = 720 };
        try
        {
            window.Show();
            await AssertTitles("high-contrast");
            Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
            await AssertTitles("dark");
            Application.Current.RequestedThemeVariant = ThemeVariant.Light;
            await AssertTitles("light");
            Application.Current.RequestedThemeVariant = FluentAvaloniaTheme.HighContrastTheme;
            await AssertTitles("high-contrast-again");
        }
        finally
        {
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }

        async Task AssertTitles(string name)
        {
            HeadlessTestHelpers.Render(2);
            // The titles fade to their new color.
            await Task.Delay(200);
            HeadlessTestHelpers.Settle();
            HeadlessTestHelpers.Render(2);
            HeadlessCapture.SaveIfRequested(window, nameof(HighContrastTextTests), name);

            ToolTabStripItem[] tabs = [.. view.GetVisualDescendants().OfType<ToolTabStripItem>()];
            Assert.That(tabs.Select(tab => tab.IsSelected).Distinct().Count(), Is.EqualTo(2), "selected and other tabs");
            Assert.Multiple(() =>
            {
                foreach (ToolTabStripItem tab in tabs)
                {
                    ContentPresenter title = tab.GetVisualDescendants().OfType<ContentPresenter>()
                        .Single(presenter => presenter.Name == "PART_HeaderPresenter");
                    // No pane has the focus, which would brighten the title of its selected tab.
                    Assert.That(ColorOf(title.Foreground), Is.EqualTo(ColorOf(Brush(window, "TextFillColorSecondaryBrush"))),
                        $"{AutomationProperties.GetName(tab)} in {name}");
                }
            });
        }
    }

    [AvaloniaTest]
    public void Dock_text_brushes_are_those_of_the_theme()
    {
        using ThemeVariantScope scope = ThemeVariantScope.Use(ThemeVariant.Light);
        var probe = new Border();
        var window = new Window { Content = probe, Width = 200, Height = 120 };
        try
        {
            window.Show();
            foreach (ThemeVariant theme in ThemePixels.Themes)
            {
                Application.Current!.RequestedThemeVariant = theme;
                HeadlessTestHelpers.Render(1);
                Assert.Multiple(() =>
                {
                    AssertColors(s_primary, "TextFillColorPrimaryBrush");
                    AssertColors(s_secondary, "TextFillColorSecondaryBrush");
                    // The dark border theme has its own white for the terminal.
                    if (theme != ThemeVariant.Dark)
                    {
                        AssertColors(["TerminalForegroundBrush"], "TextFillColorPrimaryBrush");
                    }
                });
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }

        void AssertColors(string[] keys, string expected)
        {
            foreach (string key in keys)
            {
                Assert.That(ColorOf(Brush(probe, key)), Is.EqualTo(ColorOf(Brush(probe, expected))),
                    $"{key} in {probe.ActualThemeVariant}");
            }
        }
    }

    [AvaloniaTest]
    public void The_mark_of_a_keyframe_or_an_expression_has_the_color_of_the_theme(
        [Values("hasAnimation", "hasExpression", "linked")] string state)
    {
        using ThemeVariantScope scope = ThemeVariantScope.Use(ThemeVariant.Light);
        var menu = new PropertyEditorMenu();
        var window = new Window { Content = menu, Width = 200, Height = 120 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(1);
            FluentIcon[] icons = [.. menu.GetVisualDescendants().OfType<FluentIcon>()];
            FluentIcon mark = icons.Single(icon => icon.Name != "expressionBadge");
            FluentIcon badge = icons.Single(icon => icon.Name == "expressionBadge");
            mark.Classes.Set(state, true);
            foreach (ThemeVariant theme in ThemePixels.Themes)
            {
                Application.Current!.RequestedThemeVariant = theme;
                HeadlessTestHelpers.Render(1);
                string key = state == "hasAnimation" ? "SystemFillColorCautionBrush" : "SystemFillColorSuccessBrush";
                Assert.That(ColorOf(mark.Foreground), Is.EqualTo(ColorOf(Brush(menu, key))), $"{theme}");
                Assert.That(ColorOf(badge.Foreground), Is.EqualTo(ColorOf(Brush(menu, "SystemFillColorSuccessBrush"))), $"{theme}");
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public void The_agents_text_has_the_color_of_the_theme()
    {
        using ThemeVariantScope scope = ThemeVariantScope.Use(ThemeVariant.Light);
        var renderer = new AgentMarkdownRenderer { StaticMarkdown = "Text with `code`" };
        var window = new Window { Width = 390, Height = 300 };
        window.Styles.Add(new StyleInclude((Uri?)null)
        {
            Source = new Uri("avares://Beutl.Editor.Components/AgentTab/Views/AgentMarkdownStyles.axaml"),
        });
        window.Content = renderer;
        try
        {
            window.Show();
            foreach (ThemeVariant theme in ThemePixels.Themes)
            {
                Application.Current!.RequestedThemeVariant = theme;
                HeadlessTestHelpers.Render(1);
                Color expected = ColorOf(Brush(renderer, "TextFillColorPrimaryBrush"));
                Assert.Multiple(() =>
                {
                    Assert.That(ColorOf(Brush(renderer, "ForegroundColor")), Is.EqualTo(expected), $"ForegroundColor in {theme}");
                    Assert.That(ColorOf(Brush(renderer, "CodeInlineColor")), Is.EqualTo(expected), $"CodeInlineColor in {theme}");
                    MarkdownTextBlock text = renderer.GetVisualDescendants().OfType<MarkdownTextBlock>().Single();
                    CodeInline code = renderer.GetLogicalDescendants().OfType<CodeInline>().Single();
                    Assert.That(ColorOf(text.Foreground), Is.EqualTo(expected), $"the text shown in {theme}");
                    Assert.That(ColorOf(code.Foreground), Is.EqualTo(expected), $"the code shown in {theme}");
                });
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task The_export_button_and_the_current_time_stand_out_from_the_window()
    {
        await TestReset.ResetShellAsync();
        await TestShell.OpenNewSceneEditorAsync("high-contrast-export-and-time");
        using ThemeVariantScope scope = ThemeVariantScope.Use(ThemeVariant.Light);
        var view = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1200, Height = 720 };
        try
        {
            window.Show();
            foreach (ThemeVariant theme in (ThemeVariant[])[.. ThemePixels.Themes, ThemeVariant.Light])
            {
                Application.Current!.RequestedThemeVariant = theme;
                HeadlessTestHelpers.Render(2);
                // The fill of the button fades to its new color.
                await Task.Delay(300);
                HeadlessTestHelpers.Settle();
                HeadlessTestHelpers.Render(2);
                HeadlessCapture.SaveIfRequested(window, nameof(HighContrastTextTests), $"export-and-time-{theme.Key}");

                Button button = view.GetVisualDescendants().OfType<ExportButton>().Single()
                    .GetVisualDescendants().OfType<Button>().Single();
                FluentIcon icon = button.GetVisualDescendants().OfType<FluentIcon>().Single(icon => icon.IsEffectivelyVisible);
                ExportProgressRing ring = button.GetVisualDescendants().OfType<ExportProgressRing>().Single();
                TextBlock text = button.GetVisualDescendants().OfType<TextBlock>().Single();
                TextBlock time = view.GetVisualDescendants().OfType<TextBlock>()
                    .Single(text => text.Name == "PART_CurrentTimeTextBlock");
                bool highContrast = theme == FluentAvaloniaTheme.HighContrastTheme;
                Color accent = highContrast
                    ? SystemColor("SystemColorHighlightColor")
                    : ColorOf(Brush(window, "AccentFillColorDefaultBrush"));
                Color onAccent = highContrast ? SystemColor("SystemColorHighlightTextColor") : Colors.White;
                Assert.Multiple(() =>
                {
                    Assert.That(ColorOf(button.Background), Is.EqualTo(accent), $"the button in {theme}");
                    Assert.That(ColorOf(text.Foreground), Is.EqualTo(onAccent), $"the text of the button in {theme}");
                    Assert.That(ColorOf(icon.Foreground), Is.EqualTo(onAccent), $"the icon of the button in {theme}");
                    Assert.That(ColorOf(time.Foreground), Is.EqualTo(accent), $"the time in {theme}");
                    if (highContrast)
                    {
                        Color ground = SystemColor("SystemColorWindowColor");
                        Assert.That(accent, Is.Not.EqualTo(ground), "the button and the time on the window");
                        Assert.That(onAccent, Is.Not.EqualTo(accent), "the text on the button");
                    }
                });

                // The fills that tell how an export went give way to the color of the system in high contrast.
                button.Transitions = null;
                foreach ((string state, string fill) in new[] { ("running", "#1D4FBF"), ("completed", "#1F7A48"), ("failed", "#A8323A") })
                {
                    button.Classes.Set(state, true);
                    HeadlessTestHelpers.Render(1);
                    Assert.Multiple(() =>
                    {
                        Assert.That(ColorOf(button.Background), Is.EqualTo(highContrast ? accent : Color.Parse(fill)), $"the fill of {state} in {theme}");
                        Assert.That(ColorOf(text.Foreground), Is.EqualTo(onAccent), $"the text of {state} in {theme}");
                        Assert.That(ColorOf(ring.Foreground), Is.EqualTo(onAccent), $"the ring of {state} in {theme}");
                    });
                    button.Classes.Set(state, false);
                }

                button.ClearValue(Animatable.TransitionsProperty);
            }
        }
        finally
        {
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }

        Color SystemColor(string key)
        {
            Assert.That(window.TryFindResource(key, window.ActualThemeVariant, out object? value), Is.True, key);
            return (Color)value!;
        }
    }

    private static IBrush Brush(Control control, string key)
    {
        Assert.That(control.TryFindResource(key, control.ActualThemeVariant, out object? value), Is.True, key);
        return (IBrush)value!;
    }

    private static Color ColorOf(IBrush? brush) => ((ISolidColorBrush)brush!).Color;
}
