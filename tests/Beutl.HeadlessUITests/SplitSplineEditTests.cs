using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Editor;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Transformation;
using Beutl.PropertyAdapters;
using Beutl.Serialization;
using Moq;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

// An edit of a property next to where an overshooting spline passes its end, which splits the spline there (#6485). A
// value goes from 0 to 100 in 60 frames, and the playhead is on frame 22, where it shows 99.7.
[TestFixture]
public sealed class SplitSplineEditTests
{
    private static readonly Rational s_rate = new(30, 1);

    [AvaloniaTest]
    public void A_preview_of_several_steps_is_committed_without_the_swing_and_undo_and_redo_are_exact()
    {
        using var host = new Host();
        float shown = host.Editor.Value.Value;
        Assert.That(shown, Is.EqualTo(99.7f).Within(0.05f));
        Easing original = host.Animation.KeyFrames[1].Easing.Value;
        float[] before = host.Sample();
        int undoCount = host.History.UndoCount;

        foreach (float value in new[] { 105f, 130f, shown + 10 })
            host.Editor.PreviewEdit(value, default);
        host.Editor.ConfirmEdit(shown, shown + 10);

        float[] after = host.Sample();
        Easing[] easings = [.. host.Animation.KeyFrames.Select(key => key.Easing.Value)];
        Assert.Multiple(() =>
        {
            Assert.That(host.Values(), Is.EqualTo(new[] { 0, shown + 10, 100 }));
            Assert.That(after.Min(), Is.GreaterThanOrEqualTo(before.Min() - 10));
            Assert.That(after.Max(), Is.LessThanOrEqualTo(before.Max() + 10));
            Assert.That(host.History.UndoCount, Is.EqualTo(undoCount + 1));
            Assert.That(host.History.HasPendingOperations, Is.False);
        });

        host.History.Undo();
        Assert.Multiple(() =>
        {
            Assert.That(host.Values(), Is.EqualTo(new[] { 0f, 100 }));
            Assert.That(host.Animation.KeyFrames[1].Easing.Value, Is.SameAs(original));
            Assert.That(host.Sample(), Is.EqualTo(before));
        });

        host.History.Redo();
        Assert.Multiple(() =>
        {
            Assert.That(host.Values(), Is.EqualTo(new[] { 0, shown + 10, 100 }));
            Assert.That(host.Animation.KeyFrames.Select(key => key.Easing.Value), Is.EqualTo(easings));
            Assert.That(host.Sample(), Is.EqualTo(after));
        });

        // The next edit finds the keyframe there. It fits the part after it again, whose control points are still far
        // outside 0 to 1, and leaves the part before it as it is (#6685).
        host.Editor.SetValue(shown + 10, shown + 20);
        Assert.Multiple(() =>
        {
            Assert.That(host.Values()[1], Is.EqualTo(shown + 20));
            Assert.That(host.Animation.KeyFrames[1].Easing.Value, Is.SameAs(easings[1]));
            Assert.That(host.Sample().Min(), Is.GreaterThanOrEqualTo(after.Min() - 10));
            Assert.That(host.Sample().Max(), Is.LessThanOrEqualTo(after.Max() + 10));
        });
    }

    // #6685: the keyframe that the first edit added is there before the second one, and the part after it has the control
    // points that the split or the first edit left far outside 0 to 1. The value goes no further than it did before the
    // second edit, widened by no more than that edit moves the keyframe. null adds the keyframe without a new value.
    [AvaloniaTest]
    public void A_second_edit_of_the_added_keyframe_does_not_swing([Values(100f, 100.5f, null)] float? first)
    {
        using var host = new Host();
        AddKeyFrame(host, first);
        float value = host.Values()[1];
        float[] before = host.Sample();

        host.Editor.SetValue(value, 110);

        float[] after = host.Sample();
        float change = 110 - value;
        string range = $"{after.Min():F2} to {after.Max():F2} after, {before.Min():F2} to {before.Max():F2} before";
        TestContext.Out.WriteLine(range);
        Assert.Multiple(() =>
        {
            Assert.That(host.Values(), Is.EqualTo(new[] { 0f, 110, 100 }));
            Assert.That(after.Min(), Is.GreaterThanOrEqualTo(before.Min() - change), range);
            Assert.That(after.Max(), Is.LessThanOrEqualTo(before.Max() + change), range);
            // A part that did not rise has no distance to keep: its control points come to the nearest end of 0 to 1.
            if (first == 100)
            {
                var right = (SplineEasing)host.Animation.KeyFrames[2].Easing.Value;
                Assert.That((right.Y1, right.Y2), Is.EqualTo((1f, 1f)));
            }
        });
    }

    // Only a spline with control points far outside 0 to 1 is fitted: easeOutBack, which was given to the keyframe, stays.
    [AvaloniaTest]
    public void An_edit_of_a_keyframe_keeps_the_spline_that_was_given_to_it()
    {
        using var host = new Host();
        Easing original = host.Animation.KeyFrames[1].Easing.Value;

        host.MoveTo(60);
        host.Editor.SetValue(100, 200);

        Assert.Multiple(() =>
        {
            Assert.That(host.Values(), Is.EqualTo(new[] { 0f, 200 }));
            Assert.That(host.Animation.KeyFrames[1].Easing.Value, Is.SameAs(original));
        });
    }

    // Each step of a drag is fitted from what the keyframes had when the drag began, so only the last value counts.
    [AvaloniaTest]
    public void A_drag_over_the_added_keyframe_gives_what_typing_the_last_value_gives()
    {
        using var typed = new Host();
        using var dragged = new Host();
        AddKeyFrame(typed, 100.5f);
        AddKeyFrame(dragged, 100.5f);
        Easing[] first = dragged.Easings();
        float[] before = dragged.Sample();

        typed.Editor.SetValue(100.5f, 110);
        foreach (float value in new[] { 300f, -40f, 100.5f, 105f })
            dragged.Editor.PreviewEdit(value, default);
        dragged.Editor.ConfirmEdit(100.5f, 110);

        float[] after = dragged.Sample();
        Easing[] second = dragged.Easings();
        Assert.Multiple(() =>
        {
            Assert.That(after, Is.EqualTo(typed.Sample()));
            Assert.That(second[2], Is.Not.SameAs(first[2]));
        });

        dragged.History.Undo();
        Assert.Multiple(() =>
        {
            Assert.That(dragged.Values(), Is.EqualTo(new[] { 0f, 100.5f, 100 }));
            Assert.That(dragged.Easings()[2], Is.SameAs(first[2]));
            Assert.That(dragged.Sample(), Is.EqualTo(before));
        });

        dragged.History.Redo();
        Assert.Multiple(() =>
        {
            Assert.That(dragged.Values(), Is.EqualTo(new[] { 0f, 110, 100 }));
            Assert.That(dragged.Easings()[2], Is.SameAs(second[2]));
            Assert.That(dragged.Sample(), Is.EqualTo(after));
        });

        // A third edit starts from what the second one left: a part that rises by less keeps its easing.
        dragged.Editor.SetValue(110, 105);
        Assert.That(dragged.Easings()[2], Is.SameAs(second[2]));
    }

    [AvaloniaTest]
    public void A_drag_that_ends_where_it_began_leaves_the_easings_and_no_undo_step()
    {
        using var host = new Host();
        AddKeyFrame(host, 100.5f);
        Easing[] first = host.Easings();
        float[] before = host.Sample();
        int undoCount = host.History.UndoCount;

        host.Editor.PreviewEdit(130, default);
        host.Editor.PreviewEdit(-300, default);
        // The steps fit the part after the keyframe, and going back to where the drag began puts its easing back.
        Assert.That(host.Easings()[2], Is.Not.SameAs(first[2]));
        host.Editor.PreviewEdit(100.5f, default);
        host.Editor.ConfirmEdit(100.5f, 100.5f);

        Assert.Multiple(() =>
        {
            Assert.That(host.Easings()[1], Is.SameAs(first[1]));
            Assert.That(host.Easings()[2], Is.SameAs(first[2]));
            Assert.That(host.Sample(), Is.EqualTo(before));
            Assert.That(host.History.UndoCount, Is.EqualTo(undoCount));
            Assert.That(host.History.HasPendingOperations, Is.False);
        });
    }

    // An undo in the middle of a drag gives the keyframes back what they had, and the rest of the drag starts from that.
    [AvaloniaTest]
    public void A_drag_that_goes_on_after_an_undo_gives_what_typing_the_last_value_gives()
    {
        using var typed = new Host();
        using var dragged = new Host();
        AddKeyFrame(typed, 100.5f);
        AddKeyFrame(dragged, 100.5f);
        Easing first = dragged.Easings()[2];

        typed.Editor.SetValue(100.5f, 110);
        dragged.Editor.PreviewEdit(130, default);
        dragged.History.Undo();
        dragged.Editor.PreviewEdit(110, default);
        dragged.Editor.ConfirmEdit(100.5f, 110);

        Assert.Multiple(() =>
        {
            Assert.That(dragged.Easings()[2], Is.Not.SameAs(first));
            Assert.That(dragged.Sample(), Is.EqualTo(typed.Sample()));
        });
    }

    // Nothing but the control points tells that a split left them, so they are fitted after the file is opened again.
    [AvaloniaTest]
    public void A_second_edit_after_saving_and_opening_again_does_not_swing()
    {
        JsonObject saved;
        using (var host = new Host())
        {
            AddKeyFrame(host, 100.5f);
            saved = CoreSerializer.SerializeToJsonObject(host.Rotation);
        }

        using var opened = new Host((RotationTransform)CoreSerializer.DeserializeFromJsonObject(saved, typeof(RotationTransform)));
        float[] before = opened.Sample();

        opened.Editor.SetValue(100.5f, 110);

        float[] after = opened.Sample();
        Assert.Multiple(() =>
        {
            Assert.That(opened.Values(), Is.EqualTo(new[] { 0f, 110, 100 }));
            Assert.That(after.Min(), Is.GreaterThanOrEqualTo(before.Min() - 9.5f));
            Assert.That(after.Max(), Is.LessThanOrEqualTo(before.Max() + 9.5f));
        });
    }

    // Confirming the value the edit began with takes the keyframe out again, and nothing is left of the steps.
    [AvaloniaTest]
    public void A_preview_that_ends_at_the_value_it_began_with_leaves_the_keyframes_and_easing()
    {
        using var host = new Host();
        float shown = host.Editor.Value.Value;
        Easing original = host.Animation.KeyFrames[1].Easing.Value;
        float[] before = host.Sample();
        int undoCount = host.History.UndoCount;

        foreach (float value in new[] { 105f, 130f, -300f, shown })
            host.Editor.PreviewEdit(value, default);
        host.Editor.ConfirmEdit(shown, shown);

        Assert.Multiple(() =>
        {
            Assert.That(host.Values(), Is.EqualTo(new[] { 0f, 100 }));
            Assert.That(host.Animation.KeyFrames[1].Easing.Value, Is.SameAs(original));
            Assert.That(host.Sample(), Is.EqualTo(before));
            Assert.That(host.History.UndoCount, Is.EqualTo(undoCount));
            Assert.That(host.History.HasPendingOperations, Is.False);
        });
    }

    // Typed in one step, the value is written where the keyframe is added.
    [AvaloniaTest]
    public void A_typed_value_does_not_swing()
    {
        using var host = new Host();
        float shown = host.Editor.Value.Value;
        float[] before = host.Sample();

        host.Editor.SetValue(shown, shown + 10);

        float[] after = host.Sample();
        Assert.Multiple(() =>
        {
            Assert.That(host.Values(), Is.EqualTo(new[] { 0, shown + 10, 100 }));
            Assert.That(after.Min(), Is.GreaterThanOrEqualTo(before.Min() - 10));
            Assert.That(after.Max(), Is.LessThanOrEqualTo(before.Max() + 10));
        });
    }

    // The first edit: it types first, or adds the keyframe on the playhead's frame as it is, which its button does.
    private static void AddKeyFrame(Host host, float? first)
    {
        if (first is { } typed)
            host.Editor.SetValue(host.Editor.Value.Value, typed);
        else
            host.Editor.InsertKeyFrame(host.Time);
    }

    private sealed class Host : IDisposable
    {
        private readonly PropertyEditorTestHost.HistoryScope _history;
        private readonly ReactivePropertySlim<MediaTime> _time = new(MediaTime.FromFrames(22, s_rate));

        public Host()
            : this(Animated())
        {
        }

        public Host(RotationTransform rotation)
        {
            Rotation = rotation;
            Animation = (KeyFrameAnimation<float>)rotation.Rotation.GetKeyFrameAnimation()!;
            _history = new PropertyEditorTestHost.HistoryScope(rotation);
            var clock = new Mock<IEditorClock>();
            clock.SetupGet(value => value.CurrentTime).Returns(_time);
            var adapter = PropertyAdapterFactory.CreateAdapters(rotation)
                .Single(item => ReferenceEquals(item.GetEngineProperty(), rotation.Rotation));
            Editor = (NumberEditorViewModel<float>)PropertyEditorResolver.CreateContext(
                adapter, [PropertyEditorExtension.Instance], PropertyEditorSurface.Panel)!;
            Editor.Accept(new PropertyEditorTestHost.ServiceVisitor(
                (typeof(HistoryManager), History), (typeof(IEditorClock), clock.Object)));
            History.Commit("test setup");
        }

        public RotationTransform Rotation { get; }

        public KeyFrameAnimation<float> Animation { get; }

        public MediaTime Time => _time.Value;

        public NumberEditorViewModel<float> Editor { get; }

        public HistoryManager History => _history.History;

        public float[] Values() => [.. Animation.KeyFrames.Select(key => ((KeyFrame<float>)key).Value.Value)];

        public Easing[] Easings() => [.. Animation.KeyFrames.Select(key => key.Easing.Value)];

        public void MoveTo(int frame) => _time.Value = MediaTime.FromFrames(frame, s_rate);

        // Ten values in every frame.
        public float[] Sample()
            => [.. Enumerable.Range(0, 601).Select(i => Animation.Interpolate(MediaTime.FromSeconds(i / 300.0)))];

        public void Dispose()
        {
            Editor.Dispose();
            _time.Dispose();
            _history.Dispose();
        }

        private static RotationTransform Animated()
        {
            var animation = new KeyFrameAnimation<float>();
            animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero } }, out _);
            animation.KeyFrames.Add(new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromFrames(60, s_rate) },
                Value = { Value = 100 },
                Easing = { Value = new SplineEasing(0.34f, 1.56f, 0.64f, 1f) },
            }, out _);
            var rotation = new RotationTransform();
            rotation.Rotation.SetKeyFrameAnimation(animation);
            return rotation;
        }
    }
}
