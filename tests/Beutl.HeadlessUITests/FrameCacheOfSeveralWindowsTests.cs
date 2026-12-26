using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Sessions;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.Utilities;
using Beutl.ViewModels;
using Beutl.ViewModels.Tools;
using SkiaSharp;

namespace Beutl.HeadlessUITests;

// Every window and every editor share one frame cache budget (#5422). A tab that leaves the
// screen drops its cache, an export clears the caches of every window, and the status popup counts
// the frames of every window.
[TestFixture, NonParallelizable]
public sealed class FrameCacheOfSeveralWindowsTests
{
    private const int Side = 64;

    private static void AddCachedFrame(EditViewModel editor, int frame)
    {
        FrameCacheManager manager = editor.FrameCacheManager.Value;
        manager.IsEnabled = true;
        var info = new SKImageInfo(
            Side,
            Side,
            SKColorType.RgbaF16,
            SKAlphaType.Premul,
            SKColorSpace.CreateSrgbLinear()
        );
        using var skBitmap = new SKBitmap(info);
        using (var canvas = new SKCanvas(skBitmap))
            canvas.Clear(SKColors.Gray);
        using Bitmap bitmap = new(skBitmap);
        using Ref<Bitmap> source = Ref<Bitmap>.Create(bitmap.Clone());
        manager.Add(frame, source);
    }

    // A preview render still waiting on the render thread would put a frame back after the export's clear.
    private static void WaitForPreviewRenders() => RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));

    private static bool Contains(FrameCacheManager manager, int frame)
    {
        if (!manager.TryGet(frame, out Ref<Bitmap>? cached))
            return false;

        cached!.Dispose();
        return true;
    }

    private static int CachedFrames(FrameCacheManager manager) => manager.CalculateBlocks().Sum(block => block.Length);

    [AvaloniaTest]
    public async Task Every_window_shares_the_budget_and_the_title_bar_counts_all_windows()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        EditorConfig config = TestShell.Configuration.EditorConfig;
        bool wasEnabled = config.IsFrameCacheEnabled.Value;
        config.IsFrameCacheEnabled.Value = true;
        try
        {
            await TwoMainWindows.OpenProjectAsync(windows.First, TwoMainWindows.WriteProject("first"));
            await TwoMainWindows.OpenProjectAsync(windows.Second, TwoMainWindows.WriteProject("second"));
            EditViewModel first = TwoMainWindows.EditorOf(windows.First);
            EditViewModel second = TwoMainWindows.EditorOf(windows.Second);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(windows.First.EditorService.FrameCacheBudget, Is.SameAs(windows.App.FrameCacheBudget));
                Assert.That(windows.Second.EditorService.FrameCacheBudget, Is.SameAs(windows.App.FrameCacheBudget));
            }

            AddCachedFrame(first, 0);
            AddCachedFrame(second, 0);
            AddCachedFrame(second, 1);
            long used = windows.App.FrameCacheBudget.Usage;
            Assert.That(used, Is.GreaterThan(0));

            await windows.First.Status.SampleFrameCacheAsync();

            string expected = string.Format(
                StatusStrings.FrameCacheUsage,
                StringFormats.ToHumanReadableSize(used),
                StringFormats.ToHumanReadableSize(config.FrameCacheMaxSize.Value * 1024 * 1024)
            );
            Assert.Multiple(() =>
            {
                Assert.That(
                    used,
                    Is.EqualTo(
                        first.FrameCacheManager.Value.CalculateByteCount(int.MinValue, int.MaxValue)
                            + second.FrameCacheManager.Value.CalculateByteCount(int.MinValue, int.MaxValue)
                    )
                );
                Assert.That(windows.First.Status.FrameCacheText.Value, Is.EqualTo(expected));
            });
        }
        finally
        {
            config.IsFrameCacheEnabled.Value = wasEnabled;
        }
    }

    [AvaloniaTest]
    public async Task Switching_tabs_drops_the_cache_of_the_tab_that_goes_to_the_background()
    {
        (Project project, Scene firstScene, EditViewModel first) = await TestShell.OpenNewSceneAsync("tab-cache");
        AddCachedFrame(first, 0);
        Assert.That(Contains(first.FrameCacheManager.Value, 0), Is.True);

        Scene secondScene = ProjectOperations.AddScene(
            project,
            new SceneCreateOptions(640, 480, TimeSpan.Zero, TimeSpan.FromSeconds(5), "Second")
        );
        ProjectOperations.Save(project);
        TestShell.Editor.ActivateTabItem(secondScene);
        HeadlessTestHelpers.Settle();
        EditViewModel second = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
        Assert.That(second, Is.Not.SameAs(first));
        Assert.That(CachedFrames(first.FrameCacheManager.Value), Is.Zero, "The background tab kept its frames.");
        await first.Player.Pause();
        HeadlessTestHelpers.Render(3);
        HeadlessTestHelpers.Settle();
        Assert.That(
            CachedFrames(first.FrameCacheManager.Value),
            Is.Zero,
            "The post-pause preview must not refill an inactive tab's cache."
        );

        AddCachedFrame(second, 0);
        Assert.That(Contains(second.FrameCacheManager.Value, 0), Is.True);
        TestShell.Editor.ActivateTabItem(firstScene);
        HeadlessTestHelpers.Settle();
        Assert.That(CachedFrames(second.FrameCacheManager.Value), Is.Zero, "The second tab is now in the background.");
        Assert.That(TestShell.Editor.SelectedTabItem.Value?.Context.Value, Is.SameAs(first));
    }

    [AvaloniaTest]
    public async Task Putting_the_tabs_of_a_project_aside_drops_their_caches()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        await TwoMainWindows.OpenProjectAsync(windows.First, TwoMainWindows.WriteProject("first"));
        EditViewModel first = TwoMainWindows.EditorOf(windows.First);
        AddCachedFrame(first, 0);
        Assert.That(Contains(first.FrameCacheManager.Value, 0), Is.True);

        await TwoMainWindows.OpenProjectAsync(windows.First, TwoMainWindows.WriteProject("second"));

        Assert.That(CachedFrames(first.FrameCacheManager.Value), Is.Zero, "A tab put aside is no longer on screen.");
        Assert.That(
            windows.First.EditorService.TabItems.Any(tab => ReferenceEquals(tab.Context.Value, first)),
            Is.False,
            "Its tab is not open."
        );
        Assert.That(
            windows.First.EditorService.InactiveTabItems.Any(tab => ReferenceEquals(tab.Context.Value, first)),
            Is.True,
            "Its tab was put aside."
        );
    }

    [AvaloniaTest]
    public async Task The_output_tab_clears_the_caches_of_every_window()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        await TwoMainWindows.OpenProjectAsync(windows.First, TwoMainWindows.WriteProject("first"));
        await TwoMainWindows.OpenProjectAsync(windows.Second, TwoMainWindows.WriteProject("second"));
        EditViewModel first = TwoMainWindows.EditorOf(windows.First);
        EditViewModel second = TwoMainWindows.EditorOf(windows.Second);
        WaitForPreviewRenders();
        AddCachedFrame(first, 0);
        AddCachedFrame(second, 0);

        using (var output = new OutputViewModel(first))
            output.ClearEditViewModelCaches();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CachedFrames(first.FrameCacheManager.Value), Is.Zero);
            Assert.That(CachedFrames(second.FrameCacheManager.Value), Is.Zero);
            Assert.That(windows.App.FrameCacheBudget.Usage, Is.Zero);
        }
    }

    [AvaloniaTest]
    public async Task An_agent_export_clears_the_caches_of_every_window_from_any_thread()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        await TwoMainWindows.OpenProjectAsync(windows.First, TwoMainWindows.WriteProject("first"));
        await TwoMainWindows.OpenProjectAsync(windows.Second, TwoMainWindows.WriteProject("second"));
        EditViewModel first = TwoMainWindows.EditorOf(windows.First);
        EditViewModel second = TwoMainWindows.EditorOf(windows.Second);
        WaitForPreviewRenders();
        AddCachedFrame(first, 0);
        AddCachedFrame(second, 0);

        await Task.Run(() =>
        {
            using IObservedExport export = new AgentOutputHost(
                windows.First.EditorService,
                new AgentSessionManager()
            ).Begin(first.Scene, "movie.mp4");
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CachedFrames(first.FrameCacheManager.Value), Is.Zero);
            Assert.That(CachedFrames(second.FrameCacheManager.Value), Is.Zero);
            Assert.That(windows.App.FrameCacheBudget.Usage, Is.Zero);
        }
    }

    [Test]
    public void An_editor_service_without_a_runtime_has_a_standalone_budget()
    {
        var editorService = new EditorService(
            new Beutl.Api.Services.ExtensionProvider(new ExtensionConfig()),
            (_, _) => { },
            TestShell.CreateEditorServices().Add<GlobalConfiguration>(() => TestShell.Configuration),
            TestShell.Sessions
        );

        FrameCacheBudget budget = editorService.FrameCacheBudget;

        Assert.Multiple(() =>
        {
            Assert.That(budget, Is.Not.Null);
            Assert.That(editorService.FrameCacheBudget, Is.SameAs(budget));
        });
    }
}
