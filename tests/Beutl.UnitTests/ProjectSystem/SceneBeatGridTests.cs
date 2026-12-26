using System.Text.Json.Nodes;
using Beutl.Composition;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.UnitTests.ProjectSystem;

[TestFixture]
public class SceneBeatGridTests
{
    [Test]
    public void TheBeatGrid_SurvivesASaveAndALoad()
    {
        var scene = new Scene();
        scene.Bpm.Value = 138.46;
        scene.BeatSubdivisions.Value = 2;
        scene.BeatOffset.Value = MediaTime.FromSeconds(0.5);

        var loaded = (Scene)CoreSerializer.DeserializeFromJsonObject(Serialize(scene), typeof(Scene));

        Assert.Multiple(() =>
        {
            Assert.That(loaded.Bpm.Value, Is.EqualTo(138.46));
            Assert.That(loaded.BeatSubdivisions.Value, Is.EqualTo(2));
            Assert.That(loaded.BeatOffset.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)));
            Assert.That(loaded.HasSavedBeatGrid, Is.True);
        });
    }

    [Test]
    public void ASceneFileWithoutABeatGrid_GetsTheDefaults_AndSaysItHadNone()
    {
        JsonObject json = Serialize(new Scene());
        json.Remove(nameof(Scene.Bpm));
        json.Remove(nameof(Scene.BeatSubdivisions));
        json.Remove(nameof(Scene.BeatOffset));

        var loaded = (Scene)CoreSerializer.DeserializeFromJsonObject(json, typeof(Scene));

        Assert.Multiple(() =>
        {
            Assert.That(loaded.HasSavedBeatGrid, Is.False);
            Assert.That(loaded.Bpm.Value, Is.EqualTo(120));
            Assert.That(loaded.BeatSubdivisions.Value, Is.EqualTo(4));
            Assert.That(loaded.BeatOffset.Value, Is.EqualTo(MediaTime.Zero));
        });
    }

    // An agent's file session saves scenes without reading an older view state's grid, so a file that holds only the
    // defaults leaves that grid to move into the scene when the editor opens it.
    [Test]
    public void ASceneFileWithOnlyTheDefaultGrid_SaysItHadNone()
    {
        var loaded = (Scene)CoreSerializer.DeserializeFromJsonObject(Serialize(new Scene()), typeof(Scene));

        Assert.That(loaded.HasSavedBeatGrid, Is.False);
    }

    [TestCase(0.0, 1.0)]
    [TestCase(5000.0, 999.0)]
    [TestCase(double.NaN, 120.0)]
    [TestCase(96.5, 96.5)]
    public void Bpm_StaysInTheFlyoutsRange(double value, double expected)
    {
        var scene = new Scene();
        scene.Bpm.Value = value;

        Assert.That(scene.Bpm.Value, Is.EqualTo(expected));
    }

    [TestCase(0, 1)]
    [TestCase(12, 8)]
    [TestCase(3, 3)]
    public void BeatSubdivisions_StayBetweenOneAndEight(int value, int expected)
    {
        var scene = new Scene();
        scene.BeatSubdivisions.Value = value;

        Assert.That(scene.BeatSubdivisions.Value, Is.EqualTo(expected));
    }

    [Test]
    public void BeatOffset_IsNeverNegative()
    {
        var scene = new Scene();
        scene.BeatOffset.Value = MediaTime.FromSeconds(-1);

        Assert.That(scene.BeatOffset.Value, Is.EqualTo(MediaTime.Zero));
    }

    // 120 BPM from 0.5 s puts beat 4 at 2.5 s, 1.5 s into an element that starts at 1 s.
    [TestCase("Beat(4) * 10", 15f)]
    [TestCase("Beat(2.5) * 10", 7.5f)]
    [TestCase("(Time - Beat(1)) * 10", 0f)]
    public void Beat_CountsBeatsFromTheOffset_OnTheClockOfTime(string expression, float expected)
    {
        (Scene scene, _) = CreateScene(expression);
        using var compositor = new SceneCompositor(scene, TestFonts.RenderServices);

        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.FromSeconds(1));

        Assert.That(((RectShape.Resource)frame.Objects[0]).Opacity, Is.EqualTo(expected).Within(1e-4));
    }

    [Test]
    public void Beat_FollowsANewTempoAndOffset()
    {
        (Scene scene, _) = CreateScene("Beat(4) * 10");
        using var compositor = new SceneCompositor(scene, TestFonts.RenderServices);
        compositor.EvaluateGraphics(MediaTime.FromSeconds(1));

        // 60 BPM from 1 s puts beat 4 at 5 s, 4 s into the element.
        scene.Bpm.Value = 60;
        scene.BeatOffset.Value = MediaTime.FromSeconds(1);
        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.FromSeconds(1));

        Assert.That(((RectShape.Resource)frame.Objects[0]).Opacity, Is.EqualTo(40).Within(1e-4));
    }

    [Test]
    public void Beat_OutsideAScene_Throws()
    {
        var globals = new ExpressionGlobals(Engine.Expressions.TestHelper.CreateExpressionContext(MediaTime.Zero));

        Assert.That(() => globals.Beat(1), Throws.TypeOf<ExpressionException>());
    }

    [Test]
    public void Scene_RaisesEditedForANewTempoOrOffset_OnlyOnceAnExpressionHasReadTheGrid()
    {
        var scene = new Scene();
        int edits = 0;
        scene.Edited += (_, _) => edits++;

        scene.Bpm.Value = 90;
        Assert.That(edits, Is.Zero);

        Assert.That(((IBeatGridSource)scene).TryGetBeatTime(2, out MediaTime time), Is.True);
        Assert.That(time, Is.EqualTo(MediaTime.FromSeconds(60.0 / 90 * 2)));
        Assert.That(scene.TimingAffectsRender, Is.True);

        scene.Bpm.Value = 100;
        scene.BeatOffset.Value = MediaTime.FromSeconds(1);
        // The subdivisions only change the lines the timeline draws.
        scene.BeatSubdivisions.Value = 2;

        Assert.That(edits, Is.EqualTo(2));
        Assert.That(((IBeatGridSource)scene).TryGetBeatTime(2, out time), Is.True);
        Assert.That(time, Is.EqualTo(MediaTime.FromSeconds(1 + 60.0 / 100 * 2)));
    }

    private static JsonObject Serialize(Scene scene) =>
        CoreSerializer.SerializeToJsonObject(
            scene,
            new CoreSerializerOptions { Mode = CoreSerializationMode.EmbedReferencedObjects }
        );

    private static (Scene Scene, RectShape Shape) CreateScene(string opacityExpression)
    {
        var scene = new Scene { Duration = { Value = MediaTime.FromSeconds(6) } };
        scene.Bpm.Value = 120;
        scene.BeatOffset.Value = MediaTime.FromSeconds(0.5);
        var shape = new RectShape();
        shape.Opacity.Expression = new StringExpression<float>(opacityExpression);
        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(1) },
            Length = { Value = MediaTime.FromSeconds(5) },
        };
        element.Objects.Add(shape);
        scene.Children.Add(element);
        return (scene, shape);
    }
}
