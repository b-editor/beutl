using Avalonia.Headless.NUnit;
using Beutl.Animation;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class FollowerFrameCacheTests
{
    private static readonly Color[] s_palette = [Colors.Black, Colors.Red, Colors.Blue, Colors.Lime];

    [AvaloniaTest]
    public async Task Editing_a_followed_property_drops_the_follower_frames()
    {
        EditViewModel editor = await OpenEditorAsync("follower-edit");
        try
        {
            (_, _, _, RectShape followed) = AddFollowerPair(editor);
            AddFramesAt(editor);
            followed.Width.Value = 200;
            editor.HistoryManager.Commit("edit followed");
            AssertFollowerFramesDropped(editor, "edit");
        }
        finally
        {
            RestoreCache(editor);
        }
    }

    [AvaloniaTest]
    public async Task Undo_of_a_followed_property_drops_the_follower_frames()
    {
        EditViewModel editor = await OpenEditorAsync("follower-undo");
        try
        {
            (_, _, _, RectShape followed) = AddFollowerPair(editor);
            followed.Width.Value = 200;
            editor.HistoryManager.Commit("edit followed");
            AddFramesAt(editor);
            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Settle();
            AssertFollowerFramesDropped(editor, "undo");
        }
        finally
        {
            RestoreCache(editor);
        }
    }

    [AvaloniaTest]
    public async Task Redo_of_a_followed_property_drops_the_follower_frames()
    {
        EditViewModel editor = await OpenEditorAsync("follower-redo");
        try
        {
            (_, _, _, RectShape followed) = AddFollowerPair(editor);
            followed.Width.Value = 200;
            editor.HistoryManager.Commit("edit followed");
            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Settle();
            AddFramesAt(editor);
            editor.HistoryManager.Redo();
            HeadlessTestHelpers.Settle();
            AssertFollowerFramesDropped(editor, "redo");
        }
        finally
        {
            RestoreCache(editor);
        }
    }

    [AvaloniaTest]
    public async Task Editing_a_key_frame_of_a_followed_property_drops_the_follower_frames()
    {
        EditViewModel editor = await OpenEditorAsync("follower-keyframe");
        try
        {
            var animation = new KeyFrameAnimation<float>();
            var keyFrame = new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(0.5) } };
            animation.KeyFrames.Add(keyFrame);
            (_, _, RectShape followed, _) = AddFollowerPair(editor, animation);
            AddFramesAt(editor);
            keyFrame.Value.Value = 250;
            editor.HistoryManager.Commit("edit followed key frame");
            AssertFollowerFramesDropped(editor, "key frame edit");
        }
        finally
        {
            RestoreCache(editor);
        }
    }

    [AvaloniaTest]
    public async Task Undo_and_redo_of_a_key_frame_edit_drop_the_follower_frames()
    {
        EditViewModel editor = await OpenEditorAsync("follower-keyframe-undo-redo");
        try
        {
            var animation = new KeyFrameAnimation<float>();
            var keyFrame = new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(0.5) } };
            animation.KeyFrames.Add(keyFrame);
            (_, _, RectShape followed, _) = AddFollowerPair(editor, animation);
            keyFrame.Value.Value = 250;
            editor.HistoryManager.Commit("edit followed key frame");

            AddFramesAt(editor);
            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Settle();
            AssertFollowerFramesDropped(editor, "key frame undo");

            AddFramesAt(editor);
            editor.HistoryManager.Redo();
            HeadlessTestHelpers.Settle();
            AssertFollowerFramesDropped(editor, "key frame redo");
        }
        finally
        {
            RestoreCache(editor);
        }
    }

    [AvaloniaTest]
    public async Task Removing_the_followed_element_and_undoing_drops_the_follower_frames()
    {
        EditViewModel editor = await OpenEditorAsync("follower-remove");
        try
        {
            (_, Element followed, _, _) = AddFollowerPair(editor);
            AddFramesAt(editor);
            editor.Scene.Children.Remove(followed);
            editor.HistoryManager.Commit("remove followed");
            AssertFollowerFramesDropped(editor, "removal");

            AddFramesAt(editor);
            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Settle();
            AssertFollowerFramesDropped(editor, "undo of removal");
            Assert.That(editor.Scene.Children, Does.Contain(followed));

            AddFramesAt(editor);
            editor.HistoryManager.Redo();
            HeadlessTestHelpers.Settle();
            AssertFollowerFramesDropped(editor, "redo of removal");
        }
        finally
        {
            RestoreCache(editor);
        }
    }

    [AvaloniaTest]
    public async Task Editing_the_end_of_a_link_chain_drops_the_first_follower_frames()
    {
        EditViewModel editor = await OpenEditorAsync("follower-chain");
        try
        {
            RectShape last = AddChainElements(editor);
            AddFramesAt(editor);
            last.Width.Value = 300;
            editor.HistoryManager.Commit("edit chain end");
            AssertFollowerFramesDropped(editor, "chain edit");
        }
        finally
        {
            RestoreCache(editor);
        }
    }

    [AvaloniaTest]
    public async Task Undo_and_redo_of_a_chain_edit_drop_the_first_follower_frames()
    {
        EditViewModel editor = await OpenEditorAsync("follower-chain-undo-redo");
        try
        {
            RectShape last = AddChainElements(editor);
            last.Width.Value = 300;
            editor.HistoryManager.Commit("edit chain end");

            AddFramesAt(editor);
            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Settle();
            AssertFollowerFramesDropped(editor, "chain undo");

            AddFramesAt(editor);
            editor.HistoryManager.Redo();
            HeadlessTestHelpers.Settle();
            AssertFollowerFramesDropped(editor, "chain redo");
        }
        finally
        {
            RestoreCache(editor);
        }
    }

    [AvaloniaTest]
    public async Task Undo_at_a_follower_renders_the_restored_value()
    {
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await OpenEditorAsync("follower-preview-undo");
        try
        {
            (_, _, SolidColorBrush brushB) = await AddPreviewFollowerPair(editor, Colors.Red);

            brushB.Color.Value = Colors.Blue;
            editor.HistoryManager.Commit("edit followed color");
            editor.FrameCacheManager.Value.Clear();
            editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(2));
            editor.Player.QueuePreviewRender();
            RenderThreadDrain.Drain(TimeSpan.FromSeconds(30));
            await WaitForPreviewAsync(editor, Colors.Blue);

            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Settle();
            await WaitForPreviewAsync(editor, Colors.Red);
        }
        finally
        {
            RestoreCache(editor);
        }
    }

    [AvaloniaTest]
    public async Task Removing_and_undoing_the_followed_element_renders_at_the_follower()
    {
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await OpenEditorAsync("follower-preview-remove");
        try
        {
            (_, Element followedElement, _) = await AddPreviewFollowerPair(editor, Colors.Red);
            editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(2));
            editor.FrameCacheManager.Value.Clear();
            editor.Player.QueuePreviewRender();
            RenderThreadDrain.Drain(TimeSpan.FromSeconds(30));
            await WaitForPreviewAsync(editor, Colors.Red);

            using var renders = new RenderCounter(editor);
            editor.Scene.Children.Remove(followedElement);
            editor.HistoryManager.Commit("remove followed");
            await WaitForPreviewAsync(editor, Colors.Black);
            Assert.That(renders.Count, Is.GreaterThan(0));

            int beforeUndo = renders.Count;
            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Settle();
            await WaitForPreviewAsync(editor, Colors.Red);
            Assert.Multiple(() =>
            {
                Assert.That(renders.Count, Is.GreaterThan(beforeUndo));
                Assert.That(followedElement.HierarchicalParent, Is.SameAs(editor.Scene));
            });
        }
        finally
        {
            RestoreCache(editor);
        }
    }

    // The transition holds the last frame of the follower past the follower's own end.
    [AvaloniaTest]
    public async Task Removing_the_followed_element_renders_in_the_exit_transition_of_the_follower()
    {
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await OpenEditorAsync("follower-preview-transition");
        try
        {
            var followed = new RectShape();
            Element followedElement = AddElement(editor.Scene, followed, 10, 1);
            var follower = new RectShape
            {
                Width = { Expression = new ReferenceExpression<float>(followed.Id.Value, nameof(RectShape.Width)) },
            };
            Element followerElement = AddElement(editor.Scene, follower, 0, 4);
            Element next = AddElement(editor.Scene, new RectShape(), 4, 4);
            followerElement.ExitTransition.Value = CreateTransition();
            next.EnterTransition.Value = CreateTransition();
            editor.HistoryManager.Commit("setup");
            editor.HistoryManager.Clear();

            ShowFrameAt(editor, 4.5);
            FrameCacheManager cache = editor.FrameCacheManager.Value;
            cache.IsEnabled = true;
            AddFrame(cache, FrameAt(editor, 4.5));

            using var renders = new RenderCounter(editor);
            RemoveFollowed(editor, followedElement);
            Assert.That(Contains(cache, FrameAt(editor, 4.5)), Is.False);
            await WaitForRenderAsync(renders);
        }
        finally
        {
            RestoreCache(editor);
        }

        static ClipTransition CreateTransition() =>
            new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(2) } };
    }

    [AvaloniaTest]
    public async Task Removing_the_followed_element_renders_where_the_onion_skin_shows_the_follower()
    {
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await OpenEditorAsync("follower-preview-onion-skin");
        EditorConfig config = editor.GetRequiredService<GlobalConfiguration>().EditorConfig;
        (bool enabled, int previous, float opacity) = (
            config.IsOnionSkinEnabled.Value,
            config.OnionSkinPrevCount.Value,
            config.OnionSkinPrevOpacity.Value
        );
        try
        {
            var followed = new RectShape();
            Element followedElement = AddElement(editor.Scene, followed, 10, 1);
            var follower = new RectShape
            {
                Width = { Expression = new ReferenceExpression<float>(followed.Id.Value, nameof(RectShape.Width)) },
            };
            AddElement(editor.Scene, follower, 0, 4);
            editor.HistoryManager.Commit("setup");
            config.OnionSkinPrevCount.Value = 1;
            config.OnionSkinPrevOpacity.Value = 0.5f;
            config.IsOnionSkinEnabled.Value = true;

            ShowFrameAt(editor, 4);
            using var renders = new RenderCounter(editor);
            RemoveFollowed(editor, followedElement);
            await WaitForRenderAsync(renders);
        }
        finally
        {
            config.IsOnionSkinEnabled.Value = enabled;
            config.OnionSkinPrevCount.Value = previous;
            config.OnionSkinPrevOpacity.Value = opacity;
            RestoreCache(editor);
        }
    }

    // The BPM flyout keeps its changes in an edit session until it closes, so no commit drops the frames that read the
    // grid: each change drops them, and so does the change that puts the first tempo back before a cancel.
    [AvaloniaTest]
    public async Task The_bpm_flyout_drops_the_frames_that_read_the_grid_as_it_changes()
    {
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await OpenEditorAsync("bpm-flyout-cache");
        try
        {
            var rect = new RectShape();
            rect.Width.Expression = new StringExpression<float>("(float)(Beat(1) * 100)");
            AddElement(editor.Scene, rect, 0, 4);
            editor.HistoryManager.Commit("setup");
            // Drawing the frame evaluates the expression, which reads the grid.
            ShowFrameAt(editor, 1);

            FrameCacheManager cache = editor.FrameCacheManager.Value;
            cache.IsEnabled = true;
            var options = ((ITimelineOptionsProvider)editor.GetService(typeof(ITimelineOptionsProvider))!).Options;
            BpmGridOptions initial = options.Value.BpmGrid;
            var edit = new TimelineHelper.BpmGridEdit(options, editor);

            AddFrame(cache, FrameAt(editor, 2));
            edit.Apply(initial with { Bpm = 140 });
            Assert.That(Contains(cache, FrameAt(editor, 2)), Is.False, "A live change must drop the frames.");

            AddFrame(cache, FrameAt(editor, 2));
            edit.Apply(initial);
            edit.Close();
            Assert.That(
                Contains(cache, FrameAt(editor, 2)),
                Is.False,
                "Putting the first tempo back must drop the frames."
            );
        }
        finally
        {
            RestoreCache(editor);
        }
    }

    private static void ShowFrameAt(EditViewModel editor, double seconds)
    {
        editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(seconds));
        editor.Player.QueuePreviewRender();
        HeadlessTestHelpers.Settle();
        RenderThreadDrain.Drain(TimeSpan.FromSeconds(30));
        HeadlessTestHelpers.Settle();
    }

    private static void RemoveFollowed(EditViewModel editor, Element element)
    {
        editor.Scene.Children.Remove(element);
        editor.HistoryManager.Commit("remove followed");
    }

    private static Task WaitForRenderAsync(RenderCounter renders) =>
        HeadlessTestHelpers.WaitUntilAsync(
            () => renders.Count > 0,
            TimeSpan.FromSeconds(8),
            "The preview was not rendered again."
        );

    private static async Task<EditViewModel> OpenEditorAsync(string name)
    {
        await TestReset.ResetShellAsync();
        return await TestShell.OpenNewSceneEditorAsync(name, 64, 48);
    }

    private static (
        Element Follower,
        Element Followed,
        RectShape FollowerShape,
        RectShape FollowedShape
    ) AddFollowerPair(EditViewModel editor, KeyFrameAnimation<float>? followedAnimation = null)
    {
        var followed = new RectShape();
        if (followedAnimation is not null)
            followed.Width.SetKeyFrameAnimation(followedAnimation);
        else
            followed.Width.Value = 100;
        Element followedElement = AddElement(editor.Scene, followed, 0, 1);

        var follower = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(followed.Id.Value, nameof(RectShape.Width)) },
        };
        Element followerElement = AddElement(editor.Scene, follower, 0, 4);
        editor.HistoryManager.Commit("setup");
        editor.HistoryManager.Clear();
        return (followerElement, followedElement, follower, followed);
    }

    private static async Task<(
        Element Follower,
        Element Followed,
        SolidColorBrush FollowedBrush
    )> AddPreviewFollowerPair(EditViewModel editor, Color color)
    {
        var followedBrush = new SolidColorBrush(color);
        var followed = new RectShape
        {
            Width = { Value = editor.Scene.FrameSize.Value.Width },
            Height = { Value = editor.Scene.FrameSize.Value.Height },
            Fill = { Value = followedBrush },
        };
        Element followedElement = AddElement(editor.Scene, followed, 0, 1);

        var followerBrush = new SolidColorBrush
        {
            Color =
            {
                Expression = new ReferenceExpression<Color>(followedBrush.Id.Value, nameof(SolidColorBrush.Color)),
            },
        };
        var follower = new RectShape
        {
            Width = { Value = editor.Scene.FrameSize.Value.Width },
            Height = { Value = editor.Scene.FrameSize.Value.Height },
            Fill = { Value = followerBrush },
        };
        Element followerElement = AddElement(editor.Scene, follower, 0, 4);
        editor.HistoryManager.Commit("setup");
        editor.HistoryManager.Clear();

        editor.FrameCacheManager.Value.IsEnabled = true;
        editor.GetRequiredService<IEditorClock>().Seek(MediaTime.Zero);
        editor.Player.QueuePreviewRender();
        await WaitForPreviewAsync(editor, color);
        return (followerElement, followedElement, followedBrush);
    }

    private static (Element Element, RectShape Shape) AddRectElement(EditViewModel editor, double start, double length)
    {
        var shape = new RectShape();
        return (AddElement(editor.Scene, shape, start, length), shape);
    }

    private static RectShape AddChainElements(EditViewModel editor)
    {
        RectShape last = AddRectElement(editor, 0, 1).Shape;
        RectShape middle = AddRectElement(editor, 0, 1).Shape;
        RectShape first = AddRectElement(editor, 0, 4).Shape;
        middle.Width.Expression = new ReferenceExpression<float>(last.Id.Value, nameof(RectShape.Width));
        first.Width.Expression = new ReferenceExpression<float>(middle.Id.Value, nameof(RectShape.Width));
        editor.HistoryManager.Commit("setup");
        editor.HistoryManager.Clear();
        return last;
    }

    private static Element AddElement(Scene scene, EngineObject obj, double start, double length)
    {
        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(start) },
            Length = { Value = MediaTime.FromSeconds(length) },
        };
        element.AddObject(obj);
        scene.Children.Add(element);
        return element;
    }

    private static void AddFramesAt(EditViewModel editor)
    {
        FrameCacheManager cache = editor.FrameCacheManager.Value;
        cache.IsEnabled = true;
        AddFrame(cache, FrameAt(editor, 0.5));
        AddFrame(cache, FrameAt(editor, 2));
        AddFrame(cache, FrameAt(editor, 6));
    }

    private static void AssertFollowerFramesDropped(EditViewModel editor, string action)
    {
        FrameCacheManager cache = editor.FrameCacheManager.Value;
        Assert.Multiple(() =>
        {
            Assert.That(Contains(cache, FrameAt(editor, 0.5)), Is.False, $"{action}: frame at 0.5 s must be dropped");
            Assert.That(
                Contains(cache, FrameAt(editor, 2)),
                Is.False,
                $"{action}: follower frame at 2 s must be dropped"
            );
            Assert.That(Contains(cache, FrameAt(editor, 6)), Is.True, $"{action}: frame at 6 s must stay");
        });
    }

    private static int FrameAt(EditViewModel editor, double seconds) =>
        (int)MediaTime.FromSeconds(seconds).ToFrame(editor.Player.GetFrameRate(), MidpointRounding.AwayFromZero);

    private static void AddFrame(FrameCacheManager cache, int frame)
    {
        using Ref<Bitmap> bitmap = Ref<Bitmap>.Create(new Bitmap(16, 16));
        cache.Add(frame, bitmap);
    }

    private static bool Contains(FrameCacheManager cache, int frame)
    {
        if (!cache.TryGet(frame, out Ref<Bitmap>? cached))
            return false;

        cached.Dispose();
        return true;
    }

    private static Task WaitForPreviewAsync(EditViewModel editor, Color color) =>
        HeadlessTestHelpers.WaitUntilAsync(
            () => ShownColor(editor) == color,
            TimeSpan.FromSeconds(8),
            $"The preview does not show {color}."
        );

    private static Color? ShownColor(EditViewModel editor, double x = 0.5, double y = 0.5)
    {
        using Ref<Bitmap>? image = editor.Player.PreviewImage.Value?.TryClone();
        if (image is null)
            return null;

        using Bitmap bgra = image.Value.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Premul);
        Span<byte> pixel = bgra.GetRow((int)(y * (bgra.Height - 1))).Slice((int)(x * (bgra.Width - 1)) * 4, 4);
        (int b, int g, int r) = (pixel[0], pixel[1], pixel[2]);
        return s_palette.MinBy(color => Math.Abs(color.R - r) + Math.Abs(color.G - g) + Math.Abs(color.B - b));
    }

    private static void RestoreCache(EditViewModel editor)
    {
        FrameCacheManager cache = editor.FrameCacheManager.Value;
        cache.Clear();
        cache.IsEnabled = false;
    }

    private sealed class RenderCounter : IDisposable
    {
        private readonly IDisposable _subscription;
        private int _count;

        public RenderCounter(EditViewModel editor) =>
            _subscription = editor.Player.AfterRendered.Subscribe(_ => Interlocked.Increment(ref _count));

        public int Count => Volatile.Read(ref _count);

        public void Dispose() => _subscription.Dispose();
    }
}
