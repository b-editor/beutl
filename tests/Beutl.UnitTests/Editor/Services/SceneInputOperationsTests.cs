using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public sealed class SceneInputOperationsTests
{
    private const string MissingHolderType = "[Missing.Plugin]Missing.Namespace:MissingHolder";
    private BeutlApplication _app = null!;
    private Project _project = null!;

    [SetUp]
    public void SetUp()
    {
        _project = new Project();
        _app = new BeutlApplication { Projects = { _project } };
    }

    [TearDown]
    public void TearDown()
    {
        _app.Projects.Clear();
    }

    private Scene SceneOf(SceneHistoryHarness harness)
    {
        _project.Items.Add(harness.Scene);
        return harness.Scene;
    }

    [Test]
    public void Creating_and_linking_keeps_what_every_time_shows_and_moves_the_keyframes()
    {
        using var harness = new SceneHistoryHarness("scene-input-operations");
        Scene scene = SceneOf(harness);
        var shape = new RectShape();
        Element element = harness.AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(4));
        element.AddObject(shape);
        shape.Opacity.SetKeyFrameAnimation(Animation(0, 0, 1, 100));

        float[] before = EvaluateAt(shape.Opacity, 2, 2.5, 3);
        IProperty[] properties = [shape.Opacity];

        SceneInput input = SceneInputOperations.Create(scene, properties, MediaTime.FromSeconds(2));
        SceneInputOperations.Link(input, properties);

        IProperty holderProperty = input.GetValueProperties().Single();
        IKeyFrameAnimation holderAnimation = holderProperty.GetKeyFrameAnimation()!;
        Assert.Multiple(() =>
        {
            Assert.That(holderAnimation.KeyFrames.Select(key => key.KeyTime.Value),
                Is.EqualTo(new[] { MediaTime.FromSeconds(2), MediaTime.FromSeconds(3) }));
            Assert.That(shape.Opacity.GetPropertyAnimation(), Is.Null);
            Assert.That(EvaluateAt(shape.Opacity, 2, 2.5, 3), Is.EqualTo(before));
        });
    }

    [Test]
    public void UseGlobalClock_keyframes_keep_their_times_creating_and_unlinking()
    {
        using var harness = new SceneHistoryHarness("scene-input-operations-global");
        Scene scene = SceneOf(harness);
        var shape = new RectShape();
        Element element = harness.AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(4));
        element.AddObject(shape);
        shape.Opacity.SetKeyFrameAnimation(Animation(1, 10, 2, 30, useGlobalClock: true));

        float[] before = EvaluateAt(shape.Opacity, 1, 1.5, 2);
        IProperty[] properties = [shape.Opacity];
        SceneInput input = SceneInputOperations.Create(scene, properties, MediaTime.FromSeconds(2));
        SceneInputOperations.Link(input, properties);

        IProperty holderProperty = input.GetValueProperties().Single();
        Assert.Multiple(() =>
        {
            Assert.That(holderProperty.GetKeyFrameAnimation()!.UseGlobalClock.Value, Is.True);
            Assert.That(holderProperty.GetKeyFrameAnimation()!.KeyFrames.Select(key => key.KeyTime.Value),
                Is.EqualTo(new[] { MediaTime.FromSeconds(1), MediaTime.FromSeconds(2) }));
            Assert.That(EvaluateAt(shape.Opacity, 1, 1.5, 2), Is.EqualTo(before));
        });

        SceneInputOperations.Unlink(properties, MediaTime.FromSeconds(2));
        Assert.Multiple(() =>
        {
            Assert.That(shape.Opacity.GetKeyFrameAnimation()!.UseGlobalClock.Value, Is.True);
            Assert.That(shape.Opacity.GetKeyFrameAnimation()!.KeyFrames.Select(key => key.KeyTime.Value),
                Is.EqualTo(new[] { MediaTime.FromSeconds(1), MediaTime.FromSeconds(2) }));
            Assert.That(EvaluateAt(shape.Opacity, 1, 1.5, 2), Is.EqualTo(before));
        });
    }

    [Test]
    public void Unlink_brings_back_the_picture_and_other_keyframe_instances()
    {
        using var harness = new SceneHistoryHarness("scene-input-operations-unlink");
        Scene scene = SceneOf(harness);
        var shape = new RectShape();
        Element element = harness.AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(4));
        element.AddObject(shape);
        shape.Opacity.SetKeyFrameAnimation(Animation(0, 0, 1, 100));

        float[] before = EvaluateAt(shape.Opacity, 2, 2.5, 3);
        IProperty[] properties = [shape.Opacity];
        SceneInput input = SceneInputOperations.Create(scene, properties, MediaTime.FromSeconds(2));
        SceneInputOperations.Link(input, properties);
        IProperty holderProperty = input.GetValueProperties().Single();
        var holderAnimation = (KeyFrameAnimation<float>)holderProperty.GetPropertyAnimation()!;

        SceneInputOperations.Unlink(properties, MediaTime.FromSeconds(2));

        var propertyAnimation = (KeyFrameAnimation<float>)shape.Opacity.GetPropertyAnimation()!;
        Assert.Multiple(() =>
        {
            Assert.That(shape.Opacity.HasExpression, Is.False);
            Assert.That(propertyAnimation, Is.Not.SameAs(holderAnimation));
            Assert.That(propertyAnimation.Id.Value, Is.Not.EqualTo(holderAnimation.Id.Value));
            Assert.That(propertyAnimation.KeyFrames.Select(key => key.KeyTime.Value),
                Is.EqualTo(new[] { MediaTime.Zero, MediaTime.FromSeconds(1) }));
            Assert.That(propertyAnimation.KeyFrames.Zip(holderAnimation.KeyFrames)
                    .All(pair => !ReferenceEquals(pair.First, pair.Second)),
                Is.True);
            Assert.That(EvaluateAt(shape.Opacity, 2, 2.5, 3), Is.EqualTo(before));
            Assert.That(scene.Inputs, Does.Contain(input));
            Assert.That(holderProperty.GetPropertyAnimation(), Is.SameAs(holderAnimation));
        });
    }

    [Test]
    public void An_ordinary_expression_becomes_an_input_with_its_value_and_no_keyframes()
    {
        using var harness = new SceneHistoryHarness("scene-input-operations-expression");
        Scene scene = SceneOf(harness);
        var shape = new RectShape();
        Element element = harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4));
        element.AddObject(shape);
        Assert.That(Expression.TryParse<float>("10 + 5", out StringExpression<float>? expression, out string? error),
            Is.True, error);
        shape.Opacity.Expression = expression;

        SceneInput input = SceneInputOperations.Create(scene, [shape.Opacity], MediaTime.FromSeconds(3));

        IProperty holderProperty = input.GetValueProperties().Single();
        Assert.Multiple(() =>
        {
            Assert.That(holderProperty.Value, Is.EqualTo(15f));
            Assert.That(holderProperty.GetPropertyAnimation(), Is.Null);
            Assert.That(Evaluate(holderProperty, 3), Is.EqualTo(15f));
        });
    }

    [Test]
    public void Two_joined_properties_make_one_input_and_FindFollowed_needs_their_order()
    {
        using var harness = new SceneHistoryHarness("scene-input-operations-pair");
        Scene scene = SceneOf(harness);
        var shape = new RectShape { Width = { Value = 30 }, Height = { Value = 40 } };
        Element element = harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4));
        element.AddObject(shape);
        IProperty[] properties = [shape.Width, shape.Height];

        SceneInput input = SceneInputOperations.Create(scene, properties, MediaTime.Zero);
        SceneInputOperations.Link(input, properties);

        var holder = (RectShape)input.Holder.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(input.PropertyNames, Is.EqualTo(new[] { nameof(RectShape.Width), nameof(RectShape.Height) }));
            Assert.That(holder.Width.Value, Is.EqualTo(30f));
            Assert.That(holder.Height.Value, Is.EqualTo(40f));
            Assert.That(SceneInputOperations.FindFollowed(properties), Is.SameAs(input));
            Assert.That(SceneInputOperations.FindFollowed([shape.Height, shape.Width]), Is.Null);
            Assert.That(((ReferenceExpression<float>)shape.Width.Expression!).PropertyPath, Is.EqualTo(nameof(RectShape.Width)));
            Assert.That(((ReferenceExpression<float>)shape.Height.Expression!).PropertyPath, Is.EqualTo(nameof(RectShape.Height)));
        });
    }

    [Test]
    public void Separated_component_animations_go_into_the_input_and_come_back()
    {
        using var harness = new SceneHistoryHarness("scene-input-operations-components");
        Scene scene = SceneOf(harness);
        var shadow = new DropShadow { Position = { Value = new Point(10, 20) } };
        Element element = harness.AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(4));
        element.AddObject(shadow);
        shadow.Position.SetKeyFrameAnimation(PointAnimation(0, new Point(0, 0), 1, new Point(100, 200)));
        ComponentAnimations.Separate(shadow.Position);

        Point[] before = EvaluatePoints(shadow.Position, 2, 2.5, 3);
        IProperty[] properties = [shadow.Position];
        SceneInput input = SceneInputOperations.Create(scene, properties, MediaTime.FromSeconds(2));
        SceneInputOperations.Link(input, properties);

        IProperty holderProperty = input.GetValueProperties().Single();
        var holderAnimation = (IComponentAnimation)holderProperty.GetPropertyAnimation()!;
        Assert.Multiple(() =>
        {
            Assert.That(holderAnimation, Is.InstanceOf<IComponentAnimation>());
            Assert.That(holderAnimation.Components.Select(component => component.GetKeyFrameAnimation()!.KeyFrames
                    .Select(key => key.KeyTime.Value)),
                Is.EqualTo(new[]
                {
                    new[] { MediaTime.FromSeconds(2), MediaTime.FromSeconds(3) },
                    new[] { MediaTime.FromSeconds(2), MediaTime.FromSeconds(3) }
                }));
            Assert.That(EvaluatePoints(holderProperty, 2, 2.5, 3), Is.EqualTo(before));
        });

        SceneInputOperations.Unlink(properties, MediaTime.FromSeconds(2));

        var propertyAnimation = (IComponentAnimation)shadow.Position.GetPropertyAnimation()!;
        Assert.Multiple(() =>
        {
            Assert.That(propertyAnimation, Is.Not.SameAs(holderAnimation));
            Assert.That(propertyAnimation.Components.Select(component => component.GetKeyFrameAnimation()!.KeyFrames
                    .Select(key => key.KeyTime.Value)),
                Is.EqualTo(new[]
                {
                    new[] { MediaTime.Zero, MediaTime.FromSeconds(1) },
                    new[] { MediaTime.Zero, MediaTime.FromSeconds(1) }
                }));
            Assert.That(EvaluatePoints(shadow.Position, 2, 2.5, 3), Is.EqualTo(before));
        });
    }

    [Test]
    public void An_ImageSource_is_copied_for_the_holder_and_for_Unlink()
    {
        using var harness = new SceneHistoryHarness("scene-input-operations-image");
        Scene scene = SceneOf(harness);
        var original = new ImageSource();
        original.ReadFrom(new Uri("file:///tmp/beutl-scene-input-image.png"));
        var shape = new SourceImage { Source = { Value = original } };
        Element element = harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4));
        element.AddObject(shape);
        IProperty[] properties = [shape.Source];

        SceneInput input = SceneInputOperations.Create(scene, properties, MediaTime.Zero);
        SceneInputOperations.Link(input, properties);

        var holder = (SourceImage)input.Holder.Value!;
        ImageSource holderImage = holder.Source.Value!;
        SceneInputOperations.Unlink(properties, MediaTime.Zero);
        ImageSource unlinkedImage = shape.Source.Value!;

        Assert.Multiple(() =>
        {
            Assert.That(holderImage, Is.Not.SameAs(original));
            Assert.That(unlinkedImage, Is.Not.SameAs(original));
            Assert.That(unlinkedImage, Is.Not.SameAs(holderImage));
            Assert.That(holderImage.Uri, Is.EqualTo(original.Uri));
            Assert.That(unlinkedImage.Uri, Is.EqualTo(original.Uri));
        });
    }

    [Test]
    public void Creating_from_a_followed_property_copies_its_input_without_moving_the_times()
    {
        using var harness = new SceneHistoryHarness("scene-input-operations-copy");
        Scene scene = SceneOf(harness);
        var firstShape = new RectShape { Opacity = { Value = 25 } };
        Element firstElement = harness.AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(4));
        firstElement.AddObject(firstShape);
        firstShape.Opacity.SetKeyFrameAnimation(Animation(0, 0, 1, 100));
        IProperty[] firstProperties = [firstShape.Opacity];
        SceneInput first = SceneInputOperations.Create(scene, firstProperties, MediaTime.FromSeconds(2));
        SceneInputOperations.Link(first, firstProperties);

        var secondShape = new RectShape { Opacity = { Value = 5 } };
        Element secondElement = harness.AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(4));
        secondElement.AddObject(secondShape);
        SceneInputOperations.Link(first, [secondShape.Opacity]);
        Assert.That(((IReferenceExpression)secondShape.Opacity.Expression!).ObjectId,
            Is.EqualTo(first.Holder.Value!.Id.Value));

        SceneInput copy = SceneInputOperations.Create(scene, [secondShape.Opacity], MediaTime.FromSeconds(5));

        IProperty firstHolderProperty = first.GetValueProperties().Single();
        IProperty copyHolderProperty = copy.GetValueProperties().Single();
        Assert.Multiple(() =>
        {
            Assert.That(copyHolderProperty.Value, Is.EqualTo(25f));
            Assert.That(copyHolderProperty.Value, Is.Not.EqualTo(secondShape.Opacity.Value));
            Assert.That(copyHolderProperty.GetKeyFrameAnimation(), Is.Not.Null);
            Assert.That(copyHolderProperty.GetKeyFrameAnimation()!.KeyFrames.Select(key => key.KeyTime.Value),
                Is.EqualTo(firstHolderProperty.GetKeyFrameAnimation()!.KeyFrames.Select(key => key.KeyTime.Value)));
            Assert.That(copyHolderProperty.GetKeyFrameAnimation(), Is.Not.SameAs(firstHolderProperty.GetKeyFrameAnimation()));
        });
    }

    [Test]
    public void FindCompatible_matches_types_and_count_and_leaves_out_a_missing_holder()
    {
        using var harness = new SceneHistoryHarness("scene-input-operations-compatible");
        Scene scene = SceneOf(harness);
        var shape = new RectShape();
        Element shapeElement = harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4));
        shapeElement.AddObject(shape);
        SceneInput widthInput = SceneInputOperations.Create(scene, [shape.Width], MediaTime.Zero);
        SceneInput sizeInput = SceneInputOperations.Create(scene, [shape.Width, shape.Height], MediaTime.Zero);

        var text = new TextBlock { Text = { Value = "text" } };
        Element textElement = harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4));
        textElement.AddObject(text);
        SceneInput textInput = SceneInputOperations.Create(scene, [text.Text], MediaTime.Zero);

        var missingHolder = new TextBlock { Text = { Value = "missing" } };
        var missing = new SceneInput { Name = { Value = "Missing" } };
        missing.PropertyNames.Add(nameof(TextBlock.Text));
        missing.Holder.Value = missingHolder;
        scene.Inputs.Add(missing);

        JsonObject json = CoreSerializer.SerializeToJsonObject(scene, new CoreSerializerOptions
        {
            Mode = CoreSerializationMode.EmbedReferencedObjects,
        });
        json[nameof(Scene.Inputs)]![3]!["Holder"]!["$type"] = MissingHolderType;
        var loaded = (Scene)CoreSerializer.DeserializeFromJsonObject(json, typeof(Scene));
        Assert.That(loaded.Inputs, Has.Count.EqualTo(4));
        SceneInput loadedWidth = loaded.Inputs[0];
        SceneInput loadedSize = loaded.Inputs[1];
        SceneInput loadedText = loaded.Inputs[2];
        SceneInput loadedMissing = loaded.Inputs[3];

        Assert.Multiple(() =>
        {
            Assert.That(loadedMissing.Holder.Value, Is.InstanceOf<IFallback>());
            Assert.That(loadedMissing.GetValueProperties(), Is.Empty);
            Assert.That(SceneInputOperations.FindCompatible(loaded, [new RectShape().Width]),
                Is.EqualTo(new[] { loadedWidth }));
            Assert.That(SceneInputOperations.FindCompatible(loaded, [new RectShape().Width, new RectShape().Height]),
                Is.EqualTo(new[] { loadedSize }));
            Assert.That(SceneInputOperations.FindCompatible(loaded, [new TextBlock().Text]),
                Is.EqualTo(new[] { loadedText }));
            Assert.That(SceneInputOperations.FindCompatible(loaded, [new TextBlock().TextAlignment]),
                Is.Empty);
        });
    }

    [Test]
    public void CreateName_uses_the_element_when_it_differs_and_numbers_repeated_names()
    {
        using var harness = new SceneHistoryHarness("scene-input-operations-names");
        Scene scene = SceneOf(harness);
        string widthName = Property.GetLocalizedName(new RectShape().Width);
        string heightName = Property.GetLocalizedName(new RectShape().Height);

        var unnamedShape = new RectShape();
        Element unnamedElement = harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4));
        unnamedElement.AddObject(unnamedShape);
        SceneInput unnamed = SceneInputOperations.Create(scene, [unnamedShape.Height], MediaTime.Zero);
        Assert.That(unnamed.Name.Value, Is.EqualTo(heightName));

        var equalShape = new RectShape();
        Element equalElement = harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4));
        equalElement.Name.Value = widthName;
        equalElement.AddObject(equalShape);
        SceneInput equal = SceneInputOperations.Create(scene, [equalShape.Width], MediaTime.Zero);
        Assert.That(equal.Name.Value, Is.EqualTo(widthName));

        var namedShape = new RectShape();
        Element namedElement = harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4));
        namedElement.Name.Value = "Element";
        namedElement.AddObject(namedShape);
        SceneInput first = SceneInputOperations.Create(scene, [namedShape.Width], MediaTime.Zero);
        SceneInput second = SceneInputOperations.Create(scene, [namedShape.Width], MediaTime.Zero);
        SceneInput third = SceneInputOperations.Create(scene, [namedShape.Width], MediaTime.Zero);
        Assert.Multiple(() =>
        {
            Assert.That(first.Name.Value, Is.EqualTo($"Element {widthName}"));
            Assert.That(second.Name.Value, Is.EqualTo($"Element {widthName} 2"));
            Assert.That(third.Name.Value, Is.EqualTo($"Element {widthName} 3"));
        });

        var pairShape = new RectShape();
        Element pairElement = harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4));
        pairElement.Name.Value = "Card";
        pairElement.AddObject(pairShape);
        SceneInput pair = SceneInputOperations.Create(scene, [pairShape.Width, pairShape.Height], MediaTime.Zero);
        Assert.That(pair.Name.Value, Is.EqualTo($"Card {Strings.Size}"));
    }

    [Test]
    public void CanLink_and_CanCreate_reject_what_an_input_cannot_hold()
    {
        using var harness = new SceneHistoryHarness("scene-input-operations-checks");
        Scene scene = SceneOf(harness);
        var shape = new RectShape();
        var other = new RectShape();
        Element element = harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4));
        element.AddObject(shape);
        element.AddObject(other);
        var drawable = new SceneDrawable();
        element.AddObject(drawable);
        SceneInput input = SceneInputOperations.Create(scene, [shape.Opacity], MediaTime.Zero);

        Assert.Multiple(() =>
        {
            Assert.That(SceneInputOperations.CanLink(scene, [input.GetValueProperties().Single()]), Is.False,
                "an input's own value");
            Assert.That(SceneInputOperations.CanLink(scene, [new RectShape().Opacity]), Is.False,
                "an object outside the scene");
            Assert.That(drawable.ReferencedScene.IsReference, Is.True);
            Assert.That(SceneInputOperations.CanLink(scene, [drawable.ReferencedScene]), Is.False,
                "a reference property");
            Assert.That(SceneInputOperations.CanCreate([shape.Opacity, other.Opacity]), Is.False,
                "two owners");
            Assert.That(SceneInputOperations.CanCreate([shape.Opacity]), Is.True);
            Assert.That(SceneInputOperations.CanLink(scene, [shape.Opacity]), Is.True);
        });
    }

    [Test]
    public void Undo_and_redo_of_create_and_link_are_one_step_and_restore_the_whole_scene()
    {
        using var harness = new SceneHistoryHarness("scene-input-operations-undo-create");
        Scene scene = SceneOf(harness);
        var shape = new RectShape { Opacity = { Value = 50 } };
        Element element = harness.AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(4));
        element.AddObject(shape);
        shape.Opacity.SetKeyFrameAnimation(Animation(0, 20, 1, 80));
        harness.History.Commit("setup");
        JsonObject before = Serialize(scene);
        int count = harness.History.UndoCount;
        IProperty[] properties = [shape.Opacity];

        SceneInput input = SceneInputOperations.Create(scene, properties, MediaTime.FromSeconds(1));
        SceneInputOperations.Link(input, properties);
        harness.History.Commit(CommandNames.CreateSceneInput);
        JsonObject after = Serialize(scene);

        Assert.That(JsonNode.DeepEquals(before, after), Is.False);
        Assert.That(harness.History.UndoCount, Is.EqualTo(count + 1));
        Assert.That(harness.History.Undo(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(JsonNode.DeepEquals(before, Serialize(scene)), Is.True);
            Assert.That(scene.Inputs, Is.Empty);
            Assert.That(shape.Opacity.HasExpression, Is.False);
            Assert.That(shape.Opacity.GetKeyFrameAnimation(), Is.Not.Null);
        });
        Assert.That(harness.History.Redo(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(JsonNode.DeepEquals(after, Serialize(scene)), Is.True);
            Assert.That(scene.Inputs, Has.Count.EqualTo(1));
            Assert.That(shape.Opacity.HasExpression, Is.True);
            Assert.That(shape.Opacity.Expression, Is.TypeOf<ReferenceExpression<float>>());
        });
    }

    [Test]
    public void Undo_and_redo_of_link_are_one_step_and_restore_the_whole_scene()
    {
        using var harness = new SceneHistoryHarness("scene-input-operations-undo-link");
        Scene scene = SceneOf(harness);
        var shape = new RectShape();
        Element element = harness.AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(4));
        element.AddObject(shape);
        shape.Opacity.SetKeyFrameAnimation(Animation(0, 20, 1, 80));
        IProperty[] properties = [shape.Opacity];
        SceneInput input = SceneInputOperations.Create(scene, properties, MediaTime.FromSeconds(1));
        harness.History.Commit("setup");
        JsonObject before = Serialize(scene);
        int count = harness.History.UndoCount;

        SceneInputOperations.Link(input, properties);
        harness.History.Commit(CommandNames.LinkToSceneInput);
        JsonObject after = Serialize(scene);

        Assert.That(JsonNode.DeepEquals(before, after), Is.False);
        Assert.That(harness.History.UndoCount, Is.EqualTo(count + 1));
        Assert.That(harness.History.Undo(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(JsonNode.DeepEquals(before, Serialize(scene)), Is.True);
            Assert.That(shape.Opacity.HasExpression, Is.False);
            Assert.That(shape.Opacity.GetKeyFrameAnimation(), Is.Not.Null);
        });
        Assert.That(harness.History.Redo(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(JsonNode.DeepEquals(after, Serialize(scene)), Is.True);
            Assert.That(shape.Opacity.HasExpression, Is.True);
            Assert.That(shape.Opacity.Expression, Is.TypeOf<ReferenceExpression<float>>());
            Assert.That(shape.Opacity.GetPropertyAnimation(), Is.Null);
        });
    }

    [Test]
    public void Undo_and_redo_of_unlink_are_one_step_and_restore_the_whole_scene()
    {
        using var harness = new SceneHistoryHarness("scene-input-operations-undo-unlink");
        Scene scene = SceneOf(harness);
        var shape = new RectShape();
        Element element = harness.AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(4));
        element.AddObject(shape);
        shape.Opacity.SetKeyFrameAnimation(Animation(0, 20, 1, 80));
        IProperty[] properties = [shape.Opacity];
        SceneInput input = SceneInputOperations.Create(scene, properties, MediaTime.FromSeconds(1));
        SceneInputOperations.Link(input, properties);
        harness.History.Commit("setup");
        JsonObject before = Serialize(scene);
        int count = harness.History.UndoCount;

        SceneInputOperations.Unlink(properties, MediaTime.FromSeconds(1));
        harness.History.Commit(CommandNames.UnlinkSceneInput);
        JsonObject after = Serialize(scene);

        Assert.That(JsonNode.DeepEquals(before, after), Is.False);
        Assert.That(harness.History.UndoCount, Is.EqualTo(count + 1));
        Assert.That(harness.History.Undo(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(JsonNode.DeepEquals(before, Serialize(scene)), Is.True);
            Assert.That(shape.Opacity.HasExpression, Is.True);
            Assert.That(shape.Opacity.Expression, Is.TypeOf<ReferenceExpression<float>>());
            Assert.That(shape.Opacity.GetPropertyAnimation(), Is.Null);
        });
        Assert.That(harness.History.Redo(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(JsonNode.DeepEquals(after, Serialize(scene)), Is.True);
            Assert.That(shape.Opacity.HasExpression, Is.False);
            Assert.That(shape.Opacity.GetKeyFrameAnimation(), Is.Not.Null);
        });
    }

    [Test]
    public void FindFollowers_groups_joined_rows_and_lists_each_element_and_nested_object_in_order()
    {
        using var harness = new SceneHistoryHarness("scene-input-operations-followers");
        Scene scene = SceneOf(harness);
        var sourceShape = new RectShape { Fill = { Value = new SolidColorBrush(Colors.White) } };
        var sourceBrush = (SolidColorBrush)sourceShape.Fill.Value!;
        SceneInput colorInput = SceneInputOperations.Create(scene, [sourceBrush.Color], MediaTime.Zero);
        SceneInput sizeInput = SceneInputOperations.Create(scene, [sourceShape.Width, sourceShape.Height], MediaTime.Zero);
        SceneInput unusedInput = SceneInputOperations.Create(scene, [sourceShape.Opacity], MediaTime.Zero);

        var firstShape = new RectShape { Fill = { Value = new SolidColorBrush(Colors.White) } };
        var firstBrush = (SolidColorBrush)firstShape.Fill.Value!;
        Element firstElement = harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4));
        firstElement.AddObject(firstShape);
        SceneInputOperations.Link(colorInput, [firstBrush.Color]);
        SceneInputOperations.Link(unusedInput, [firstShape.Opacity]);

        var joinedShape = new RectShape();
        var reversedShape = new RectShape();
        var partlyShape = new RectShape();
        Element secondElement = harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4));
        secondElement.AddObject(joinedShape);
        secondElement.AddObject(reversedShape);
        secondElement.AddObject(partlyShape);
        SceneInputOperations.Link(sizeInput, [joinedShape.Width, joinedShape.Height]);
        SceneInputOperations.Link(sizeInput, [reversedShape.Height, reversedShape.Width]);
        SceneInputOperations.Link(sizeInput, [partlyShape.Width, partlyShape.Height]);
        partlyShape.Height.Expression = null;

        IReadOnlyList<IReadOnlyList<IProperty>> colorRows = SceneInputOperations.FindFollowers(scene, colorInput);
        IReadOnlyList<IReadOnlyList<IProperty>> sizeRows = SceneInputOperations.FindFollowers(scene, sizeInput);
        IReadOnlyList<IReadOnlyList<IProperty>> unusedRows = SceneInputOperations.FindFollowers(scene, unusedInput);
        Assert.Multiple(() =>
        {
            Assert.That(colorRows, Has.Count.EqualTo(1));
            Assert.That(colorRows[0], Is.EqualTo(new IProperty[] { firstBrush.Color }));
            Assert.That(unusedRows, Has.Count.EqualTo(1));
            Assert.That(unusedRows[0], Is.EqualTo(new IProperty[] { firstShape.Opacity }));
            Assert.That(SceneInputOperations.FindFollowers(scene, SceneInputOperations.Create(
                scene, [new RectShape().Opacity], MediaTime.Zero)), Is.Empty);
            Assert.That(sizeRows, Has.Count.EqualTo(4));
            Assert.That(sizeRows[0], Is.EqualTo(new IProperty[] { joinedShape.Width, joinedShape.Height }));
            Assert.That(sizeRows[1], Is.EqualTo(new IProperty[] { reversedShape.Width }));
            Assert.That(sizeRows[2], Is.EqualTo(new IProperty[] { reversedShape.Height }));
            Assert.That(sizeRows[3], Is.EqualTo(new IProperty[] { partlyShape.Width }));
        });
    }

    [Test]
    public void Values_of_other_inputs_are_followers_too_and_take_what_they_show_on_delete()
    {
        using var harness = new SceneHistoryHarness("scene-input-operations-input-followers");
        Scene scene = SceneOf(harness);
        var shape = new RectShape { Opacity = { Value = 40 }, Fill = { Value = new SolidColorBrush(Colors.Red) } };
        harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4)).AddObject(shape);
        SceneInput first = SceneInputOperations.Create(scene, [shape.Opacity], MediaTime.Zero);
        SceneInput second = SceneInputOperations.Create(scene, [shape.Opacity], MediaTime.Zero);
        SceneInput color = SceneInputOperations.Create(scene, [((SolidColorBrush)shape.Fill.Value!).Color], MediaTime.Zero);
        var secondValue = (RectShape)second.Holder.Value!;
        secondValue.Opacity.Expression = new ReferenceExpression<float>(first.Holder.Value!.Id.Value, nameof(RectShape.Opacity));
        // An input of a whole brush, as a document can have.
        var brush = new SolidColorBrush(Colors.Blue);
        scene.Inputs.Add(new SceneInput
        {
            PropertyNames = { nameof(RectShape.Fill) },
            Holder = { Value = new RectShape { Fill = { Value = brush } } },
        });
        SceneInputOperations.Link(color, [brush.Color]);

        Assert.Multiple(() =>
        {
            Assert.That(SceneInputOperations.FindFollowers(scene, first), Is.EqualTo(new[] { new IProperty[] { secondValue.Opacity } }));
            Assert.That(SceneInputOperations.FindFollowers(scene, color), Is.EqualTo(new[] { new IProperty[] { brush.Color } }));
        });

        SceneInputOperations.Delete(scene, first, MediaTime.Zero);
        SceneInputOperations.Delete(scene, color, MediaTime.Zero);
        Assert.Multiple(() =>
        {
            Assert.That(secondValue.Opacity.HasExpression, Is.False);
            Assert.That(secondValue.Opacity.Value, Is.EqualTo(40f));
            Assert.That(brush.Color.HasExpression, Is.False);
            Assert.That(brush.Color.Value, Is.EqualTo(Colors.Red));
        });
    }

    [Test]
    public void An_object_with_properties_of_its_own_cannot_link_but_a_file_can()
    {
        using var harness = new SceneHistoryHarness("scene-input-operations-objects");
        Scene scene = SceneOf(harness);
        var shape = new RectShape();
        var image = new SourceImage();
        Element element = harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4));
        element.AddObject(shape);
        element.AddObject(image);

        Assert.Multiple(() =>
        {
            Assert.That(SceneInputOperations.CanLink(scene, [shape.Fill]), Is.False);
            Assert.That(SceneInputOperations.CanLink(scene, [shape.Transform]), Is.False);
            Assert.That(SceneInputOperations.CanLink(scene, [image.Source]), Is.True);
        });
    }

    [Test]
    public void Delete_gives_followers_what_they_show_and_undo_restores_the_scene_in_one_step()
    {
        using var harness = new SceneHistoryHarness("scene-input-operations-delete");
        Scene scene = SceneOf(harness);
        var shape = new RectShape();
        Element element = harness.AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(4));
        element.AddObject(shape);
        shape.Width.SetKeyFrameAnimation(Animation(0, 10, 1, 30));
        shape.Height.SetKeyFrameAnimation(Animation(0, 20, 1, 40));
        IProperty[] properties = [shape.Width, shape.Height];
        float[] widthBefore = EvaluateAt(shape.Width, 2, 2.5, 3);
        float[] heightBefore = EvaluateAt(shape.Height, 2, 2.5, 3);
        SceneInput input = SceneInputOperations.Create(scene, properties, MediaTime.FromSeconds(2));
        SceneInputOperations.Link(input, properties);
        harness.History.Commit("setup");
        JsonObject before = Serialize(scene);
        int count = harness.History.UndoCount;

        IReadOnlyList<Element> locked = SceneInputOperations.Delete(scene, input, MediaTime.FromSeconds(2));
        harness.History.Commit(CommandNames.DeleteSceneInput);
        JsonObject after = Serialize(scene);
        Assert.Multiple(() =>
        {
            Assert.That(locked, Is.Empty);
            Assert.That(scene.Inputs, Is.Empty);
            Assert.That(shape.Width.HasExpression, Is.False);
            Assert.That(shape.Height.HasExpression, Is.False);
            Assert.That(EvaluateAt(shape.Width, 2, 2.5, 3), Is.EqualTo(widthBefore));
            Assert.That(EvaluateAt(shape.Height, 2, 2.5, 3), Is.EqualTo(heightBefore));
            Assert.That(harness.History.UndoCount, Is.EqualTo(count + 1));
        });

        Assert.That(harness.History.Undo(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(JsonNode.DeepEquals(before, Serialize(scene)), Is.True);
            Assert.That(scene.Inputs, Has.Count.EqualTo(1));
            Assert.That(shape.Width.HasExpression, Is.True);
            Assert.That(shape.Height.HasExpression, Is.True);
            Assert.That(EvaluateAt(shape.Width, 2, 2.5, 3), Is.EqualTo(widthBefore));
            Assert.That(EvaluateAt(shape.Height, 2, 2.5, 3), Is.EqualTo(heightBefore));
        });
        Assert.That(harness.History.Redo(), Is.True);
        Assert.That(JsonNode.DeepEquals(after, Serialize(scene)), Is.True);
    }

    [Test]
    public void Release_gives_the_property_what_it_shows_and_removes_an_input_that_nothing_else_follows()
    {
        using var harness = new SceneHistoryHarness("scene-input-release");
        Scene scene = SceneOf(harness);
        var first = new RectShape { Opacity = { Value = 40 } };
        var second = new RectShape { Opacity = { Value = 80 } };
        harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4)).AddObject(first);
        harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4)).AddObject(second);
        SceneInput input = SceneInputOperations.Create(scene, [first.Opacity], MediaTime.Zero, "Look");
        SceneInputOperations.Link(input, [first.Opacity]);
        SceneInputOperations.Link(input, [second.Opacity]);
        Assert.That(input.Name.Value, Does.EndWith("Look"), "The row's name takes the place of the property's.");

        bool removedWithFollower = SceneInputOperations.Release(scene, input, [second.Opacity], MediaTime.Zero);
        Assert.Multiple(() =>
        {
            Assert.That(removedWithFollower, Is.False);
            Assert.That(scene.Inputs, Is.EqualTo(new[] { input }));
            Assert.That(second.Opacity.HasExpression, Is.False);
            Assert.That(second.Opacity.Value, Is.EqualTo(40));
        });

        Assert.That(SceneInputOperations.Release(scene, input, [first.Opacity], MediaTime.Zero), Is.True);
        Assert.That(scene.Inputs, Is.Empty);
        Assert.That(first.Opacity.Value, Is.EqualTo(40));
    }

    [Test]
    public void CountFollowed_counts_each_input_once_with_those_of_nested_objects()
    {
        using var harness = new SceneHistoryHarness("scene-input-count");
        Scene scene = SceneOf(harness);
        var blur = new Blur();
        var shape = new RectShape { FilterEffect = { Value = new FilterEffectGroup { Children = { blur } } } };
        Element element = harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4));
        element.AddObject(shape);
        Element other = harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4));
        other.AddObject(new RectShape());
        Assert.That(SceneInputOperations.CountFollowed(scene, element), Is.Zero);

        foreach (IProperty[] row in new IProperty[][] { [shape.Width, shape.Height], [blur.Sigma] })
            SceneInputOperations.Link(SceneInputOperations.Create(scene, row, MediaTime.Zero), row);

        Assert.Multiple(() =>
        {
            Assert.That(SceneInputOperations.CountFollowed(scene, element), Is.EqualTo(2));
            Assert.That(SceneInputOperations.CountFollowed(scene, other), Is.Zero);
        });
    }

    [Test]
    public void Delete_with_a_locked_element_or_locked_layer_changes_nothing_and_gives_the_element()
    {
        using var harness = new SceneHistoryHarness("scene-input-operations-delete-locked");
        Scene scene = SceneOf(harness);
        var shape = new RectShape();
        Element element = harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4));
        element.Name.Value = "Locked";
        element.AddObject(shape);
        shape.Opacity.SetKeyFrameAnimation(Animation(0, 10, 1, 30));
        IProperty[] properties = [shape.Opacity];
        SceneInput input = SceneInputOperations.Create(scene, properties, MediaTime.Zero);
        SceneInputOperations.Link(input, properties);
        element.IsLocked.Value = true;
        harness.History.Commit("element lock");
        JsonObject elementLocked = Serialize(scene);
        int count = harness.History.UndoCount;

        IReadOnlyList<Element> refused = SceneInputOperations.Delete(scene, input, MediaTime.Zero);
        Assert.Multiple(() =>
        {
            Assert.That(refused, Is.EqualTo(new[] { element }));
            Assert.That(JsonNode.DeepEquals(elementLocked, Serialize(scene)), Is.True);
            Assert.That(scene.Inputs, Does.Contain(input));
            Assert.That(shape.Opacity.HasExpression, Is.True);
            Assert.That(harness.History.UndoCount, Is.EqualTo(count));
        });

        element.IsLocked.Value = false;
        TimelineLayer layer = harness.AddLayer(0);
        layer.IsLocked.Value = true;
        harness.History.Commit("layer lock");
        JsonObject layerLocked = Serialize(scene);
        count = harness.History.UndoCount;

        refused = SceneInputOperations.Delete(scene, input, MediaTime.Zero);
        Assert.Multiple(() =>
        {
            Assert.That(refused, Is.EqualTo(new[] { element }));
            Assert.That(JsonNode.DeepEquals(layerLocked, Serialize(scene)), Is.True);
            Assert.That(scene.Inputs, Does.Contain(input));
            Assert.That(shape.Opacity.HasExpression, Is.True);
            Assert.That(harness.History.UndoCount, Is.EqualTo(count));
        });
    }

    [Test]
    public void Delete_takes_the_links_to_an_input_of_a_missing_type_away()
    {
        using var harness = new SceneHistoryHarness("scene-input-operations-delete-missing");
        Scene scene = SceneOf(harness);
        var shape = new RectShape { Opacity = { Value = 30 } };
        Element element = harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4));
        element.AddObject(shape);
        SceneInput input = SceneInputOperations.Create(scene, [shape.Opacity], MediaTime.Zero);
        SceneInputOperations.Link(input, [shape.Opacity]);
        input.Holder.Value = new FallbackEngineObject { Id = { Value = input.Holder.Value!.Id.Value } };
        element.IsLocked.Value = true;

        IReadOnlyList<Element> refused = SceneInputOperations.Delete(scene, input, MediaTime.Zero);
        Assert.Multiple(() =>
        {
            Assert.That(refused, Is.EqualTo(new[] { element }));
            Assert.That(scene.Inputs, Does.Contain(input));
            Assert.That(shape.Opacity.HasExpression, Is.True);
        });

        element.IsLocked.Value = false;
        IReadOnlyList<Element> locked = SceneInputOperations.Delete(scene, input, MediaTime.Zero);
        Assert.Multiple(() =>
        {
            Assert.That(locked, Is.Empty);
            Assert.That(scene.Inputs, Is.Empty);
            Assert.That(shape.Opacity.HasExpression, Is.False);
            Assert.That(shape.Opacity.Value, Is.EqualTo(30f));
        });
    }

    private static KeyFrameAnimation<float> Animation(
        double firstSeconds, float first, double secondSeconds, float second, bool useGlobalClock = false)
    {
        var animation = new KeyFrameAnimation<float> { UseGlobalClock = { Value = useGlobalClock } };
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(firstSeconds) },
            Value = { Value = first },
            Easing = { Value = new LinearEasing() },
        });
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(secondSeconds) },
            Value = { Value = second },
            Easing = { Value = new LinearEasing() },
        });
        return animation;
    }

    private static KeyFrameAnimation<Point> PointAnimation(
        double firstSeconds, Point first, double secondSeconds, Point second)
    {
        var animation = new KeyFrameAnimation<Point>();
        animation.KeyFrames.Add(new KeyFrame<Point>
        {
            KeyTime = { Value = MediaTime.FromSeconds(firstSeconds) },
            Value = { Value = first },
            Easing = { Value = new LinearEasing() },
        });
        animation.KeyFrames.Add(new KeyFrame<Point>
        {
            KeyTime = { Value = MediaTime.FromSeconds(secondSeconds) },
            Value = { Value = second },
            Easing = { Value = new LinearEasing() },
        });
        return animation;
    }

    private static float[] EvaluateAt(IProperty property, params double[] seconds)
        => [.. seconds.Select(second => Evaluate(property, second))];

    private static float Evaluate(IProperty property, double seconds)
        => property is IExpressionProperty<float> typed
            ? typed.Evaluate(new EvaluationContext(MediaTime.FromSeconds(seconds)))
            : (float)property.Value!;

    private static Point[] EvaluatePoints(IProperty property, params double[] seconds)
        => [.. seconds.Select(second => ((IExpressionProperty<Point>)property)
            .Evaluate(new EvaluationContext(MediaTime.FromSeconds(second))))];

    private static JsonObject Serialize(Scene scene)
        => CoreSerializer.SerializeToJsonObject(scene, new CoreSerializerOptions
        {
            Mode = CoreSerializationMode.EmbedReferencedObjects,
        });
}
