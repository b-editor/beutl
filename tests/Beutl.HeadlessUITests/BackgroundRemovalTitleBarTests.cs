using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;

namespace Beutl.HeadlessUITests;

// The rows of the status popup for the analyses of background removals.
[TestFixture]
public sealed class BackgroundRemovalTitleBarTests
{
    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task The_status_popup_lists_the_analyses_that_run_and_wait_and_stops_them()
    {
        using var theme = new DarkBorderTheme();
        await TestReset.ResetShellAsync();
        using var host = new BackgroundRemovalTestHost();
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("background-title");
        await AddVideoAsync(editor, scene, host, "猫とコーヒー", layer: 0);
        await AddVideoAsync(editor, scene, host, "ロゴ", layer: 1);
        TitleBarStatusViewModel status = TestShell.MainViewModel.Status;
        // Part of the first one. The preview asks for the frames at the playhead of both before the analyses go on.
        host.Models.Allow(33);
        await WaitAsync(() => status.BackgroundRemovals is [{ Status.Value: var first }, _] && first.Contains("・残り約")
            && status.BackgroundRemovals[0].Ratio.Value > 0.3);

        var view = new TitleBarStatusView { DataContext = status };
        var window = new Window { Content = view, Width = 400, Height = 800 };
        try
        {
            window.Show();
            Button button = view.FindControl<Button>("StatusButton")!;
            button.Flyout!.ShowAt(button);
            HeadlessTestHelpers.Render(10);
            HeadlessCapture.SaveIfRequested(window, "BackgroundRemoval", "title-bar");

            Assert.Multiple(() =>
            {
                Assert.That(status.BackgroundRemovals.Select(row => row.Title.Value),
                    Is.EqualTo(new[] { "背景除去　猫とコーヒー", "背景除去　ロゴ" }));
                Assert.That(status.BackgroundRemovals[0].Status.Value, Does.Match("^[0-9]+%・残り約[0-9]+分$"));
                Assert.That(status.BackgroundRemovals[1].Status.Value, Is.EqualTo("順番待ち"));
                Assert.That(status.BackgroundRemovals[0].ShowsProgress.Value, Is.True);
                Assert.That(status.BackgroundRemovals[1].ShowsProgress.Value, Is.False);
                Assert.That(status.Activities.Value.HasFlag(TitleBarActivities.Analysis), Is.True);
                Assert.That(status.ToolTip.Value, Does.Contain("背景除去　ロゴ: 順番待ち"));
            });

            status.BackgroundRemovals[0].Stop();
            await WaitAsync(() => status.BackgroundRemovals is [{ Title.Value: "背景除去　ロゴ" }]);
            status.BackgroundRemovals[0].Stop();
            await WaitAsync(() => status.BackgroundRemovals.Count == 0);
            Assert.That(status.Activities.Value.HasFlag(TitleBarActivities.Analysis), Is.False);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    private static async Task AddVideoAsync(
        EditViewModel editor, Scene scene, BackgroundRemovalTestHost host, string name, int layer)
    {
        await TestShell.AddElementAsync(
            editor,
            () =>
            {
                var video = host.CreateVideoObject(name);
                ((FilterEffectGroup)video.FilterEffect.Value!).Children.Add(new BackgroundRemoval());
                return video;
            },
            MediaTime.Zero, MediaTime.FromSeconds(2), layer);
        scene.Children.Single(item => item.ZIndex.Value == layer).Name.Value = name;
    }

    private static Task WaitAsync(Func<bool> condition)
        => HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return condition();
        }, BackgroundRemovalTestHost.Limit);
}
