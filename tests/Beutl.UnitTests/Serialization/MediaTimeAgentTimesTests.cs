using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Graphics.Shapes;
using Beutl.JsonConverters;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Serialization;

// An agent writes a time as a number of seconds, where a project file holds a count of flicks. The scope that makes a
// number mean seconds is set where an agent's document is read, and a file read inside it still holds flicks.
[TestFixture]
public sealed class MediaTimeAgentTimesTests
{
    [Test]
    public void Outside_the_scope_a_number_is_a_count_of_flicks()
    {
        Assert.Multiple(() =>
        {
            Assert.That(JsonSerializer.Deserialize<MediaTime>("5"), Is.EqualTo(new MediaTime(5)));
            Assert.That(JsonSerializer.Deserialize<MediaTime>("705600000"), Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(MediaTimeJsonConverter.ReadsNumbersAsSeconds, Is.False);
        });
    }

    [TestCase("5", 5.0)]
    [TestCase("0.5", 0.5)]
    [TestCase("1.25", 1.25)]
    [TestCase("0", 0.0)]
    [TestCase("-2", -2.0)]
    [TestCase("1e1", 10.0)]
    public void In_the_scope_a_number_is_seconds(string json, double seconds)
    {
        using (MediaTimeJsonConverter.ReadNumbersAsSeconds())
        {
            Assert.That(JsonSerializer.Deserialize<MediaTime>(json), Is.EqualTo(MediaTime.FromSeconds(seconds)));
        }
    }

    [TestCase("8", 8.0)]
    [TestCase("0.5", 0.5)]
    [TestCase("1.25", 1.25)]
    [TestCase("-0.5", -0.5)]
    [TestCase("+3", 3.0)]
    [TestCase(" 8 ", 8.0)]
    public void In_the_scope_a_text_that_holds_a_number_is_seconds(string text, double seconds)
    {
        using (MediaTimeJsonConverter.ReadNumbersAsSeconds())
        {
            Assert.That(
                JsonSerializer.Deserialize<MediaTime>(JsonSerializer.Serialize(text)),
                Is.EqualTo(MediaTime.FromSeconds(seconds))
            );
        }
    }

    // What a TimeSpan string reads as does not change, "0:08" among them: hours and minutes.
    [TestCase("00:00:08", 8.0)]
    [TestCase("00:00:01.500", 1.5)]
    [TestCase("00:00:01.5000000", 1.5)]
    [TestCase("1.02:03:04", 93784.0)]
    [TestCase("-00:00:02", -2.0)]
    [TestCase("0:08", 480.0)]
    public void In_the_scope_a_TimeSpan_string_reads_as_before(string text, double seconds)
    {
        string json = JsonSerializer.Serialize(text);
        MediaTime before = JsonSerializer.Deserialize<MediaTime>(json);

        using (MediaTimeJsonConverter.ReadNumbersAsSeconds())
        {
            Assert.That(JsonSerializer.Deserialize<MediaTime>(json), Is.EqualTo(before));
        }

        Assert.That(before.ToSeconds(), Is.EqualTo(seconds).Within(1e-6));
    }

    [TestCase("\"8s\"")]
    [TestCase("\"abc\"")]
    [TestCase("\"\"")]
    [TestCase("\"NaN\"")]
    [TestCase("\"Infinity\"")]
    [TestCase("\"-Infinity\"")]
    [TestCase("\"1e400\"")]
    [TestCase("1e20")]
    [TestCase("-1e20")]
    public void In_the_scope_a_time_that_is_neither_form_is_rejected_and_names_both(string json)
    {
        using (MediaTimeJsonConverter.ReadNumbersAsSeconds())
        {
            JsonException? exception = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<MediaTime>(json));

            Assert.That(exception!.Message, Does.Contain("seconds").And.Contain("00:00:08"));
        }
    }

    // The text takes its digits as the invariant culture writes them, whichever culture reads.
    [Test]
    public void A_text_number_reads_in_the_invariant_culture()
    {
        CultureInfo previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            using (MediaTimeJsonConverter.ReadNumbersAsSeconds())
            {
                Assert.Multiple(() =>
                {
                    Assert.That(
                        JsonSerializer.Deserialize<MediaTime>("\"0.5\""),
                        Is.EqualTo(MediaTime.FromSeconds(0.5))
                    );
                    Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<MediaTime>("\"0,5\""));
                });
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Test]
    public void Scopes_nest_and_end_where_they_began()
    {
        using (MediaTimeJsonConverter.ReadNumbersAsSeconds())
        {
            using (MediaTimeJsonConverter.ReadNumbersAsFlicks())
            {
                Assert.That(JsonSerializer.Deserialize<MediaTime>("5"), Is.EqualTo(new MediaTime(5)));
            }

            Assert.That(JsonSerializer.Deserialize<MediaTime>("5"), Is.EqualTo(MediaTime.FromSeconds(5)));
        }

        Assert.That(JsonSerializer.Deserialize<MediaTime>("5"), Is.EqualTo(new MediaTime(5)));
    }

    // A seconds value becomes a time as a TimeSpan string does: on the frame grid of the project that is read.
    [Test]
    public void A_seconds_value_snaps_to_the_frame_grid_as_a_TimeSpan_string_does()
    {
        var rate = new Rational(30000, 1001);
        MediaTime frame = MediaTime.FromFrames(37, rate);
        double seconds = frame.ToSeconds();
        string timeSpan = JsonSerializer.Serialize(
            TimeSpan.FromTicks(frame.ToTicks(MidpointRounding.ToNegativeInfinity))
        );

        using (MediaTimeJsonConverter.ReadOnFrameGrid(rate))
        using (MediaTimeJsonConverter.ReadNumbersAsSeconds())
        {
            MediaTime fromTimeSpan = JsonSerializer.Deserialize<MediaTime>(timeSpan);
            Assert.Multiple(() =>
            {
                Assert.That(fromTimeSpan, Is.EqualTo(frame));
                Assert.That(
                    JsonSerializer.Deserialize<MediaTime>(
                        JsonSerializer.Serialize(seconds, JsonHelper.SerializerOptions)
                    ),
                    Is.EqualTo(frame)
                );
                Assert.That(
                    JsonSerializer.Deserialize<MediaTime>(
                        JsonSerializer.Serialize(seconds.ToString("R", CultureInfo.InvariantCulture))
                    ),
                    Is.EqualTo(frame)
                );
            });
        }
    }

    // A start and a length read as text keep their ends where the strings put them, whichever form each is in.
    [TestCase("2", "1")]
    [TestCase("00:00:02", "1")]
    [TestCase("2", "00:00:01")]
    [TestCase("00:00:02", "00:00:01")]
    public void An_Element_reads_a_start_and_a_length_in_either_form(string start, string length)
    {
        var json = new JsonObject
        {
            ["$type"] = "[Beutl.ProjectSystem]:Element",
            [nameof(Element.Start)] = start,
            [nameof(Element.Length)] = length,
        };

        Element element;
        using (MediaTimeJsonConverter.ReadNumbersAsSeconds())
        {
            element = (Element)CoreSerializer.DeserializeFromJsonObject(json, typeof(Element));
        }

        Assert.Multiple(() =>
        {
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        });
    }

    // Half a frame at 30 fps twice is one frame: the end lands on frame 1 whether the start and the length are written as
    // numbers, as texts or one of each, as their summed ticks are less than two ticks from it.
    [TestCase(true, true)]
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public void An_Element_ends_on_the_same_frame_whether_its_times_are_numbers_or_texts(
        bool startIsNumber,
        bool lengthIsNumber
    )
    {
        const double halfFrame = 0.0166667;
        var json = new JsonObject
        {
            ["$type"] = "[Beutl.ProjectSystem]:Element",
            [nameof(Element.Start)] = startIsNumber ? halfFrame : halfFrame.ToString("R", CultureInfo.InvariantCulture),
            [nameof(Element.Length)] = lengthIsNumber
                ? halfFrame
                : halfFrame.ToString("R", CultureInfo.InvariantCulture),
        };

        var rate = new Rational(30, 1);
        Element element;
        using (MediaTimeJsonConverter.ReadOnFrameGrid(rate))
        using (MediaTimeJsonConverter.ReadNumbersAsSeconds())
        {
            element = (Element)CoreSerializer.DeserializeFromJsonObject(json, typeof(Element));
        }

        Assert.That(element.Start.Value + element.Length.Value, Is.EqualTo(MediaTime.FromFrames(1, rate)));
    }

    // A file holds flicks, and reads as flicks wherever it is read from, also inside the scope of an agent's document.
    [Test]
    public void A_project_file_read_inside_the_scope_still_holds_flicks()
    {
        using var harness = new SceneHistoryHarness("beutl_agent_times_files");
        Scene scene = BuildScene(harness);
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        string[] expected = Describe(scene);

        Scene restored;
        using (MediaTimeJsonConverter.ReadNumbersAsSeconds())
        {
            restored = CoreSerializer.RestoreFromUri<Scene>(scene.Uri!);
        }

        Assert.Multiple(() =>
        {
            Assert.That(Describe(restored), Is.EqualTo(expected));
            Assert.That(restored.Children, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public void An_element_file_read_on_its_own_inside_the_scope_still_holds_flicks()
    {
        using var harness = new SceneHistoryHarness("beutl_agent_times_element");
        Scene scene = BuildScene(harness);
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        Element source = scene.Children[0];

        Element restored;
        using (MediaTimeJsonConverter.ReadNumbersAsSeconds())
        {
            restored = CoreSerializer.RestoreFromUri<Element>(source.Uri!);
        }

        Assert.Multiple(() =>
        {
            Assert.That(restored.Start.Value, Is.EqualTo(source.Start.Value));
            Assert.That(restored.Length.Value, Is.EqualTo(source.Length.Value));
            Assert.That(
                ((RectShape)restored.Objects.Single()).Width.GetKeyFrameAnimation()!.KeyFrames.Single().KeyTime.Value,
                Is.EqualTo(KeyTimeOf(source))
            );
        });
    }

    // The file is also read in place, as a reload from disk reads the open copy's own files.
    [Test]
    public void Populating_from_a_file_inside_the_scope_still_holds_flicks()
    {
        using var harness = new SceneHistoryHarness("beutl_agent_times_populate");
        Scene scene = BuildScene(harness);
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        Element source = scene.Children[0];

        var target = new Element();
        using (MediaTimeJsonConverter.ReadNumbersAsSeconds())
        {
            CoreSerializer.PopulateFromUri(target, source.Uri!);
        }

        Assert.Multiple(() =>
        {
            Assert.That(target.Start.Value, Is.EqualTo(source.Start.Value));
            Assert.That(target.Length.Value, Is.EqualTo(source.Length.Value));
        });
    }

    // The same JSON that a file holds reads as seconds when it is an agent's document, so the scope, and not the shape of
    // the JSON, tells them apart.
    [Test]
    public void The_same_element_JSON_reads_as_flicks_in_a_file_and_as_seconds_in_an_agent_document()
    {
        var json = new JsonObject
        {
            ["$type"] = "[Beutl.ProjectSystem]:Element",
            [nameof(Element.Start)] = 2,
            [nameof(Element.Length)] = 1,
        };

        var asFile = (Element)CoreSerializer.DeserializeFromJsonObject((JsonObject)json.DeepClone(), typeof(Element));
        Element asDocument;
        using (MediaTimeJsonConverter.ReadNumbersAsSeconds())
        {
            asDocument = (Element)
                CoreSerializer.DeserializeFromJsonObject((JsonObject)json.DeepClone(), typeof(Element));
        }

        Assert.Multiple(() =>
        {
            Assert.That(asFile.Start.Value, Is.EqualTo(new MediaTime(2)));
            Assert.That(asFile.Length.Value, Is.EqualTo(new MediaTime(1)));
            Assert.That(asDocument.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(asDocument.Length.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        });
    }

    // Times off every tick and frame, so that reading flicks as seconds could not pass for the right answer.
    private static Scene BuildScene(SceneHistoryHarness harness)
    {
        Scene scene = harness.Scene;
        scene.Start.Value = new MediaTime(1_234_567);
        scene.Duration.Value = new MediaTime(3_000_000_007);
        MediaTime[] starts = [new(705_600_007), new(1_411_200_013)];
        MediaTime[] keys = [new(987_654_321), new(123_456_789)];
        for (int i = 0; i < starts.Length; i++)
        {
            Element element = harness.AddElement(starts[i], new MediaTime(1_411_200_000 + 29 + i), i);
            var animation = new KeyFrameAnimation<float>();
            animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = keys[i] }, Value = { Value = 1 } });
            var shape = new RectShape();
            shape.Width.SetKeyFrameAnimation(animation);
            element.AddObject(shape);
        }

        scene.Markers.Add(new SceneMarker { Time = { Value = new MediaTime(555_555_555) } });
        return scene;
    }

    private static MediaTime KeyTimeOf(Element element) =>
        ((RectShape)element.Objects.Single()).Width.GetKeyFrameAnimation()!.KeyFrames.Single().KeyTime.Value;

    private static string[] Describe(Scene scene) =>
        [
            $"scene {scene.Start.Value.Flicks} + {scene.Duration.Value.Flicks}, marker {scene.Markers.Single().Time.Value.Flicks}",
            .. scene
                .Children.OrderBy(element => element.ZIndex.Value)
                .Select(element =>
                    $"{element.Start.Value.Flicks} + {element.Length.Value.Flicks}, key {KeyTimeOf(element).Flicks}"
                ),
        ];
}
