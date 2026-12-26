using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.ProjectSystem;

[TestFixture]
public class SceneInputTests
{
    private const string MissingHolderType = "[Missing.Plugin]Missing.Namespace:MissingHolder";

    [Test]
    public void Linked_properties_follow_the_input_for_a_number_a_text_and_an_image()
    {
        var scene = new Scene(64, 64, "scene");

        var numberHolder = new RectShape { Width = { Value = 42 } };
        SceneInput numberInput = AddInput(scene, "Width", numberHolder, nameof(RectShape.Width));
        var first = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(numberHolder.Id.Value, nameof(RectShape.Width)) },
        };
        var second = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(numberHolder.Id.Value, nameof(RectShape.Width)) },
        };
        AddElement(scene, first);
        AddElement(scene, second);

        var textHolder = new TextBlock { Text = { Value = "hello" } };
        AddInput(scene, "Text", textHolder, nameof(TextBlock.Text));
        var text = new TextBlock
        {
            Text = { Expression = new ReferenceExpression<string?>(textHolder.Id.Value, nameof(TextBlock.Text)) },
        };
        AddElement(scene, text);

        var image = new ImageSource();
        var imageHolder = new SourceImage { Source = { Value = image } };
        AddInput(scene, "Image", imageHolder, nameof(SourceImage.Source));
        var imageSource = new SourceImage
        {
            Source =
            {
                Expression = new ReferenceExpression<ImageSource?>(imageHolder.Id.Value, nameof(SourceImage.Source)),
            },
        };
        AddElement(scene, imageSource);

        var context = new EvaluationContext(MediaTime.Zero);
        Assert.Multiple(() =>
        {
            Assert.That(first.Width.Evaluate(context), Is.EqualTo(42));
            Assert.That(second.Width.Evaluate(context), Is.EqualTo(42));
            Assert.That(text.Text.Evaluate(context), Is.EqualTo("hello"));
            Assert.That(imageSource.Source.Evaluate(context), Is.SameAs(image));
            Assert.That(SceneInput.Find(numberHolder.Width), Is.SameAs(numberInput));
        });

        numberHolder.Width.Value = 64;
        textHolder.Text.Value = "changed";
        Assert.Multiple(() =>
        {
            Assert.That(first.Width.Evaluate(context), Is.EqualTo(64));
            Assert.That(second.Width.Evaluate(context), Is.EqualTo(64));
            Assert.That(text.Text.Evaluate(context), Is.EqualTo("changed"));
        });
    }

    [Test]
    public void Input_keyframes_count_in_scene_time()
    {
        var scene = new Scene(64, 64, "scene");
        var holder = new RectShape();
        AddInput(scene, "Width", holder, nameof(RectShape.Width));
        holder.Width.SetKeyFrameAnimation(CreateWidthAnimation(100, 1100, 10));
        var shape = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(holder.Id.Value, nameof(RectShape.Width)) },
        };
        Element element = AddElement(scene, shape, MediaTime.FromSeconds(5), MediaTime.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(
                holder.TimeRange.Value,
                Is.EqualTo(new TimeRange(MediaTime.Zero, MediaTime.Zero)),
                "A holder is not below an EngineObject, so its keyframes count in scene time."
            );
            Assert.That(shape.Width.Evaluate(new EvaluationContext(MediaTime.FromSeconds(5))), Is.EqualTo(600));
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
        });
    }

    [Test]
    public void A_placed_scene_reads_the_input_at_scene_time()
    {
        var project = new Project();
        _ = new BeutlApplication { Projects = { project } };
        var inner = new Scene(100, 100, "inner")
        {
            Uri = new Uri(Path.Combine(Path.GetTempPath(), $"beutl_input_inner_{Guid.NewGuid():N}.scene")),
            Start = { Value = MediaTime.Zero },
            Duration = { Value = MediaTime.FromSeconds(10) },
        };
        project.Items.Add(inner);
        var holder = new RectShape();
        AddInput(inner, "Width", holder, nameof(RectShape.Width));
        holder.Width.SetKeyFrameAnimation(CreateWidthAnimation(100, 1100, 10));
        var shape = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(holder.Id.Value, nameof(RectShape.Width)) },
        };
        AddElement(inner, shape, MediaTime.FromSeconds(5), MediaTime.FromSeconds(5));

        var outer = new Scene(100, 100, "outer")
        {
            Uri = new Uri(Path.Combine(Path.GetTempPath(), $"beutl_input_outer_{Guid.NewGuid():N}.scene")),
            Start = { Value = MediaTime.Zero },
            Duration = { Value = MediaTime.FromSeconds(10) },
        };
        project.Items.Add(outer);
        var drawable = new SceneDrawable
        {
            ReferencedScene = { Expression = SceneReferenceTestHelper.Create(outer, inner) },
        };
        AddElement(outer, drawable, MediaTime.Zero, MediaTime.FromSeconds(10));

        using var compositor = new SceneCompositor(outer, TestFonts.RenderServices)
        {
            DisableResourceShare = true,
            ForceOriginalSource = true,
        };

        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.FromSeconds(5));
        var sceneDrawable = (SceneDrawable.Resource)frame.Objects.Single();
        CompositionFrame innerFrame = sceneDrawable.Frame!.Value;
        Assert.That(((RectShape.Resource)innerFrame.Objects.Single()).Width, Is.EqualTo(600));
    }

    [Test]
    public void Edited_is_raised_by_a_value_and_a_keyframe_but_not_by_the_name()
    {
        var scene = new Scene(64, 64, "scene");
        var holder = new RectShape { Width = { Value = 10 } };
        SceneInput input = AddInput(scene, "Width", holder, nameof(RectShape.Width));
        int edits = 0;
        scene.Edited += (_, _) => edits++;

        holder.Width.Value = 20;
        Assert.That(edits, Is.EqualTo(1));

        var animation = CreateWidthAnimation(20, 100, 4);
        holder.Width.SetKeyFrameAnimation(animation);
        edits = 0;
        ((KeyFrame<float>)animation.KeyFrames[0]).Value.Value = 30;
        Assert.That(edits, Is.EqualTo(1));
        edits = 0;
        animation.KeyFrames[0].KeyTime.Value = MediaTime.FromSeconds(1);
        Assert.That(edits, Is.EqualTo(1));

        edits = 0;
        input.Name.Value = "Renamed";
        Assert.That(edits, Is.Zero);
    }

    [Test]
    public void A_placed_scene_hears_an_edit_of_its_input()
    {
        var outer = new Scene(64, 48, "outer");
        var inner = new Scene(64, 48, "inner");
        var holder = new RectShape { Width = { Value = 10 } };
        AddInput(inner, "Width", holder, nameof(RectShape.Width));
        var shape = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(holder.Id.Value, nameof(RectShape.Width)) },
        };
        AddElement(inner, shape, MediaTime.Zero, MediaTime.FromSeconds(10));
        var drawable = new SceneDrawable
        {
            ReferencedScene = { Expression = SceneReferenceTestHelper.Create(outer, inner) },
        };
        Element outerElement = AddElement(outer, drawable, MediaTime.Zero, MediaTime.FromSeconds(1));

        using var compositor = new SceneCompositor(outer, TestFonts.RenderServices);
        var edits = new List<ElementEditedEventArgs>();
        compositor.NestedSceneEdited += (_, e) => edits.Add(e);
        compositor.EvaluateGraphics(MediaTime.Zero);

        holder.Width.Value = 20;

        Assert.That(edits.Single().AffectedRange, Is.EqualTo(new[] { outerElement.Range }));
    }

    [Test]
    public void Saving_and_loading_keeps_the_input_and_writes_only_the_holder_value_property()
    {
        var scene = new Scene(64, 64, "scene");
        var holder = new RectShape { Width = { Value = 10 } };
        holder.Width.SetKeyFrameAnimation(CreateWidthAnimation(10, 110, 10));
        SceneInput input = AddInput(scene, "Shared width", holder, nameof(RectShape.Width));
        var shape = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(holder.Id.Value, nameof(RectShape.Width)) },
        };
        AddElement(scene, shape);

        JsonObject json = SerializeScene(scene);
        JsonObject holderJson = json[nameof(Scene.Inputs)]![0]!["Holder"]!.AsObject();
        Scene loaded = (Scene)CoreSerializer.DeserializeFromJsonObject(json, typeof(Scene));
        SceneInput loadedInput = loaded.Inputs.Single();
        var loadedHolder = (RectShape)loadedInput.Holder.Value!;
        var loadedShape = (RectShape)loaded.Children.Single().Objects.Single();

        Assert.Multiple(() =>
        {
            Assert.That(json.ContainsKey(nameof(Scene.Inputs)), Is.True);
            Assert.That(
                holderJson.Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "Id", "Name", "Animations", "Expressions", nameof(RectShape.Width), "$type" })
            );
            Assert.That(holderJson.ContainsKey(nameof(EngineObject.IsEnabled)), Is.False);
            Assert.That(holderJson.ContainsKey(nameof(RectShape.Height)), Is.False);
            Assert.That(loadedInput.Name.Value, Is.EqualTo("Shared width"));
            Assert.That(loadedInput.PropertyNames, Is.EqualTo(new[] { nameof(RectShape.Width) }));
            Assert.That(loadedInput.GetValueProperties().Single(), Is.SameAs(loadedHolder.Width));
            Assert.That(loadedHolder.Width.GetKeyFrameAnimation()!.KeyFrames, Has.Count.EqualTo(2));
            Assert.That(loadedShape.Width.Expression, Is.InstanceOf<ReferenceExpression<float>>());
            var reference = (ReferenceExpression<float>)loadedShape.Width.Expression!;
            Assert.That(reference.ObjectId, Is.EqualTo(loadedHolder.Id.Value));
            Assert.That(reference.PropertyPath, Is.EqualTo(nameof(RectShape.Width)));
            Assert.That(loadedShape.Width.Evaluate(new EvaluationContext(MediaTime.FromSeconds(5))), Is.EqualTo(60));
        });

        JsonObject plain = SerializeScene(new Scene());
        Assert.That(plain.ContainsKey(nameof(Scene.Inputs)), Is.False);
    }

    [Test]
    public void A_holder_of_a_missing_type_survives_load_and_save_unchanged()
    {
        var scene = new Scene(64, 64, "scene");
        var holder = new TextBlock { Text = { Value = "Hello" } };
        AddInput(scene, "Text", holder, nameof(TextBlock.Text));
        JsonObject json = SerializeScene(scene);
        JsonObject holderJson = json[nameof(Scene.Inputs)]![0]!["Holder"]!.AsObject();
        holderJson["$type"] = MissingHolderType;
        JsonNode expected = holderJson.DeepClone();

        Scene loaded = (Scene)CoreSerializer.DeserializeFromJsonObject(json, typeof(Scene));
        SceneInput loadedInput = loaded.Inputs.Single();
        JsonObject saved = SerializeScene(loaded);

        Assert.Multiple(() =>
        {
            Assert.That(loadedInput.Holder.Value, Is.InstanceOf<IFallback>());
            Assert.That(loadedInput.Holder.Value!.Id.Value, Is.EqualTo(holder.Id.Value), "The links name the holder.");
            Assert.That(loadedInput.GetValueProperties(), Is.Empty);
            Assert.That(JsonNode.DeepEquals(saved[nameof(Scene.Inputs)]![0]!["Holder"], expected), Is.True);
        });
    }

    [Test]
    public void Duplicating_an_element_keeps_the_link_and_a_scene_copy_links_its_own_holder()
    {
        var scene = new Scene(64, 64, "scene");
        var holder = new RectShape { Width = { Value = 12 } };
        SceneInput input = AddInput(scene, "Width", holder, nameof(RectShape.Width));
        var shape = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(holder.Id.Value, nameof(RectShape.Width)) },
        };
        Element element = AddElement(scene, shape);

        ObjectRegenerator.Regenerate(element, out Element elementCopy);
        scene.Children.Add(elementCopy);
        var copiedShape = (RectShape)elementCopy.Objects.Single();

        ObjectRegenerator.Regenerate(scene, out Scene sceneCopy);
        SceneInput copiedInput = sceneCopy.Inputs.Single();
        var sceneCopyShape = (RectShape)sceneCopy.Children.First().Objects.Single();

        Assert.Multiple(() =>
        {
            Assert.That(((IReferenceExpression)copiedShape.Width.Expression!).ObjectId, Is.EqualTo(holder.Id.Value));
            Assert.That(copiedShape.Width.Evaluate(new EvaluationContext(MediaTime.Zero)), Is.EqualTo(12));
            Assert.That(copiedInput, Is.Not.SameAs(input));
            Assert.That(copiedInput.Id.Value, Is.Not.EqualTo(input.Id.Value));
            Assert.That(copiedInput.Holder.Value!.Id.Value, Is.Not.EqualTo(holder.Id.Value));
            Assert.That(
                ((IReferenceExpression)sceneCopyShape.Width.Expression!).ObjectId,
                Is.EqualTo(copiedInput.Holder.Value!.Id.Value)
            );
            Assert.That(sceneCopyShape.Width.Evaluate(new EvaluationContext(MediaTime.Zero)), Is.EqualTo(12));
            Assert.That(((IReferenceExpression)shape.Width.Expression!).ObjectId, Is.EqualTo(holder.Id.Value));
        });
    }

    [Test]
    public void Find_and_GetValueProperties_follow_the_property_names()
    {
        var scene = new Scene(64, 64, "scene");
        var holder = new RectShape();
        SceneInput input = AddInput(scene, "Size", holder, nameof(RectShape.Height));
        input.PropertyNames.Add(nameof(RectShape.Width));

        Assert.Multiple(() =>
        {
            Assert.That(input.GetValueProperties(), Is.EqualTo(new IProperty[] { holder.Height, holder.Width }));
            Assert.That(SceneInput.Find(holder.Height), Is.SameAs(input));
            Assert.That(SceneInput.Find(holder.Width), Is.SameAs(input));
            Assert.That(SceneInput.Find(holder.Fill), Is.Null);
            Assert.That(SceneInput.Find(new RectShape().Width), Is.Null);
        });

        input.PropertyNames.Clear();
        input.PropertyNames.Add(nameof(RectShape.Width));

        Assert.Multiple(() =>
        {
            Assert.That(input.GetValueProperties(), Is.EqualTo(new IProperty[] { holder.Width }));
            Assert.That(SceneInput.Find(holder.Height), Is.Null);
            Assert.That(SceneInput.Find(holder.Width), Is.SameAs(input));
            JsonObject holderJson = CoreSerializer.SerializeToJsonObject(input)["Holder"]!.AsObject();
            Assert.That(holderJson.ContainsKey(nameof(RectShape.Width)), Is.True);
            Assert.That(holderJson.ContainsKey(nameof(RectShape.Height)), Is.False);
        });
    }

    private static SceneInput AddInput(Scene scene, string name, EngineObject holder, params string[] propertyNames)
    {
        var input = new SceneInput { Name = { Value = name } };
        foreach (string propertyName in propertyNames)
        {
            input.PropertyNames.Add(propertyName);
        }

        input.Holder.Value = holder;
        scene.Inputs.Add(input);
        return input;
    }

    private static Element AddElement(Scene scene, EngineObject obj, MediaTime? start = null, MediaTime? length = null)
    {
        var element = new Element
        {
            Start = { Value = start ?? MediaTime.Zero },
            Length = { Value = length ?? MediaTime.FromSeconds(1) },
        };
        element.AddObject(obj);
        scene.Children.Add(element);
        return element;
    }

    private static KeyFrameAnimation<float> CreateWidthAnimation(float first, float last, double durationSeconds)
    {
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(
            new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = first } }
        );
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromSeconds(durationSeconds) },
                Value = { Value = last },
            }
        );
        return animation;
    }

    private static JsonObject SerializeScene(Scene scene) =>
        CoreSerializer.SerializeToJsonObject(
            scene,
            new CoreSerializerOptions { Mode = CoreSerializationMode.EmbedReferencedObjects }
        );
}
