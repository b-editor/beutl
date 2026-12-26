using System.Globalization;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Editor.VersionControl.Changes;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.ProjectSystem;
using static Beutl.UnitTests.Editor.VersionControl.Changes.ProjectChangeDetectorTesting;

namespace Beutl.UnitTests.Editor.VersionControl.Changes;

// Animations, their key frames and expressions belong to the property they animate. A key frame's time is the time
// in the scene: its anchor's start plus its KeyTime, or its KeyTime alone on the global clock.
[TestFixture]
public class ProjectChangeDetectorKeyFrameTests
{
    // The element starts at 2 s; the rectangle's Width has key frames at 0 s and 1 s.
    private static (Element Element, RectShape Shape, KeyFrameAnimation<float> Animation) CreateAnimatedElement(
        bool useGlobalClock = false
    )
    {
        (Element element, RectShape shape) = CreateElement();
        var animation = new KeyFrameAnimation<float> { UseGlobalClock = { Value = useGlobalClock } };
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 10 } });
        animation.KeyFrames.Add(
            new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = 20 } }
        );
        shape.Width.SetKeyFrameAnimation(animation);
        return (element, shape, animation);
    }

    [TestCase(false, 5)]
    [TestCase(true, 3)]
    public void An_added_key_frame_is_at_its_time_in_the_scene(bool useGlobalClock, double seconds)
    {
        (Element element, RectShape shape, KeyFrameAnimation<float> animation) = CreateAnimatedElement(useGlobalClock);
        byte[] before = ToBytes(element);
        var keyFrame = new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(3) }, Value = { Value = 30 } };
        animation.KeyFrames.Add(keyFrame);

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.KeyFrameAdded));
            Assert.That(items[0].ObjectPath, Is.EqualTo(new[] { shape.Id.Value }));
            Assert.That(items[0].PropertyName, Is.EqualTo("Width"));
            Assert.That(items[0].KeyFrameId, Is.EqualTo(keyFrame.Id.Value));
            Assert.That(items[0].Time, Is.EqualTo(MediaTime.FromSeconds(seconds)));
            Assert.That(items[0].NewValue?.Text, Is.EqualTo(30f.ToString(CultureInfo.CurrentCulture)));
        });
    }

    [Test]
    public void A_removed_key_frame_is_at_its_former_time()
    {
        (Element element, _, KeyFrameAnimation<float> animation) = CreateAnimatedElement();
        IKeyFrame keyFrame = animation.KeyFrames[1];
        byte[] before = ToBytes(element);
        animation.KeyFrames.Remove(keyFrame);

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.KeyFrameRemoved));
            Assert.That(items[0].KeyFrameId, Is.EqualTo(keyFrame.Id.Value));
            Assert.That(items[0].Time, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(items[0].OldValue?.Text, Is.EqualTo(20f.ToString(CultureInfo.CurrentCulture)));
        });
    }

    // The key frame list is kept in time order, so moving a key frame past another also reorders the list.
    [Test]
    public void A_key_frame_moved_past_another_is_moved_and_not_reordered()
    {
        (Element element, _, KeyFrameAnimation<float> animation) = CreateAnimatedElement();
        IKeyFrame first = animation.KeyFrames[0];
        byte[] before = ToBytes(element);
        first.KeyTime.Value = MediaTime.FromSeconds(1.5);
        Assert.That(animation.KeyFrames.IndexOf(first), Is.EqualTo(1));

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.KeyFrameMoved));
            Assert.That(items[0].KeyFrameId, Is.EqualTo(first.Id.Value));
            Assert.That(items[0].OldValue?.Time, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(items[0].NewValue?.Time, Is.EqualTo(MediaTime.FromSeconds(3.5)));
            Assert.That(items[0].Time, Is.EqualTo(MediaTime.FromSeconds(3.5)));
        });
    }

    [Test]
    public void A_key_frame_value_change_is_at_the_key_frame()
    {
        (Element element, RectShape shape, KeyFrameAnimation<float> animation) = CreateAnimatedElement();
        var keyFrame = (KeyFrame<float>)animation.KeyFrames[1];
        byte[] before = ToBytes(element);
        keyFrame.Value.Value = 25;

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.KeyFrameValueChanged));
            Assert.That(items[0].ObjectPath, Is.EqualTo(new[] { shape.Id.Value }));
            Assert.That(items[0].PropertyName, Is.EqualTo("Width"));
            Assert.That(items[0].KeyFrameId, Is.EqualTo(keyFrame.Id.Value));
            Assert.That(items[0].Time, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(items[0].OldValue?.Text, Is.EqualTo(20f.ToString(CultureInfo.CurrentCulture)));
            Assert.That(items[0].NewValue?.Text, Is.EqualTo(25f.ToString(CultureInfo.CurrentCulture)));
        });
    }

    [Test]
    public void An_easing_change_names_the_easings()
    {
        (Element element, _, KeyFrameAnimation<float> animation) = CreateAnimatedElement();
        IKeyFrame keyFrame = animation.KeyFrames[1];
        byte[] linear = ToBytes(element);
        keyFrame.Easing.Value = new SineEaseIn();
        byte[] sine = ToBytes(element);
        keyFrame.Easing.Value = new SplineEasing(0.1f, 0.2f, 0.3f, 0.4f);
        byte[] spline = ToBytes(element);

        IReadOnlyList<ProjectChange> toSine = DetectItems(linear, sine);
        IReadOnlyList<ProjectChange> toSpline = DetectItems(sine, spline);

        Assert.That(toSine, Has.Count.EqualTo(1));
        Assert.That(toSpline, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(toSine[0].Kind, Is.EqualTo(ProjectChangeKind.KeyFrameEasingChanged));
            Assert.That(toSine[0].KeyFrameId, Is.EqualTo(keyFrame.Id.Value));
            Assert.That(toSine[0].Time, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(
                toSine[0].OldValue?.Text,
                Is.EqualTo(TypeDisplayHelpers.GetLocalizedName(typeof(LinearEasing)))
            );
            Assert.That(toSine[0].NewValue?.Text, Is.EqualTo(TypeDisplayHelpers.GetLocalizedName(typeof(SineEaseIn))));
            Assert.That(toSpline[0].NewValue?.Text, Does.StartWith(Strings.VersionChange_Custom + " ("));
        });
    }

    // Both sides would read "Custom" by the name of the easing alone.
    [Test]
    public void A_spline_easing_changed_to_another_spline_shows_its_control_points()
    {
        (Element element, _, KeyFrameAnimation<float> animation) = CreateAnimatedElement();
        IKeyFrame keyFrame = animation.KeyFrames[1];
        keyFrame.Easing.Value = new SplineEasing(0.1f, 0.2f, 0.3f, 0.4f);
        byte[] before = ToBytes(element);
        keyFrame.Easing.Value = new SplineEasing(0.25f, 0.1f, 0.25f, 1f);

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        string separator = CultureInfo.CurrentCulture.TextInfo.ListSeparator + " ";
        string Points(params float[] points) =>
            $"{Strings.VersionChange_Custom} ({string.Join(separator, points.Select(point => point.ToString(CultureInfo.CurrentCulture)))})";
        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.KeyFrameEasingChanged));
            Assert.That(items[0].OldValue?.Text, Is.EqualTo(Points(0.1f, 0.2f, 0.3f, 0.4f)));
            Assert.That(items[0].NewValue?.Text, Is.EqualTo(Points(0.25f, 0.1f, 0.25f, 1f)));
        });
    }

    [Test]
    public void Adding_or_removing_an_animation_is_at_its_first_key_frame()
    {
        (Element element, RectShape shape, _) = CreateAnimatedElement();
        byte[] animated = ToBytes(element);
        shape.Width.SetKeyFrameAnimation<float>(null);
        byte[] still = ToBytes(element);

        IReadOnlyList<ProjectChange> added = DetectItems(still, animated);
        IReadOnlyList<ProjectChange> removed = DetectItems(animated, still);

        Assert.That(added, Has.Count.EqualTo(1));
        Assert.That(removed, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(added[0].Kind, Is.EqualTo(ProjectChangeKind.AnimationAdded));
            Assert.That(added[0].ObjectPath, Is.EqualTo(new[] { shape.Id.Value }));
            Assert.That(added[0].PropertyName, Is.EqualTo("Width"));
            Assert.That(added[0].Time, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(removed[0].Kind, Is.EqualTo(ProjectChangeKind.AnimationRemoved));
            Assert.That(removed[0].PropertyName, Is.EqualTo("Width"));
            Assert.That(removed[0].Time, Is.EqualTo(MediaTime.FromSeconds(2)));
        });
    }

    [Test]
    public void Switching_to_the_global_clock_is_a_change_of_the_animation()
    {
        (Element element, RectShape shape, KeyFrameAnimation<float> animation) = CreateAnimatedElement();
        byte[] before = ToBytes(element);
        animation.UseGlobalClock.Value = true;

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.PropertyChanged));
            Assert.That(items[0].ObjectPath, Is.EqualTo(new[] { shape.Id.Value, animation.Id.Value }));
            Assert.That(items[0].PropertyName, Is.EqualTo("UseGlobalClock"));
        });
    }

    [Test]
    public void Setting_changing_and_removing_an_expression()
    {
        (Element element, RectShape shape) = CreateElement();
        byte[] none = ToBytes(element);
        shape.Height.Expression = Expression.Create<float>("Time * 10");
        byte[] first = ToBytes(element);
        shape.Height.Expression = Expression.Create<float>("Time * 20");
        byte[] second = ToBytes(element);

        IReadOnlyList<ProjectChange> set = DetectItems(none, first);
        IReadOnlyList<ProjectChange> changed = DetectItems(first, second);
        IReadOnlyList<ProjectChange> removed = DetectItems(second, none);

        Assert.That(set, Has.Count.EqualTo(1));
        Assert.That(changed, Has.Count.EqualTo(1));
        Assert.That(removed, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(set[0].Kind, Is.EqualTo(ProjectChangeKind.ExpressionSet));
            Assert.That(set[0].ObjectPath, Is.EqualTo(new[] { shape.Id.Value }));
            Assert.That(set[0].PropertyName, Is.EqualTo("Height"));
            Assert.That(set[0].NewValue?.Text, Is.EqualTo("Time * 10"));
            Assert.That(changed[0].Kind, Is.EqualTo(ProjectChangeKind.ExpressionChanged));
            Assert.That(changed[0].OldValue?.Text, Is.EqualTo("Time * 10"));
            Assert.That(changed[0].NewValue?.Text, Is.EqualTo("Time * 20"));
            Assert.That(removed[0].Kind, Is.EqualTo(ProjectChangeKind.ExpressionRemoved));
            Assert.That(removed[0].OldValue?.Text, Is.EqualTo("Time * 20"));
        });
    }
}
