using System.Text.Json;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Composition;
using Beutl.NodeGraph.Nodes;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.ProjectSystem;

[TestFixture]
public class SceneParameterTests
{
    [Test]
    public void LinkedDefaultAndTwoPlacementOverridesAreIndependentAfterRoundTrip()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"beutl-params-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string sourceDirectory = Path.Combine(directory, "source");
            string outerDirectory = Path.Combine(directory, "outer");
            Directory.CreateDirectory(sourceDirectory);
            Directory.CreateDirectory(outerDirectory);
            var source = new Scene(300, 200, "Template") { Uri = new Uri(Path.Combine(sourceDirectory, "source.scene")) };
            var outer = new Scene(300, 200, "Placement") { Uri = new Uri(Path.Combine(outerDirectory, "outer.scene")) };
            var first = new RectShape { Width = { Value = 65 }, Height = { Value = 20 } };
            var second = new RectShape { Width = { Value = 47 }, Height = { Value = 30 } };
            var dependent = new RectShape
            {
                Width = { Expression = new ReferenceExpression<float>(second.Id.Value, nameof(RectShape.Width)) },
            };
            AddElement(source, sourceDirectory, first, 0);
            AddElement(source, sourceDirectory, second, 1);
            AddElement(source, sourceDirectory, dependent, 2);

            Assert.That(source.TryCreateParameter(first.Id.Value, nameof(RectShape.Width), "Width", out SceneParameter? parameter), Is.True);
            Assert.That(parameter, Is.Not.Null);
            Assert.That(parameter!.GetDefaultJson(), Is.EqualTo("65"));
            Assert.That(source.TryBindParameter(parameter, second.Id.Value, nameof(RectShape.Width)), Is.True);
            Assert.That(source.TryBindParameter(parameter, second.Id.Value, nameof(RectShape.Width)), Is.True);
            Assert.That(parameter.Targets, Has.Count.EqualTo(2));
            Assert.That(source.TryCreateParameter(second.Id.Value, nameof(RectShape.Width), "Duplicate", out _), Is.False);
            Assert.That(source.TryBindParameter(parameter, second.Id.Value, nameof(RectShape.Name)), Is.False);
            Assert.That(source.TrySetParameterDefault(parameter, "35"), Is.True);
            Assert.That(source.TrySetParameterDefault(parameter, "null"), Is.False);
            Assert.That(source.TrySetParameterDefault(parameter, "1e99"), Is.False);

            var left = new SceneDrawable();
            var right = new SceneDrawable();
            AddElement(outer, outerDirectory, left, 0);
            AddElement(outer, outerDirectory, right, 1);
            left.ReferencedScene.Expression = SceneReferenceTestHelper.Create(outer, source);
            right.ReferencedScene.Expression = SceneReferenceTestHelper.Create(outer, source);
            Assert.That(left.TrySetParameterOverride(new SceneParameter(), "20"), Is.False);
            Assert.That(left.TrySetParameterOverride(parameter, "20"), Is.True);
            Assert.That(left.TrySetParameterOverride(parameter, "20.0"), Is.True);
            Assert.That(left.ParameterOverrides, Has.Count.EqualTo(1));
            Assert.That(right.TrySetParameterOverride(parameter, "75"), Is.True);

            parameter.Name.Value = "Width renamed";
            Assert.That(left.GetEffectiveParameterJson(parameter), Is.EqualTo("20"));
            Assert.That(right.GetEffectiveParameterJson(parameter), Is.EqualTo("75"));
            var project = outer.FindRequiredHierarchicalParent<Project>();
            project.Uri = new Uri(Path.Combine(directory, "fixture.bep"));
            CoreSerializer.StoreToUri(project, project.Uri!);
            var restored = CoreSerializer.RestoreFromUri<Project>(project.Uri!);
            _ = new BeutlApplication { Projects = { restored } };
            Scene restoredSource = restored.Items.OfType<Scene>().Single(scene => scene.Name.Value == "Template");
            Scene restoredOuter = restored.Items.OfType<Scene>().Single(scene => scene.Name.Value == "Placement");
            SceneParameter restoredParameter = restoredSource.Parameters.Single();

            Assert.That(restoredParameter.Id.Value, Is.EqualTo(parameter.Id.Value));
            Assert.That(restoredParameter.Name.Value, Is.EqualTo("Width renamed"));
            Assert.That(restoredParameter.Targets, Has.Count.EqualTo(2));

            using var compositor = new SceneCompositor(restoredOuter, TestFonts.RenderServices);
            using var standalone = new SceneCompositor(restoredSource, TestFonts.RenderServices);
            MediaTime time = MediaTime.FromSeconds(0.5);
            var placements = compositor.EvaluateGraphics(time).Objects.OfType<SceneDrawable.Resource>().ToArray();
            Assert.That(placements, Has.Length.EqualTo(2));
            Assert.That(Widths(placements[0].Frame!.Value.Objects), Is.EqualTo(new[] { 20f, 20f, 20f }));
            Assert.That(Widths(placements[1].Frame!.Value.Objects), Is.EqualTo(new[] { 75f, 75f, 75f }));
            Assert.That(Widths(standalone.EvaluateGraphics(time).Objects), Is.EqualTo(new[] { 35f, 35f, 35f }));
            var restoredLeft = (SceneDrawable)placements[0].RequireOriginal();
            Assert.That(restoredLeft.ResetParameterOverride(restoredParameter.Id.Value), Is.True);
            placements = compositor.EvaluateGraphics(time).Objects.OfType<SceneDrawable.Resource>().ToArray();
            Assert.That(Widths(placements[0].Frame!.Value.Objects), Is.EqualTo(new[] { 35f, 35f, 35f }));
            Assert.That(restoredSource.UnbindParameter(restoredParameter, second.Id.Value, nameof(RectShape.Width)), Is.True);
            Assert.That(Widths(standalone.EvaluateGraphics(time).Objects), Is.EqualTo(new[] { 35f, 47f, 47f }));
            var underlying = restoredSource.Children.SelectMany(element => element.Objects).OfType<RectShape>();
            Assert.That(underlying.Where(shape => shape.Id.Value == first.Id.Value).Single().Width.Value, Is.EqualTo(65));
            Assert.That(underlying.Where(shape => shape.Id.Value == second.Id.Value).Single().Width.Value, Is.EqualTo(47));

            var restoredRight = (SceneDrawable)placements[1].RequireOriginal();
            restoredSource.Parameters.Remove(restoredParameter);
            Assert.That(restoredRight.ParameterOverrides, Has.Count.EqualTo(1), "Undo can restore the parameter with its value.");
            restoredRight.ReferencedScene.Expression = new ReferenceExpression<Scene?>(Guid.NewGuid());
            CoreSerializer.StoreToUri(restored, restored.Uri!);
            Assert.That(ReopenPlacement().ParameterOverrides, Has.Count.EqualTo(1), "An unresolved source gives no deletion evidence.");

            restoredRight.ReferencedScene.Expression = new ReferenceExpression<Scene?>(restoredSource.Id.Value);
            CoreSerializer.StoreToUri(restored, restored.Uri!);
            Assert.That(restoredRight.ParameterOverrides, Has.Count.EqualTo(1), "A save does not mutate history's live objects.");
            Assert.That(ReopenPlacement().ParameterOverrides, Is.Empty);

            SceneDrawable ReopenPlacement()
            {
                var reopened = CoreSerializer.RestoreFromUri<Project>(restored.Uri!);
                return reopened.Items.OfType<Scene>().Single(scene => scene.Name.Value == "Placement")
                    .Children.SelectMany(element => element.Objects).OfType<SceneDrawable>()
                    .Single(drawable => drawable.Id.Value == restoredRight.Id.Value);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void TextResourceUsesOneValueForTwoTextLayersWithoutChangingThem()
    {
        var scene = new Scene(300, 200, "Text");
        var first = new TextBlock { Text = { Value = "original one" } };
        var second = new TextBlock { Text = { Value = "original two" } };
        SceneDrawableTestHelpers.AddElement(scene, Path.GetTempPath(), first, 0);
        SceneDrawableTestHelpers.AddElement(scene, Path.GetTempPath(), second, 1);

        Assert.That(scene.TryCreateParameter(first.Id.Value, nameof(TextBlock.Text), "Heading", out SceneParameter? parameter), Is.True);
        Assert.That(scene.TryBindParameter(parameter!, second.Id.Value, nameof(TextBlock.Text)), Is.True);
        Assert.That(scene.TrySetParameterDefault(parameter!, "\"Heading\""), Is.True);
        using var standalone = new SceneCompositor(scene, TestFonts.RenderServices);
        var frame = standalone.EvaluateGraphics(MediaTime.FromSeconds(0.5));
        Assert.That(frame.Objects.OfType<TextBlock.Resource>().Select(resource => resource.Text),
            Is.EqualTo(new[] { "Heading", "Heading" }));
        Assert.That(first.Text.Value, Is.EqualTo("original one"));
        Assert.That(second.Text.Value, Is.EqualTo("original two"));
    }

    [Test]
    public void SceneNodeReadsPlacedParameterWithoutBindingAGraphPort()
    {
        var source = new Scene(300, 200, "Source");
        var outer = new Scene(300, 200, "Host");
        var rect = new RectShape { Width = { Value = 65 } };
        AddElement(source, Path.GetTempPath(), rect, 0);
        var model = new GraphModel();
        var node = new SceneNode();
        model.Nodes.Add(node);
        AddElement(outer, Path.GetTempPath(), new NodeGraphDrawable { Model = { Value = model } }, 0);
        node.Object.Value.ReferencedScene.Expression = SceneReferenceTestHelper.Create(outer, source);
        MediaTime time = MediaTime.FromSeconds(0.5);
        node.Time.Property!.SetValue(time);

        Assert.That(outer.TryCreateParameter(node.Object.Value.Id.Value, nameof(SceneDrawable.Opacity), "Graph port", out _), Is.False);
        Assert.That(source.TryCreateParameter(rect.Id.Value, nameof(RectShape.Width), "Size", out SceneParameter? parameter), Is.True);
        Assert.That(node.Object.Value.TrySetParameterOverride(parameter!, "25"), Is.True);

        using var snapshot = new GraphSnapshot();
        var context = new CompositionContext(time) { Fonts = TestFonts.Manager };
        snapshot.Build(model, context);
        snapshot.Evaluate(context);
        var resource = (SceneNode.Resource)snapshot.GetResource(snapshot.FindSlotIndex(node))!;
        Assert.That(Widths(resource.SceneResource!.Frame!.Value.Objects), Is.EqualTo(new[] { 25f }));
    }

    [Test]
    public void ColorOverrideDoesNotFollowACopyWithTheSameParameterId()
    {
        var origin = new Scene(100, 100, "Original");
        var copy = new Scene(100, 100, "Copy");
        var outer = new Scene(100, 100, "Host");
        var originalBrush = new SolidColorBrush(Colors.Red);
        var copyBrush = new SolidColorBrush(Colors.Blue);
        AddElement(origin, Path.GetTempPath(), new RectShape { Fill = { Value = originalBrush } }, 0);
        AddElement(copy, Path.GetTempPath(), new RectShape { Fill = { Value = copyBrush } }, 0);
        Assert.That(origin.TryCreateParameter(originalBrush.Id.Value, nameof(SolidColorBrush.Color), "Accent", out SceneParameter? original), Is.True);
        Assert.That(copy.TryCreateParameter(copyBrush.Id.Value, nameof(SolidColorBrush.Color), "Accent", out SceneParameter? copied), Is.True);
        copied!.Id.Value = original!.Id.Value;

        var placement = new SceneDrawable();
        AddElement(outer, Path.GetTempPath(), placement, 0);
        placement.ReferencedScene.Expression = SceneReferenceTestHelper.Create(outer, origin);
        Assert.That(placement.TrySetParameterOverride(original, JsonSerializer.Serialize("#FF00FF00")), Is.True);
        Assert.That(placement.TrySetParameterOverride(original, JsonSerializer.Serialize("not a color")), Is.False);
        Assert.That(placement.TrySetParameterOverride(original, "42"), Is.False);
        using var compositor = new SceneCompositor(outer, TestFonts.RenderServices);
        MediaTime time = MediaTime.FromSeconds(0.5);

        Color DrawnColor()
        {
            var nested = compositor.EvaluateGraphics(time).Objects.OfType<SceneDrawable.Resource>().Single();
            var rect = nested.Frame!.Value.Objects.OfType<RectShape.Resource>().Single();
            return ((SolidColorBrush.Resource)rect.Fill!).Color;
        }

        Assert.That(DrawnColor(), Is.EqualTo(Colors.Lime));
        placement.ReferencedScene.Expression = SceneReferenceTestHelper.Create(outer, copy);
        Assert.That(placement.FindParameterOverride(copied.Id.Value), Is.Null);
        Assert.That(DrawnColor(), Is.EqualTo(Colors.Blue));
        Assert.That(placement.TrySetParameterOverride(copied, JsonSerializer.Serialize("#FFFFFF00")), Is.True);
        Assert.That(DrawnColor(), Is.EqualTo(Colors.Yellow));

        placement.ReferencedScene.Expression = SceneReferenceTestHelper.Create(outer, origin);
        Assert.That(DrawnColor(), Is.EqualTo(Colors.Lime));
        Assert.That(originalBrush.Color.Value, Is.EqualTo(Colors.Red));
        Assert.That(copyBrush.Color.Value, Is.EqualTo(Colors.Blue));
    }

    [Test]
    public void NativePlacementAnimationUsesItsOwnClockAndSurvivesRoundTrip()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"beutl-params-{Guid.NewGuid():N}");
        string sourceDirectory = Path.Combine(directory, "source");
        string outerDirectory = Path.Combine(directory, "outer");
        Directory.CreateDirectory(sourceDirectory);
        Directory.CreateDirectory(outerDirectory);
        try
        {
            var source = new Scene(300, 200, "Template") { Uri = new Uri(Path.Combine(sourceDirectory, "source.scene")) };
            var outer = new Scene(300, 200, "Placement") { Uri = new Uri(Path.Combine(outerDirectory, "outer.scene")) };
            var rect = new RectShape { Width = { Value = 42 } };
            var secondRect = new RectShape { Width = { Value = 35 } };
            AddElement(source, sourceDirectory, rect, 0, lengthSeconds: 2);
            AddElement(source, sourceDirectory, secondRect, 1, lengthSeconds: 2);
            Assert.That(source.TryCreateParameter(rect.Id.Value, nameof(RectShape.Width), "Width", out SceneParameter? parameter), Is.True);
            Assert.That(source.TryBindParameter(parameter!, secondRect.Id.Value, nameof(RectShape.Width)), Is.True);
            var left = new SceneDrawable { OffsetPosition = { Value = MediaTime.FromSeconds(0.25) } };
            var right = new SceneDrawable();
            AddElement(outer, outerDirectory, left, 0, startSeconds: 2);
            AddElement(outer, outerDirectory, right, 1, startSeconds: 2);
            left.ReferencedScene.Expression = SceneReferenceTestHelper.Create(outer, source);
            right.ReferencedScene.Expression = SceneReferenceTestHelper.Create(outer, source);

            Assert.That(left.FindParameterInputProperty(parameter!), Is.Null);
            Assert.That(left.ParameterOverrides, Is.Empty);
            var input = (IExpressionProperty<float>)left.GetParameterInputProperty(parameter!)!;
            Assert.That(input.Value, Is.EqualTo(42));
            Assert.That((input.GetOwnerObject() as EngineObject)?.Start, Is.EqualTo(MediaTime.FromSeconds(2)));
            var animation = new KeyFrameAnimation<float>
            {
                KeyFrames =
                {
                    new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 20 } },
                    new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = 60 } },
                },
            };
            input.SetKeyFrameAnimation(animation);
            Assert.That(left.TrySetParameterOverride(parameter!, "99"), Is.True);
            Assert.That(left.GetEffectiveParameterJson(parameter!), Is.EqualTo("99"));
            Assert.That(input.Expression, Is.SameAs(animation));

            using var compositor = new SceneCompositor(outer, TestFonts.RenderServices);
            AssertWidths(compositor, 2.25, 30, 42);
            AssertWidths(compositor, 2.75, 50, 42);
            animation.UseGlobalClock.Value = true;
            AssertWidths(compositor, 2.25, 60, 42);
            animation.UseGlobalClock.Value = false;

            Project project = outer.FindRequiredHierarchicalParent<Project>();
            project.Uri = new Uri(Path.Combine(directory, "fixture.bep"));
            CoreSerializer.StoreToUri(project, project.Uri);
            var restored = CoreSerializer.RestoreFromUri<Project>(project.Uri);
            _ = new BeutlApplication { Projects = { restored } };
            Scene restoredOuter = restored.Items.OfType<Scene>().Single(scene => scene.Name.Value == "Placement");
            Scene restoredSource = restored.Items.OfType<Scene>().Single(scene => scene.Name.Value == "Template");
            SceneParameter restoredParameter = restoredSource.Parameters.Single();
            SceneDrawable restoredLeft = restoredOuter.Children.Single(element => element.ZIndex.Value == 0)
                .Objects.OfType<SceneDrawable>().Single();
            var restoredInput = restoredLeft.FindParameterInputProperty(restoredParameter);
            Assert.That(restoredInput?.GetOwnerObject()?.Id.Value, Is.EqualTo(input.GetOwnerObject()?.Id.Value));
            Assert.That(restoredInput?.Expression, Is.InstanceOf<KeyFrameAnimation<float>>());
            using var restoredCompositor = new SceneCompositor(restoredOuter, TestFonts.RenderServices);
            AssertWidths(restoredCompositor, 2.25, 30, 42);
            AssertWidths(restoredCompositor, 2.75, 50, 42);
            Assert.That(restoredLeft.ResetParameterOverride(restoredParameter.Id.Value), Is.True);
            Assert.That(restoredLeft.FindParameterInputProperty(restoredParameter), Is.Null);
            AssertWidths(restoredCompositor, 2.75, 42, 42);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

        static void AssertWidths(SceneCompositor compositor, double time, float left, float right)
        {
            var placements = compositor.EvaluateGraphics(MediaTime.FromSeconds(time)).Objects
                .OfType<SceneDrawable.Resource>().ToArray();
            Assert.That(placements, Has.Length.EqualTo(2));
            Assert.That(Widths(placements[0].Frame!.Value.Objects), Is.EqualTo(new[] { left, left }).Within(0.001f));
            Assert.That(Widths(placements[1].Frame!.Value.Objects), Is.EqualTo(new[] { right, right }).Within(0.001f));
        }
    }

    [Test]
    public void NativePlacementReferenceReadsEffectiveOuterParameter()
    {
        var leaf = new Scene(100, 100, "Leaf");
        var middle = new Scene(100, 100, "Middle");
        var outer = new Scene(100, 100, "Outer");
        _ = new BeutlApplication { Projects = { new Project { Items = { leaf, middle, outer } } } };
        var leafRect = new RectShape { Width = { Value = 12 } };
        var middleRect = new RectShape { Width = { Value = 16 } };
        AddElement(leaf, Path.GetTempPath(), leafRect, 0);
        AddElement(middle, Path.GetTempPath(), middleRect, 0);
        Assert.That(leaf.TryCreateParameter(leafRect.Id.Value, nameof(RectShape.Width), "Width", out SceneParameter? leafInput), Is.True);
        Assert.That(middle.TryCreateParameter(middleRect.Id.Value, nameof(RectShape.Width), "Width", out SceneParameter? middleInput), Is.True);

        var innerPlacement = new SceneDrawable { ReferencedScene = { Expression = new ReferenceExpression<Scene?>(leaf.Id.Value) } };
        var outerPlacement = new SceneDrawable { ReferencedScene = { Expression = new ReferenceExpression<Scene?>(middle.Id.Value) } };
        AddElement(middle, Path.GetTempPath(), innerPlacement, 1);
        AddElement(outer, Path.GetTempPath(), outerPlacement, 0);
        var input = (IExpressionProperty<float>)innerPlacement.GetParameterInputProperty(leafInput!)!;
        input.Expression = new ReferenceExpression<float>(middleRect.Id.Value, nameof(RectShape.Width));
        Assert.That(outerPlacement.TrySetParameterOverride(middleInput!, "65"), Is.True);

        using var outerCompositor = new SceneCompositor(outer, TestFonts.RenderServices);
        using var middleCompositor = new SceneCompositor(middle, TestFonts.RenderServices);
        MediaTime time = MediaTime.FromSeconds(0.5);
        var outerFrame = outerCompositor.EvaluateGraphics(time).Objects.OfType<SceneDrawable.Resource>().Single().Frame!.Value;
        Assert.That(Widths(outerFrame.Objects.OfType<SceneDrawable.Resource>().Single().Frame!.Value.Objects),
            Is.EqualTo(new[] { 65f }));
        Assert.That(Widths(middleCompositor.EvaluateGraphics(time).Objects.OfType<SceneDrawable.Resource>().Single().Frame!.Value.Objects),
            Is.EqualTo(new[] { 16f }));
        Assert.That(input.Value, Is.EqualTo(12));
    }

    private static void AddElement(Scene scene, string directory, EngineObject content, int zIndex,
        double startSeconds = 0, double lengthSeconds = 1)
    {
        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(startSeconds) },
            Length = { Value = MediaTime.FromSeconds(lengthSeconds) },
            ZIndex = { Value = zIndex },
            Uri = new Uri(Path.Combine(directory, $"{Guid.NewGuid():N}.belm")),
        };
        element.AddObject(content);
        scene.Children.Add(element);
    }

    private static IEnumerable<float> Widths(IEnumerable<EngineObject.Resource> resources)
        => resources.OfType<RectShape.Resource>().Select(resource => resource.Width);
}
