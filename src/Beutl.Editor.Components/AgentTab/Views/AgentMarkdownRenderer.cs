using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.VisualTree;
using Beutl.Logging;
using Beutl.Utilities;
using FluentAvalonia.UI.Controls;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;
using LiveMarkdown.Avalonia;
using Markdig;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Microsoft.Extensions.Logging;
using CodeBlock = LiveMarkdown.Avalonia.CodeBlock;

namespace Beutl.Editor.Components.AgentTab.Views;

internal sealed class AgentMarkdownRenderer : MarkdownRenderer
{
    // Markdown that never changes, such as a sent prompt. It is parsed on the UI thread when it is set,
    // so the text is there in the first frame; streamed Markdown goes through MarkdownBuilder instead,
    // which LiveMarkdown parses off the UI thread.
    public static readonly StyledProperty<string?> StaticMarkdownProperty =
        AvaloniaProperty.Register<AgentMarkdownRenderer, string?>(nameof(StaticMarkdown));

    // Set on a task box that takes the place of its item's bullet, on that bullet's marker and on the paragraph
    // that holds the box. AgentMarkdownStyles then leaves the bullet undrawn and moves the box into its column,
    // as the composer draws such an item.
    private const string TaskBulletClass = "task-bullet";

    // The text block a list's bullet or number lines up with: the first block of the marker's item.
    private static readonly AttachedProperty<TextBlock?> MarkerTextProperty =
        AvaloniaProperty.RegisterAttached<AgentMarkdownRenderer, MarkdownListMarker, TextBlock?>("MarkerText");

    // On that text block, the marker to line up again when the block's font size changes.
    private static readonly AttachedProperty<MarkdownListMarker?> TextMarkerProperty =
        AvaloniaProperty.RegisterAttached<AgentMarkdownRenderer, TextBlock, MarkdownListMarker?>("TextMarker");

    private const int BaselineCacheLimit = 64;
    private static readonly Dictionary<(Typeface Typeface, double Size, double LineHeight, string Text), double> s_baselines = [];

    private static readonly MarkdownPipeline s_pipeline = CreatePipeline();
    private static readonly ILogger s_logger = Log.CreateLogger<AgentMarkdownRenderer>();

    internal static Action<string> LaunchUrl { get; set; } = DefaultLaunchUrl;

    // Test seam. Schedules the background highlight work and returns its task. The guard runs a
    // preparation with the non-fatal failure handling; the preparation defaults to Prepare and
    // Complete. Null in production, where Task.Run schedules the default preparation with
    // e.CancellationToken.
    internal delegate Task HighlightTaskScheduler(Func<Func<Task>, Task> guard, Func<Task> prepare);

    internal HighlightTaskScheduler? HighlightTaskScheduled { get; set; }

    public AgentMarkdownRenderer()
    {
        UpdateProducer = new MarkdownUpdateProducer { Pipeline = s_pipeline };
        AddHandler(CodeBlock.CopyingToClipboardEvent, OnCopyCode);
        AddHandler(CodeBlock.SyntaxHighlightRequestedEvent, OnSyntaxHighlightRequested);
        LinkClick += OnLinkClick;
        ActualThemeVariantChanged += (_, _) => UpdateCodeTheme();
        NodeHooks.Register<ListBlockNode>(afterUpdate: UpdateListItems);
        NodeHooks.Register<TaskListNode>(afterUpdate: MarkTaskBox);
    }

    public string? StaticMarkdown
    {
        get => GetValue(StaticMarkdownProperty);
        set => SetValue(StaticMarkdownProperty, value);
    }

    protected override Type StyleKeyOverride => typeof(MarkdownRenderer);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == StaticMarkdownProperty)
            UpdateProducer = new StaticProducer(change.GetNewValue<string?>() ?? string.Empty);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateCodeTheme();
    }

    // Code takes the composer's colors, so a prompt's code looks the same before and after it is sent.
    private void UpdateCodeTheme() => CodeBlockColorTheme = AgentComposerCodeHighlighter.ThemeFor(ActualThemeVariant);

    // A list holds a grid that lays its items out in two columns, in each item's row: the marker with the
    // bullet or number in column 0, and in column 1 the item, whose content is a panel of its blocks, its first
    // paragraph first.
    private static void UpdateListItems(NodeAfterUpdateContext<ListBlockNode> context)
    {
        if (context.Result != NodeUpdateResult.Applied
            || context.Update.MarkdownObject is not ListBlock list
            || context.Element is not MarkdownList { Content: Panel grid })
            return;

        var markers = new MarkdownListMarker?[list.Count];
        var texts = new MarkdownTextBlock?[list.Count];
        foreach (Control child in grid.Children)
        {
            int row = Grid.GetRow(child);
            if (row >= list.Count)
                continue;

            if (Grid.GetColumn(child) == 0)
                markers[row] = child as MarkdownListMarker;
            else if (child is MarkdownListItem { Content: Panel { Children: [MarkdownTextBlock text, ..] } })
                texts[row] = text;
        }

        for (int row = 0; row < list.Count; row++)
        {
            // A task box that opens the item takes its bullet's place. The paragraph that holds the box is
            // marked too: the box is drawn outside it, and a text block clips to its bounds.
            bool isTaskBullet = list[row] is ListItemBlock { Count: > 0 } item
                && item[0] is ParagraphBlock { Inline.FirstChild: TaskList task }
                && AgentComposerMarkdownDocument.IsTaskBullet(task);
            texts[row]?.Classes.Set(TaskBulletClass, isTaskBullet);
            if (markers[row] is { } marker)
            {
                marker.Classes.Set(TaskBulletClass, isTaskBullet);
                AlignMarker(marker, texts[row]);
            }
        }
    }

    // LiveMarkdown sets a bullet or number in its own font at the top of the item's row, while the item's
    // text is centered lower in its taller line. The marker's glyphs are moved down until their baseline is the
    // text's, which also centers a bullet on the text's lowercase letters. The glyphs are a text block of the
    // marker's template, styled once it is there, so a marker that has no template yet is lined up when the
    // template is applied, and again when it loads.
    private static void AlignMarker(MarkdownListMarker marker, TextBlock? text)
    {
        FollowText(marker, text);
        marker.TemplateApplied -= OnMarkerReady;
        marker.TemplateApplied += OnMarkerReady;
        marker.Loaded -= OnMarkerReady;
        marker.Loaded += OnMarkerReady;
        AlignGlyphs(marker);
    }

    // A text block takes its font size from its place in the tree, so it can still have the default size when
    // the marker's template is applied. The marker follows the block's size: each block has one handler, for
    // its current marker, and a marker that moves to another block leaves none behind.
    private static void FollowText(MarkdownListMarker marker, TextBlock? text)
    {
        if (marker.GetValue(MarkerTextProperty) is { } previous && previous != text
            && previous.GetValue(TextMarkerProperty) == marker)
        {
            previous.PropertyChanged -= OnMarkerTextChanged;
            previous.ClearValue(TextMarkerProperty);
        }

        marker.SetValue(MarkerTextProperty, text);
        if (text is null)
            return;

        text.SetValue(TextMarkerProperty, marker);
        text.PropertyChanged -= OnMarkerTextChanged;
        text.PropertyChanged += OnMarkerTextChanged;
    }

    private static void OnMarkerTextChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextBlock.FontSizeProperty && sender is TextBlock text
            && text.GetValue(TextMarkerProperty) is { } marker)
        {
            AlignGlyphs(marker);
        }
    }

    private static void OnMarkerReady(object? sender, RoutedEventArgs e)
    {
        if (sender is MarkdownListMarker marker)
            AlignGlyphs(marker);
    }

    private static void AlignGlyphs(MarkdownListMarker marker)
    {
        if (marker.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(block => block.Name == "PART_Marker")
            is not { } glyphs)
        {
            return;
        }

        if (marker.GetValue(MarkerTextProperty) is not { } text || glyphs.Text is not { Length: > 0 } shown)
        {
            glyphs.RenderTransform = null;
            return;
        }

        double offset = text.Margin.Top + FirstBaseline(text, "x") - glyphs.Margin.Top - FirstBaseline(glyphs, shown);
        if (glyphs.RenderTransform is not TranslateTransform { X: 0 } current || current.Y != offset)
            glyphs.RenderTransform = new TranslateTransform(0, offset);
    }

    // Where the first line's baseline sits in a text block, as its own layout would put it.
    private static double FirstBaseline(TextBlock block, string text)
    {
        var typeface = new Typeface(block.FontFamily, block.FontStyle, block.FontWeight, block.FontStretch);
        var key = (typeface, block.FontSize, block.LineHeight, text);
        if (!s_baselines.TryGetValue(key, out double baseline))
        {
            using var layout = new TextLayout(text, typeface, block.FontSize, lineHeight: block.LineHeight);
            baseline = layout.TextLines[0].Baseline;
            if (s_baselines.Count >= BaselineCacheLimit)
                s_baselines.Clear();
            s_baselines[key] = baseline;
        }

        return block.Padding.Top + baseline;
    }

    private static void MarkTaskBox(NodeAfterUpdateContext<TaskListNode> context)
    {
        if (context.Result == NodeUpdateResult.Applied
            && context.Update.MarkdownObject is TaskList task
            && context.Element is InlineUIContainer { Child: { } box })
        {
            box.Classes.Set(TaskBulletClass, AgentComposerMarkdownDocument.IsTaskBullet(task));
        }
    }

    private async void OnLinkClick(object? sender, LinkClickedEventArgs e)
    {
        e.Handled = true;
        try
        {
            if (e.HRef is { IsAbsoluteUri: true } uri && uri.Scheme is "https" or "http")
                await OpenExternalLinkAsync(uri);
            else if (AgentMarkdownLink.Parse(e.HRef) is { } link && this.FindAncestorOfType<AgentTimelineView>() is { } timeline)
                await timeline.OpenLinkAsync(link);
        }
        catch (Exception ex) when (!ExceptionHelpers.ContainsFatalFailure(ex))
        {
            s_logger.LogWarning(ex, "Could not open an agent Markdown link.");
        }
    }

    private async Task OpenExternalLinkAsync(Uri uri)
    {
        if (TopLevel.GetTopLevel(this) is not { } owner) return;

        string url = uri.AbsoluteUri;
        var dialog = new FAContentDialog
        {
            Title = ExtensionsStrings.OpenUrl_Title,
            Content = new SelectableTextBlock
            {
                Text = string.Format(CultureInfo.CurrentCulture, ExtensionsStrings.OpenUrl_Content, url),
                TextWrapping = Avalonia.Media.TextWrapping.Wrap
            },
            PrimaryButtonText = Strings.Open,
            CloseButtonText = Strings.Cancel
        };

        if (await dialog.ShowAsync(owner) is FAContentDialogResult.Primary)
            LaunchUrl(url);
    }

    private static void DefaultLaunchUrl(string url)
        => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true, Verb = "open" });

    private void OnSyntaxHighlightRequested(object? sender, SyntaxHighlightRequestedEventArgs e)
    {
        if (e.IsWarm)
            return;

        e.Handled = true;
        Func<Func<Task>, Task> guard = prepare => RunHighlightAsync(e, prepare);
        Func<Task> prepare = () =>
        {
            e.Prepare();
            e.Complete();
            return Task.CompletedTask;
        };
        _ = HighlightTaskScheduled is { } schedule
            ? schedule(guard, prepare)
            : Task.Run(() => guard(prepare), e.CancellationToken);
    }

    private static async Task RunHighlightAsync(SyntaxHighlightRequestedEventArgs e, Func<Task> prepare)
    {
        try
        {
            await prepare();
        }
        catch (Exception ex) when (!ExceptionHelpers.ContainsFatalFailure(ex))
        {
            Log.CreateLogger<AgentMarkdownRenderer>().LogWarning(ex, "Could not prepare syntax highlighting for '{Language}'.", e.Language);
        }
    }

    private static async void OnCopyCode(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not CodeBlock block)
            return;
        e.Handled = true;
        if (!await AgentClipboardHelper.TryCopyTextAsync(block, block.Inlines.Text, s_logger, "Could not copy an agent code block."))
            return;

        if (block.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button.Name == "PART_CopyButton")
            is { Content: FluentIcon { Icon: Icon.Copy } icon })
        {
            await AgentClipboardHelper.ShowCopiedAsync(icon);
        }
    }

    // Hands the renderer one parsed document as soon as it subscribes.
    private sealed class StaticProducer(string markdown) : IMarkdownUpdateProducer
    {
        private MarkdownDocumentUpdate? _update;

        public ObservableStringBuilder? MarkdownBuilder
        {
            get => null;
            set
            {
                if (value is not null)
                    throw new NotSupportedException("Static Markdown has no builder.");
            }
        }

        public IDisposable Subscribe(IObserver<MarkdownDocumentUpdate> observer)
        {
            _update ??= new MarkdownDocumentUpdate.Full(Markdown.Parse(markdown, s_pipeline));
            observer.OnNext(_update);
            return System.Reactive.Disposables.Disposable.Empty;
        }
    }

    private static MarkdownPipeline CreatePipeline()
    {
        var builder = new MarkdownPipelineBuilder().UseAdvancedExtensions().UseCodeBlockSpanFixer().DisableHtml();
        builder.DocumentProcessed += document =>
        {
            // Only independently validated local files get thumbnails. Never hand an
            // agent-provided image destination to the Markdown image loader.
            foreach (var image in document.Descendants<LinkInline>().Where(link => link.IsImage).ToArray())
            {
                image.MoveChildrenAfter(image);
                image.Remove();
            }
        };
        return builder.Build();
    }
}
