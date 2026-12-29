using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.BackgroundMattes;
using Beutl.Editor.Components.BackgroundRemovalProperties.ViewModels;
using Beutl.Editor.Components.BackgroundRemovalProperties.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Language;
using Beutl.Matting;
using Beutl.Media;
using Beutl.Media.Mattes;
using Beutl.ProjectSystem;
using Beutl.RuntimeComponents;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// The row above the fields of the background removal, which tells how the analysis of its video or image stands.
public sealed partial class ElementPanelTests
{
    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task A_video_shows_how_far_its_analysis_is_and_can_be_stopped_and_resumed()
    {
        using var theme = new DarkBorderTheme();
        using var host = new BackgroundRemovalTestHost();
        using Panel_ panel = await OpenRemovalAsync(() => host.CreateVideoObject("cat"));
        // 27 of the 62 frames, the two seconds and the frames that steady the last ones.
        host.Models.Allow(27);
        BackgroundRemovalRow running = await RowAsync(panel, row => row.Text.Contains("43%"));
        await CaptureAsync(panel, "analyzing");

        Assert.Multiple(() =>
        {
            Assert.That(running.Text, Is.EqualTo("解析中 43%"));
            Assert.That(running.Detail, Is.EqualTo("残り約4分"));
            Assert.That(running.Action, Is.EqualTo(BackgroundRemovalAction.Stop));
            Assert.That(running.Progress, Is.EqualTo(27 / 62.0).Within(1e-6));
            Assert.That(ShownNames(panel), Is.EqualTo(new[]
            {
                GraphicsStrings.BackgroundRemoval_Expansion, GraphicsStrings.BackgroundRemoval_Feather,
                GraphicsStrings.BackgroundRemoval_ReduceFlicker, GraphicsStrings.Invert,
            }));
        });

        Click(panel, "stopButton");
        BackgroundRemovalRow stopped = await RowAsync(panel, row => row.Action == BackgroundRemovalAction.Resume);
        await CaptureAsync(panel, "stopped");
        (double text, double link) = (Middle(panel, "text"), Middle(panel, "linkButton"));
        Click(panel, "linkButton");
        host.Models.Open();
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return Model(panel).Row.Value is null;
        });
        await CaptureAsync(panel, "done");

        Assert.Multiple(() =>
        {
            Assert.That(stopped.Text, Is.EqualTo("解析を停止中"));
            Assert.That(link, Is.EqualTo(text).Within(0.5), "The words of the button are on the line of the text.");
            Assert.That(stopped.Mark, Is.EqualTo(BackgroundRemovalMark.Stopped));
            Assert.That(stopped.Detail, Does.EndWith("%"));
            Assert.That(View(panel).GetVisualDescendants().OfType<ProgressBar>().Single().IsEffectivelyVisible, Is.False);
        });
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task The_model_is_shown_as_it_is_downloaded_and_a_failure_can_be_tried_again()
    {
        using var theme = new DarkBorderTheme();
        using var host = new BackgroundRemovalTestHost();
        host.Models.State = MatteModelDownloadState.Downloading;
        using Panel_ panel = await OpenRemovalAsync(() => host.CreateVideoObject("cat"));
        BackgroundRemovalRow downloading = await RowAsync(panel, row => row.Text == GraphicsStrings.BackgroundRemoval_Downloading);
        await CaptureAsync(panel, "downloading");

        host.Models.Failure = new RuntimeComponentFailure(RuntimeComponentFailureKind.Offline, "offline") { Host = "github.com" };
        host.Models.State = MatteModelDownloadState.Failed;
        BackgroundRemovalRow failed = await RowAsync(panel, row => row.Action == BackgroundRemovalAction.Retry);
        await CaptureAsync(panel, "download-failed");

        Assert.Multiple(() =>
        {
            Assert.That(downloading.Detail, Is.EqualTo("62 / 134 MB"));
            Assert.That(downloading.Action, Is.EqualTo(BackgroundRemovalAction.Stop));
            Assert.That(failed.Text, Is.EqualTo("モデルをダウンロードできません"));
            Assert.That(failed.Mark, Is.EqualTo(BackgroundRemovalMark.Failed));
            Assert.That(failed.ToolTip, Does.Contain("github.com"));
        });

        // Nothing but the user's asking lets it go on.
        host.Models.AfterRetry = MatteModelDownloadState.Ready;
        host.Models.Open();
        HeadlessTestHelpers.Render(4);
        Assert.That(Model(panel).Row.Value?.Action, Is.EqualTo(BackgroundRemovalAction.Retry));
        Click(panel, "linkButton");
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return Model(panel).Row.Value is null;
        });
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task A_second_video_says_that_it_waits()
    {
        using var theme = new DarkBorderTheme();
        using var host = new BackgroundRemovalTestHost();
        using Panel_ panel = await OpenRemovalAsync(() => host.CreateVideoObject("cat"));
        await RowAsync(panel, row => row.Action == BackgroundRemovalAction.Stop);
        await AddAndShowAsync(panel, () => WithRemoval(host.CreateVideoObject("logo")), layer: 1);

        BackgroundRemovalRow waiting = await RowAsync(panel, row => row.Mark == BackgroundRemovalMark.Waiting);
        await CaptureAsync(panel, "waiting");

        Assert.Multiple(() =>
        {
            Assert.That(waiting.Text, Is.EqualTo("ほかの解析を待っています"));
            Assert.That(waiting.Action, Is.EqualTo(BackgroundRemovalAction.None));
        });
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task A_video_without_a_subject_says_so()
    {
        using var theme = new DarkBorderTheme();
        using var host = new BackgroundRemovalTestHost();
        host.Models.FindsNothing = true;
        host.Models.Open();
        using Panel_ panel = await OpenRemovalAsync(() => host.CreateVideoObject("sky"));

        BackgroundRemovalRow none = await RowAsync(panel, row => row.Mark == BackgroundRemovalMark.Warning);
        await CaptureAsync(panel, "no-subject");

        Assert.Multiple(() =>
        {
            Assert.That(none.Text, Is.EqualTo("被写体が見つかりません"));
            Assert.That(none.Progress, Is.Null);
        });
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task An_image_has_neither_a_time_nor_a_button_and_no_flicker_to_reduce()
    {
        using var theme = new DarkBorderTheme();
        using var host = new BackgroundRemovalTestHost();
        using Panel_ panel = await OpenRemovalAsync(() => host.CreateImageObject("photo"));

        BackgroundRemovalRow running = await RowAsync(panel, row => row.IsIndeterminate);
        await CaptureAsync(panel, "image");

        Assert.Multiple(() =>
        {
            Assert.That(running.Text, Is.EqualTo("解析中"));
            Assert.That(running.Detail, Is.Null);
            Assert.That(running.Action, Is.EqualTo(BackgroundRemovalAction.None));
            Assert.That(ShownNames(panel), Is.EqualTo(new[]
            {
                GraphicsStrings.BackgroundRemoval_Expansion, GraphicsStrings.BackgroundRemoval_Feather, GraphicsStrings.Invert,
            }));
        });
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task The_accuracy_is_a_switch_where_the_computer_has_two_models()
    {
        using var theme = new DarkBorderTheme();
        using var host = new BackgroundRemovalTestHost(hasTwoModels: true);
        host.Models.Open();
        using Panel_ panel = await OpenRemovalAsync(() => host.CreateVideoObject("cat"));
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return Session(panel).IsSettled && Model(panel).Row.Value is null;
        });
        await CaptureAsync(panel, "two-models");

        BackgroundRemovalAccuracyEditor accuracy = View(panel).GetVisualDescendants()
            .OfType<BackgroundRemovalAccuracyEditor>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(accuracy.IsEffectivelyVisible, Is.True);
            Assert.That(ShownNames(panel).First(), Is.EqualTo(GraphicsStrings.BackgroundRemoval_Accuracy));
        });
    }

    [AvaloniaTest]
    public async Task A_computer_with_one_model_has_no_accuracy_to_choose()
    {
        using var host = new BackgroundRemovalTestHost();
        host.Models.Open();
        using Panel_ panel = await OpenRemovalAsync(() => host.CreateVideoObject("cat"));

        Assert.That(
            View(panel).GetVisualDescendants().OfType<BackgroundRemovalAccuracyEditor>().Any(editor => editor.IsEffectivelyVisible),
            Is.False);
    }

    private static T WithRemoval<T>(T drawable)
        where T : Drawable
    {
        ((FilterEffectGroup)drawable.FilterEffect.Value!).Children.Add(new BackgroundRemoval());
        return drawable;
    }

    // The panel of a two-second element with the effect, its heading open, at the width that the design is drawn for.
    private static async Task<Panel_> OpenRemovalAsync(Func<Drawable> create)
    {
        Panel_ panel = await Panel_.OpenAsync(() => WithRemoval(create()));
        panel.Window.Width = 375;
        Expand(panel);
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return Session(panel).IsSettled;
        });
        HeadlessTestHelpers.Render(4);
        return panel;
    }

    private static void Expand(Panel_ panel)
    {
        ((FilterEffectEditorViewModel)panel.EffectRows[0].DataContext!).IsExpanded.Value = true;
        HeadlessTestHelpers.Render(4);
    }

    private static async Task AddAndShowAsync(Panel_ panel, Func<Drawable> create, int layer)
    {
        await TestShell.AddElementAsync(panel.EditorContext, create, MediaTime.FromSeconds(2), MediaTime.FromSeconds(2), layer);
        Scene scene = (Scene)panel.EditorContext.GetService(typeof(Scene))!;
        Element added = scene.Children.Single(element => element.ZIndex.Value == layer);
        var selection = (IEditorSelection)panel.EditorContext.GetService(typeof(IEditorSelection))!;
        selection.Select(added);
        panel.Tab.Element.Value = added;
        HeadlessTestHelpers.Render(4);
        Expand(panel);
    }

    private static BackgroundRemovalSession Session(Panel_ panel)
        => (BackgroundRemovalSession)panel.EditorContext.GetService(typeof(BackgroundRemovalSession))!;

    private static BackgroundRemovalPropertiesEditor View(Panel_ panel)
        => panel.View.GetVisualDescendants().OfType<BackgroundRemovalPropertiesEditor>().Single();

    private static BackgroundRemovalPropertiesViewModel Model(Panel_ panel)
        => (BackgroundRemovalPropertiesViewModel)View(panel).DataContext!;

    private static async Task<BackgroundRemovalRow> RowAsync(Panel_ panel, Func<BackgroundRemovalRow, bool> condition)
    {
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return Model(panel).Row.Value is { } row && condition(row);
        });
        HeadlessTestHelpers.Render(4);
        return Model(panel).Row.Value!;
    }

    private static void Click(Panel_ panel, string button)
    {
        Button target = View(panel).GetVisualDescendants().OfType<Button>().Single(item => item.Name == button);
        target.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Render(2);
    }

    // How far down the words of a control of the row are. The text block can be higher than its line, which is drawn at its top.
    private static double Middle(Panel_ panel, string name)
    {
        BackgroundRemovalPropertiesEditor view = View(panel);
        Control control = view.GetVisualDescendants().OfType<Control>().Single(item => item.Name == name);
        TextBlock words = control as TextBlock ?? control.GetVisualDescendants().OfType<TextBlock>().Single();
        return Avalonia.VisualExtensions.TranslatePoint(words, new Avalonia.Point(0, words.TextLayout.Height / 2), view)!.Value.Y;
    }

    private static string[] ShownNames(Panel_ panel)
        => [.. View(panel).GetVisualDescendants().OfType<PropertyEditor>()
            .Where(editor => editor.IsEffectivelyVisible)
            .Select(editor => editor.Header!)];

    private static async Task CaptureAsync(Panel_ panel, string name)
    {
        // Until what opens has opened.
        if (HeadlessCapture.IsRequested)
            await panel.RestAsync();
        HeadlessTestHelpers.Render(4);
        HeadlessCapture.SaveIfRequested(panel.View, "BackgroundRemoval", name);
    }
}
