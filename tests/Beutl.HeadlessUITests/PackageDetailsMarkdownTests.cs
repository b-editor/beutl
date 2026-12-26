using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.LogicalTree;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Converters;
using Beutl.Pages.ExtensionsPages.DiscoverPages;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels.ExtensionsPages.DiscoverPages;
using FluentAvalonia.Styling;
using FluentAvalonia.UI.Controls;
using LiveMarkdown.Avalonia;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using TextMateSharp.Grammars;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class PackageDetailsMarkdownTests
{
    private const string Description = """
        ## 拡張機能について

        **Sample Extension** adds *animated* titles and `captions` to your projects.

        - Create titles with reusable presets.
        - Customize colors, timing, and layout. Long descriptions wrap inside the card even when the extensions window is narrow.
        - [ ] Translate the presets.

        > Compatible with the latest version of Beutl.

        [Documentation](https://example.com/docs)

        ```json
        { "quality": "high", "enabled": true }
        ```
        """;

    private const string ReleaseNotes = """
        ### Changes

        - **Improved** title rendering.
        - Fixed the `caption` layout.

        1. Install the extension.
        2. Restart Beutl.
        3. [x] Add a title.
        """;

    [AvaloniaTest]
    [TestCase(800, "light")]
    [TestCase(1100, "light")]
    [TestCase(800, "dark")]
    [TestCase(1100, "dark")]
    [TestCase(800, "high-contrast")]
    [TestCase(1100, "high-contrast")]
    public async Task DetailsRenderMarkdownAndFollowDescriptionAndReleaseChanges(int width, string theme)
    {
        using StoreHandler handler = CreateHandler();
        using var http = new HttpClient(handler);
        var provider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        await using var app = new BeutlApiApplication(
            http,
            provider,
            TestShell.Configuration.ViewConfig,
            TestShell.Configuration.UpdateConfig
        );
        var package = await app.GetResource<DiscoverService>()
            .GetPackage("Beutl.MarkdownSample", CancellationToken.None);
        using var viewModel = new PackageDetailsPageViewModel(
            package,
            app,
            new EditorService(provider, TestShell.MainViewModel.AppServices, TestShell.Sessions),
            new ProjectService(
                TestShell.Configuration.ViewConfig,
                TestShell.FontManager,
                TestShell.Notifications,
                TestShell.Sessions
            )
        );
        await viewModel.IsBusy.FirstAsync(busy => !busy).ToTask().WaitAsync(TimeSpan.FromSeconds(10));
        var page = new PackageDetailsPage { DataContext = viewModel };
        var window = new Window
        {
            Content = page,
            Width = width,
            Height = 950,
            RequestedThemeVariant = theme switch
            {
                "dark" => ThemeVariant.Dark,
                "high-contrast" => FluentAvaloniaTheme.HighContrastTheme,
                _ => ThemeVariant.Light,
            },
        };

        try
        {
            window.Show();
            var description = page.FindControl<MarkdownRenderer>("descriptionMarkdown")!;
            var notes = page.FindControl<MarkdownRenderer>("releaseNotesMarkdown")!;
            await WaitForUpdate(description, null);
            await WaitForUpdate(notes, null);
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(
                    description
                        .GetVisualDescendants()
                        .OfType<MarkdownHeading>()
                        .Any(control => control.Classes.Contains("Heading2Block")),
                    Is.True
                );
                Assert.That(
                    notes
                        .GetVisualDescendants()
                        .OfType<MarkdownHeading>()
                        .Any(control => control.Classes.Contains("Heading3Block")),
                    Is.True
                );
                Assert.That(
                    description.GetVisualDescendants().OfType<LiveMarkdown.Avalonia.CodeBlock>().Single().Language,
                    Is.EqualTo("json")
                );
                Assert.That(
                    description.CodeBlockColorTheme,
                    Is.EqualTo(theme == "dark" ? ThemeName.DarkPlus : ThemeName.LightPlus)
                );
                Assert.That(description.Bounds.Width, Is.GreaterThan(0));
                Assert.That(
                    description.TranslatePoint(new Point(description.Bounds.Width, 0), window)!.Value.X,
                    Is.LessThanOrEqualTo(width),
                    "The description must wrap inside the window instead of running past its edge."
                );
                Assert.That(notes.Bounds.Width, Is.EqualTo(description.Bounds.Width));
            });

            var codeBlock = description.GetVisualDescendants().OfType<LiveMarkdown.Avalonia.CodeBlock>().Single();
            var frame = (Control)codeBlock.GetVisualChildren().Single();
            MarkdownTextBlock code = codeBlock.CodeTextBlock;
            Assert.That(code.GetVisualAncestors(), Does.Contain(frame), "the code is in the block's frame");
            Assert.That(code.Bounds.Height, Is.GreaterThan(0), "the code is laid out");
            Assert.That(
                new Rect(frame.Bounds.Size).Contains(
                    new Rect(code.TranslatePoint(default, frame)!.Value, code.Bounds.Size)
                ),
                Is.True,
                "the frame holds the code"
            );

            // A task item shows its box beside its bullet or number.
            static string[] Markers(MarkdownRenderer renderer) =>
                renderer
                    .GetVisualDescendants()
                    .OfType<MarkdownListMarker>()
                    .Select(marker =>
                        marker.GetVisualDescendants().OfType<TextBlock>().Single(glyph => glyph.Name == "PART_Marker")
                    )
                    .Select(glyph => glyph.IsEffectivelyVisible ? glyph.Text! : "hidden")
                    .ToArray();
            Assert.That(Markers(description), Is.EqualTo(new[] { "●", "●", "●" }));
            Assert.That(Markers(notes), Is.EqualTo(new[] { "●", "●", "1.", "2.", "3." }));
            Assert.That(
                description.TryFindResource("ControlCornerRadius", description.ActualThemeVariant, out object? radius),
                Is.True
            );
            Assert.That(
                description.GetVisualDescendants().OfType<CheckBox>().Single().CornerRadius,
                Is.EqualTo(radius),
                "the box keeps the round corners of the page's other controls"
            );

            if (theme == "high-contrast")
            {
                Assert.That(
                    description.TryFindResource(
                        "SystemColorWindowTextColor",
                        description.ActualThemeVariant,
                        out object? foreground
                    ),
                    Is.True
                );
                Assert.That(
                    description.TryFindResource(
                        "SystemColorWindowColor",
                        description.ActualThemeVariant,
                        out object? background
                    ),
                    Is.True
                );
                var inline = description.GetLogicalDescendants().OfType<LiveMarkdown.Avalonia.CodeInline>().Single();
                Assert.That(((Avalonia.Media.ISolidColorBrush)inline.Foreground!).Color, Is.EqualTo(foreground));
                Assert.That(((Avalonia.Media.ISolidColorBrush)inline.Background!).Color, Is.EqualTo(background));
                var language = description
                    .GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Single(control => control.Name == "PART_LanguageTextBlock");
                var header = (Border)language.Parent!.Parent!;
                Assert.That(((Avalonia.Media.ISolidColorBrush)language.Foreground!).Color, Is.EqualTo(foreground));
                Assert.That(((Avalonia.Media.ISolidColorBrush)header.Background!).Color, Is.EqualTo(background));
            }

            description.SelectAll();
            Assert.That(
                description.SelectedText,
                Does.Contain("Sample Extension").And.Not.Contain("**Sample Extension**")
            );
            description.ClearSelection();

            var previousNotes = notes.DocumentUpdate;
            viewModel.SelectedRelease.Value = viewModel.AllReleases.Single(release => release.Version.Value == "1.0.0");
            await WaitForUpdate(notes, previousNotes);
            notes.SelectAll();
            Assert.That(notes.SelectedText, Does.Contain("Previous release").And.Not.Contain("Improved"));
            notes.ClearSelection();

            previousNotes = notes.DocumentUpdate;
            viewModel.SelectedRelease.Value = viewModel.AllReleases.Single(release => release.Version.Value == "0.9.0");
            await WaitForUpdate(notes, previousNotes);
            Assert.That(
                notes.DocumentUpdate!.Document,
                Is.Empty,
                "A release with no notes must clear the previous version's text."
            );

            var previousDescription = description.DocumentUpdate;
            handler.Package = TestStore.CreatePackageResponse("Beutl.MarkdownSample");
            await package.RefreshAsync(CancellationToken.None);
            await WaitForUpdate(description, previousDescription);
            Assert.That(
                description.DocumentUpdate!.Document,
                Is.Empty,
                "Refreshing an empty description must clear the previous text."
            );
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task AnUnwrappedCodeLineKeepsItsScrollBarBelowTheText()
    {
        var page = new PackageDetailsPage();
        MarkdownRenderer renderer = SetDescription(page, $"```\n{new string('x', 200)}\n```");
        var window = new Window
        {
            Content = page,
            Width = 800,
            Height = 600,
        };
        try
        {
            window.Show();
            await WaitForUpdate(renderer, null);
            var codeBlock = renderer.GetVisualDescendants().OfType<LiveMarkdown.Avalonia.CodeBlock>().Single();
            HeadlessTestHelpers.Click(
                codeBlock
                    .GetVisualDescendants()
                    .OfType<ToggleButton>()
                    .Single(button => button.Name == "PART_ToggleTextWrapButton"),
                move: true
            );
            HeadlessTestHelpers.Render();

            ScrollViewer scroller = codeBlock
                .GetVisualDescendants()
                .OfType<ScrollViewer>()
                .Single(viewer => viewer.Name == "PART_ScrollViewer");
            Assert.That(
                scroller.Extent.Width,
                Is.GreaterThan(scroller.Viewport.Width),
                "the line is wider than the block"
            );
            double Bottom(Control control) =>
                control.TranslatePoint(new Point(0, control.Bounds.Height), page)!.Value.Y;
            Assert.That(
                Bottom(scroller) - Bottom(codeBlock.CodeTextBlock),
                Is.EqualTo(4).Within(0.5),
                "the scroll bar at the foot of the block is below the code, not through it"
            );
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task TableCellsStartAtTheTopOfTheirRow()
    {
        var page = new PackageDetailsPage();
        MarkdownRenderer renderer = SetDescription(
            page,
            """
            +------+---------+-------+
            | Name | Notes   | Value |
            +======+=========+=======+
            | Fade | First.  | 2 s   |
            |      |         |       |
            |      | Second. |       |
            +------+---------+-------+
            """
        );
        var window = new Window
        {
            Content = page,
            Width = 800,
            Height = 600,
        };
        try
        {
            window.Show();
            await WaitForUpdate(renderer, null);
            double Top(string text) =>
                renderer
                    .GetVisualDescendants()
                    .OfType<MarkdownTextBlock>()
                    .Single(block => block.Inlines?.Text == text)
                    .TranslatePoint(default, renderer)!
                    .Value.Y;

            Assert.That(Top("Second."), Is.GreaterThan(Top("First.")), "the row is as tall as two paragraphs");
            Assert.That(new[] { Top("Fade"), Top("2 s") }, Is.All.EqualTo(Top("First.")).Within(0.5));
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    [TestCase("file:///C:/Windows/example.txt")]
    [TestCase("javascript:alert(1)")]
    [TestCase("beutl://install/Beutl.Sample")]
    [TestCase("relative/page")]
    public void MarkdownLinksHandleUnsupportedUrisWithoutLaunchingThem(string url)
    {
        var page = new PackageDetailsPage();
        var renderer = page.FindControl<MarkdownRenderer>("descriptionMarkdown")!;
        var args = new LinkClickedEventArgs(
            MarkdownTextBlock.LinkClickEvent,
            renderer,
            new Uri(url, UriKind.RelativeOrAbsolute)
        );
        renderer.RaiseEvent(args);
        Assert.That(args.Handled, Is.True);
    }

    [AvaloniaTest]
    [TestCase("http://127.0.0.1:12345/private.png")]
    [TestCase("https://tracking.example/preview.png")]
    [TestCase("file:///C:/Windows/private.png")]
    [TestCase("avares://Beutl/Assets/private.png")]
    [TestCase("data:image/png;base64,AAAA")]
    [TestCase("relative/preview.png")]
    public async Task PackageImagesKeepAltTextWithoutCreatingImageControls(string url)
    {
        string markdown =
            $"![Inline preview]({url})\n\n![Reference preview][preview]\n\n[preview]: {url}\n\n[![Linked preview]({url})](https://example.com/docs)\n\n![Outer ![Nested preview]({url})]({url})";
        using StoreHandler handler = CreateHandler(markdown, markdown);
        using var http = new HttpClient(handler);
        var provider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        await using var app = new BeutlApiApplication(
            http,
            provider,
            TestShell.Configuration.ViewConfig,
            TestShell.Configuration.UpdateConfig
        );
        var package = await app.GetResource<DiscoverService>()
            .GetPackage("Beutl.MarkdownSample", CancellationToken.None);
        using var viewModel = new PackageDetailsPageViewModel(
            package,
            app,
            new EditorService(provider, TestShell.MainViewModel.AppServices, TestShell.Sessions),
            new ProjectService(
                TestShell.Configuration.ViewConfig,
                TestShell.FontManager,
                TestShell.Notifications,
                TestShell.Sessions
            )
        );
        await viewModel.IsBusy.FirstAsync(busy => !busy).ToTask().WaitAsync(TimeSpan.FromSeconds(10));
        var page = new PackageDetailsPage { DataContext = viewModel };
        var window = new Window
        {
            Content = page,
            Width = 1100,
            Height = 950,
        };
        try
        {
            window.Show();
            foreach (string name in new[] { "descriptionMarkdown", "releaseNotesMarkdown" })
            {
                var renderer = page.FindControl<MarkdownRenderer>(name)!;
                await WaitForUpdate(renderer, null);
                Assert.That(
                    renderer.DocumentUpdate!.Document.Descendants<LinkInline>().Any(link => link.IsImage),
                    Is.False
                );
                Assert.That(
                    renderer.GetVisualDescendants().OfType<Image>(),
                    Is.Empty,
                    "Image nodes must be removed before the renderer can invoke its image loader."
                );
                renderer.SelectAll();
                Assert.That(
                    renderer.SelectedText,
                    Does.Contain("Inline preview")
                        .And.Contain("Reference preview")
                        .And.Contain("Linked preview")
                        .And.Contain("Nested preview")
                );
                renderer.ClearSelection();
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    [TestCase("http://example.com/docs", false)]
    [TestCase("http://example.com/docs", true)]
    [TestCase("https://example.com/docs", false)]
    [TestCase("https://example.com/docs", true)]
    public async Task RenderedWebLinksRequireConfirmationBeforeLaunching(string url, bool open)
    {
        var launched = new List<string>();
        var page = new PackageDetailsPage(launched.Add);
        var renderer = page.FindControl<MarkdownRenderer>("descriptionMarkdown")!;
        renderer.UpdateProducer = (MarkdownUpdateProducer)
            MarkdownConverters.ToProducer.Convert(
                $"[Documentation]({url})",
                typeof(MarkdownUpdateProducer),
                null,
                System.Globalization.CultureInfo.InvariantCulture
            )!;
        var window = new Window
        {
            Content = page,
            Width = 900,
            Height = 600,
        };
        try
        {
            window.Show();
            await WaitForUpdate(renderer, null);
            var text = renderer.GetVisualDescendants().OfType<MarkdownTextBlock>().Single();
            Assert.That(launched, Is.Empty);
            HeadlessTestHelpers.Click(text, new Point(5, text.Bounds.Height / 2), move: true);
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                window.GetVisualDescendants().OfType<FAContentDialog>().Any()
            );
            HeadlessTestHelpers.Render();
            var dialog = window.GetVisualDescendants().OfType<FAContentDialog>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(dialog.Title, Is.EqualTo(Beutl.Language.ExtensionsStrings.OpenUrl_Title));
                Assert.That(((SelectableTextBlock)dialog.Content!).Text, Does.Contain(url));
                Assert.That(launched, Is.Empty, "Clicking the link must only show a confirmation dialog.");
            });

            var button = dialog
                .GetVisualDescendants()
                .OfType<Button>()
                .Single(control => control.Name == (open ? "PrimaryButton" : "CloseButton"));
            HeadlessTestHelpers.Click(button, move: true);
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                !window.GetVisualDescendants().OfType<FAContentDialog>().Any()
            );
            Assert.That(launched, Is.EqualTo(open ? new[] { url } : Array.Empty<string>()));
        }
        finally
        {
            foreach (var dialog in window.GetVisualDescendants().OfType<FAContentDialog>().ToArray())
                dialog.Hide();
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // Shows Markdown as a package's description, without a package.
    private static MarkdownRenderer SetDescription(PackageDetailsPage page, string markdown)
    {
        var renderer = page.FindControl<MarkdownRenderer>("descriptionMarkdown")!;
        renderer.UpdateProducer = (MarkdownUpdateProducer)
            MarkdownConverters.ToProducer.Convert(
                markdown,
                typeof(MarkdownUpdateProducer),
                null,
                System.Globalization.CultureInfo.InvariantCulture
            )!;
        return renderer;
    }

    private static async Task WaitForUpdate(MarkdownRenderer renderer, MarkdownDocumentUpdate? previous)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (renderer.DocumentUpdate is null || ReferenceEquals(renderer.DocumentUpdate, previous))
        {
            HeadlessTestHelpers.Settle();
            await Task.Delay(10, timeout.Token);
        }
        HeadlessTestHelpers.Render();
    }

    private static StoreHandler CreateHandler(string description = Description, string releaseNotes = ReleaseNotes) =>
        new(
            TestStore.CreatePackageResponse("Beutl.MarkdownSample", description),
            TestStore.CreateReleaseResponse("2.0.0", releaseNotes),
            TestStore.CreateReleaseResponse("1.0.0", "Previous release"),
            TestStore.CreateReleaseResponse("0.9.0")
        );
}
