using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Extensibility;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.Styling;
using static Beutl.HeadlessUITests.CommandPaletteTestHost;

namespace Beutl.HeadlessUITests;

// Pins the result item layout: the title has its own full-width row, and the bounded category and the
// description each sit on their own line below it.
[TestFixture]
public class CommandPaletteViewLayoutTests
{
    private const double CategoryMaxWidth = 120;

    private const string TitleText = "Test Command";
    private const string CategoryText = "Very Long Category Name That Should Be Bounded";
    private const string DescriptionText =
        "This is a very long command description that would previously be cramped next to the category label on a narrow window";

    private static (Control Built, Window ViewWindow, Window HostWindow) BuildItem(double hostWidth)
    {
        // Inflate the real view so we can lift its ListBox.ItemTemplate out, then materialize it for a
        // single item. A null DataContext leaves the FilteredCommands binding unset (no items), but the
        // ItemTemplate object is still present on the ListBox. The palette shows only while open, so it is shown
        // here by hand.
        var view = new CommandPaletteView { IsVisible = true };
        var window = new Window { Content = view, Width = 480, Height = 480 };
        Window? host = null;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();

            ListBox? listBox = view.FindDescendantOfType<ListBox>();
            Assert.That(listBox, Is.Not.Null, "CommandPaletteView should inflate its results ListBox");
            IDataTemplate? template = listBox!.ItemTemplate;
            Assert.That(template, Is.Not.Null, "results ListBox should declare an ItemTemplate");

            var command = new PaletteCommand(
                Id: "test.command",
                DisplayName: TitleText,
                Description: DescriptionText,
                CategoryName: CategoryText,
                KeyGesture: new KeyGesture(Key.P, KeyModifiers.Control),
                CanExecute: () => true,
                ExecuteAsync: _ => Task.CompletedTask);
            var item = new CommandPaletteItemViewModel(command, isEnabled: true, relevance: 0);

            Control? built = template!.Build(item);
            Assert.That(built, Is.Not.Null, "the ItemTemplate should build a control for the item");
            built!.DataContext = item;

            host = new Window { Content = built, Width = hostWidth, Height = 200 };
            host.Show();
            HeadlessTestHelpers.Render();
            return (built, window, host);
        }
        catch
        {
            // The shared headless Application does not auto-close windows; close them on failure too.
            host?.Close();
            window.Close();
            HeadlessTestHelpers.Settle();
            throw;
        }
    }

    private static TextBlock FindTextBlock(Control root, Func<string, bool> predicate)
    {
        TextBlock? match = root.GetVisualDescendants()
            .OfType<TextBlock>()
            .FirstOrDefault(t => t.Text is { } text && predicate(text));
        Assert.That(match, Is.Not.Null, "expected a matching TextBlock in the item template");
        return match!;
    }

    [AvaloniaTest]
    [TestCase(320, false)]
    [TestCase(900, false)]
    [TestCase(320, true)]
    [TestCase(900, true)]
    public async Task Command_search_starts_below_the_input_without_prompt_space(int width, bool light)
    {
        var extension = new SearchExtension();
        var provider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        provider.AddExtensions(-45009, [extension]);
        var editor = new EditorService(provider, TestShell.MainViewModel.AppServices, TestShell.Sessions);
        var manager = new ContextCommandManager(new ContextCommandSettingsStore(), new NotificationService());
        manager.Register(extension);
        var handler = new Handler(async execution =>
            await execution.Interaction!.ShowInputAsync(new ContextCommandInputOptions { Prompt = "Prompt message" }));
        var service = new CommandPaletteService(manager, new FixedHandlerProvider(handler), () => null, editor, provider);
        using var palette = new CommandPaletteViewModel(service, editor);
        var view = new CommandPaletteView { DataContext = palette };
        var window = new Window
        {
            Content = view,
            Width = width,
            Height = 640,
            RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark
        };
        window.Show();
        try
        {
            palette.Open();
            HeadlessTestHelpers.Render();
            TextBox query = view.FindControl<TextBox>("QueryTextBox")!;
            ListBox results = view.FindControl<ListBox>("ResultsListBox")!;
            ListBoxItem first = results.GetVisualDescendants().OfType<ListBoxItem>().First();
            double queryBottom = query.TranslatePoint(new Point(0, query.Bounds.Height), view)!.Value.Y;
            double firstTop = first.TranslatePoint(default, view)!.Value.Y;

            Assert.That(firstTop - queryBottom, Is.InRange(0d, 16d),
                "The command list must follow the input without reserving blank prompt messages.");
            Assert.That(results.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "."), Is.True);
            HeadlessCapture.SaveIfRequested(window, nameof(CommandPaletteViewLayoutTests), $"command-search-{width}-{light}");

            // Returning from an interactive step must not leave its message area behind.
            Task operation = palette.ExecuteSelectedAsync();
            HeadlessTestHelpers.Render();
            palette.Close();
            await operation;
            palette.Open();
            HeadlessTestHelpers.Render();
            first = results.GetVisualDescendants().OfType<ListBoxItem>().First();
            queryBottom = query.TranslatePoint(new Point(0, query.Bounds.Height), view)!.Value.Y;
            firstTop = first.TranslatePoint(default, view)!.Value.Y;
            Assert.That(firstTop - queryBottom, Is.InRange(0d, 16d));
        }
        finally
        {
            palette.Close();
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Shortcut_font_applies_to_the_key_hint_and_keeps_description_styling(bool light)
    {
        using var theme = ThemeVariantScope.Use(light ? ThemeVariant.Light : ThemeVariant.Dark);
        var (built, viewWindow, hostWindow) = BuildItem(320);
        try
        {
            TextBlock hint = FindTextBlock(built, text => text == "Ctrl+P");
            TextBlock description = FindTextBlock(built, text => text == DescriptionText);
            Assert.Multiple(() =>
            {
                Assert.That(hint.Classes, Does.Contain("shortcut"));
                Assert.That(description.Classes, Does.Not.Contain("shortcut"));
                Assert.That(hint.FontFamily, Is.EqualTo(Application.Current!.FindResource("BeutlShortcutFontFamily")));
                Assert.That(description.FontFamily, Is.EqualTo(Application.Current!.FindResource("BeutlUIFontFamily")));
            });
        }
        finally
        {
            hostWindow.Close();
            viewWindow.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    [TestCase(Key.OemPeriod, KeyModifiers.None, ".")]
    [TestCase(Key.OemComma, KeyModifiers.None, ",")]
    [TestCase(Key.OemPeriod, KeyModifiers.Alt, "Alt+.")]
    [TestCase(Key.OemComma, KeyModifiers.Shift, "Shift+,")]
    [TestCase(Key.OemQuestion, KeyModifiers.Control, "Ctrl+/")]
    [TestCase(Key.D1, KeyModifiers.Control, "Ctrl+1")]
    [TestCase(Key.OemComma, KeyModifiers.Meta | KeyModifiers.Shift, "Shift+Cmd+,")]
    public void Shortcut_labels_show_keys_instead_of_enum_names(Key key, KeyModifiers modifiers, string expected)
    {
        Assert.That(CreateItem(new KeyGesture(key, modifiers)).KeyGestureText, Is.EqualTo(expected));
    }

    [Test]
    public void Missing_shortcut_has_no_label()
    {
        Assert.That(CreateItem(null).KeyGestureText, Is.Null);
    }

    private static CommandPaletteItemViewModel CreateItem(KeyGesture? gesture)
        => new(new PaletteCommand("test", "Test", null, "Test", gesture, () => true, _ => Task.CompletedTask), true, 0);

    private sealed class SearchExtension : ViewExtension
    {
        public override string DisplayName => "タイムライン";
        public override IEnumerable<ContextCommandDefinition> ContextCommands =>
        [
            HandlerCommand("test.moveRight", "1 フレーム右へ移動", [new("OemPeriod")]),
            HandlerCommand("test.moveLeft", "1 フレーム左へ移動", [new("OemComma")]),
            HandlerCommand("test.moveSecond", "1 秒右へ移動", [new("Alt+OemPeriod")]),
            HandlerCommand("test.moveTen", "10 フレーム左へ移動", [new("Shift+OemComma")])
        ];
    }

    // #6681: high contrast fills a row that is selected or pointed at with the color of the selection, on which a category or
    // a description with a color of its own can hardly be read.
    [AvaloniaTest]
    public void The_texts_of_a_command_follow_its_row_in_high_contrast()
    {
        using var theme = ThemeVariantScope.Use(FluentAvaloniaTheme.HighContrastTheme);
        var (palette, view, window) = OpenRows(new Handler(_ => Task.CompletedTask));
        try
        {
            ListBox results = view.FindControl<ListBox>("ResultsListBox")!;
            ListBoxItem[] rows = RowTextColors.Rows(results);
            Assert.That(rows.Select(row => ((CommandPaletteItemViewModel)row.DataContext!).DisplayName),
                Is.SupersetOf(["Described command", "Other command", "Plain command"]));
            RowTextColors.Capture(results, rows[0], rows[1], nameof(CommandPaletteViewLayoutTests), "command-palette");

            RowTextColors.AssertColors(results, rows, (row, mark) =>
                mark is TextBlock text && row.DataContext is CommandPaletteItemViewModel command
                    ? text.Text == command.Description ? "TextSecondaryBrush"
                        : text.Text == command.CategoryName ? "TextFaintBrush"
                        : null
                    : null,
                // The shortcut badge has a fill of its own, which high contrast leaves transparent.
                grounded: mark => mark.Classes.Contains("shortcut"));
        }
        finally
        {
            palette.Close();
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task The_descriptions_of_a_choice_follow_its_row_in_high_contrast()
    {
        using var theme = ThemeVariantScope.Use(FluentAvaloniaTheme.HighContrastTheme);
        var handler = new Handler(async execution => await execution.Interaction!.ShowQuickPickAsync<int>(
        [
            new("First choice", 1, "About the first choice"),
            new("Second choice", 2, "About the second choice"),
            new("Third choice", 3),
        ]));
        var (palette, view, window) = OpenRows(handler);
        Task? operation = null;
        try
        {
            palette.SelectedCommand.Value = palette.FilteredCommands.Single(command => command.DisplayName == "Described command");
            operation = palette.ExecuteSelectedAsync();
            await UntilAsync(() => palette.Prompt.Value?.FilteredChoices.Count == 3);
            FrameClock.SkipMotion(window);
            ListBox choices = view.FindControl<ListBox>("ChoicesListBox")!;
            ListBoxItem[] rows = RowTextColors.Rows(choices);
            Assert.That(rows, Has.Length.EqualTo(3));
            RowTextColors.Capture(choices, rows[0], rows[1], nameof(CommandPaletteViewLayoutTests), "command-palette-choices");

            RowTextColors.AssertColors(choices, rows, (row, mark) =>
                mark is TextBlock text && text.Text == ((CommandPaletteChoiceViewModel)row.DataContext!).Description
                    ? "TextSecondaryBrush"
                    : null);
        }
        finally
        {
            palette.Close();
            if (operation is not null)
                await operation;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // The palette with commands that have a category, a description or a shortcut, open in a window of its own.
    private static (CommandPaletteViewModel Palette, CommandPaletteView View, Window Window) OpenRows(Handler handler)
    {
        var extension = new DescribedExtension();
        var provider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        provider.AddExtensions(-45010, [extension]);
        var editor = new EditorService(provider, TestShell.MainViewModel.AppServices, TestShell.Sessions);
        var manager = new ContextCommandManager(new ContextCommandSettingsStore(), new NotificationService());
        manager.Register(extension);
        var service = new CommandPaletteService(manager, new FixedHandlerProvider(handler), () => null, editor, provider);
        var palette = new CommandPaletteViewModel(service, editor);
        var view = new CommandPaletteView { DataContext = palette };
        var window = new Window { Content = view, Width = 480, Height = 480 };
        window.Show();
        palette.Open();
        HeadlessTestHelpers.Render();
        FrameClock.SkipMotion(window);
        return (palette, view, window);
    }

    private sealed class DescribedExtension : ViewExtension
    {
        public override string DisplayName => "Timeline";
        public override IEnumerable<ContextCommandDefinition> ContextCommands =>
        [
            new ContextCommandDefinition<Handler>("test.described", "Described command", "What the described command does",
                [new("Ctrl+Shift+K")])
            {
                ExecuteOnAsync = (handler, execution) => handler.ExecuteAsync(execution),
            },
            new ContextCommandDefinition<Handler>("test.other", "Other command", "What the other command does")
            {
                ExecuteOnAsync = (handler, execution) => handler.ExecuteAsync(execution),
            },
            HandlerCommand("test.plain", "Plain command", [new("OemPeriod")]),
        ];
    }

    [AvaloniaTest]
    public void Description_is_on_its_own_line_below_the_category()
    {
        (Control built, Window viewWindow, Window hostWindow) = BuildItem(hostWidth: 320);
        try
        {
            TextBlock category = FindTextBlock(built, t => t == CategoryText);
            TextBlock description = FindTextBlock(built, t => t.StartsWith("This is a very long"));

            double categoryY = category.TranslatePoint(new Point(0, 0), built)!.Value.Y;
            double descriptionY = description.TranslatePoint(new Point(0, 0), built)!.Value.Y;

            Assert.That(
                descriptionY,
                Is.GreaterThan(categoryY + 1),
                "the description should wrap to its own line below the category, not sit beside it");
        }
        finally
        {
            hostWindow.Close();
            viewWindow.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public void Category_label_is_width_bounded()
    {
        (Control built, Window viewWindow, Window hostWindow) = BuildItem(hostWidth: 320);
        try
        {
            TextBlock category = FindTextBlock(built, t => t == CategoryText);

            Assert.That(
                category.Bounds.Width,
                Is.LessThanOrEqualTo(CategoryMaxWidth + 0.5),
                "the category label should be a compact, width-bounded label even for long category names");
        }
        finally
        {
            hostWindow.Close();
            viewWindow.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public void Title_is_not_starved_at_narrow_width()
    {
        (Control built, Window viewWindow, Window hostWindow) = BuildItem(hostWidth: 320);
        try
        {
            TextBlock title = FindTextBlock(built, t => t == TitleText);
            TextBlock category = FindTextBlock(built, t => t == CategoryText);

            // On its own full-width row the title spans most of the content column; sharing a row with
            // the bounded ~120px category would leave it far narrower than this threshold.
            Assert.That(
                title.Bounds.Width,
                Is.GreaterThan(CategoryMaxWidth + 60),
                "the command title must keep a substantial, full-row width and not be starved by the category at narrow widths");

            double titleY = title.TranslatePoint(new Point(0, 0), built)!.Value.Y;
            double categoryY = category.TranslatePoint(new Point(0, 0), built)!.Value.Y;

            Assert.That(
                categoryY,
                Is.GreaterThan(titleY + 1),
                "the category should sit on its own line below the title, not share the title's row");
        }
        finally
        {
            hostWindow.Close();
            viewWindow.Close();
            HeadlessTestHelpers.Settle();
        }
    }
}
