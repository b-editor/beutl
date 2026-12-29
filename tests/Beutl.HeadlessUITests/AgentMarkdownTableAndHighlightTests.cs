using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Testing.Headless;
using LiveMarkdown.Avalonia;
using Markdig;
using TextMateSharp.Grammars;
using CodeBlock = LiveMarkdown.Avalonia.CodeBlock;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable]
public sealed class AgentMarkdownTableAndHighlightTests
{
    private const string WideThreeColumnTableMarkdown = """
        Here is a comparison of the export profiles for this scene:

        | Export Profile | Codec and Audio Format | Recommended Use Case |
        | --- | --- | --- |
        | Archive Master | ProRes 422 HQ, 48 kHz PCM | Archival and color grading |
        | Web Delivery | H.264 High, AAC 320 kbps | Uploads and client review |
        | Proxy Draft | H.264 Main, 720p proxy | Quick timeline preview |
        """;

    private const string NumericMatrixTableMarkdown = """
        | Metric | Q1 2025 | Q2 2025 | Q3 2025 | Q4 2025 | YoY Change |
        | --- | ---: | ---: | ---: | ---: | ---: |
        | Frame Time | 16.4 ms | 14.8 ms | 13.2 ms | 11.9 ms | -27.4% |
        | Memory | 512 MB | 498 MB | 476 MB | 440 MB | -14.1% |
        | Cache Hit | 82.5% | 86.0% | 91.2% | 94.8% | +12.3% |
        """;

    [AvaloniaTest]
    public async Task WideThreeColumnTableStacksAt340PxAndStaysTableAt900Px()
    {
        using var theme = AgentTabViewTests.UseDockTheme(ThemeVariant.Dark);
        await using var workspace = new AgentTabTestWorkspace();
        workspace.Bridge.Script = (request, _) =>
        {
            workspace.Bridge.Emit(new AgentAssistantMessageCompleted(
                request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, WideThreeColumnTableMarkdown));
            return Task.CompletedTask;
        };

        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var view = new AgentTabView { DataContext = model };
        var window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 340, 720);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(4);

            model.Prompt = "Compare export profiles";
            await model.SendAsync();
            await HeadlessTestHelpers.WaitUntilAsync(() => !model.IsRunning);
            await HeadlessTestHelpers.WaitUntilAsync(() => view.GetVisualDescendants().OfType<MarkdownTable>().Any());
            FrameClock.SkipMotion(window);
            HeadlessTestHelpers.Render(6);

            HeadlessCapture.SaveIfRequested(view, string.Empty, "agent-table-340");

            MarkdownTable table = view.GetVisualDescendants().OfType<MarkdownTable>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(table.LayoutMode, Is.EqualTo(MarkdownTableLayoutMode.Auto));
                Assert.That(table.EffectiveLayoutMode, Is.EqualTo(MarkdownTableLayoutMode.Stacked));
                Assert.That(table.Classes.Contains(":stacked"), Is.True);
            });

            window.Width = 900;
            HeadlessTestHelpers.Render(6);

            Assert.Multiple(() =>
            {
                Assert.That(table.LayoutMode, Is.EqualTo(MarkdownTableLayoutMode.Auto));
                Assert.That(table.EffectiveLayoutMode, Is.EqualTo(MarkdownTableLayoutMode.Table));
                Assert.That(table.Classes.Contains(":stacked"), Is.False);
                Assert.That(table.Classes.Contains(":table"), Is.True);
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public void NumericMatrixTableStaysTableAt340Px()
    {
        var renderer = new AgentMarkdownRenderer();
        var window = CreateAgentMarkdownWindow(renderer, 340, 480);
        try
        {
            window.Show();
            renderer.StaticMarkdown = NumericMatrixTableMarkdown;
            HeadlessTestHelpers.Render(4);

            MarkdownTable table = renderer.GetVisualDescendants().OfType<MarkdownTable>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(table.LayoutMode, Is.EqualTo(MarkdownTableLayoutMode.Auto));
                Assert.That(table.IsNumericMatrix, Is.True);
                Assert.That(table.EffectiveLayoutMode, Is.EqualTo(MarkdownTableLayoutMode.Table));
                Assert.That(table.Classes.Contains(":stacked"), Is.False);
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public void PlainMarkdownRendererKeepsTableLayoutAndDoesNotInterceptSyntaxHighlighting()
    {
        const string language = "perl";
        Assert.That(SyntaxHighlighting.IsWarm(language, ThemeName.DarkPlus), Is.False,
            "The scope test requires a cold language not warmed by earlier tests.");

        var renderer = new MarkdownRenderer
        {
            CodeBlockColorTheme = ThemeName.DarkPlus,
        };
        var events = new List<(bool IsWarm, bool Handled)>();
        renderer.AddHandler(
            CodeBlock.SyntaxHighlightRequestedEvent,
            (_, e) => events.Add((e.IsWarm, e.Handled)),
            RoutingStrategies.Direct | RoutingStrategies.Bubble,
            handledEventsToo: true);

        var window = CreatePlainMarkdownWindow(renderer, 340, 480);
        try
        {
            window.Show();
            renderer.UpdateProducer = new ImmediateMarkdownProducer(
                WideThreeColumnTableMarkdown + "\n\n```perl\nsub greet {\n    my ($name) = @_;\n    return \"hello $name\";\n}\n```");
            HeadlessTestHelpers.Render(4);

            MarkdownTable table = renderer.GetVisualDescendants().OfType<MarkdownTable>().Single();
            CodeBlock codeBlock = renderer.GetVisualDescendants().OfType<CodeBlock>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(table.LayoutMode, Is.EqualTo(MarkdownTableLayoutMode.Table));
                Assert.That(table.EffectiveLayoutMode, Is.EqualTo(MarkdownTableLayoutMode.Table));
                Assert.That(table.Classes.Contains(":stacked"), Is.False);
                Assert.That(events, Has.Count.EqualTo(1));
                Assert.That(events[0].IsWarm, Is.False);
                Assert.That(events[0].Handled, Is.False,
                    "Plain MarkdownRenderer must not have AgentMarkdownRenderer's SyntaxHighlightRequested handler.");
                Assert.That(HasColoredFormattedRuns(codeBlock), Is.True,
                    "Plain MarkdownRenderer must highlight synchronously when unhandled.");
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task FirstCodeBlockHighlightsOffUiThreadAndSecondBlockHighlightsSynchronously()
    {
        const string language = "lua";
        const string firstCode = "```lua\nlocal function greet(name)\n    return \"hello \" .. name\nend\n```";
        const string secondCode = "```lua\nlocal total = 42\nreturn total\n```";
        Assert.That(SyntaxHighlighting.IsWarm(language, ThemeName.DarkPlus), Is.False,
            "The first-vs-second highlight test requires a cold language.");

        var firstRenderer = new AgentMarkdownRenderer();
        var firstEvents = new List<(bool IsWarm, bool Handled)>();
        firstRenderer.AddHandler(
            CodeBlock.SyntaxHighlightRequestedEvent,
            (_, e) => firstEvents.Add((e.IsWarm, e.Handled)),
            RoutingStrategies.Direct | RoutingStrategies.Bubble,
            handledEventsToo: true);

        var container = new StackPanel { Spacing = 8 };
        container.Children.Add(firstRenderer);
        var window = CreateAgentMarkdownWindow(container, 420, 500);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);

            firstRenderer.StaticMarkdown = firstCode;
            CodeBlock firstBlock = firstRenderer.GetVisualDescendants().OfType<CodeBlock>().Single();

            // Immediately on the UI thread, before the dispatcher can process the background completion:
            Assert.Multiple(() =>
            {
                Assert.That(firstEvents, Has.Count.EqualTo(1));
                Assert.That(firstEvents[0].IsWarm, Is.False);
                Assert.That(firstEvents[0].Handled, Is.True,
                    "AgentMarkdownRenderer must intercept cold code block highlighting.");
                Assert.That(firstBlock.Inlines.Text, Does.Contain("local function greet"));
                Assert.That(HasColoredFormattedRuns(firstBlock), Is.False,
                    "The first cold code block must render plain text immediately instead of blocking the UI thread.");
            });

            await HeadlessTestHelpers.WaitUntilAsync(
                () => HasColoredFormattedRuns(firstBlock),
                message: "The cold code block should receive syntax colors after background preparation completes.");

            Assert.That(SyntaxHighlighting.IsWarm(language, ThemeName.DarkPlus), Is.True);

            var secondRenderer = new AgentMarkdownRenderer();
            var secondEvents = new List<(bool IsWarm, bool Handled)>();
            secondRenderer.AddHandler(
                CodeBlock.SyntaxHighlightRequestedEvent,
                (_, e) => secondEvents.Add((e.IsWarm, e.Handled)),
                RoutingStrategies.Direct | RoutingStrategies.Bubble,
                handledEventsToo: true);
            container.Children.Add(secondRenderer);
            HeadlessTestHelpers.Render(2);

            secondRenderer.StaticMarkdown = secondCode;
            CodeBlock secondBlock = secondRenderer.GetVisualDescendants().OfType<CodeBlock>().Single();

            // Synchronously on the UI thread with no dispatcher pump:
            Assert.Multiple(() =>
            {
                Assert.That(secondEvents, Has.Count.EqualTo(1));
                Assert.That(secondEvents[0].IsWarm, Is.True);
                Assert.That(secondEvents[0].Handled, Is.False,
                    "AgentMarkdownRenderer must leave warm code blocks alone so they highlight synchronously.");
                Assert.That(HasColoredFormattedRuns(secondBlock), Is.True,
                    "The second code block of a warm language must be highlighted synchronously at once.");
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task RemovingOrCancellingCodeBlockBeforeBackgroundHighlightCompletesDoesNotThrow()
    {
        const string detachLanguage = "ruby";
        const string cancelLanguage = "rust";
        Assert.That(SyntaxHighlighting.IsWarm(detachLanguage, ThemeName.DarkPlus), Is.False,
            "The detachment test requires a cold language.");
        Assert.That(SyntaxHighlighting.IsWarm(cancelLanguage, ThemeName.DarkPlus), Is.False,
            "The cancellation test requires a cold language.");

        // 1. Detach renderer and close window before background highlighting finishes.
        var detachTasks = new List<Task>();
        var detachRenderer = new AgentMarkdownRenderer
        {
            HighlightTaskScheduled = detachTasks.Add,
        };
        var detachEvents = new List<(bool IsWarm, bool Handled)>();
        detachRenderer.AddHandler(
            CodeBlock.SyntaxHighlightRequestedEvent,
            (_, e) => detachEvents.Add((e.IsWarm, e.Handled)),
            RoutingStrategies.Direct | RoutingStrategies.Bubble,
            handledEventsToo: true);

        var detachWindow = CreateAgentMarkdownWindow(detachRenderer, 420, 400);
        try
        {
            detachWindow.Show();
            HeadlessTestHelpers.Render(2);

            detachRenderer.StaticMarkdown = "```ruby\ndef greet(name)\n  puts \"hello #{name}\"\nend\n```";
            Assert.That(detachEvents, Has.Count.EqualTo(1));
            Assert.That(detachEvents[0], Is.EqualTo((false, true)));
            Assert.That(detachTasks, Has.Count.EqualTo(1));

            CodeBlock detachBlock = detachRenderer.GetVisualDescendants().OfType<CodeBlock>().Single();
            Assert.That(HasColoredFormattedRuns(detachBlock), Is.False);

            detachWindow.Content = null;
            detachWindow.Close();
            Assert.That(detachBlock.IsAttachedToVisualTree(), Is.False);

            Task detachTask = detachTasks[0];
            await detachTask.WaitAsync(TestLimits.Hang);
            Assert.That(detachTask.IsFaulted, Is.False);
            Assert.That(detachTask.IsCompletedSuccessfully, Is.True);
            Assert.That(SyntaxHighlighting.IsWarm(detachLanguage, ThemeName.DarkPlus), Is.True);

            // Drain the UI callback posted by e.Complete() and confirm it ran cleanly on the detached block.
            HeadlessTestHelpers.Settle(4);
            Assert.That(HasColoredFormattedRuns(detachBlock), Is.True);
        }
        finally
        {
            if (detachWindow.IsVisible)
                detachWindow.Close();
            HeadlessTestHelpers.Settle();
        }

        // 2. Clear and replace content immediately so the pending highlight CancellationToken is cancelled in flight.
        var cancelTasks = new List<Task>();
        var cancelRenderer = new AgentMarkdownRenderer
        {
            HighlightTaskScheduled = cancelTasks.Add,
        };
        var cancelEvents = new List<(bool IsWarm, bool Handled, CancellationToken Token)>();
        cancelRenderer.AddHandler(
            CodeBlock.SyntaxHighlightRequestedEvent,
            (_, e) => cancelEvents.Add((e.IsWarm, e.Handled, e.CancellationToken)),
            RoutingStrategies.Direct | RoutingStrategies.Bubble,
            handledEventsToo: true);

        var cancelWindow = CreateAgentMarkdownWindow(cancelRenderer, 420, 400);
        try
        {
            cancelWindow.Show();
            HeadlessTestHelpers.Render(2);

            cancelRenderer.StaticMarkdown = "```rust\nfn main() {\n    println!(\"hello\");\n}\n```";
            Assert.That(cancelEvents, Has.Count.EqualTo(1));
            Assert.That((cancelEvents[0].IsWarm, cancelEvents[0].Handled), Is.EqualTo((false, true)));
            Assert.That(cancelTasks, Has.Count.EqualTo(1));

            CodeBlock cancelBlock = cancelRenderer.GetVisualDescendants().OfType<CodeBlock>().Single();
            cancelBlock.Code = null;
            cancelRenderer.StaticMarkdown = "Plain text replacement.";
            Assert.That(cancelEvents[0].Token.IsCancellationRequested, Is.True);

            Task cancelTask = cancelTasks[0];
            await cancelTask.ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(TestLimits.Hang);
            Assert.That(cancelTask.IsFaulted, Is.False,
                () => $"Cancelled highlight task faulted: {cancelTask.Exception}");
            Assert.That(cancelTask.Status, Is.AnyOf(TaskStatus.RanToCompletion, TaskStatus.Canceled));

            // Drain any UI callbacks queued before cancellation and confirm the cleared block was untouched.
            HeadlessTestHelpers.Render(4);
            HeadlessTestHelpers.Settle(4);
            Assert.That(cancelBlock.Inlines, Is.Empty);
        }
        finally
        {
            cancelWindow.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    private static Window CreateAgentMarkdownWindow(Control content, double width, double height)
    {
        var window = new Window
        {
            Width = width,
            Height = height,
            RequestedThemeVariant = ThemeVariant.Dark,
        };
        window.Styles.Add(new StyleInclude((Uri?)null)
        {
            Source = new Uri("avares://Beutl.Editor.Components/AgentTab/Views/AgentMarkdownStyles.axaml"),
        });
        window.Content = content;
        return window;
    }

    private static Window CreatePlainMarkdownWindow(Control content, double width, double height)
    {
        var window = new Window
        {
            Width = width,
            Height = height,
            RequestedThemeVariant = ThemeVariant.Dark,
        };
        window.Resources.MergedDictionaries.Add(new ResourceInclude((Uri?)null)
        {
            Source = new Uri("avares://LiveMarkdown.Avalonia/Defaults.axaml"),
        });
        window.Styles.Add(new StyleInclude((Uri?)null)
        {
            Source = new Uri("avares://LiveMarkdown.Avalonia/Styles.axaml"),
        });
        window.Content = content;
        return window;
    }

    private static bool HasColoredFormattedRuns(CodeBlock codeBlock)
    {
        return EnumerateRuns(codeBlock.Inlines)
            .Any(run => SyntaxHighlighting.IsRunFormatted(run) && run.Foreground is not null);
    }

    private static IEnumerable<Run> EnumerateRuns(InlineCollection inlines)
    {
        foreach (Inline inline in inlines)
        {
            if (inline is Run run)
            {
                yield return run;
            }
            else if (inline is Span span)
            {
                foreach (Run child in EnumerateRuns(span.Inlines))
                    yield return child;
            }
        }
    }

    private sealed class ImmediateMarkdownProducer(string markdown) : IMarkdownUpdateProducer
    {
        private static readonly MarkdownPipeline s_pipeline =
            new MarkdownPipelineBuilder().UseAdvancedExtensions().UseCodeBlockSpanFixer().Build();

        private MarkdownDocumentUpdate? _update;

        public ObservableStringBuilder? MarkdownBuilder
        {
            get => null;
            set
            {
                if (value is not null)
                    throw new NotSupportedException("Immediate Markdown has no builder.");
            }
        }

        public IDisposable Subscribe(IObserver<MarkdownDocumentUpdate> observer)
        {
            _update ??= new MarkdownDocumentUpdate.Full(Markdown.Parse(markdown, s_pipeline));
            observer.OnNext(_update);
            return System.Reactive.Disposables.Disposable.Empty;
        }
    }
}
