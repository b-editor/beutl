using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Extensibility;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.Views;
using Dock.Model.Controls;
using Dock.Model.Core;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

// Reloading an extension closes its tool tabs and opens them again from the new build, in place and with their state,
// while the other tabs stay as they are and the editor stays shown (b-editor/beutl#5385).
[TestFixture, NonParallelizable]
public sealed class ToolTabReloadSwapTests
{
    private const int PackageId = -5_385;

    [AvaloniaTest]
    public async Task A_tool_tab_reopens_in_place_with_its_state()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("tool-tab-reload");
        var window = new Window { Content = new EditView { DataContext = editor }, Width = 1200, Height = 700 };
        var extension = new SwapProbeExtension();
        TestShell.Extensions.AddExtensions(PackageId, [extension]);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            IToolDock dock = editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Right)!;
            (WeakReference oldContext, string id, int index) = OpenProbe(editor, dock, extension);
            BeutlToolDockable[] others =
                [.. editor.DockHost.Factory.EnumerateTools().Where(tool => tool.ToolContext is not SwapProbeContext)];
            HeadlessTestHelpers.Render(3);

            HeldToolTabs held = LoadedToolTabSwap.TakeOut(
                TestShell.Editor, type => type == typeof(SwapProbeExtension));
            HeadlessTestHelpers.Render(3);
            Assert.Multiple(() =>
            {
                Assert.That(dock.VisibleDockables![index], Is.TypeOf<NewToolTabDockable>(), "An empty tab holds the place.");
                Assert.That(editor.DockHost.Factory.EnumerateTools().Any(tool => tool.ToolContext is SwapProbeContext), Is.False);
            });
            Assert.That(await IsCollectedAsync(oldContext), Is.True, "The old tool must go while the editor stays shown.");

            IReadOnlyList<HeldToolTab> missing = LoadedToolTabSwap.PutBack(held);
            HeadlessTestHelpers.Render(3);

            BeutlToolDockable reopened = editor.DockHost.Factory.EnumerateTools()
                .Single(tool => tool.ToolContext is SwapProbeContext);
            Assert.Multiple(() =>
            {
                Assert.That(missing, Is.Empty);
                Assert.That(((SwapProbeContext)reopened.ToolContext).Counter, Is.EqualTo(7));
                Assert.That(reopened.Owner, Is.SameAs(dock));
                Assert.That(dock.VisibleDockables!.IndexOf(reopened), Is.EqualTo(index));
                Assert.That(reopened.Id, Is.EqualTo(id));
                Assert.That(dock.VisibleDockables!.OfType<NewToolTabDockable>(), Is.Empty);
                Assert.That(editor.DockHost.Factory.EnumerateTools().Where(tool => tool.ToolContext is not SwapProbeContext),
                    Is.EqualTo(others), "The other tools keep their instances.");
            });
        }
        finally
        {
            window.Close();
            _ = TestShell.Extensions.RemoveExtensions(PackageId);
            HeadlessTestHelpers.Settle();
        }
    }

    // A tab whose extension the new build no longer has stays closed, and its place goes.
    [AvaloniaTest]
    public async Task A_tool_tab_the_new_build_lacks_stays_closed()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("tool-tab-reload-missing");
        var extension = new SwapProbeExtension();
        TestShell.Extensions.AddExtensions(PackageId, [extension]);
        try
        {
            IToolDock dock = editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Right)!;
            OpenProbe(editor, dock, extension);
            HeldToolTabs held = LoadedToolTabSwap.TakeOut(TestShell.Editor, type => type == typeof(SwapProbeExtension));
            _ = TestShell.Extensions.RemoveExtensions(PackageId);
            HeadlessTestHelpers.Settle();

            IReadOnlyList<HeldToolTab> missing = LoadedToolTabSwap.PutBack(held);

            Assert.Multiple(() =>
            {
                Assert.That(missing.Select(tab => tab.Name), Is.EqualTo(new[] { nameof(SwapProbeExtension) }));
                Assert.That(BeutlDockFactory.Traverse(editor.DockHost.Layout.Value).OfType<NewToolTabDockable>(), Is.Empty);
            });
        }
        finally
        {
            _ = TestShell.Extensions.RemoveExtensions(PackageId);
            HeadlessTestHelpers.Settle();
        }
    }

    // A tool that throws when disposed is still held, and comes back.
    [AvaloniaTest]
    public async Task A_tool_that_fails_to_dispose_still_reloads()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("tool-tab-reload-dispose");
        var extension = new SwapProbeExtension();
        TestShell.Extensions.AddExtensions(PackageId, [extension]);
        try
        {
            IToolDock dock = editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Right)!;
            var context = new SwapProbeContext(extension) { Counter = 7, ThrowsOnDispose = true };
            Assert.That(editor.DockHost.OpenToolTab(context, dock), Is.True);

            HeldToolTabs held = LoadedToolTabSwap.TakeOut(
                TestShell.Editor, type => type == typeof(SwapProbeExtension));
            IReadOnlyList<HeldToolTab> missing = LoadedToolTabSwap.PutBack(held);

            Assert.Multiple(() =>
            {
                Assert.That(missing, Is.Empty);
                Assert.That(editor.DockHost.Factory.EnumerateTools().Select(tool => tool.ToolContext)
                    .OfType<SwapProbeContext>().Single().Counter, Is.EqualTo(7));
            });
        }
        finally
        {
            _ = TestShell.Extensions.RemoveExtensions(PackageId);
            HeadlessTestHelpers.Settle();
        }
    }

    // A new build's tool that fails to open leaves its place closed and is reported; the others come back.
    [AvaloniaTest]
    public async Task A_tool_that_fails_to_open_is_reported_and_the_others_come_back()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("tool-tab-reload-open");
        var failing = new SwapProbeExtension();
        var working = new OtherProbeExtension();
        TestShell.Extensions.AddExtensions(PackageId, [failing, working]);
        try
        {
            IToolDock dock = editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Right)!;
            Assert.That(editor.DockHost.OpenToolTab(new SwapProbeContext(failing), dock), Is.True);
            Assert.That(editor.DockHost.OpenToolTab(new SwapProbeContext(working), dock), Is.True);
            HeldToolTabs held = LoadedToolTabSwap.TakeOut(
                TestShell.Editor, type => type == typeof(SwapProbeExtension) || type == typeof(OtherProbeExtension));
            failing.HeaderThrows = true;

            IReadOnlyList<HeldToolTab> missing = LoadedToolTabSwap.PutBack(held);

            Assert.Multiple(() =>
            {
                Assert.That(missing.Select(tab => tab.Name), Is.EqualTo(new[] { nameof(SwapProbeExtension) }));
                Assert.That(editor.DockHost.Factory.EnumerateTools().Select(tool => tool.ToolContext.Extension),
                    Does.Contain(working));
                Assert.That(BeutlDockFactory.Traverse(editor.DockHost.Layout.Value).OfType<NewToolTabDockable>(), Is.Empty);
            });
        }
        finally
        {
            _ = TestShell.Extensions.RemoveExtensions(PackageId);
            HeadlessTestHelpers.Settle();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Context, string Id, int Index) OpenProbe(
        EditViewModel editor, IToolDock dock, SwapProbeExtension extension)
    {
        var context = new SwapProbeContext(extension) { Counter = 7 };
        Assert.That(editor.DockHost.OpenToolTab(context, dock), Is.True);
        BeutlToolDockable tool = editor.DockHost.FindDockable(context)!;
        return (new WeakReference(context), tool.Id, dock.VisibleDockables!.IndexOf(tool));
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

    private sealed class SwapProbeContext(SwapProbeExtension extension) : IToolContext
    {
        private readonly ReactivePropertySlim<string> _header = new("Swap probe");

        public int Counter { get; set; }

        public ToolTabExtension Extension => extension;

        public IReactiveProperty<bool> IsSelected { get; } = new ReactivePropertySlim<bool>();

        public IReadOnlyReactiveProperty<string> Header
            => extension.HeaderThrows ? throw new InvalidOperationException("The extension failed.") : _header;

        public bool ThrowsOnDispose { get; set; }

        public void Dispose()
        {
            IsSelected.Dispose();
            if (ThrowsOnDispose) throw new InvalidOperationException("The extension failed.");
        }

        public object? GetService(Type serviceType) => null;

        public void ReadFromJson(JsonObject json) => Counter = (int?)json[nameof(Counter)] ?? 0;

        public void WriteToJson(JsonObject json) => json[nameof(Counter)] = Counter;
    }

    private class SwapProbeExtension : ToolTabExtension
    {
        public bool HeaderThrows { get; set; }

        public override bool CanMultiple => false;

        public override bool TryCreateContent(IEditorContext editorContext, [NotNullWhen(true)] out Control? control)
        {
            control = new Border();
            return true;
        }

        public override bool TryCreateContext(IEditorContext editorContext, [NotNullWhen(true)] out IToolContext? context)
        {
            context = new SwapProbeContext(this);
            return true;
        }
    }

    private sealed class OtherProbeExtension : SwapProbeExtension;
}
