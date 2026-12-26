using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Editor.VersionControl.Changes;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transitions;
using Beutl.JsonConverters;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using static Beutl.UnitTests.Editor.VersionControl.Changes.ProjectChangeDetectorTesting;

namespace Beutl.UnitTests.Editor.VersionControl.Changes;

// A value written another way is the same value: a time saved as a TimeSpan string, as preview.9 and earlier saved
// times, and a member saved under a former name.
[TestFixture]
public class ProjectChangeDetectorMigrationTests
{
    private static readonly Rational s_ntsc = new(30000, 1001);

    // A time one frame at 30000/1001 is not on whole ticks, so its string reads back a little off.
    private static MediaTime Frames(long count) => MediaTime.FromFrames(count, s_ntsc);

    // The element starts one frame in and lasts 120 frames; its rectangle's Width has key frames at frames 0 and 3, a
    // probe holds key frames of a time, and the exit transition lasts 15 frames.
    private static (Element Element, RectShape Shape, MigrationProbe Probe) CreateTimedElement()
    {
        (Element element, RectShape shape) = CreateElement();
        element.Start.Value = Frames(1);
        element.Length.Value = Frames(120);
        var width = new KeyFrameAnimation<float>();
        width.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 10 } });
        width.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = Frames(3) }, Value = { Value = 20 } });
        shape.Width.SetKeyFrameAnimation(width);

        var probe = new MigrationProbe();
        var delay = new KeyFrameAnimation<MediaTime>();
        delay.KeyFrames.Add(new KeyFrame<MediaTime> { KeyTime = { Value = Frames(2) }, Value = { Value = Frames(7) } });
        probe.Delay.SetKeyFrameAnimation(delay);
        element.AddObject(probe);
        element.ExitTransition.Value = new FadeTransition { Duration = { Value = Frames(15) } };
        return (element, shape, probe);
    }

    // What the serializer writes when it saves times as TimeSpan strings.
    private static JsonObject ToStringTimes(Element element)
    {
        using (MediaTimeJsonConverter.WriteTimeSpanStrings())
        {
            return ToJson(element);
        }
    }

    [Test]
    public void Times_saved_as_strings_are_the_same_times_in_flicks()
    {
        (Element element, _, _) = CreateTimedElement();
        JsonObject strings = ToStringTimes(element);
        JsonObject flicks = ToJson(element);
        Assert.That(strings[nameof(Element.Start)]!.GetValueKind(), Is.EqualTo(JsonValueKind.String));
        Assert.That(
            strings[nameof(Element.Start)]!.Deserialize<MediaTime>(JsonHelper.SerializerOptions),
            Is.Not.EqualTo(element.Start.Value),
            "The string must read back off the frame, or the test proves nothing."
        );

        ProjectChangeSet changes = DetectElement(strings, flicks);

        Assert.That(changes.IsEmpty, Is.True);
    }

    // Files from before preview.9 name the generic types of times over TimeSpan, which the loader reads over MediaTime.
    [Test]
    public void Time_types_named_over_TimeSpan_before_preview_9_are_the_same_types()
    {
        const string MediaTimeName = "[Beutl.Core]Beutl:MediaTime";
        (Element element, _, _) = CreateTimedElement();
        // As a file holds it, without escaping the angle brackets.
        string current = ToJson(element).ToJsonString(JsonHelper.SerializerOptions);
        Assert.That(current, Does.Contain($"<{MediaTimeName}>"));
        string older = current.Replace(
            MediaTimeName,
            "[System.Private.CoreLib]System:TimeSpan",
            StringComparison.Ordinal
        );

        ProjectChangeSet changes = DetectElement(Encoding.UTF8.GetBytes(older), Encoding.UTF8.GetBytes(current));

        Assert.That(changes.IsEmpty, Is.True);
    }

    [Test]
    public void A_one_frame_move_saved_as_strings_is_still_a_move()
    {
        (Element element, _, _) = CreateTimedElement();
        JsonObject strings = ToStringTimes(element);
        element.Start.Value = Frames(2);

        IReadOnlyList<ProjectChange> items = DetectItems(strings, ToJson(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.Moved));
            Assert.That(items[0].Time, Is.EqualTo(Frames(2)));
        });
    }

    [Test]
    public void A_key_frame_moved_by_a_frame_in_old_format_is_moved()
    {
        (Element element, RectShape shape, _) = CreateTimedElement();
        JsonObject strings = ToStringTimes(element);
        IKeyFrame keyFrame = ((KeyFrameAnimation<float>)shape.Width.GetPropertyAnimation()!).KeyFrames[1];
        keyFrame.KeyTime.Value = Frames(4);

        IReadOnlyList<ProjectChange> items = DetectItems(strings, ToJson(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.KeyFrameMoved));
            Assert.That(items[0].KeyFrameId, Is.EqualTo(keyFrame.Id.Value));
            Assert.That(items[0].Time, Is.EqualTo(Frames(1) + Frames(4)));
        });
    }

    [Test]
    public void A_time_key_frame_value_changed_by_a_frame_in_old_format_is_changed()
    {
        (Element element, _, MigrationProbe probe) = CreateTimedElement();
        JsonObject strings = ToStringTimes(element);
        var keyFrame =
            (KeyFrame<MediaTime>)((KeyFrameAnimation<MediaTime>)probe.Delay.GetPropertyAnimation()!).KeyFrames[0];
        keyFrame.Value.Value = Frames(8);

        IReadOnlyList<ProjectChange> items = DetectItems(strings, ToJson(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.KeyFrameValueChanged));
            Assert.That(items[0].PropertyName, Is.EqualTo(nameof(MigrationProbe.Delay)));
            Assert.That(items[0].NewValue?.Time, Is.EqualTo(Frames(8)));
        });
    }

    [Test]
    public void A_scene_start_and_duration_saved_as_strings_are_the_same_times()
    {
        var scene = new Scene(1920, 1080, "Main")
        {
            FrameRate = { Value = s_ntsc },
            Uri = new Uri("file:///project/scene/main.scene"),
        };
        scene.Start.Value = Frames(1);
        scene.Duration.Value = Frames(300);
        scene.Markers.Add(new SceneMarker(Frames(5), "Cue"));
        JsonObject strings;
        using (MediaTimeJsonConverter.WriteTimeSpanStrings())
        {
            strings = CoreSerializer.SerializeToJsonObject(scene);
        }

        ProjectChangeSet changes = Detect(
            new Dictionary<string, byte[]?> { [MainScene.ScenePath] = ToBytes(strings) },
            new Dictionary<string, byte[]?>
            {
                [MainScene.ScenePath] = ToBytes(CoreSerializer.SerializeToJsonObject(scene)),
            },
            MainScene
        );

        Assert.That(changes.IsEmpty, Is.True);
    }

    [Test]
    public void A_value_spelled_another_way_is_the_same_value()
    {
        (Element element, _) = CreateElement();
        JsonObject before = ToJson(element);
        JsonObject brush = (JsonObject)FirstObject(before)["Fill"]!;
        Assert.That((string?)brush["Color"], Is.EqualTo("White"));
        brush["Color"] = "#FFFFFFFF";

        ProjectChangeSet changes = DetectElement(before, ToJson(element));

        Assert.That(changes.IsEmpty, Is.True);
    }

    [Test]
    public void A_member_saved_under_its_former_name_is_the_member()
    {
        (Element element, _) = CreateElement();
        var probe = new MigrationProbe { Width = { Value = 3 } };
        element.AddObject(probe);
        JsonObject before = ToJson(element);
        RenameKey(ProbeOf(before), nameof(MigrationProbe.Width), MigrationProbe.FormerWidth);

        ProjectChangeSet unchanged = DetectElement(before, ToJson(element));
        probe.Width.Value = 5;
        IReadOnlyList<ProjectChange> items = DetectItems(before, ToJson(element));

        Assert.That(unchanged.IsEmpty, Is.True);
        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.PropertyChanged));
            Assert.That(items[0].ObjectPath, Is.EqualTo(new[] { probe.Id.Value }));
            Assert.That(items[0].PropertyName, Is.EqualTo(nameof(MigrationProbe.Width)));
            Assert.That(
                items[0].NewValue?.Text,
                Is.EqualTo(5f.ToString(System.Globalization.CultureInfo.CurrentCulture))
            );
        });
    }

    [Test]
    public void An_animation_and_an_expression_saved_under_the_former_name_are_the_member_s()
    {
        (Element element, _) = CreateElement();
        var probe = new MigrationProbe();
        var animation = new KeyFrameAnimation<float>();
        var keyFrame = new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = 10 } };
        animation.KeyFrames.Add(keyFrame);
        probe.Width.SetKeyFrameAnimation(animation);
        // A string expression holds no key frames below it, so the expression goes on another property.
        probe.Height.Expression = Expression.Create<float>("Time * 2");
        element.AddObject(probe);
        JsonObject before = ToJson(element);
        RenameKey(ProbeOf(before)["Animations"]!.AsObject(), nameof(MigrationProbe.Width), MigrationProbe.FormerWidth);
        RenameKey(
            ProbeOf(before)["Expressions"]!.AsObject(),
            nameof(MigrationProbe.Height),
            MigrationProbe.FormerHeight
        );

        ProjectChangeSet unchanged = DetectElement(before, ToJson(element));
        keyFrame.Value.Value = 15;
        probe.Height.Expression = Expression.Create<float>("Time * 3");
        IReadOnlyList<ProjectChange> items = DetectItems(before, ToJson(element));

        Assert.That(unchanged.IsEmpty, Is.True);
        Assert.That(
            items.Select(item => (item.Kind, item.PropertyName)),
            Is.EquivalentTo(
                new[]
                {
                    (ProjectChangeKind.KeyFrameValueChanged, nameof(MigrationProbe.Width)),
                    (ProjectChangeKind.ExpressionChanged, nameof(MigrationProbe.Height)),
                }
            )
        );
    }

    private static JsonObject ProbeOf(JsonObject element) => (JsonObject)element["Objects"]![1]!;

    private static void RenameKey(JsonObject json, string name, string newName)
    {
        Assert.That(
            json.Remove(name, out JsonNode? value),
            Is.True,
            $"{name} must have been written, or the test proves nothing."
        );
        json[newName] = value;
    }

    // An object with renamed properties and an animatable time.
    [SuppressResourceClassGeneration]
    private sealed class MigrationProbe : EngineObject
    {
        public const string FormerWidth = "FormerWidth";
        public const string FormerHeight = "FormerHeight";

        public MigrationProbe() => ScanProperties<MigrationProbe>();

        [FormerPersistedName(FormerWidth)]
        public IExpressionProperty<float> Width { get; } = Property.CreateAnimatable(1f);

        [FormerPersistedName(FormerHeight)]
        public IExpressionProperty<float> Height { get; } = Property.CreateAnimatable(1f);

        public IExpressionProperty<MediaTime> Delay { get; } = Property.CreateAnimatable(MediaTime.Zero);
    }
}
