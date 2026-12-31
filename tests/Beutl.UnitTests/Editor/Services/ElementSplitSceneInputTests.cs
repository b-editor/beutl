using Beutl.Composition;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

// A placement can give an input of its scene a video of its own, which plays on the clock of the placement. A cut continues it (#6750).
[TestFixture]
public sealed class ElementSplitSceneInputTests
{
    private SceneHistoryHarness _harness = null!;
    private Scene _inner = null!;

    [SetUp]
    public void SetUp()
    {
        _harness = new SceneHistoryHarness("beutl_split_input", start: MediaTime.Zero, duration: Seconds(60));
        _inner = new Scene(100, 100, "inner")
        {
            Uri = new Uri(Path.Combine(_harness.BasePath, "inner.scene")),
            Duration = { Value = Seconds(20) },
        };
        var project = new Project();
        new TestHierarchicalRoot().HierarchicalChildren.Add(project);
        project.Items.Add(_harness.Scene);
        project.Items.Add(_inner);
    }

    [TearDown]
    public void TearDown() => _harness.Dispose();

    private static MediaTime Seconds(double value) => MediaTime.FromSeconds(value);

    // The input is the fill of a shape, or only the video in it. The value starts at 0.5 s with the placement, and the video 1.5 s into its file.
    [TestCase("video", 100f, null)]
    [TestCase("fill", 150f, null)]
    [TestCase("video", 100f, 200f)]
    [TestCase("fill in an effect", 50f, 50f)]
    public void The_video_of_an_input_plays_on_after_the_cut(string kind, float speed, float? controllerSpeed)
    {
        SourceVideo video = TrimTestMedia.CreateVideo(30, speed, offsetSeconds: 1.5);
        Element element = Place(kind, new DrawableBrush(video));
        if (controllerSpeed is { } controlled) element.AddObject(new DrawableTimeController { Speed = { Value = controlled } });
        _harness.History.Commit("Setup");
        MediaTime[] times = [.. new[] { 0.5, 1, 1.9, 2, 2.1, 3, 4, 5 }.Select(Seconds)];
        double[] uncut = [.. times.Select(ReadPosition)];
        double rate = speed / 100 * (controllerSpeed ?? 100) / 100;
        Assert.That(uncut[3], Is.EqualTo(1.5 + (1.5 * rate)).Within(1e-6), "at the cut");

        var service = new ElementStructureService(_harness.History, new Beutl.Configuration.EditorConfig(), decoders: TestMediaHelper.CreateRegistry());
        service.Split(_harness.Scene, [element], Seconds(2));
        service.Split(_harness.Scene, [.. _harness.Scene.Children], Seconds(4));

        Assert.That(_harness.Scene.Children, Has.Count.EqualTo(3));
        Assert.That(times.Select(ReadPosition), Is.EqualTo(uncut).Within(1e-6));
        _harness.History.Undo();
        _harness.History.Undo();
        Assert.That(video.OffsetPosition.Value, Is.EqualTo(Seconds(1.5)));
        Assert.That(times.Select(ReadPosition), Is.EqualTo(uncut).Within(1e-6));
    }

    // The other edits that keep the pictures in place, or slip them, take the video along with the scene (#6777).
    [TestCase("roll", 1, 2.4, 3.4)]
    [TestCase("slide", 2, 5, 6)]
    [TestCase("slip", 1, 2.4, 3.7)]
    [TestCase("trim the start", 1, 2.4, 3.4)]
    public void The_video_of_an_input_goes_along_with_an_edit(string edit, int piece, double at, double expected)
    {
        SourceVideo video = TrimTestMedia.CreateVideo(30, offsetSeconds: 1.5);
        video.FilterEffect.Value = new Echo();
        Element element = Place("video", new DrawableBrush(video));
        _harness.History.Commit("Setup");
        Element[] pieces = SplitTwice(element);
        MediaTime offset = Input(pieces[piece]).OffsetPosition.Value;
        MediaTime history = ((Echo)Input(pieces[piece]).FilterEffect.Value!).ContinuedDuration.Value;

        Edit(edit, pieces, Seconds(0.3));

        Assert.That(ReadPosition(Seconds(at)), Is.EqualTo(expected).Within(1e-6));
        // The effect keeps what it draws from before the cut.
        Assert.That(((Echo)Input(pieces[piece]).FilterEffect.Value!).ContinuedDuration.Value,
            Is.EqualTo(edit == "slip" ? history : history + Seconds(0.3)));
        _harness.History.Undo();
        Assert.That(Input(pieces[piece]).OffsetPosition.Value, Is.EqualTo(offset));
    }

    // The placed scene limits an edit, and a shorter video for an input does not.
    [TestCase(1, 5, 5)]
    [TestCase(8, -3, 0)]
    public void The_video_of_an_input_does_not_limit_an_edit(double sceneOffset, double delta, double expected)
    {
        SourceVideo video = TrimTestMedia.CreateVideo(2);
        Element element = Place("video", new DrawableBrush(video));
        var placement = (SceneDrawable)element.Objects.Single();
        placement.OffsetPosition.Value = Seconds(sceneOffset);

        Edit("slip", [element, element], Seconds(delta));

        Assert.That(placement.OffsetPosition.Value, Is.EqualTo(Seconds(sceneOffset + delta)));
        Assert.That(video.OffsetPosition.Value, Is.EqualTo(Seconds(expected)));
    }

    private Element[] SplitTwice(Element element)
    {
        var service = new ElementStructureService(_harness.History, new Beutl.Configuration.EditorConfig(), decoders: TestMediaHelper.CreateRegistry());
        service.Split(_harness.Scene, [element], Seconds(2));
        service.Split(_harness.Scene, [.. _harness.Scene.Children], Seconds(4));
        return [.. _harness.Scene.Children.OrderBy(static piece => piece.Start.Value)];
    }

    // Edits the middle one of the pieces, or the cut before it.
    private void Edit(string edit, Element[] pieces, MediaTime delta)
    {
        var decoders = TestMediaHelper.CreateRegistry();
        var resize = new ElementResizeService(_harness.History, new Beutl.Configuration.EditorConfig(), decoders);
        Assert.That(edit switch
        {
            "roll" => resize.Roll(_harness.Scene, [new(pieces[0], pieces[1])], delta),
            "slide" => resize.Slide(_harness.Scene, [new(pieces[0], [pieces[1]], pieces[2])], delta),
            "slip" => new ElementSlipService(_harness.History, decoders).Slip(_harness.Scene, [pieces[1]], delta),
            _ => resize.TrimStart(_harness.Scene, pieces[1], delta),
        }, Is.True);
    }

    private static SourceVideo Input(Element piece)
        => (SourceVideo)((DrawableBrush)((SceneDrawable)piece.Objects.Single()).InputValues.Single().Holder.Value!).Drawable.Value!;

    // A frame is not taken from a placement for what it gives an input: the scene would go on.
    [Test]
    public void A_placement_with_a_video_for_an_input_cannot_be_frozen()
    {
        Element element = Place("fill", new DrawableBrush(TrimTestMedia.CreateVideo(30)));

        Assert.That(FreezeFrameService.CanFreeze(_harness.Scene, element, Seconds(2)), Is.False);
    }

    private Element Place(string kind, DrawableBrush brush)
    {
        string property = kind == "video" ? nameof(DrawableBrush.Drawable) : nameof(RectShape.Fill);
        EngineObject holder = kind == "video" ? new DrawableBrush(new RectShape()) : new RectShape();
        var input = new SceneInput { Name = { Value = "Given" } };
        input.PropertyNames.Add(property);
        input.Holder.Value = holder;
        _inner.Inputs.Add(input);
        var shape = new RectShape();
        if (kind == "video")
        {
            var fill = new DrawableBrush();
            fill.Drawable.Expression = new ReferenceExpression<Drawable?>(holder.Id.Value, property);
            shape.Fill.Value = fill;
        }
        else if (kind == "fill")
        {
            shape.Fill.Expression = new ReferenceExpression<Brush?>(holder.Id.Value, property);
        }
        else
        {
            var blend = new BlendEffect();
            blend.Brush.Expression = new ReferenceExpression<Brush?>(holder.Id.Value, property);
            shape.FilterEffect.Value = blend;
        }

        var element = new Element { Length = { Value = Seconds(20) }, Uri = new Uri(Path.Combine(_harness.BasePath, "inner.belm")) };
        element.AddObject(shape);
        _inner.Children.Add(element);

        var placement = new SceneDrawable();
        placement.ReferencedScene.Expression = SceneReferenceTestHelper.Create(_harness.Scene, _inner);
        var value = new SceneInputValue { InputId = { Value = input.Id.Value } };
        value.PropertyNames.Add(property);
        value.Holder.Value = kind == "video" ? brush : new RectShape { Fill = { Value = brush } };
        placement.InputValues.Add(value);
        Element placed = _harness.AddElement(Seconds(0.5), Seconds(8));
        placed.AddObject(placement);
        return placed;
    }

    // Where in its file the video is that the placement shows at that time.
    private double ReadPosition(MediaTime time)
    {
        using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
        Drawable.Resource shown = compositor.EvaluateGraphics(time).Objects.OfType<Drawable.Resource>().Single();
        if (shown is DrawableTimeController.Resource { Target: { } target }) shown = target;
        RectShape.Resource shape = ((SceneDrawable.Resource)shown).Frame!.Value.Objects.OfType<RectShape.Resource>().Single();
        Brush.Resource? brush = shape.FilterEffect is BlendEffect.Resource blend ? blend.Brush : shape.Fill;
        var video = (SourceVideo.Resource)((DrawableBrush.Resource)brush!).Drawable!;
        return (video.RequestedPosition + video.OffsetPosition).ToSeconds();
    }
}
