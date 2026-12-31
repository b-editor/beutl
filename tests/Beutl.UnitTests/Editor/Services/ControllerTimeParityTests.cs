using System.Reflection;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using static Beutl.UnitTests.TestInfrastructure.TrimTestMedia;

namespace Beutl.UnitTests.Editor.Services;

// MediaTimeMapping repeats DrawableTimeController's time rules for slip, trim and split. These hold the copy to the
// engine: a time property it does not know, or a rule it applies differently, fails here (#2569).
[TestFixture]
public class ControllerTimeParityTests
{
    private readonly DecoderRegistry _decoders = TestMediaHelper.CreateRegistry();

    [Test]
    public void EveryTimePropertyOfAControllerCountsAsATimeExpression()
    {
        PropertyInfo[] properties = typeof(DrawableTimeController)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(property => property.PropertyType.IsGenericType
                && property.PropertyType.GetGenericTypeDefinition() == typeof(IExpressionProperty<>)
                && property.Name != nameof(DrawableTimeController.Target))
            .ToArray();
        MethodInfo setExpression = typeof(ControllerTimeParityTests)
            .GetMethod(nameof(SetExpression), BindingFlags.NonPublic | BindingFlags.Static)!;

        Assert.That(properties, Is.Not.Empty);
        foreach (PropertyInfo property in properties)
        {
            var controller = new DrawableTimeController();
            setExpression.MakeGenericMethod(property.PropertyType.GenericTypeArguments[0])
                .Invoke(null, [property.GetValue(controller)]);

            Assert.That(MediaTimeMapping.HasTimeExpression(controller), Is.True, property.Name);
        }
    }

    [TestCase("plain")]
    [TestCase("offset")]
    [TestCase("half speed")]
    [TestCase("double speed")]
    [TestCase("speed ramp")]
    [TestCase("adjusted to an anchored target")]
    [TestCase("reverse")]
    [TestCase("loop")]
    [TestCase("hold first frame")]
    [TestCase("hold last frame")]
    [TestCase("frame rate")]
    [TestCase("frame rate on a split grid")]
    [TestCase("negative offset on a split grid")]
    [TestCase("offset, reverse and loop")]
    [TestCase("plays on in a loop")]
    [TestCase("plays on reversed at a frame rate")]
    [TestCase("plays on at a keyed speed")]
    public void TheEditorMapsAControllersTimeAsTheEngineDoes(string rule)
    {
        var video = CreateVideo(durationSeconds: 20);
        var controller = new DrawableTimeController { Target = { Value = video } };
        // Attached before the rule is set, because an element gives what joins it its own range.
        var element = new Element { Start = { Value = Seconds(2) }, Length = { Value = Seconds(6) } };
        element.AddObject(controller);
        element.AddObject(video);
        switch (rule)
        {
            case "offset":
                controller.OffsetPosition.Value = Seconds(1);
                break;
            case "half speed":
                controller.Speed.Value = 50;
                break;
            case "double speed":
                controller.Speed.Value = 200;
                break;
            case "speed ramp":
                controller.Speed.SetKeyFrameAnimation(CreateSpeedRamp(useGlobalClock: false));
                break;
            case "adjusted to an anchored target":
                video.TimeRange.Value = TimeRange.FromSeconds(1, 4);
                controller.AdjustTimeRange.Value = true;
                break;
            case "reverse":
                controller.Reverse.Value = true;
                break;
            case "loop":
                controller.Speed.Value = 200;
                controller.Loop.Value = true;
                break;
            case "hold first frame":
                controller.OffsetPosition.Value = Seconds(-2);
                controller.HoldFirstFrame.Value = true;
                break;
            case "hold last frame":
                controller.Speed.Value = 200;
                controller.HoldLastFrame.Value = true;
                break;
            case "frame rate":
                controller.FrameRate.Value = 4;
                break;
            case "frame rate on a split grid":
                controller.FrameRate.Value = 4;
                controller.GridOffset.Value = Seconds(0.1);
                break;
            case "negative offset on a split grid":
                controller.OffsetPosition.Value = Seconds(-1);
                controller.GridOffset.Value = Seconds(1.5);
                break;
            case "offset, reverse and loop":
                controller.OffsetPosition.Value = Seconds(1.5);
                controller.Reverse.Value = true;
                controller.Loop.Value = true;
                break;
            case "plays on in a loop":
                controller.Speed.Value = 200;
                controller.Loop.Value = true;
                controller.PlayedDuration.Value = Seconds(3);
                controller.UncutDuration.Value = Seconds(8);
                controller.GridOffset.Value = Seconds(1);
                break;
            case "plays on reversed at a frame rate":
                controller.Reverse.Value = true;
                controller.FrameRate.Value = 4;
                controller.PlayedDuration.Value = Seconds(3.1);
                controller.UncutDuration.Value = Seconds(12);
                controller.GridOffset.Value = Seconds(0.1);
                break;
            case "plays on at a keyed speed":
                controller.Speed.SetKeyFrameAnimation(CreateSpeedRamp(useGlobalClock: false));
                controller.OffsetPosition.Value = Seconds(-1);
                controller.PlayedDuration.Value = Seconds(2);
                break;
        }

        var mapping = new MediaTimeMapping(element, video, video.Speed, [new(controller, video)], sampleRate: 60, sourceDuration: Seconds(20));

        foreach (double local in new[] { 0, 0.3, 2.25, 4.9, 5.75 })
        {
            var context = new CompositionContext(element.Start.Value + Seconds(local)) { Decoders = _decoders };
            using var resource = (DrawableTimeController.Resource)controller.ToResource(context);
            // At 100% with no offset, the video asks for the time the controller gave it, from its own start.
            var source = (SourceVideo.Resource)resource.Target!;
            MediaTime played = source.RequestedPosition + source.OffsetPosition;

            Assert.That(mapping.MapControllerTime(Seconds(local)).Flicks, Is.EqualTo(played.Flicks).Within(1),
                $"{rule} at {local}s");
            if (rule == "negative offset on a split grid")
            {
                MediaTime mappedSource = mapping.Range(Seconds(local), Seconds(local),
                    extrapolate: false, conservative: false).Min;
                Assert.That(mappedSource.Flicks, Is.EqualTo(played.Flicks).Within(1), $"{rule} source at {local}s");
            }
        }

        if (rule == "negative offset on a split grid")
        {
            // Before the target's start, the uncut clip continues where result + GridOffset >= 0 and reads back from
            // the source's end where it does not.
            foreach (double local in new[] { -0.75, 0.75 })
            {
                var context = new CompositionContext(element.Start.Value + Seconds(local)) { Decoders = _decoders };
                using var resource = (DrawableTimeController.Resource)controller.ToResource(context);
                var source = (SourceVideo.Resource)resource.Target!;
                MediaTime played = source.RequestedPosition + source.OffsetPosition;
                MediaTime mapped = mapping.Range(Seconds(local), Seconds(local),
                    extrapolate: false, conservative: false).Min;
                Assert.That(mapped.Flicks, Is.EqualTo(played.Flicks).Within(1), $"{rule} source at {local}s");
            }
        }
    }

    [Test]
    public void TheEditorMapsNestedControllersWithNegativeOffsetsAsTheEngineDoes()
    {
        var video = CreateVideo(durationSeconds: 20);
        var inner = new DrawableTimeController
        {
            Target = { Value = video },
            OffsetPosition = { Value = Seconds(-1) },
            GridOffset = { Value = Seconds(1.5) },
        };
        var outer = new DrawableTimeController
        {
            Target = { Value = inner },
            OffsetPosition = { Value = Seconds(-1) },
            GridOffset = { Value = Seconds(1.5) },
        };
        var element = new Element { Start = { Value = Seconds(2) }, Length = { Value = Seconds(6) } };
        element.AddObject(outer);
        element.AddObject(inner);
        element.AddObject(video);
        var mapping = new MediaTimeMapping(element, video, video.Speed,
            [new(outer, inner), new(inner, video)], sampleRate: 60, sourceDuration: Seconds(20));

        foreach (double local in new[] { 0, 0.3, 0.6, 1.5, 2.0, 4.9 })
        {
            var context = new CompositionContext(element.Start.Value + Seconds(local)) { Decoders = _decoders };
            using var resource = (DrawableTimeController.Resource)outer.ToResource(context);
            var source = (SourceVideo.Resource)((DrawableTimeController.Resource)resource.Target!).Target!;
            MediaTime played = source.RequestedPosition + source.OffsetPosition;
            MediaTime mapped = mapping.Range(Seconds(local), Seconds(local),
                extrapolate: false, conservative: false).Min;

            Assert.That(mapped.Flicks, Is.EqualTo(played.Flicks).Within(1), $"nested at {local}s");
        }
    }

    private static void SetExpression<T>(object property)
        => ((IExpressionProperty<T>)property).Expression = Expression.Create<T>("0");
}
