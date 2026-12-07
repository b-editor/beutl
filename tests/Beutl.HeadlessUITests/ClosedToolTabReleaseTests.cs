using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Extensibility;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

// A tool tab closed while its editor stays open is released with the content Dock built for it, so it does not stay in
// memory, with the load context of the extension that made it, until the editor closes (b-editor/beutl#5383).
[TestFixture, NonParallelizable]
public sealed class ClosedToolTabReleaseTests
{
    private const string ContentName = "releaseProbeContent";

    [AvaloniaTest]
    public async Task A_closed_tool_tab_is_released_while_the_editor_stays_open()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("closed-tool-tab");
        var window = new Window { Content = new EditView { DataContext = editor }, Width = 1200, Height = 700 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            WeakReference context = OpenProbe(editor);
            HeadlessTestHelpers.Render(3);
            Assert.That(window.GetVisualDescendants().OfType<Border>().Any(border => border.Name == ContentName),
                Is.True, "The tab's content must have been built, or the test proves nothing.");

            editor.DockHost.CloseToolTab(
                editor.DockHost.Factory.EnumerateTools().Single(tool => tool.ToolContext is ReleaseProbeContext).ToolContext);
            HeadlessTestHelpers.Render(3);

            Assert.That(await IsCollectedAsync(context), Is.True);
        }
        finally
        {
            window.Close();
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

        public void ReadFromJson(JsonObject json)
        {
        }

        public void WriteToJson(JsonObject json)
        {
        }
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

        public override bool TryCreateContext(IEditorContext editorContext, [NotNullWhen(true)] out IToolContext? context)
        {
            context = new ReleaseProbeContext();
            return true;
        }
    }
}
