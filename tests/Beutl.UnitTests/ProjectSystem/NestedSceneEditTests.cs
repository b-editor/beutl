using System.Runtime.CompilerServices;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.AudioVisualizers;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.ProjectSystem;

// SceneCompositor.NestedSceneEdited tells the editor of a scene about edits of the scenes that are shown in it.
[TestFixture]
public class NestedSceneEditTests
{
    [Test]
    public void AnEditReadsLikeOneOfTheElementThatShowsTheScene()
    {
        (Scene outer, Scene inner, RectShape shape) = CreateScenes();
        AddScene(outer, inner, start: 1, length: 2);
        using var compositor = new SceneCompositor(outer, TestFonts.RenderServices);
        List<ElementEditedEventArgs> edits = Observe(compositor);

        shape.Width.Value = 10;
        Assert.That(edits, Is.Empty, "No frame can show a scene that was not evaluated.");

        compositor.EvaluateGraphics(Seconds(1));
        shape.Width.Value = 20;

        Assert.That(edits.Single().AffectedRange, Is.EqualTo(new[] { Range(1, 2) }));

        AddElement(inner, new RectShape(), start: 0, length: 1, zIndex: 1);
        Assert.That(edits, Has.Count.EqualTo(2));
    }

    [Test]
    public void AnEditCoversTheTransitionThatDrawsTheElementPastItsRange()
    {
        (Scene outer, Scene inner, RectShape shape) = CreateScenes();
        AddScene(outer, inner, start: 0, length: 2);
        Element next = AddElement(outer, new RectShape(), start: 2, length: 2);
        next.EnterTransition.Value = new CrossDissolveTransition { Duration = { Value = Seconds(1) } };
        using var compositor = new SceneCompositor(outer, TestFonts.RenderServices);
        List<ElementEditedEventArgs> edits = Observe(compositor);
        compositor.EvaluateGraphics(Seconds(2.5));

        shape.Width.Value = 20;

        Assert.That(edits.Single().AffectedRange, Does.Contain(Range(0, 2)).And.Contain(Range(2, 1)));
    }

    // The presenter's element draws the scene, whatever becomes of the element that the drawable is in.
    [Test]
    public void AnEditReadsLikeOneOfTheElementWhosePresenterShowsTheScene()
    {
        (Scene outer, Scene inner, RectShape shape) = CreateScenes();
        SceneDrawable drawable = AddScene(outer, inner, start: 0, length: 1);
        AddElement(outer, new DrawablePresenter { Target = { Value = drawable } }, start: 5, length: 2);
        using var compositor = new SceneCompositor(outer, TestFonts.RenderServices);
        List<ElementEditedEventArgs> edits = Observe(compositor);
        compositor.EvaluateGraphics(Seconds(6));

        shape.Width.Value = 20;

        Assert.That(edits.Single().AffectedRange, Is.EqualTo(new[] { Range(5, 2) }));
    }

    // The presenter draws the scene with a resource of its own, also when the element of the drawable was drawn first.
    [Test]
    public void AnEditIsReportedForEveryElementThatShowsTheScene()
    {
        (Scene outer, Scene inner, RectShape shape) = CreateScenes();
        SceneDrawable drawable = AddScene(outer, inner, start: 0, length: 1);
        AddElement(outer, new DrawablePresenter { Target = { Value = drawable } }, start: 5, length: 2);
        using var compositor = new SceneCompositor(outer, TestFonts.RenderServices);
        List<ElementEditedEventArgs> edits = Observe(compositor);
        compositor.EvaluateGraphics(MediaTime.Zero);
        compositor.EvaluateGraphics(Seconds(6));

        shape.Width.Value = 20;

        Assert.That(
            edits.Select(edit => edit.AffectedRange.Single()),
            Is.EquivalentTo(new[] { Range(0, 1), Range(5, 2) })
        );
    }

    [Test]
    public void AnEditOfASceneThatIsNoLongerReferencedIsNotReported()
    {
        (Scene outer, Scene inner, RectShape shape) = CreateScenes();
        SceneDrawable drawable = AddScene(outer, inner, start: 0, length: 1);
        (_, Scene other, RectShape otherShape) = CreateScenes();
        using var compositor = new SceneCompositor(outer, TestFonts.RenderServices);
        List<ElementEditedEventArgs> edits = Observe(compositor);
        compositor.EvaluateGraphics(MediaTime.Zero);
        drawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(outer, other);
        compositor.EvaluateGraphics(MediaTime.Zero);

        shape.Width.Value = 20;
        Assert.That(edits, Is.Empty);

        otherShape.Width.Value = 20;
        Assert.That(edits, Has.Count.EqualTo(1));
    }

    // Scenes that show each other draw each scene twice at most: outer shows inner, which shows a copy of outer, which
    // shows a copy of inner. Each copy that an edit changes reports it.
    [Test]
    public void ScenesThatShowEachOtherReportAnEditOfEachCopy()
    {
        (Scene outer, Scene inner, RectShape shape) = CreateScenes();
        AddElement(outer, CreateSceneGraph(outer, inner), start: 0, length: 1);
        AddElement(inner, CreateSceneGraph(inner, outer), start: 0, length: 1, zIndex: 1);
        var outerShape = new RectShape();
        AddElement(outer, outerShape, start: 0, length: 1, zIndex: 1);
        using var compositor = new SceneCompositor(outer, TestFonts.RenderServices);
        List<ElementEditedEventArgs> edits = Observe(compositor);
        compositor.EvaluateGraphics(MediaTime.Zero);

        shape.Width.Value = 20;
        Assert.That(edits, Has.Count.EqualTo(2));

        // Its copy is shown in the scene that its own one shows.
        outerShape.Width.Value = 20;
        Assert.That(edits, Has.Count.EqualTo(3));
    }

    [Test]
    public void ADisposedCompositorReportsNoEdits()
    {
        (Scene outer, Scene inner, RectShape shape) = CreateScenes();
        AddScene(outer, inner, start: 0, length: 1);
        var compositor = new SceneCompositor(outer, TestFonts.RenderServices);
        List<ElementEditedEventArgs> edits = Observe(compositor);
        compositor.EvaluateGraphics(MediaTime.Zero);

        compositor.Dispose();
        shape.Width.Value = 20;

        Assert.That(edits, Is.Empty);
    }

    // An audio visualizer keeps its samples while its sound's resource keeps its version. An edit of the scene that a
    // SceneSound plays changes nothing of the sound itself, so its resource moves its version with the scene (#5322).
    [Test]
    public void AVisualizerOfASceneReadsTheSceneAgainAfterAnEdit()
    {
        var inner = new Scene(64, 48, "inner");
        var sound = new CountingSound();
        AddElement(inner, sound, start: 0, length: 10);
        var outer = new Scene(64, 48, "outer");
        var visualizer = new AudioWaveformDrawable
        {
            Source =
            {
                Value = new SceneSound
                {
                    ReferencedScene = { Expression = SceneReferenceTestHelper.Create(outer, inner) },
                },
            },
        };
        AddElement(outer, visualizer, start: 0, length: 10);
        using var compositor = new SceneCompositor(outer, TestFonts.RenderServices) { DisableResourceShare = true };
        compositor.EvaluateGraphics(Seconds(1));

        CountingSound.Processed = 0;
        compositor.EvaluateGraphics(Seconds(1));
        int unchanged = CountingSound.Processed;

        sound.Gain.Value = 50;
        compositor.EvaluateGraphics(Seconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(unchanged, Is.Zero, "An unchanged scene is not read again.");
            Assert.That(CountingSound.Processed, Is.GreaterThan(0));
        });
    }

    // As when a resource is finalized: its compositor still hears the nested scene, which stays open.
    [Test]
    public void ANestedCompositorThatWasNotDisposedKeepsNeitherTheOuterOneNorItsScene()
    {
        (_, Scene inner, _) = CreateScenes();

        (WeakReference compositor, WeakReference scene) = EvaluateAndDispose(inner);
        for (int i = 0; i < 10 && (compositor.IsAlive || scene.IsAlive); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.That((compositor.IsAlive, scene.IsAlive), Is.EqualTo((false, false)));
        GC.KeepAlive(inner);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static (WeakReference Compositor, WeakReference Scene) EvaluateAndDispose(Scene nested)
        {
            var outer = new Scene(64, 48, "outer");
            AddElement(outer, new UndisposedSceneDrawable { Scene = nested }, start: 0, length: 1);
            using var compositor = new SceneCompositor(outer, TestFonts.RenderServices);
            compositor.EvaluateGraphics(MediaTime.Zero);
            return (new WeakReference(compositor), new WeakReference(outer));
        }
    }

    private static List<ElementEditedEventArgs> Observe(SceneCompositor compositor)
    {
        var edits = new List<ElementEditedEventArgs>();
        compositor.NestedSceneEdited += (_, e) => edits.Add(e);
        return edits;
    }

    // An empty scene, and another one that holds a shape.
    private static (Scene Outer, Scene Inner, RectShape Shape) CreateScenes()
    {
        var inner = new Scene(64, 48, "inner");
        var shape = new RectShape();
        AddElement(inner, shape, start: 0, length: 10);
        return (new Scene(64, 48, "outer"), inner, shape);
    }

    private static SceneDrawable AddScene(Scene scene, Scene nested, double start, double length)
    {
        var drawable = new SceneDrawable
        {
            ReferencedScene = { Expression = SceneReferenceTestHelper.Create(scene, nested) },
        };
        AddElement(scene, drawable, start, length);
        return drawable;
    }

    private static NodeGraphDrawable CreateSceneGraph(Scene scene, Scene nested)
    {
        var drawable = new NodeGraphDrawable();
        var node = new SceneNode();
        node.Object.Value.ReferencedScene.Expression = SceneReferenceTestHelper.Create(scene, nested);
        drawable.Model.Value!.Nodes.Add(node);
        return drawable;
    }

    private static Element AddElement(Scene scene, EngineObject obj, double start, double length, int zIndex = 0)
    {
        var element = new Element
        {
            Start = { Value = Seconds(start) },
            Length = { Value = Seconds(length) },
            ZIndex = { Value = zIndex },
        };
        element.AddObject(obj);
        scene.Children.Add(element);
        return element;
    }

    private static TimeRange Range(double start, double length) => new(Seconds(start), Seconds(length));

    private static MediaTime Seconds(double seconds) => MediaTime.FromSeconds(seconds);
}

// Draws nothing, and leaves the compositor of its scene as a finalizer would.
internal sealed partial class UndisposedSceneDrawable : Drawable
{
    public Scene? Scene { get; init; }

    public new partial class Resource
    {
        private SceneCompositor? _compositor;

        partial void PostReconcile(UndisposedSceneDrawable obj, CompositionContext context) =>
            SceneCompositor.Refresh(ref _compositor, obj.Scene, obj, context);

        protected override Size MeasureCore(Size availableSize) => Size.Empty;

        protected override void OnDraw(GraphicsContext2D context) { }
    }
}
