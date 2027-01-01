using Avalonia;
using Avalonia.Animation;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Configuration;
using Beutl.Controls.Styling;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Editor.Components.GraphEditorTab.Views;
using Beutl.Editor.Components.HistoryTab.ViewModels;
using Beutl.Editor.Components.HistoryTab.Views;
using Beutl.Editor.Components.LibraryTab.Views;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Components.Views;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Media.Decoding;
using Beutl.Pages.SettingsPages;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.SettingsPages;
using Beutl.Views;
using Beutl.Views.Export;
using Dock.Avalonia.Controls;
using Dock.Avalonia.Selectors;
using FluentAvalonia.Styling;
using FluentIcons.Avalonia.Fluent;
using LiveMarkdown.Avalonia;
using RectShape = Beutl.Graphics.Shapes.RectShape;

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

    // #6745: the view does nothing for this itself, as no list has to.
    [AvaloniaTest]
    public async Task Every_text_of_a_filled_row_has_the_color_of_the_selection()
    {
        await TestReset.ResetShellAsync();
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("high-contrast-history");
        for (int i = 0; i < 3; i++)
            await TestShell.AddElementAsync(editor, () => new RectShape(), MediaTime.FromSeconds(i), MediaTime.FromSeconds(1));
        using ThemeVariantScope scope = ThemeVariantScope.Use(FluentAvaloniaTheme.HighContrastTheme);
        using var history = new HistoryViewModel(editor);
        var view = new HistoryView { DataContext = history };
        var window = new Window { Content = view, Width = 320, Height = 300 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(4);
            ListBox list = view.FindControl<ListBox>("HistoryList")!;
            ListBoxItem[] rows = RowTextColors.Rows(list);
            RowTextColors.Capture(list, rows[^1], rows[0], nameof(HighContrastTextTests), "history");

            // The number, the name and the time. Where a row is selected the history goes there, which takes a moment.
            RowTextColors.AssertColors(list, rows, (_, mark) => Grid.GetColumn(mark) switch
            {
                0 => "TextSecondaryBrush",
                4 => "TextFaintBrush",
                _ => null,
            }, isSelectionOver: () => history.CurrentIndex.Value == list.SelectedIndex);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // #6746: black on black.
    [AvaloniaTest]
    public async Task The_logos_of_the_start_screen_stand_out_from_it()
    {
        await TestReset.ResetShellAsync();
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1000, Height = 700 };
        using ThemeVariantScope scope = ThemeVariantScope.Use(ThemeVariant.Light);
        try
        {
            window.Show();
            foreach (ThemeVariant theme in ThemePixels.Themes)
            {
                Application.Current!.RequestedThemeVariant = theme;
                HeadlessTestHelpers.Render(4);
                using WriteableBitmap frame = window.CaptureRenderedFrame()!;
                foreach (string name in (string[])["githubLogo", "xLogo"])
                {
                    var logo = view.FindControl<Avalonia.Controls.Image>(name)!;
                    Avalonia.Point corner = logo.TranslatePoint(default, window)!.Value;
                    int[] greens =
                    [
                        .. from x in Enumerable.Range((int)corner.X, (int)logo.Bounds.Width)
                           from y in Enumerable.Range((int)corner.Y, (int)logo.Bounds.Height)
                           select HeadlessTestHelpers.ReadPixel(frame, new PixelPoint(x, y)).Item2,
                    ];
                    Assert.That(greens.Max() - greens.Min(), Is.GreaterThan(150), $"{name} in {theme.Key}");
                }
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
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

    // #6681: the extensions below a decoder's name have a color of their own, on which high contrast fills a row that is
    // selected or pointed at.
    [AvaloniaTest]
    public void The_texts_of_a_decoder_follow_its_row_in_high_contrast()
    {
        using ThemeVariantScope scope = ThemeVariantScope.Use(FluentAvaloniaTheme.HighContrastTheme);
        var config = new ExtensionConfig();
        var registry = new DecoderRegistry(config);
        registry.Register(new ListedDecoder("First decoder", [".mp4", ".mov"], [".m4a"]));
        registry.Register(new ListedDecoder("Second decoder", [], [".wav", ".flac"]));
        registry.Register(new ListedDecoder("Third decoder", [".webm"], []));
        using var viewModel = new DecoderPriorityPageViewModel(config, registry);
        var view = new DecoderPriorityPage { DataContext = viewModel };
        var window = new Window { Content = view, Width = 480, Height = 400 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            ListBox list = view.FindControl<ListBox>("listBox")!;
            ListBoxItem[] rows = RowTextColors.Rows(list);
            Assert.That(rows, Has.Length.EqualTo(3));
            RowTextColors.Capture(list, rows[0], rows[1], nameof(HighContrastTextTests), "decoder-priority");

            RowTextColors.AssertColors(list, rows, (row, mark) =>
                mark is TextBlock text && row.DataContext is DecoderPriorityPageViewModel.DecoderDetailViewModel decoder
                    && (text.Text == decoder.VideoExtensions || text.Text == decoder.AudioExtensions)
                    ? "TextSecondaryBrush"
                    : null);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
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
                string key = state == "hasAnimation" ? "AnimatedBrush" : "SuccessBrush";
                Assert.That(ColorOf(mark.Foreground), Is.EqualTo(ColorOf(Brush(menu, key))), $"{theme}");
                Assert.That(ColorOf(badge.Foreground), Is.EqualTo(ColorOf(Brush(menu, "SuccessBrush"))), $"{theme}");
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
                    ? SystemColor(window, "SystemColorHighlightColor")
                    : ColorOf(Brush(window, "AccentFillColorDefaultBrush"));
                Color onAccent = highContrast ? SystemColor(window, "SystemColorHighlightTextColor") : Colors.White;
                Assert.Multiple(() =>
                {
                    Assert.That(ColorOf(button.Background), Is.EqualTo(accent), $"the button in {theme}");
                    Assert.That(ColorOf(text.Foreground), Is.EqualTo(onAccent), $"the text of the button in {theme}");
                    Assert.That(ColorOf(icon.Foreground), Is.EqualTo(onAccent), $"the icon of the button in {theme}");
                    Assert.That(ColorOf(time.Foreground), Is.EqualTo(accent), $"the time in {theme}");
                    if (highContrast)
                    {
                        Color ground = SystemColor(window, "SystemColorWindowColor");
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
    }

    [AvaloniaTest]
    public async Task Dock_surfaces_and_selection_marks_follow_the_theme()
    {
        await TestReset.ResetShellAsync();
        await TestShell.OpenNewSceneEditorAsync("high-contrast-dock");
        using IDisposable scope = AgentTabViewTests.UseDockTheme(ThemeVariant.Dark);
        Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
        var view = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1200, Height = 720 };
        try
        {
            window.Show();
            using var assertions = Assert.EnterMultipleScope();
            foreach (ThemeVariant theme in (ThemeVariant[])[.. ThemePixels.Themes, ThemeVariant.Light])
            {
                Application.Current!.RequestedThemeVariant = theme;
                HeadlessTestHelpers.Render(2);
                // The selected pipes animate into place when the controls attach.
                await Task.Delay(250);
                HeadlessTestHelpers.Settle();
                HeadlessTestHelpers.Render(2);
                bool highContrast = theme == FluentAvaloniaTheme.HighContrastTheme;
                if (highContrast)
                {
                    HeadlessCapture.SaveIfRequested(window, nameof(HighContrastTextTests), "dock-surfaces");
                }

                var tool = view.GetVisualDescendants().OfType<PreviewToolButton>()
                    .Single(button => button.IsEffectivelyVisible && button.IsChecked == true);
                var library = view.GetVisualDescendants().OfType<LibraryTabView>().Single();
                var strip = library.GetVisualDescendants().OfType<TabStrip>().Single(tabs => tabs.Name == "tabStrip");
                TimelineBarsControl[] playheads = [.. view.GetVisualDescendants().OfType<TimelineBarsControl>()
                    .Where(control => control.Name is "Scale" or "overlay")];
                Assert.That(playheads, Has.Length.EqualTo(2));

                Color accent = highContrast
                    ? SystemColor(window, "SystemColorHighlightColor")
                    : ColorOf(Brush(window, "AccentFillColorDefaultBrush"));
                Assert.Multiple(() =>
                {
                    if (highContrast)
                    {
                        Color ground = SystemColor(window, "SystemColorWindowColor");
                        foreach (string surface in new[]
                        {
                            "DockSurfaceWorkbenchBrush", "DockSurfaceSidebarBrush",
                            "DockSurfaceEditorBrush", "DockSurfacePanelBrush",
                        })
                        {
                            Assert.That(ColorOf(Brush(window, surface)), Is.EqualTo(ground), surface);
                        }

                        Border[] panels = [.. view.GetVisualDescendants().OfType<Border>().Where(panel =>
                            panel is { Name: "PART_Border", TemplatedParent: ToolControl, IsEffectivelyVisible: true })];
                        Assert.That(panels, Is.Not.Empty, "the visible tool dock panels");
                        foreach (Border panel in panels)
                            AssertWindowFill(panel.Background, ground, "the tool dock panel background");

                        Assert.That(accent, Is.Not.EqualTo(ground), "the selection marks on the dock surface");

                        TextBox search = library.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "SearchBox");
                        TextBlock placeholder = search.GetVisualDescendants().OfType<TextBlock>()
                            .Single(text => text.Name == "PART_Placeholder");
                        Color secondary = ColorOf(Brush(window, "TextFillColorSecondaryBrush"));
                        Assert.That(ColorOf(placeholder.Foreground), Is.EqualTo(secondary), "the library search placeholder");

                        TextBox layer = view.GetVisualDescendants().OfType<TextBox>()
                            .First(box => box.Name == "NameTextBox" && box.IsEffectivelyVisible);
                        TextPresenter name = layer.GetVisualDescendants().OfType<TextPresenter>().Single();
                        Color primary = ColorOf(Brush(window, "TextFillColorPrimaryBrush"));
                        Assert.That(ColorOf(name.Foreground), Is.EqualTo(primary), "the timeline layer name");
                    }

                    Rectangle toolMark = SelectionMark(tool);
                    Border categoryMark = SelectionLine(strip);
                    Assert.That(toolMark.IsEffectivelyVisible, Is.True, "the selected preview tool mark");
                    Assert.That(categoryMark.IsEffectivelyVisible, Is.True, "the selected library category mark");
                    Assert.That(ColorOf(toolMark.Fill), Is.EqualTo(accent), $"the preview tool in {theme}");
                    Assert.That(ColorOf(categoryMark.Background), Is.EqualTo(accent), $"the library category in {theme}");
                    foreach (TimelineBarsControl playhead in playheads)
                    {
                        Assert.That(ColorOf(playhead.SeekBarBrush), Is.EqualTo(accent), $"{playhead.Name} in {theme}");
                    }
                });

                if (highContrast)
                    AssertDockSelectorBadges(SystemColor(window, "SystemColorWindowColor"));
                if (theme == ThemeVariant.Dark)
                    AssertAccentSwap(SelectionMark(tool), SelectionLine(strip), playheads);
            }
        }
        finally
        {
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }

        void AssertDockSelectorBadges(Color ground)
        {
            DockControl dock = view.GetVisualDescendants().OfType<DockControl>().Single(control => control.IsEffectivelyVisible);
            dock.ShowSelector(DockSelectorMode.Tools);
            try
            {
                HeadlessTestHelpers.Render(2);
                DockSelectorOverlay selector = dock.GetVisualDescendants().OfType<DockSelectorOverlay>().Single(control => control.IsOpen);
                ListBox items = selector.GetVisualDescendants().OfType<ListBox>().Single();
                Border panel = items.GetVisualAncestors().OfType<Border>().First();
                var badges = items.GetVisualDescendants().OfType<Border>()
                    .Where(border => border is { IsEffectivelyVisible: true, Child: TextBlock { Text: "DOC" or "TOOL" } })
                    .Select(border => (Border: border, Row: border.FindAncestorOfType<ListBoxItem>()!)).ToArray();
                HeadlessCapture.SaveIfRequested(window, nameof(HighContrastTextTests), "dock-selector");

                Color buttonText = SystemColor(window, "SystemColorButtonTextColor");
                Color highlight = SystemColor(window, "SystemColorHighlightColor");
                Color highlightText = SystemColor(window, "SystemColorHighlightTextColor");
                AssertWindowFill(panel.Background, ground, "the tool selector panel background");
                Assert.That(badges.Any(badge => badge.Row.IsSelected), Is.True, "the selected tool badges");
                Assert.That(badges.Any(badge => !badge.Row.IsSelected), Is.True, "the unselected tool badges");
                foreach ((Border badge, ListBoxItem row) in badges)
                {
                    var label = (TextBlock)badge.Child!;
                    ContentPresenter content = row.GetVisualDescendants().OfType<ContentPresenter>()
                        .Single(presenter => presenter.Name == "PART_ContentPresenter" && presenter.TemplatedParent == row);
                    Assert.That(ColorOf(badge.Background).A, Is.Zero, label.Text);
                    Assert.That(ColorOf(label.Foreground), Is.EqualTo(row.IsSelected ? highlightText : buttonText), label.Text);
                    AssertWindowFill(content.Background, row.IsSelected ? highlight : ground, "the tool selector row background");
                }
            }
            finally
            {
                dock.HideSelector();
                HeadlessTestHelpers.Render(2);
            }
        }

        void AssertAccentSwap(Rectangle toolMark, Border categoryMark, TimelineBarsControl[] playheads)
        {
            const string key = "AccentFillColorDefaultBrush";
            IBrush original = Brush(window, key);
            AssertSelectionBrush(original);
            Uri uri = DarkBorderThemeExtension.Instance.GetThemeDescriptor().ResourceUri!;
            var overlay = (IResourceProvider)AvaloniaXamlLoader.Load(uri, null)!;
            IList<IResourceProvider> merged = Application.Current!.Resources.MergedDictionaries;
            try
            {
                merged.Add(overlay);
                HeadlessTestHelpers.Render(2);

                IBrush accent = Brush(window, key);
                Assert.That(window.ActualThemeVariant, Is.EqualTo(ThemeVariant.Dark));
                Assert.That(accent, Is.Not.SameAs(original), "the theme overlay replaces the accent brush");
                AssertSelectionBrush(accent);
            }
            finally
            {
                merged.Remove(overlay);
                HeadlessTestHelpers.Render(2);
            }

            AssertSelectionBrush(original);

            void AssertSelectionBrush(IBrush expected) => Assert.Multiple(() =>
            {
                Assert.That(toolMark.Fill, Is.SameAs(expected), "the preview tool mark");
                Assert.That(categoryMark.Background, Is.SameAs(expected), "the library category mark");
                foreach (TimelineBarsControl playhead in playheads)
                    Assert.That(playhead.SeekBarBrush, Is.SameAs(expected), playhead.Name);
            });
        }
    }

    [AvaloniaTest]
    public async Task Grouped_and_inline_layer_names_use_the_system_text_in_high_contrast()
    {
        await TestReset.ResetShellAsync();
        var duration = MediaTime.FromSeconds(2);
        using TimelineTestHost host = await TimelineTestHost.CreateAsync("layer-names", duration, theme: ThemeVariant.Dark);
        var editor = (EditViewModel)host.Model.EditorContext;

        Assert.That((await TestShell.AddElementAsync(editor, () => new DrawableGroup(), MediaTime.Zero, duration)).IsSuccess, Is.True);
        Element group = host.Scene.Children.Single();
        group.Objects.OfType<PortalObject>().Single().Count.Value = 1;
        var shape = new RectShape();
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 100 } });
        shape.Width.SetKeyFrameAnimation(animation);
        Assert.That((await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, duration, layer: 1)).IsSuccess, Is.True);
        Element child = host.Scene.Children.Single(element => element != group);
        host.Model.AttachInline(new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)shape.Width, shape), child);
        host.Model.LayerHeaders[0].Rename("Group");
        host.Model.LayerHeaders[1].Rename("Grouped layer");
        HeadlessTestHelpers.Render(4);

        var layer = host.View.GetVisualDescendants().OfType<LayerHeader>()
            .Single(header => ReferenceEquals(header.DataContext, host.Model.LayerHeaders[1]));
        var inline = host.View.GetVisualDescendants().OfType<InlineAnimationLayerHeader>().Single();
        TextBox groupedName = layer.FindControl<TextBox>("NameTextBox")!;
        TextBox inlineName = inline.FindControl<TextBox>("NameTextBox")!;
        Assert.That(groupedName.Classes, Does.Contain("in-group"));
        Assert.Multiple(() =>
        {
            AssertName(groupedName, ColorOf(Brush(host.Window, "TimelineGroupLayerForeground")));
            AssertName(inlineName, ColorOf(Brush(host.Window, "TextControlForeground")));
        });

        host.Window.RequestedThemeVariant = FluentAvaloniaTheme.HighContrastTheme;
        HeadlessTestHelpers.Render(2);
        Color systemText = SystemColor(host.Window, "SystemColorWindowTextColor");

        HeadlessCapture.SaveIfRequested(host.Window, nameof(HighContrastTextTests), "layer-names");
        Assert.Multiple(() =>
        {
            AssertName(groupedName, systemText);
            AssertName(inlineName, systemText);
        });

        host.Window.MouseMove(HeadlessTestHelpers.Center(inlineName, host.Window));
        HeadlessTestHelpers.Render(2);
        Assert.That(inlineName.IsPointerOver, Is.True);
        AssertName(inlineName, systemText);
        Assert.That(inlineName.Focus(), Is.True);
        HeadlessTestHelpers.Render(2);
        AssertName(inlineName, systemText);

        static void AssertName(TextBox box, Color expected)
        {
            Assert.That(box.IsEffectivelyVisible, Is.True, box.Text);
            TextPresenter name = box.GetVisualDescendants().OfType<TextPresenter>().Single();
            Assert.That(ColorOf(name.Foreground), Is.EqualTo(expected), box.Text);
        }
    }

    [AvaloniaTest]
    public async Task Graph_playheads_use_the_system_highlight_in_high_contrast()
    {
        using var graph = await GraphEditorContextMenuTests.GraphScope.CreateAsync();
        TimelineBarsControl[] playheads =
        [
            graph.View.FindControl<TimelineScale>("scale")!,
            graph.View.FindControl<TimelineOverlay>("overlay")!,
        ];
        Panel[] grounds = [graph.View.FindControl<Grid>("grid")!, graph.View.FindControl<Panel>("graphPanel")!];
        graph.Model.Seek(MediaTime.FromSeconds(1));
        graph.Window.RequestedThemeVariant = FluentAvaloniaTheme.HighContrastTheme;
        HeadlessTestHelpers.Render(2);

        Color highlight = SystemColor(graph.Window, "SystemColorHighlightColor");
        graph.Window.Resources["AccentFillColorDefaultBrush"] =
            new SolidColorBrush(highlight == Colors.Magenta ? Colors.Lime : Colors.Magenta);
        HeadlessTestHelpers.Render(2);
        HeadlessCapture.SaveIfRequested(graph.Window, nameof(HighContrastTextTests), "graph-playheads");
        Assert.Multiple(() =>
        {
            foreach (Panel ground in grounds)
            {
                AssertWindowFill(ground.Background, SystemColor(graph.Window, "SystemColorWindowColor"), ground.Name!);
                foreach (TimelineBarsControl playhead in playheads)
                    AssertContrast(playhead.SeekBarBrush, ground.Background, 3, $"{playhead.Name} on {ground.Name}");
            }

            foreach (TimelineBarsControl playhead in playheads)
                Assert.That(ColorOf(playhead.SeekBarBrush), Is.EqualTo(highlight), playhead.Name);
        });

        graph.Window.Resources.Remove("AccentFillColorDefaultBrush");
        foreach (ThemeVariant theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            graph.Window.RequestedThemeVariant = theme;
            HeadlessTestHelpers.Render(2);
            Color accent = ColorOf(Brush(graph.Window, "AccentFillColorDefaultBrush"));
            Assert.Multiple(() =>
            {
                foreach (TimelineBarsControl playhead in playheads)
                    Assert.That(ColorOf(playhead.SeekBarBrush), Is.EqualTo(accent), $"{playhead.Name} in {theme}");
            });
        }
    }

    // WCAG AA asks for a contrast of 4.5 to 1 for text, and of 3 to 1 for the lines and marks of a graph.
    [AvaloniaTest]
    public async Task What_the_graph_editor_draws_stands_out_from_its_canvas_in_high_contrast()
    {
        using var graph = await GraphEditorContextMenuTests.GraphScope.CreateAsync(separateHandles: true, selectAll: false);
        graph.Model.SelectedView.Value!.SetSelection([graph.Second]);
        graph.Window.RequestedThemeVariant = FluentAvaloniaTheme.HighContrastTheme;
        HeadlessTestHelpers.Render(4);
        HeadlessCapture.SaveIfRequested(graph.Window, nameof(HighContrastTextTests), "graph-palette");

        IBrush canvas = graph.View.FindControl<Panel>("graphPanel")!.Background!;
        Color highlight = SystemColor(graph.Window, "SystemColorHighlightColor");
        var times = graph.View.FindControl<TimelineScale>("scale")!;
        var values = graph.View.FindControl<GraphEditorScale>("verticalScale")!;
        var key = graph.KeyFrame(graph.First);
        var selectedKey = graph.KeyFrame(graph.Second);
        var handle = graph.Handle("ControlPoint2");
        Line handleLine = ((Panel)handle.Parent!).Children.OfType<Line>().First(line => line.IsVisible);
        Assert.Multiple(() =>
        {
            AssertContrast(times.ScaleBrush, canvas, 4.5, "the times");
            AssertContrast(Brush(graph.View, "GraphEditorScaleTextBrush"), canvas, 4.5, "the values");
            AssertContrast(times.TickBrush, canvas, 3, "the ticks between the times");
            AssertContrast(values.TickBrush, canvas, 3, "the ticks between the values");
            AssertContrast(times.EndingBarBrush, canvas, 3, "the end of the element");
            AssertContrast(Brush(graph.View, "GraphEditorGridLineBrush"), canvas, 3, "the lines at the values");
            AssertContrast(Brush(graph.View, "GraphEditorHandleLineBrush"), canvas, 3, "the brush for the line of a handle");
            AssertContrast(key.Stroke, canvas, 3, "the curve and its keys");
            Assert.That(ColorOf(key.Fill), Is.EqualTo(ColorOf(canvas)), "A key that is not selected is hollow.");
            AssertSelected(selectedKey.Fill, "a selected key");
            AssertSelected(handle.Fill, "the inside of a control point");
            AssertSelected(handle.Stroke, "the edge of a control point");
            AssertSelected(handleLine.Stroke, "the line to a control point");
        });

        void AssertSelected(IBrush? mark, string description)
        {
            Assert.That(ColorOf(mark), Is.EqualTo(highlight), description);
            AssertContrast(mark, canvas, 3, description);
        }
    }

    [AvaloniaTest]
    public async Task Timeline_toolbar_checked_state_stands_out_in_high_contrast()
    {
        await TestReset.ResetShellAsync();
        using TimelineTestHost host = await TimelineTestHost.CreateAsync("high-contrast-timeline-toolbar", MediaTime.FromSeconds(2));
        AssertCheckedToggles(host.Window, [host.View.FindControl<ToggleButton>("SnapButton")!, host.View.FindControl<ToggleButton>("RippleButton")!]);
    }

    [AvaloniaTest]
    public async Task Graph_toolbar_checked_state_stands_out_in_high_contrast()
    {
        using var graph = await GraphEditorContextMenuTests.GraphScope.CreateAsync();
        ToggleButton[] toggles = [.. graph.View.FindControl<WrapPanel>("GraphToolbar")!.GetVisualDescendants().OfType<ToggleButton>()];
        Assert.That(toggles.Select(toggle => toggle.Tag), Is.EqualTo(new[] { "Snap", "TransformBox", "AutoHeight" }));
        AssertCheckedToggles(graph.Window, toggles);
    }

    private static void AssertCheckedToggles(Window window, ToggleButton[] toggles)
    {
        foreach (ThemeVariant theme in ThemePixels.Themes)
        {
            window.RequestedThemeVariant = theme;
            HeadlessTestHelpers.Render(2);
            bool highContrast = theme == FluentAvaloniaTheme.HighContrastTheme;
            Color checkedFill = highContrast
                ? SystemColor(window, "SystemColorHighlightColor")
                : ColorOf(Brush(window, "ToggleButtonBackgroundIndeterminate"));
            Color checkedText = highContrast
                ? SystemColor(window, "SystemColorHighlightTextColor")
                : ColorOf(Brush(window, "ToggleButtonForegroundIndeterminate"));

            foreach (ToggleButton toggle in toggles)
            {
                foreach (bool? state in (bool?[])[false, null, true])
                {
                    using IDisposable? stateOverride = toggle.SetValue(ToggleButton.IsCheckedProperty, state, Avalonia.Data.BindingPriority.Animation);
                    HeadlessTestHelpers.Render(2);
                    ContentPresenter presenter = toggle.GetVisualDescendants().OfType<ContentPresenter>()
                        .Single(control => control.Name == "ContentPresenter");
                    string context = $"{toggle.Name ?? toggle.Tag}, {theme}, checked = {state?.ToString() ?? "indeterminate"}";
                    Assert.Multiple(() =>
                    {
                        Assert.That(toggle.IsChecked, Is.EqualTo(state), context);
                        Color expectedFill = state == true ? checkedFill : Colors.Transparent;
                        Assert.That(ColorOf(presenter.Background), Is.EqualTo(expectedFill), context);
                        if (state == true)
                        {
                            Assert.That(ColorOf(presenter.Foreground), Is.EqualTo(checkedText), context);
                        }
                    });
                }
            }
        }
    }

    private static void AssertWindowFill(IBrush? background, Color expected, string description)
    {
        Assert.That(background, Is.InstanceOf<ISolidColorBrush>(), description);
        if (background is ISolidColorBrush brush)
        {
            Assert.That(brush.Color, Is.EqualTo(expected), description);
            Assert.That(brush.Opacity, Is.EqualTo(1), description);
        }
    }

    // Between what a translucent brush leaves on the ground and the ground itself, as in WCAG.
    private static void AssertContrast(IBrush? mark, IBrush? ground, double minimum, string description)
    {
        var brush = (ISolidColorBrush)mark!;
        Color under = ColorOf(ground);
        double alpha = brush.Color.A / 255d * brush.Opacity;
        double drawn = AccentResolution.RelativeLuminance(Color.FromRgb(
            Mix(brush.Color.R, under.R), Mix(brush.Color.G, under.G), Mix(brush.Color.B, under.B))) + 0.05;
        double empty = AccentResolution.RelativeLuminance(under) + 0.05;
        Assert.That(Math.Max(drawn, empty) / Math.Min(drawn, empty), Is.GreaterThanOrEqualTo(minimum), description);

        byte Mix(byte color, byte background) => (byte)Math.Round(double.Lerp(background, color, alpha));
    }

    private static Rectangle SelectionMark(Control selection) =>
        selection.GetVisualDescendants().OfType<Rectangle>().Single(mark => mark.Name == "PART_SelectedPipe");

    private static Border SelectionLine(TabStrip tabs) =>
        tabs.GetVisualDescendants().OfType<Border>().Single(line => line.Name == "SelectionLine");

    private static Color SystemColor(Control control, string key)
    {
        Assert.That(control.TryFindResource(key, control.ActualThemeVariant, out object? value), Is.True, key);
        return (Color)value!;
    }

    private static IBrush Brush(Control control, string key)
    {
        Assert.That(control.TryFindResource(key, control.ActualThemeVariant, out object? value), Is.True, key);
        return (IBrush)value!;
    }

    private static Color ColorOf(IBrush? brush) => ((ISolidColorBrush)brush!).Color;

    private sealed class ListedDecoder(string name, string[] video, string[] audio) : IDecoderInfo
    {
        public string Name => name;

        public MediaReader? Open(string file, MediaOptions options) => null;

        public IEnumerable<string> VideoExtensions() => video;

        public IEnumerable<string> AudioExtensions() => audio;
    }
}
