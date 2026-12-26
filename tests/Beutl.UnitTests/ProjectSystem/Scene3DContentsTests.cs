using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Primitives;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.UnitTests.ProjectSystem;

[TestFixture]
public class Scene3DContentsTests
{
    [Test]
    public void PortalTakesLightsAndObjectsInLayerOrder()
    {
        var scene = new Scene();
        var scene3D = new Scene3D();
        Element receiver = AddReceiver(scene, layer: 0, scene3D, portalCount: 5);
        Element firstLight = AddElement(scene, layer: 1, new DirectionalLight3D());
        Element firstObject = AddElement(scene, layer: 2, new Cube3D());
        Element secondObject = AddElement(scene, layer: 3, new Sphere3D());
        Element secondLight = AddElement(scene, layer: 4, new PointLight3D());
        Element thirdObject = AddElement(scene, layer: 5, new Cylinder3D());

        Scene3DContent content = AssertMatchesComposer(scene, MediaTime.Zero);
        Assert.Multiple(() =>
        {
            Assert.That(content.Element, Is.SameAs(receiver));
            Assert.That(
                content.Lights.Select(item => item.Object),
                Is.EqualTo(new EngineObject[] { firstLight.Objects.Single(), secondLight.Objects.Single() })
            );
            Assert.That(
                content.Lights.Select(item => item.Element),
                Is.EqualTo(new Element[] { firstLight, secondLight })
            );
            Assert.That(
                content.Objects.Select(item => item.Object),
                Is.EqualTo(
                    new EngineObject[]
                    {
                        firstObject.Objects.Single(),
                        secondObject.Objects.Single(),
                        thirdObject.Objects.Single(),
                    }
                )
            );
            Assert.That(
                content.Objects.Select(item => item.Element),
                Is.EqualTo(new[] { firstObject, secondObject, thirdObject })
            );
        });
    }

    [Test]
    public void PortalSpanIgnoresTwoDimensionalElements()
    {
        var scene = new Scene();
        var scene3D = new Scene3D();
        AddReceiver(scene, layer: 0, scene3D, portalCount: 3);
        Element cubeElement = AddElement(scene, layer: 1, new Cube3D());
        AddElement(scene, layer: 2, new RectShape());
        Element lightElement = AddElement(scene, layer: 3, new DirectionalLight3D());

        Scene3DContent content = AssertMatchesComposer(scene, MediaTime.Zero);
        Assert.Multiple(() =>
        {
            Assert.That(
                content.Objects.Select(item => item.Object),
                Is.EqualTo(new EngineObject[] { cubeElement.Objects.Single() })
            );
            Assert.That(
                content.Lights.Select(item => item.Object),
                Is.EqualTo(new EngineObject[] { lightElement.Objects.Single() })
            );
        });
    }

    [Test]
    public void NestedPortalInsideExtrusionConsumesItsInput()
    {
        var scene = new Scene();
        var scene3D = new Scene3D();
        AddReceiver(scene, layer: 0, scene3D, portalCount: 1);

        var extrusion = new Extrusion3D();
        var extrusionPortal = new PortalObject { Count = { Value = 1 } };
        Element extrusionElement = AddElement(scene, layer: 1, extrusionPortal, extrusion);
        Element textElement = AddElement(scene, layer: 2, new RectShape(), new Cube3D());

        Scene3DContent content = AssertMatchesComposer(scene, MediaTime.Zero);
        Assert.Multiple(() =>
        {
            Assert.That(content.Objects.Select(item => item.Object), Does.Contain(extrusion));
            Assert.That(
                content.Objects.Single(item => ReferenceEquals(item.Object, extrusion)).Element,
                Is.SameAs(extrusionElement)
            );
            Assert.That(
                content.Objects.Single(item => ReferenceEquals(item.Object, textElement.Objects[1])).Element,
                Is.SameAs(textElement)
            );
            Assert.That(content.Objects, Has.Count.EqualTo(2));
            Assert.That(content.Objects.Count(item => ReferenceEquals(item.Object, textElement.Objects[0])), Is.Zero);
        });
    }

    [Test]
    public void PortalClearEmptiesEarlierInputs()
    {
        var scene = new Scene();
        var scene3D = new Scene3D();
        var portal = new PortalObject { Count = { Value = 1 }, Clear = { Value = true } };
        AddElement(scene, layer: 0, new Cube3D(), portal, scene3D);
        Element lightElement = AddElement(scene, layer: 1, new PointLight3D());

        Scene3DContent content = AssertMatchesComposer(scene, MediaTime.Zero);
        Assert.Multiple(() =>
        {
            Assert.That(content.Objects, Is.Empty);
            Assert.That(
                content.Lights.Select(item => item.Object),
                Is.EqualTo(new EngineObject[] { lightElement.Objects.Single() })
            );
        });
    }

    [Test]
    public void DisabledPortalIsIgnored()
    {
        var scene = new Scene();
        var scene3D = new Scene3D();
        var portal = new PortalObject { Count = { Value = 1 }, IsEnabled = { Value = false } };
        AddElement(scene, layer: 0, portal, scene3D);
        AddElement(scene, layer: 1, new Cube3D(), new DirectionalLight3D());

        Scene3DContent content = AssertMatchesComposer(scene, MediaTime.Zero);
        Assert.Multiple(() =>
        {
            Assert.That(content.Objects, Is.Empty);
            Assert.That(content.Lights, Is.Empty);
        });
    }

    [Test]
    public void ElementsOutsideTheTimeAreIgnored()
    {
        var scene = new Scene();
        var scene3D = new Scene3D();
        AddReceiver(scene, layer: 0, scene3D, portalCount: 2);
        AddElement(scene, layer: 1, new Cube3D(), start: 10, duration: 1);
        Element active = AddElement(scene, layer: 2, new Sphere3D(), start: 0, duration: 1);

        Scene3DContent early = AssertMatchesComposer(scene, MediaTime.Zero);
        Assert.That(
            early.Objects.Select(item => item.Object),
            Is.EqualTo(new EngineObject[] { active.Objects.Single() })
        );
        Assert.That(Scene3DContents.Resolve(scene, MediaTime.FromSeconds(10.5)), Is.Empty);
        AssertMatchesComposer(scene, MediaTime.FromSeconds(0.5));
    }

    [Test]
    public void NestedSceneItemsComeAfterFlowItemsWithoutAnElement()
    {
        var scene = new Scene();
        var scene3D = new Scene3D();
        var nestedObject = new Group3D();
        nestedObject.Children.Add(new Cube3D());
        var nestedLight = new SpotLight3D();
        scene3D.Objects.Add(nestedObject);
        scene3D.Lights.Add(nestedLight);
        AddReceiver(scene, layer: 0, scene3D, portalCount: 1);
        Element flowObject = AddElement(scene, layer: 1, new Cube3D(), new PointLight3D());

        Scene3DContent content = AssertMatchesComposer(scene, MediaTime.Zero);
        Assert.Multiple(() =>
        {
            Assert.That(
                content.Lights.Select(item => item.Object),
                Is.EqualTo(new EngineObject[] { flowObject.Objects[1], nestedLight })
            );
            Assert.That(
                content.Objects.Select(item => item.Object),
                Is.EqualTo(new EngineObject[] { flowObject.Objects[0], nestedObject })
            );
            Assert.That(content.Lights.Last().Element, Is.Null);
            Assert.That(content.Objects.Last().Element, Is.Null);
        });
    }

    [Test]
    public void TwoScenesAreReturnedInLayerOrder()
    {
        var scene = new Scene();
        var first = new Scene3D();
        var second = new Scene3D();
        var firstPortal = new PortalObject { Count = { Value = 1 } };
        var secondPortal = new PortalObject { Count = { Value = 1 } };
        Element firstElement = AddElement(scene, layer: 0, firstPortal, first);
        Element firstInput = AddElement(scene, layer: 1, new Cube3D());
        Element secondElement = AddElement(scene, layer: 2, secondPortal, second);
        Element secondInput = AddElement(scene, layer: 3, new PointLight3D());

        using var compositor = new SceneCompositor(scene, SceneRenderServices.Empty);
        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.Zero);
        Scene3D.Resource[] resources = frame.Objects.OfType<Scene3D.Resource>().ToArray();
        IReadOnlyList<Scene3DContent> contents = Scene3DContents.Resolve(scene, MediaTime.Zero);

        Assert.Multiple(() =>
        {
            Assert.That(contents, Has.Count.EqualTo(2));
            Assert.That(resources, Has.Length.EqualTo(2));
            Assert.That(contents[0].Scene, Is.SameAs(first));
            Assert.That(contents[0].Element, Is.SameAs(firstElement));
            Assert.That(
                contents[0].Objects.Select(item => item.Object),
                Is.EqualTo(new EngineObject[] { firstInput.Objects.Single() })
            );
            Assert.That(contents[1].Scene, Is.SameAs(second));
            Assert.That(contents[1].Element, Is.SameAs(secondElement));
            Assert.That(
                contents[1].Lights.Select(item => item.Object),
                Is.EqualTo(new EngineObject[] { secondInput.Objects.Single() })
            );
            Assert.That(
                resources.Select(resource => resource.GetOriginal()),
                Is.EqualTo(new Scene3D[] { first, second })
            );
        });
    }

    [Test]
    public void DisabledObjectStaysInTheResultAsHiddenAtItsOldPlace()
    {
        var scene = new Scene();
        var scene3D = new Scene3D();
        AddReceiver(scene, layer: 0, scene3D, portalCount: 3);
        Element first = AddElement(scene, layer: 1, new Cube3D());
        Cube3D hidden = new();
        hidden.IsEnabled.Value = false;
        Element middle = AddElement(scene, layer: 2, hidden);
        Element last = AddElement(scene, layer: 3, new Sphere3D());

        using var compositor = new SceneCompositor(scene, SceneRenderServices.Empty);
        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.Zero);
        Scene3D.Resource resource = frame.Objects.OfType<Scene3D.Resource>().Single();
        EngineObject?[] composed = resource.Objects.Select(item => item.GetOriginal()).ToArray();
        Scene3DContent content = Scene3DContents.Resolve(scene, MediaTime.Zero).Single();

        Assert.Multiple(() =>
        {
            Assert.That(composed, Is.EqualTo(new EngineObject[] { first.Objects.Single(), last.Objects.Single() }));
            Assert.That(
                content.Objects.Select(item => item.Object),
                Is.EqualTo(new EngineObject[] { first.Objects.Single(), hidden, last.Objects.Single() })
            );
            Assert.That(content.Objects.Select(item => item.IsHidden), Is.EqualTo(new[] { false, true, false }));
            Assert.That(
                content.Objects.Select(item => item.Element),
                Is.EqualTo(new Element[] { first, middle, last })
            );
        });
    }

    [Test]
    public void DisabledLightAndNestedItemAreKeptHidden()
    {
        var scene = new Scene();
        var scene3D = new Scene3D();
        var nestedLight = new DirectionalLight3D { IsEnabled = { Value = false } };
        scene3D.Lights.Add(nestedLight);
        AddReceiver(scene, layer: 0, scene3D, portalCount: 1);
        var hiddenLight = new PointLight3D { IsEnabled = { Value = false } };
        AddElement(scene, layer: 1, hiddenLight);

        Scene3DContent content = Scene3DContents.Resolve(scene, MediaTime.Zero).Single();
        Assert.Multiple(() =>
        {
            Assert.That(
                content.Lights.Select(item => item.Object),
                Is.EqualTo(new EngineObject[] { hiddenLight, nestedLight })
            );
            Assert.That(content.Lights.Select(item => item.IsHidden), Is.EqualTo(new[] { true, true }));
        });

        using var compositor = new SceneCompositor(scene, SceneRenderServices.Empty);
        Scene3D.Resource resource = compositor
            .EvaluateGraphics(MediaTime.Zero)
            .Objects.OfType<Scene3D.Resource>()
            .Single();
        Assert.That(resource.Lights.Where(item => item.IsEnabled), Is.Empty);
    }

    [Test]
    public void AClearingPortalInAnInputKeepsWhatTheReceiverAlreadyHas()
    {
        var scene = new Scene();
        var own = new Cube3D();
        AddElement(scene, layer: 0, own, new PortalObject { Count = { Value = 1 } }, new Scene3D());
        var input = new Sphere3D();
        AddElement(scene, layer: 1, new PortalObject { Clear = { Value = true } }, input);

        Scene3DContent content = AssertMatchesComposer(scene, MediaTime.Zero);
        Assert.That(content.Objects.Select(item => item.Object), Is.EqualTo(new EngineObject[] { own, input }));
    }

    [Test]
    public void ASceneInAnInputDoesNotTakeTheInputsBeforeIt()
    {
        var scene = new Scene();
        var outer = new Scene3D();
        AddReceiver(scene, layer: 0, outer, portalCount: 2);
        var cube = new Cube3D();
        AddElement(scene, layer: 1, cube);
        var inner = new Scene3D();
        AddElement(scene, layer: 2, inner);

        using var compositor = new SceneCompositor(scene, SceneRenderServices.Empty);
        Scene3D.Resource resource = compositor
            .EvaluateGraphics(MediaTime.Zero)
            .Objects.OfType<Scene3D.Resource>()
            .Single(item => ReferenceEquals(item.GetOriginal(), outer));
        IReadOnlyList<Scene3DContent> contents = Scene3DContents.Resolve(scene, MediaTime.Zero);
        Assert.Multiple(() =>
        {
            Assert.That(Originals(resource.Objects), Is.EqualTo(new EngineObject[] { cube }));
            Assert.That(
                contents.Single(item => item.Scene == outer).Objects.Select(item => item.Object),
                Is.EqualTo(new EngineObject[] { cube })
            );
            Assert.That(contents.Single(item => item.Scene == inner).Objects, Is.Empty);
        });
    }

    [Test]
    public void DisabledSceneLeavesItsInputsToAnEnabledOne()
    {
        var scene = new Scene();
        var disabled = new Scene3D { IsEnabled = { Value = false } };
        var nested = new Sphere3D();
        disabled.Objects.Add(nested);
        var enabled = new Scene3D();
        AddElement(scene, layer: 0, new PortalObject { Count = { Value = 1 } }, disabled, enabled);
        var cube = new Cube3D();
        AddElement(scene, layer: 1, cube);

        using var compositor = new SceneCompositor(scene, SceneRenderServices.Empty);
        Scene3D.Resource resource = compositor
            .EvaluateGraphics(MediaTime.Zero)
            .Objects.OfType<Scene3D.Resource>()
            .Single();
        IReadOnlyList<Scene3DContent> contents = Scene3DContents.Resolve(scene, MediaTime.Zero);
        Assert.Multiple(() =>
        {
            Assert.That(resource.GetOriginal(), Is.SameAs(enabled));
            Assert.That(Originals(resource.Objects), Is.EqualTo(new EngineObject[] { cube }));
            Assert.That(contents.Select(content => content.Scene), Is.EqualTo(new[] { disabled, enabled }));
            Assert.That(contents[0].Objects.Select(item => item.Object), Is.EqualTo(new EngineObject[] { nested }));
            Assert.That(contents[1].Objects.Select(item => item.Object), Is.EqualTo(new EngineObject[] { cube }));
        });
    }

    [Test]
    public void DisabledSceneAloneKeepsItsInputs()
    {
        var scene = new Scene();
        var scene3D = new Scene3D { IsEnabled = { Value = false } };
        AddReceiver(scene, layer: 0, scene3D, portalCount: 1);
        var cube = new Cube3D();
        AddElement(scene, layer: 1, cube);

        Scene3DContent content = Scene3DContents.Resolve(scene, MediaTime.Zero).Single();
        Assert.Multiple(() =>
        {
            Assert.That(content.IsHidden, Is.True);
            Assert.That(content.Objects.Select(item => item.Object), Is.EqualTo(new EngineObject[] { cube }));
        });
    }

    private static Scene3DContent AssertMatchesComposer(Scene scene, MediaTime time)
    {
        using var compositor = new SceneCompositor(scene, SceneRenderServices.Empty);
        CompositionFrame frame = compositor.EvaluateGraphics(time);
        Scene3D.Resource[] resources = frame.Objects.OfType<Scene3D.Resource>().ToArray();
        IReadOnlyList<Scene3DContent> contents = Scene3DContents.Resolve(scene, time);
        Assert.That(contents, Has.Count.EqualTo(resources.Length), "The resolver found a different number of scenes.");
        for (int i = 0; i < resources.Length; i++)
        {
            Scene3D.Resource resource = resources[i];
            Scene3DContent content = contents[i];
            Assert.Multiple(() =>
            {
                Assert.That(content.Scene, Is.SameAs(resource.GetOriginal() as Scene3D));
                Assert.That(
                    Visible(content.Lights),
                    Is.EqualTo(Originals(resource.Lights)),
                    "The visible lights differ from the composed lights."
                );
                Assert.That(
                    Visible(content.Objects),
                    Is.EqualTo(Originals(resource.Objects)),
                    "The visible objects differ from the composed objects."
                );
            });
        }

        return contents.Single();
    }

    private static EngineObject[] Visible(IReadOnlyList<Scene3DContentItem> items) =>
        items.Where(item => !item.IsHidden).Select(item => item.Object).ToArray();

    private static EngineObject[] Originals(IEnumerable<EngineObject.Resource> resources) =>
        resources
            .Where(resource => resource.IsEnabled)
            .Select(resource => resource.GetOriginal())
            .OfType<EngineObject>()
            .ToArray();

    private static Element AddReceiver(Scene scene, int layer, Scene3D scene3D, int portalCount) =>
        AddElement(scene, layer, new PortalObject { Count = { Value = portalCount } }, scene3D);

    private static Element AddElement(Scene scene, int layer, params EngineObject[] objects) =>
        AddElement(scene, layer, objects, start: 0, duration: 10);

    private static Element AddElement(Scene scene, int layer, EngineObject obj, double start, double duration) =>
        AddElement(scene, layer, [obj], start, duration);

    private static Element AddElement(Scene scene, int layer, EngineObject[] objects, double start, double duration)
    {
        var element = new Element
        {
            ZIndex = { Value = layer },
            Start = { Value = MediaTime.FromSeconds(start) },
            Length = { Value = MediaTime.FromSeconds(duration) },
        };
        foreach (EngineObject obj in objects)
            element.Objects.Add(obj);
        scene.Children.Add(element);
        return element;
    }
}
