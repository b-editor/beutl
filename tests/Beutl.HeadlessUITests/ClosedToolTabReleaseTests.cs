using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Editor.Components.AudioVisualizerTab.ViewModels;
using Beutl.Editor.Components.AudioVisualizerTab.Views;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Extensibility;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

// A tool tab closed while its editor stays open is released with the content Dock built for it, so it does not stay in
// memory, with the load context of the extension that made it, until the editor closes (b-editor/beutl#5383). So is
// every tab and control of a layout another one replaces (b-editor/beutl#5389).
[TestFixture, NonParallelizable]
public sealed class ClosedToolTabReleaseTests
{
    private const string ContentName = "releaseProbeContent";

    [AvaloniaTest]
    public async Task A_closed_tool_tab_is_released_while_the_editor_stays_open()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("closed-tool-tab");
        var window = new Window
        {
            Content = new EditView { DataContext = editor },
            Width = 1200,
            Height = 700,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            WeakReference context = OpenProbe(editor);
            HeadlessTestHelpers.Render(3);
            Assert.That(
                window.GetVisualDescendants().OfType<Border>().Any(border => border.Name == ContentName),
                Is.True,
                "The tab's content must have been built, or the test proves nothing."
            );

            editor.DockHost.CloseToolTab(
                editor
                    .DockHost.Factory.EnumerateTools()
                    .Single(tool => tool.ToolContext is ReleaseProbeContext)
                    .ToolContext
            );
            HeadlessTestHelpers.Render(3);

            Assert.That(await IsCollectedAsync(context), Is.True);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    [TestCase(LayoutChange.Reset)]
    [TestCase(LayoutChange.BuiltIn)]
    [TestCase(LayoutChange.Saved)]
    public async Task A_tool_tab_replaced_by_a_layout_change_is_released(LayoutChange change)
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("replaced-tool-tab");
        var window = new Window
        {
            Content = new EditView { DataContext = editor },
            Width = 1200,
            Height = 700,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            WeakReference context = OpenProbe(editor);
            HeadlessTestHelpers.Render(3);
            Assert.That(
                window.GetVisualDescendants().OfType<Border>().Any(border => border.Name == ContentName),
                Is.True,
                "The tab's content must have been built, or the test proves nothing."
            );

            ChangeLayout(editor, change);
            HeadlessTestHelpers.Render(3);

            Assert.That(await IsCollectedAsync(context), Is.True);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // An extension's view can keep listening to the editor after its tab goes, and keep the controls around it in
    // memory. The tab it was in must let go of the tool all the same, or the extension's load context stays loaded.
    [AvaloniaTest]
    [TestCase(LayoutChange.Reset)]
    [TestCase(LayoutChange.BuiltIn)]
    [TestCase(LayoutChange.Saved)]
    public async Task A_replaced_tool_tab_is_released_even_when_its_controls_stay(LayoutChange change)
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("kept-tool-tab-controls");
        var window = new Window
        {
            Content = new EditView { DataContext = editor },
            Width = 1200,
            Height = 700,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            WeakReference context = OpenProbe(editor);
            HeadlessTestHelpers.Render(3);
            WeakReference host = KeepHostAlive(window, editor);

            ChangeLayout(editor, change);
            HeadlessTestHelpers.Render(3);

            Assert.That(await IsCollectedAsync(context), Is.True);
            Assert.That(host.IsAlive, Is.True, "The tab's controls must have stayed, or the test proves nothing.");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // Every control a layout showed goes with it, the tools' views among them, which listen to the editor that
    // outlives them. A view that kept listening would keep the whole layout in memory.
    [AvaloniaTest]
    [TestCase(LayoutChange.Reset)]
    [TestCase(LayoutChange.BuiltIn)]
    [TestCase(LayoutChange.Saved)]
    public async Task A_replaced_layout_leaves_none_of_its_controls_behind(LayoutChange change)
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("replaced-layout");
        var window = new Window
        {
            Content = new EditView { DataContext = editor },
            Width = 1200,
            Height = 700,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            var shown = new List<WeakReference>();
            Capture(window, shown);
            // Every tool, so that each one's view has been shown.
            foreach (
                ToolTabExtension extension in editor.ExtensionProvider.AllExtensions.OfType<ToolTabExtension>().ToList()
            )
            {
                OpenTool(editor, extension);
                HeadlessTestHelpers.Render(2);
                Capture(window, shown);
            }

            ChangeLayout(editor, change);
            HeadlessTestHelpers.Render(3);
            await CollectAsync();

            string[] left = LeftBehind(window, shown);
            Assert.That(left, Is.Empty, $"Of {shown.Count} controls shown, these stayed: {string.Join(", ", left)}");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Clearing_the_detached_visualizers_context_releases_its_controls()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("detached-visualizer");
        using var context = new AudioVisualizerTabViewModel(editor);
        var window = new Window { Width = 480, Height = 320 };
        try
        {
            window.Show();
            WeakReference view = DetachVisualizer(window, context);
            HeadlessTestHelpers.Render(3);
            Assert.That(await IsCollectedAsync(view), Is.True);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference DetachVisualizer(Window window, AudioVisualizerTabViewModel context)
    {
        var view = new AudioVisualizerTabView { DataContext = context };
        window.Content = view;
        HeadlessTestHelpers.Render();
        // BeutlToolDockable.ReleaseContents removes the view before clearing its bindings.
        window.Content = null;
        view.DataContext = null;
        return new WeakReference(view);
    }

    public enum LayoutChange
    {
        Reset,
        BuiltIn,
        Saved,
    }

    private static void ChangeLayout(EditViewModel editor, LayoutChange change)
    {
        switch (change)
        {
            case LayoutChange.Reset:
                editor.DockHost.ResetLayout();
                break;
            case LayoutChange.BuiltIn:
                editor.DockHost.ApplyBuiltInLayout(BuiltInDockLayout.Landscape);
                break;
            default:
                Assert.That(editor.DockHost.ApplyLayout(editor.DockHost.CaptureLayout()), Is.True);
                break;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OpenTool(EditViewModel editor, ToolTabExtension extension)
    {
        if (extension.TryCreateContext(editor, out IToolContext? context) && !editor.DockHost.OpenToolTab(context))
            context.Dispose();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Capture(Window window, List<WeakReference> shown)
    {
        var known = new HashSet<object>(
            shown.Select(reference => reference.Target).OfType<object>(),
            ReferenceEqualityComparer.Instance
        );
        foreach (Visual visual in window.GetVisualDescendants())
        {
            if (known.Add(visual))
                shown.Add(new WeakReference(visual));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string[] LeftBehind(Window window, List<WeakReference> shown)
    {
        var current = new HashSet<Visual>(window.GetVisualDescendants(), ReferenceEqualityComparer.Instance);
        return shown
            .Select(reference => reference.Target)
            .OfType<Visual>()
            .Where(visual => !current.Contains(visual))
            .GroupBy(visual => visual.GetType().Name)
            .OrderByDescending(group => group.Count())
            .Select(group => $"{group.Count()} {group.Key}")
            .ToArray();
    }

    // Stands for a view that keeps listening to the editor: it keeps the tab's host, and with it every control of the
    // layout, until the editor closes.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference KeepHostAlive(Window window, EditViewModel editor)
    {
        Border content = window.GetVisualDescendants().OfType<Border>().Single(border => border.Name == ContentName);
        ToolTabContent host = content.FindAncestorOfType<ToolTabContent>()
            ?? throw new AssertionException("The tab's content has no host.");
        editor.Player.PreviewInvalidated += (_, _) => host.Tag = null;
        return new WeakReference(host);
    }

    private static async Task CollectAsync()
    {
        for (int i = 0; i < 10; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(50);
            HeadlessTestHelpers.Settle();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference OpenProbe(EditViewModel editor)
    {
        var context = new ReleaseProbeContext();
        Assert.That(editor.DockHost.OpenToolTab(context), Is.True);
        return new WeakReference(context);
    }

    private static async Task<bool> IsCollectedAsync(WeakReference reference)
    {
        for (int i = 0; reference.IsAlive && i < 10; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(50);
            HeadlessTestHelpers.Settle();
        }

        return !reference.IsAlive;
    }

    private sealed class ReleaseProbeContext : IToolContext
    {
        public ToolTabExtension Extension => ReleaseProbeExtension.Instance;

        public IReactiveProperty<bool> IsSelected { get; } = new ReactivePropertySlim<bool>();

        public IReadOnlyReactiveProperty<string> Header { get; } = new ReactivePropertySlim<string>("Release probe");

        public void Dispose()
        {
            IsSelected.Dispose();
        }

        public object? GetService(Type serviceType) => null;

        public void ReadFromJson(JsonObject json) { }

        public void WriteToJson(JsonObject json) { }
    }

    private sealed class ReleaseProbeExtension : ToolTabExtension
    {
        public static readonly ReleaseProbeExtension Instance = new();

        public override bool CanMultiple => true;

        public override bool TryCreateContent(IEditorContext editorContext, [NotNullWhen(true)] out Control? control)
        {
            control = new Border { Name = ContentName };
            return true;
        }

        public override bool TryCreateContext(
            IEditorContext editorContext,
            [NotNullWhen(true)] out IToolContext? context
        )
        {
            context = new ReleaseProbeContext();
            return true;
        }
    }
}
