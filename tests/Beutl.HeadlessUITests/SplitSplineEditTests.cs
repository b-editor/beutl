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

        // The keyframe was there before the next edit, which leaves the easings as they are.
        host.Editor.SetValue(shown + 10, shown + 20);
        Assert.That(host.Values()[1], Is.EqualTo(shown + 20));
        Assert.That(host.Animation.KeyFrames.Select(key => key.Easing.Value), Is.EqualTo(easings));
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

    private sealed class Host : IDisposable
    {
        private readonly PropertyEditorTestHost.HistoryScope _history;
        private readonly ReactivePropertySlim<MediaTime> _time = new(MediaTime.FromFrames(22, s_rate));

        public Host()
        {
            Animation = new KeyFrameAnimation<float>();
            Animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero } }, out _);
            Animation.KeyFrames.Add(new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromFrames(60, s_rate) },
                Value = { Value = 100 },
                Easing = { Value = new SplineEasing(0.34f, 1.56f, 0.64f, 1f) },
            }, out _);
            var rotation = new RotationTransform();
            rotation.Rotation.SetKeyFrameAnimation(Animation);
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

        public KeyFrameAnimation<float> Animation { get; }

        public NumberEditorViewModel<float> Editor { get; }

        public HistoryManager History => _history.History;

        public float[] Values() => [.. Animation.KeyFrames.Select(key => ((KeyFrame<float>)key).Value.Value)];

        // Ten values in every frame.
        public float[] Sample()
            => [.. Enumerable.Range(0, 601).Select(i => Animation.Interpolate(MediaTime.FromSeconds(i / 300.0)))];

        public void Dispose()
        {
            Editor.Dispose();
            _time.Dispose();
            _history.Dispose();
        }
    }
}
