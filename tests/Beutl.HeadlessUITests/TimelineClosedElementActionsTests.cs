using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

// Element actions that used to go through the timeline tab and did nothing once it was closed.
[TestFixture]
[NonParallelizable]
public class TimelineClosedElementActionsTests
{
    private const string TestVideoExtension = ".timeline-closed-video";

    [AvaloniaTest]
    public async Task Menu_paste_adds_the_copied_element_at_the_playhead_with_the_timeline_closed()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("timeline-closed-paste");
        Element copied = await AddElementAsync(editor, () => new RectShape(), lengthSeconds: 4);
        CloseTimeline(editor);
        editor.GetRequiredService<IEditorSelection>().Select(copied);
        editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(1));
        MenuBarViewModel menuBar = TestShell.MainViewModel.MenuBar;
        var window = new Window();
        using var notifications = new NotificationCapture(TestShell.Notifications);
        try
        {
            window.Show();
            ClipboardHelper.OverrideClipboard = window.Clipboard;

            await menuBar.CopyLayer.ExecuteAsync();
            await menuBar.PasteLayer.ExecuteAsync();
            HeadlessTestHelpers.Settle();

            Assert.That(editor.Scene.Children, Has.Count.EqualTo(2));
            Element pasted = editor.Scene.Children.Single(e => e != copied);
            Assert.Multiple(() =>
            {
                Assert.That(pasted.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
                Assert.That(pasted.Length.Value, Is.EqualTo(copied.Length.Value));
                // The layer above the copied clip, which shows at the playhead.
                Assert.That(pasted.ZIndex.Value, Is.EqualTo(1));
                Assert.That(pasted.Objects.OfType<RectShape>().Count(), Is.EqualTo(1));
                Assert.That(notifications.All, Is.Empty);
            });
        }
        finally
        {
            ClipboardHelper.OverrideClipboard = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Menu_paste_into_a_scene_not_saved_yet_says_so_with_the_timeline_closed()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("timeline-closed-paste-unsaved");
        Element copied = await AddElementAsync(editor, () => new RectShape(), lengthSeconds: 4);
        CloseTimeline(editor);
        editor.GetRequiredService<IEditorSelection>().Select(copied);
        MenuBarViewModel menuBar = TestShell.MainViewModel.MenuBar;
        Uri uri = editor.Scene.Uri!;
        var window = new Window();
        using var notifications = new NotificationCapture(TestShell.Notifications);
        try
        {
            window.Show();
            ClipboardHelper.OverrideClipboard = window.Clipboard;

            await menuBar.CopyLayer.ExecuteAsync();
            editor.Scene.Uri = null;
            await menuBar.PasteLayer.ExecuteAsync();
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(editor.Scene.Children, Has.Count.EqualTo(1));
                Assert.That(
                    notifications.All.Select(notification => notification.Message),
                    Is.EqualTo(new[] { Strings.Paste_ProjectNotSaved })
                );
            });
        }
        finally
        {
            editor.Scene.Uri = uri;
            ClipboardHelper.OverrideClipboard = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Choosing_a_new_video_matches_the_clip_length_with_the_timeline_closed()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("timeline-closed-media-length");
        Element element = await AddElementAsync(editor, () => new SourceVideo(), lengthSeconds: 5);
        var video = element.Objects.OfType<SourceVideo>().Single();
        CloseTimeline(editor);
        var adapter = new AnimatablePropertyAdapter<VideoSource?>(
            (AnimatableProperty<VideoSource?>)video.Source,
            video
        );
        using var viewModel = new VideoSourceEditorViewModel(adapter);
        viewModel.Accept(new EditorServices(editor, element));
        var decoder = new TestVideoDecoder();
        TestShell.Decoders.Register(decoder);
        try
        {
            // What the video source editor does once a file is picked. The test video is 37 frames at 25 fps
            // (1.48 s), which is not a whole number of frames at the project's 30 fps.
            viewModel.SetValue(VideoSource.Open(CreateTestVideoFile()));
            MediaSourceEditorHelper.MatchElementToOriginalDuration(viewModel);

            Assert.Multiple(() =>
            {
                Assert.That(video.Source.Value, Is.Not.Null);
                Assert.That(element.Start.Value, Is.EqualTo(MediaTime.Zero));
                Assert.That(
                    element.Length.Value,
                    Is.EqualTo(
                        MediaTime
                            .FromSeconds(37d / 25)
                            .RoundToFrame(new Rational(30), MidpointRounding.ToNegativeInfinity)
                    )
                );
            });
        }
        finally
        {
            TestShell.Decoders.Unregister(decoder);
        }
    }

    [AvaloniaTest]
    public async Task Edit_animation_in_inline_view_opens_the_closed_timeline_first()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("timeline-closed-inline-animation");
        Element element = await AddElementAsync(editor, () => new RectShape(), lengthSeconds: 4);
        var shape = element.Objects.OfType<RectShape>().Single();
        CloseTimeline(editor);
        editor.GetRequiredService<IEditorSelection>().Select(element);
        using var tab = new ElementPropertyTabViewModel(editor);
        tab.Element.Value = element;
        HeadlessTestHelpers.Settle();
        var menu = new PropertyEditorMenu { DataContext = WidthEditor(tab, shape) };
        var window = new Window
        {
            Width = 320,
            Height = 240,
            Content = menu,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            menu.EnsureMenuInitialized();
            Button button = menu.GetVisualDescendants().OfType<Button>().First();
            FAMenuFlyoutItem item = ((FAMenuFlyout)button.ContextFlyout!)
                .Items.OfType<FAMenuFlyoutItem>()
                .Single(i => i.Name == "editInlineAnimationItem");

            item.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            HeadlessTestHelpers.Settle();

            TimelineTabViewModel? timeline = editor.FindToolTab<TimelineTabViewModel>();
            Assert.That(timeline, Is.Not.Null, "The inline view lives in the timeline, so the timeline opens.");
            InlineAnimationLayerViewModel inline = timeline!.Inlines.Single();
            Assert.Multiple(() =>
            {
                Assert.That(inline.Element.Model, Is.SameAs(element));
                Assert.That(inline.Property.GetEngineProperty(), Is.SameAs(shape.Width));
                Assert.That(shape.Width.GetKeyFrameAnimation(), Is.InstanceOf<IKeyFrameAnimation>());
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    private static async Task<Element> AddElementAsync(
        EditViewModel editor,
        Func<EngineObject> create,
        double lengthSeconds
    )
    {
        ElementAddResult result = await TestShell.AddElementAsync(
            editor,
            create,
            MediaTime.Zero,
            MediaTime.FromSeconds(lengthSeconds)
        );
        Assert.That(result.IsSuccess, Is.True);
        return result.Items.Single().PrimaryElement;
    }

    private static void CloseTimeline(EditViewModel editor)
    {
        editor.CloseToolTab(editor.FindToolTab<TimelineTabViewModel>()!);
        HeadlessTestHelpers.Settle();
        Assert.That(editor.FindToolTab<TimelineTabViewModel>(), Is.Null);
    }

    private static string CreateTestVideoFile()
    {
        string path = Path.Combine(
            BeutlHomeIsolation.CurrentHome!,
            $"replacement-{Guid.NewGuid():N}{TestVideoExtension}"
        );
        File.WriteAllBytes(path, []);
        return path;
    }

    private static NumberEditorViewModel<float> WidthEditor(ElementPropertyTabViewModel tab, RectShape shape) =>
        PropertyEditorTestHost.FindNumberEditor(tab.Items[0].Properties, shape.Width);

    // The services a property editor gets from the property tab it is shown in.
    private sealed class EditorServices(EditViewModel editor, Element element)
        : IPropertyEditorContextVisitor,
            IServiceProvider
    {
        public void Visit(IPropertyEditorContext context) { }

        public object? GetService(Type serviceType) =>
            serviceType == typeof(Beutl.Services.INotificationService) ? TestShell.Notifications
            : serviceType == typeof(Beutl.Media.FontManager) ? TestShell.FontManager
            : serviceType == typeof(Beutl.Media.Decoding.DecoderRegistry) ? TestShell.Decoders
            : serviceType == typeof(Element) ? element
            : editor.GetService(serviceType);
    }

    private sealed class TestVideoDecoder : IDecoderInfo
    {
        public string Name => "Timeline-closed test decoder";

        public IEnumerable<string> VideoExtensions() => [TestVideoExtension];

        public IEnumerable<string> AudioExtensions() => [];

        public MediaReader? Open(string file, MediaOptions options) =>
            Path.GetExtension(file) == TestVideoExtension ? new TestVideoReader() : null;
    }

    private sealed class TestVideoReader : MediaReader
    {
        public override VideoStreamInfo VideoInfo { get; } =
            new("test", 37, new PixelSize(16, 16), new Rational(25, 1));
        public override AudioStreamInfo AudioInfo => throw new NotSupportedException();
        public override bool HasVideo => true;
        public override bool HasAudio => false;

        public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
        {
            image = null;
            return false;
        }

        public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
        {
            sound = null;
            return false;
        }
    }
}
