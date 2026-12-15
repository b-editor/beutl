using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Composition;
using Beutl.Editor;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Media.Source;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.ProjectSystem;

public class ScenePropertyOverrideTests
{
    [Test]
    public void Placements_evaluate_independent_values_without_editing_the_template()
    {
        var template = new Scene(240, 160, "Template");
        var rect = new RectShape { Width = { Value = 10 } };
        Element sourceClip = AddClip(template, rect);
        rect.Height.Expression = new ReferenceExpression<float>(rect.Id.Value, nameof(RectShape.Width));
        SceneExposedProperty exposed = AddExposure(template, sourceClip, rect);
        var host = new Scene(240, 160, "Host");
        var first = new SceneDrawable();
        var second = new SceneDrawable();
        first.ReferencedScene.Expression = SceneReferenceTestHelper.Create(host, template);
        second.ReferencedScene.Expression = SceneReferenceTestHelper.Create(host, template);
        AddClip(host, first);
        AddClip(host, second, 1);

        Assert.That(first.ResolveSourceScene(), Is.SameAs(template));
        Assert.That(first.TrySetPropertyOverride(exposed.Id.Value, "20"), Is.True);
        Assert.That(second.TrySetPropertyOverride(exposed.Id.Value, "30"), Is.True);
        Assert.That(second.TrySetPropertyOverride(exposed.Id.Value, "-1"), Is.False);
        int edits = 0;
        rect.Width.Edited += (_, _) => edits++;

        using var compositor = new SceneCompositor(host, SceneRenderServices.Empty);
        using var sourceCompositor = new SceneCompositor(template, SceneRenderServices.Empty);
        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.Zero);
        Assert.That(frame.Objects.OfType<SceneDrawable.Resource>().Select(Width), Is.EqualTo(new[] { 20f, 30f }));
        Assert.That(((RectShape.Resource)sourceCompositor.EvaluateGraphics(MediaTime.Zero).Objects.Single()).Width, Is.EqualTo(10));
        Assert.That(frame.Objects.OfType<SceneDrawable.Resource>().Select(Height), Is.EqualTo(new[] { 20f, 30f }));
        Assert.That(rect.Width.Value, Is.EqualTo(10));
        Assert.That(edits, Is.Zero);

        template.ExposedProperties.Clear();
        frame = compositor.EvaluateGraphics(MediaTime.Zero);
        Assert.That(frame.Objects.OfType<SceneDrawable.Resource>().Select(Width), Is.EqualTo(new[] { 10f, 10f }));
        Assert.That(first.PropertyOverrides, Has.Count.EqualTo(1));
        Assert.That(CoreSerializer.SerializeToJsonObject(first).ContainsKey(nameof(SceneDrawable.PropertyOverrides)), Is.False);
    }

    [Test]
    public void Definitions_and_unresolved_placement_values_round_trip()
    {
        var template = new Scene(240, 160, "Template");
        var rect = new RectShape();
        SceneExposedProperty exposed = AddExposure(template, AddClip(template, rect), rect);
        JsonObject sceneJson = CoreSerializer.SerializeToJsonObject(template, new CoreSerializerOptions
        {
            Mode = CoreSerializationMode.Write | CoreSerializationMode.EmbedReferencedObjects
        });
        JsonObject definition = sceneJson[nameof(Scene.ExposedProperties)]!.AsArray().Single()!.AsObject();
        var restoredDefinition = (SceneExposedProperty)CoreSerializer.DeserializeFromJsonObject(definition, typeof(SceneExposedProperty));
        Assert.That(restoredDefinition.Id.Value, Is.EqualTo(exposed.Id.Value));
        Assert.That(restoredDefinition.ObjectId.Value, Is.EqualTo(rect.Id.Value));
        Assert.That(restoredDefinition.PropertyName.Value, Is.EqualTo(nameof(RectShape.Width)));

        var placement = new SceneDrawable();
        placement.PropertyOverrides.Add(new ScenePropertyOverride { ExposureId = { Value = exposed.Id.Value }, JsonValue = { Value = "25" } });
        JsonObject json = CoreSerializer.SerializeToJsonObject(placement);
        var restored = (SceneDrawable)CoreSerializer.DeserializeFromJsonObject(json, typeof(SceneDrawable));
        Assert.That(restored.PropertyOverrides.Single().ExposureId.Value, Is.EqualTo(exposed.Id.Value));
        Assert.That(restored.PropertyOverrides.Single().JsonValue.Value, Is.EqualTo("25"));
    }

    [Test]
    public void Image_override_remains_an_asset_after_moving_the_placement_document()
    {
        DirectoryInfo workspace = Directory.CreateTempSubdirectory();
        try
        {
            string original = Directory.CreateDirectory(Path.Combine(workspace.FullName, "original")).FullName;
            string moved = Path.Combine(workspace.FullName, "moved");
            string image = Path.Combine(original, "photo.png");
            File.WriteAllBytes(image, [1]);
            var template = new Scene(240, 160, "Template");
            var sourceImage = new SourceImage();
            Element sourceClip = AddClip(template, sourceImage);
            var exposure = new SceneExposedProperty
            {
                ElementId = { Value = sourceClip.Id.Value },
                ObjectId = { Value = sourceImage.Id.Value },
                PropertyName = { Value = nameof(SourceImage.Source) },
                DisplayName = { Value = "Photo" }
            };
            template.ExposedProperties.Add(exposure);
            var host = new Scene(240, 160, "Host");
            var placement = new SceneDrawable();
            placement.ReferencedScene.Expression = SceneReferenceTestHelper.Create(host, template);
            Element clip = AddClip(host, placement);
            clip.Uri = new Uri(Path.Combine(original, "placement.belm"));

            Assert.That(placement.TrySetPropertyOverride(exposure.Id.Value, JsonSerializer.Serialize(image)), Is.True);
            Assert.That(placement.PropertyOverrides.Single().SourceImage.Value, Is.TypeOf<ImageSource>());
            Assert.That(ProxySourceEnumerator.EnumerateFileSources((IHierarchical)clip), Does.Contain(image));
            CoreSerializer.StoreToUri(clip, clip.Uri);
            Assert.That(File.ReadAllText(clip.Uri.LocalPath), Does.Not.Contain(original));

            Directory.Move(original, moved);
            Element restored = CoreSerializer.RestoreFromUri<Element>(new Uri(Path.Combine(moved, "placement.belm")));
            var restoredPlacement = (SceneDrawable)restored.Objects.Single();
            ScenePropertyOverride entry = restoredPlacement.PropertyOverrides.Single();
            string expected = Path.Combine(moved, "photo.png");
            Assert.That(entry.SourceImage.Value?.Uri.LocalPath, Is.EqualTo(expected));
            Assert.That(JsonSerializer.Deserialize<string>(entry.GetJsonValue()), Is.EqualTo(expected));
            Assert.That(ProxySourceEnumerator.EnumerateFileSources((IHierarchical)restored), Does.Contain(expected));
            Assert.That(CoreSerializer.Visit(restored, visit => ReferenceEquals(visit.Value, entry.SourceImage.Value)),
                Is.True, "Asset collection uses the serializer's live file source and can relink it.");
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
    }

    private static float Width(SceneDrawable.Resource resource)
        => ((RectShape.Resource)resource.Frame!.Value.Objects.Single()).Width;

    private static float Height(SceneDrawable.Resource resource)
        => ((RectShape.Resource)resource.Frame!.Value.Objects.Single()).Height;

    private static Element AddClip(Scene scene, Beutl.Engine.EngineObject obj, int layer = 0)
    {
        var clip = new Element { Length = { Value = MediaTime.FromSeconds(2) }, ZIndex = { Value = layer } };
        clip.AddObject(obj);
        scene.Children.Add(clip);
        return clip;
    }

    private static SceneExposedProperty AddExposure(Scene scene, Element sourceClip, RectShape rect)
    {
        var exposure = new SceneExposedProperty
        {
            ElementId = { Value = sourceClip.Id.Value },
            ObjectId = { Value = rect.Id.Value },
            PropertyName = { Value = nameof(RectShape.Width) },
            DisplayName = { Value = "Custom width" }
        };
        scene.ExposedProperties.Add(exposure);
        return exposure;
    }
}
