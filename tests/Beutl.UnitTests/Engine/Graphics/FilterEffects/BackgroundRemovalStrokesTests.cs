using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Media.Mattes;
using Beutl.Serialization;

namespace Beutl.UnitTests.Engine.Graphics.FilterEffects;

[TestFixture]
public sealed class BackgroundRemovalStrokesTests
{
    [Test]
    public void A_project_has_the_strokes_as_they_were_painted_and_none_without_any()
    {
        var effect = new BackgroundRemoval();
        JsonObject empty = CoreSerializer.SerializeToJsonObject(effect);
        effect.Strokes.Value = new BackgroundRemovalStrokes(
        [
            new BackgroundRemovalStroke(12, true, 0.0123456f, 0.021f, 25, [new Point(0.1234567f, 0.5f), new Point(0.2f, 1.01f)]),
            new BackgroundRemovalStroke(0, false, 0.01f, 0.02f, BackgroundRemovalStroke.WholeVideo, [new Point(0.5f, 0.5f)]),
        ]);

        JsonObject json = CoreSerializer.SerializeToJsonObject(effect);
        var read = (BackgroundRemoval)CoreSerializer.DeserializeFromJsonObject(json, typeof(BackgroundRemoval));

        Assert.Multiple(() =>
        {
            Assert.That(empty.ToJsonString(), Does.Not.Contain(nameof(BackgroundRemoval.Strokes)));
            Assert.That(read.Strokes.Value, Is.EqualTo(effect.Strokes.Value));
            Assert.That(read.Strokes.Value.GetHashCode(), Is.EqualTo(effect.Strokes.Value.GetHashCode()));
        });
    }

    [TestCase("""{"Frame":-1,"Keeps":true,"RadiusX":0.1,"RadiusY":0.1,"Reach":0,"Points":[0.5,0.5]}""")]
    [TestCase("""{"Frame":1,"Keeps":true,"RadiusX":0,"RadiusY":0.1,"Reach":0,"Points":[0.5,0.5]}""")]
    [TestCase("""{"Frame":1,"Keeps":true,"RadiusX":0.1,"RadiusY":0.1,"Reach":0,"Points":[0.5]}""")]
    [TestCase("""{"Frame":1,"Keeps":true,"RadiusX":0.1,"RadiusY":0.1,"Reach":0,"Points":[]}""")]
    [TestCase("""{"Frame":1,"Keeps":true,"RadiusX":0.1,"RadiusY":0.1,"Reach":-5,"Points":[0.5,0.5]}""")]
    [TestCase("""{"Frame":1,"Keeps":"yes","RadiusX":0.1,"RadiusY":0.1,"Points":[0.5,0.5]}""")]
    [TestCase("""{"Frame":1,"Keeps":true,"RadiusX":0.1,"RadiusY":0.1,"Points":[1e30,0.5]}""")]
    [TestCase("7")]
    public void What_is_no_stroke_is_left_out(string damaged)
    {
        const string Good = """{"Frame":1,"Keeps":true,"RadiusX":0.1,"RadiusY":0.1,"Reach":"Whole","Points":[0.5,0.5]}""";

        var strokes = JsonSerializer.Deserialize<BackgroundRemovalStrokes>($"[{damaged},{Good}]")!;

        Assert.That(strokes.Single().Reach, Is.EqualTo(BackgroundRemovalStroke.WholeVideo));
    }

    // A project can come from anyone.
    [TestCase("1", "0.5,0.5,0.6,0.5", TestName = "A_file_with_more_of_a_large_brush_than_a_hand_paints_is_read_in_part")]
    [TestCase("0.001", "0,0,1,1", TestName = "A_file_with_more_leaps_of_a_small_brush_than_a_hand_paints_is_read_in_part")]
    public void A_file_with_more_than_a_hand_paints_is_read_in_part(string radius, string pair)
    {
        string points = string.Join(',', Enumerable.Repeat(pair, BackgroundRemovalStroke.MaxPoints / 2));
        string json = $"[{string.Join(',', Enumerable.Repeat($$"""{"Frame":1,"Keeps":true,"RadiusX":{{radius}},"RadiusY":{{radius}},"Points":[{{points}}]}""", 3))}]";

        var strokes = JsonSerializer.Deserialize<BackgroundRemovalStrokes>(json)!;

        Assert.Multiple(() =>
        {
            Assert.That(strokes, Has.Count.EqualTo(1));
            Assert.That(strokes.HasRoomFor(strokes[0]), Is.False);
            Assert.That(() => strokes.Add(strokes[0]), Throws.InstanceOf<ArgumentOutOfRangeException>());
        });
    }

    [Test]
    public void Strokes_of_a_frame_and_a_kind_that_touch_are_one_place()
    {
        static BackgroundRemovalStroke Dot(int frame, bool keeps, float x) => new(frame, keeps, 0.05f, 0.05f, 0, [new Point(x, 0.5f)]);

        Assert.Multiple(() =>
        {
            Assert.That(new BackgroundRemovalStrokes([Dot(0, true, 0.3f), Dot(0, true, 0.36f), Dot(0, true, 0.7f)]).Places, Is.EqualTo(2));
            Assert.That(new BackgroundRemovalStrokes([Dot(0, true, 0.3f), Dot(0, false, 0.3f), Dot(1, true, 0.3f)]).Places, Is.EqualTo(3));
            Assert.That(BackgroundRemovalStrokes.Empty.Places, Is.Zero);
        });
    }

    [Test]
    public void The_last_of_the_strokes_that_lie_over_each_other_holds()
    {
        StrokeRaster raster = StrokeRaster.Of(
        [
            new BackgroundRemovalStroke(0, true, 0.2f, 0.2f, 0, [new Point(0.3f, 0.5f), new Point(0.7f, 0.5f)]),
            new BackgroundRemovalStroke(0, false, 0.1f, 0.1f, 0, [new Point(0.5f, 0.5f)]),
        ], 100, 100);

        Assert.Multiple(() =>
        {
            Assert.That(raster.Apply(90, (50 * 100) + 30), Is.EqualTo(255), "kept");
            Assert.That(raster.Apply(90, (50 * 100) + 50), Is.Zero, "removed after that");
            Assert.That(raster.Apply(90, (80 * 100) + 50), Is.EqualTo(90), "not painted on");
        });
    }
}
