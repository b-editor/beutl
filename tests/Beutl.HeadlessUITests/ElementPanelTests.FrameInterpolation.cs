using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.Matting;
using Beutl.Media;
using Beutl.RuntimeComponents;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// The choice of what a slow video shows between its frames, and the row below it, which tells how the analysis stands.
public sealed partial class ElementPanelTests
{
    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task A_slow_video_chooses_what_is_between_its_frames_and_another_does_not()
    {
        using var theme = new DarkBorderTheme();
        using var host = new FrameInterpolationTestHost();
        host.Models.Open();
        using Panel_ panel = await Panel_.OpenAsync(() => host.CreateVideoObject(speed: 100));
        var video = (SourceVideo)panel.Object;
        bool isShownAtFullSpeed = Interpolation(panel).IsEffectivelyVisible;
        double loop = TopOf(panel, video.IsLoop);

        video.Speed.Value = 25;
        await SettleAsync(panel);
        bool isShownWhenSlow = Interpolation(panel).IsEffectivelyVisible;
        double moved = TopOf(panel, video.IsLoop);
        bool isWholeRow = Interpolation(panel).Bounds.Width > panel.View.Bounds.Width * 0.9;
        await CaptureSlowAsync(panel, "slow");
        video.Speed.Value = 100;
        await SettleAsync(panel);

        Assert.Multiple(() =>
        {
            Assert.That(isShownAtFullSpeed, Is.False);
            Assert.That(isShownWhenSlow, Is.True);
            Assert.That(isWholeRow, Is.True);
            Assert.That(moved, Is.EqualTo(loop + 80), "Both the speed and the list have a row of their own.");
            Assert.That(Interpolation(panel).IsEffectivelyVisible, Is.False);
            Assert.That(TopOf(panel, video.IsLoop), Is.EqualTo(loop));
        });
    }

    // It has to be opened to know that.
    [AvaloniaTest]
    public async Task A_video_with_fewer_frames_than_the_scene_chooses_as_well()
    {
        using var host = new FrameInterpolationTestHost();
        host.Models.Open();
        using Panel_ panel = await Panel_.OpenAsync(() => host.CreateVideoObject(rate: 24, speed: 100));

        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return Interpolation(panel).IsEffectivelyVisible;
        });
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task The_analysis_of_a_slow_video_can_be_stopped_and_resumed()
    {
        using var theme = new DarkBorderTheme();
        using var host = new FrameInterpolationTestHost();
        // Half of the 60 frames are between two of the video.
        host.Models.Allow(1);
        using Panel_ panel = await Panel_.OpenAsync(() => host.CreateVideoObject());
        EffectStatus started = await StatusAsync(panel, status => status.Text.Contains(" 3%"));
        host.Models.Allow(11);
        EffectStatus running = await StatusAsync(panel, status => status.Text.Contains("40%"));
        await CaptureSlowAsync(panel, "analyzing");

        Click(Interpolation(panel), "stopButton");
        EffectStatus stopped = await StatusAsync(panel, status => status.Mark == EffectStatusMark.Stopped);
        await CaptureSlowAsync(panel, "stopped");
        Click(Interpolation(panel), "linkButton");
        host.Models.Open();
        await NoStatusAsync(panel);

        Assert.Multiple(() =>
        {
            Assert.That(started.Detail, Is.Null, "The first moment also loads the model, so it does not tell how long the rest takes.");
            Assert.That((running.Text, running.Detail), Is.EqualTo(("解析中 40%", "残り約54秒")));
            Assert.That(running.StopTip, Is.EqualTo("解析を停止"));
            Assert.That(running.Progress, Is.EqualTo(0.4).Within(1e-6));
            Assert.That(stopped.Text, Is.EqualTo("解析を停止中"));
            Assert.That(stopped.Link, Is.EqualTo("再開"));
        });
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task The_download_of_the_model_shows_how_far_it_is_and_can_be_tried_again()
    {
        using var theme = new DarkBorderTheme();
        using var host = new FrameInterpolationTestHost();
        host.Models.Open();
        host.Models.State = ModelState.Downloading;
        using Panel_ panel = await Panel_.OpenAsync(() => host.CreateVideoObject());
        EffectStatus downloading = await StatusAsync(panel, status => status.Text == GraphicsStrings.BackgroundRemoval_Downloading);
        await CaptureSlowAsync(panel, "downloading");

        host.Models.State = ModelState.Failed;
        EffectStatus failed = await StatusAsync(panel, status => status.Mark == EffectStatusMark.Failed);
        await CaptureSlowAsync(panel, "failed");
        host.Models.AfterRetry = ModelState.Ready;
        Click(Interpolation(panel), "linkButton");
        await NoStatusAsync(panel);

        Assert.Multiple(() =>
        {
            Assert.That(downloading.Detail, Is.EqualTo("12 / 23 MB"));
            Assert.That(downloading.StopTip, Is.EqualTo("ダウンロードを停止"));
            Assert.That((failed.Text, failed.Link), Is.EqualTo(("モデルをダウンロードできません", "再試行")));
        });
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task A_computer_that_cannot_follow_motion_says_so_and_does_not_offer_it()
    {
        using var theme = new DarkBorderTheme();
        using var host = new FrameInterpolationTestHost(isAvailable: false);
        using Panel_ panel = await Panel_.OpenAsync(() => host.CreateVideoObject());
        EffectStatus status = await StatusAsync(panel, item => item.Mark == EffectStatusMark.Warning);
        ComboBox list = Interpolation(panel).GetVisualDescendants().OfType<ComboBox>().Single();
        list.IsDropDownOpen = true;
        HeadlessTestHelpers.Render(4);
        await CaptureSlowAsync(panel, "unavailable");
        bool[] enabled = [.. Enumerable.Range(0, 3).Select(i => list.ContainerFromIndex(i)!.IsEnabled)];
        list.IsDropDownOpen = false;

        Assert.Multiple(() =>
        {
            Assert.That(status.Text, Is.EqualTo("このパソコンでは使えません"));
            Assert.That(enabled, Is.EqualTo(new[] { true, true, false }));
        });
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task A_system_that_makes_the_frames_itself_says_when_it_gets_ready()
    {
        using var theme = new DarkBorderTheme();
        using var host = new FrameInterpolationTestHost(isLive: true);
        using Panel_ panel = await Panel_.OpenAsync(() => host.CreateVideoObject());
        await NoStatusAsync(panel);
        Task preparing = host.PrepareAsync((SourceVideo)panel.Object);
        EffectStatus getsReady = await StatusAsync(panel, status => status.IsIndeterminate);
        await CaptureSlowAsync(panel, "preparing");
        host.Models.FailsToGetReady = true;
        host.Models.Allow(1);
        EffectStatus failed = await StatusAsync(panel, status => status.Mark == EffectStatusMark.Failed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => preparing);
        Click(Interpolation(panel), "linkButton");
        await NoStatusAsync(panel);

        Assert.Multiple(() =>
        {
            Assert.That(getsReady.Text, Is.EqualTo("準備中"));
            Assert.That(getsReady.StopTip, Is.Null);
            Assert.That(failed.Link, Is.EqualTo("再試行"));
        });
    }

    [AvaloniaTest]
    public async Task What_the_user_chooses_is_one_step_to_undo()
    {
        using var host = new FrameInterpolationTestHost();
        host.Models.Open();
        using Panel_ panel = await Panel_.OpenAsync(() =>
        {
            SourceVideo created = host.CreateVideoObject();
            created.FrameInterpolation.Value = FrameInterpolation.None;
            return created;
        });
        var video = (SourceVideo)panel.Object;

        ComboBox list = Interpolation(panel).GetVisualDescendants().OfType<ComboBox>().Single();
        list.SelectedIndex = 1;
        HeadlessTestHelpers.Render(2);
        FrameInterpolation chosen = video.FrameInterpolation.Value;
        panel.History.Undo();

        Assert.Multiple(() =>
        {
            Assert.That(chosen, Is.EqualTo(FrameInterpolation.Blend));
            Assert.That(video.FrameInterpolation.Value, Is.EqualTo(FrameInterpolation.None));
        });
    }

    private static FrameInterpolationField Interpolation(Panel_ panel)
        => panel.View.GetVisualDescendants().OfType<FrameInterpolationField>().Single();

    private static FrameInterpolationEditorViewModel InterpolationModel(Panel_ panel)
        => (FrameInterpolationEditorViewModel)panel.Editor(((SourceVideo)panel.Object).FrameInterpolation);

    private static double TopOf(Panel_ panel, IProperty property)
        => Avalonia.VisualExtensions.TranslatePoint(panel.Field(property), default, panel.View)!.Value.Y;

    private static async Task SettleAsync(Panel_ panel)
    {
        await panel.RestAsync();
        HeadlessTestHelpers.Render(4);
    }

    private static async Task<EffectStatus> StatusAsync(Panel_ panel, Func<EffectStatus, bool> condition)
    {
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return InterpolationModel(panel).Status.Value is { } status && condition(status);
        }, FrameInterpolationTestHost.Limit);
        HeadlessTestHelpers.Render(4);
        return InterpolationModel(panel).Status.Value!;
    }

    private static Task NoStatusAsync(Panel_ panel)
        => HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return InterpolationModel(panel).Status.Value is null;
        }, FrameInterpolationTestHost.Limit);

    private static void Click(Control view, string button)
    {
        Button target = view.GetVisualDescendants().OfType<Button>().Single(item => item.Name == button);
        target.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Render(2);
    }

    private static async Task CaptureSlowAsync(Panel_ panel, string name)
    {
        if (!HeadlessCapture.IsRequested) return;

        await SettleAsync(panel);
        HeadlessCapture.SaveIfRequested(panel.View, "FrameInterpolation", name);
    }
}
