using System.Text.Json.Nodes;
using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.ProjectSystem;

[TestFixture]
public class SceneParametersTests
{
    private GlobalConfiguration _testConfiguration = new();
    private string _basePath = null!;

    private SceneRenderServices RenderServices
        => new(TestFonts.Manager, EditorConfig: _testConfiguration.EditorConfig, ProxyConfig: _testConfiguration.ProxyStoreConfig);

    [SetUp]
    public void SetUp()
    {
        _testConfiguration = new();
        _basePath = Path.Combine(Path.GetTempPath(), $"beutl_scene_parameters_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_basePath);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_basePath)) Directory.Delete(_basePath, recursive: true);
    }

    private sealed record Template(Scene Scene, TextBlock Text, RectShape Rect, SolidColorBrush Brush);

    // A template whose stored values deliberately differ from its parameter defaults, so a
    // default can only show through the parameter, never through the stored property.
    private Template CreateTemplate()
    {
        var scene = new Scene(100, 100, string.Empty)
        {
            Uri = new Uri(Path.Combine(_basePath, "template.scene"))
        };
        var text = new TextBlock { Text = { Value = "Stored" } };
        text.Size.Expression = Expression.Create<float>("GetProp<float>(\"scale\") * 10");
        var brush = new SolidColorBrush(Colors.Red);
        var rect = new RectShape
        {
            Width = { Value = 10f },
            Height = { Value = 20f },
            Fill = { Value = brush }
        };
        SceneDrawableTestHelpers.AddElement(scene, _basePath, text, zIndex: 0);
        SceneDrawableTestHelpers.AddElement(scene, _basePath, rect, zIndex: 1);
        scene.Parameters.Add(new SceneParameter("title", SceneParameterValueKind.String)
            .Bind(text.Id.Value, "Text").WithDefault("Default"));
        scene.Parameters.Add(new SceneParameter("width", SceneParameterValueKind.Number)
            .Bind(rect.Id.Value, "Width").WithDefault(10d));
        scene.Parameters.Add(new SceneParameter("tint", SceneParameterValueKind.Color)
            .Bind(brush.Id.Value, "Color").WithDefault(Colors.Red));
        scene.Parameters.Add(new SceneParameter("tabular", SceneParameterValueKind.Bool)
            .Bind(text.Id.Value, "SplitByCharacters").WithDefault(false));
        scene.Parameters.Add(new SceneParameter("scale", SceneParameterValueKind.Number).WithDefault(2d));
        return new Template(scene, text, rect, brush);
    }

    private Scene CreateOuter(Scene template, params SceneParameterOverride[][] overridesPerInstance)
    {
        var outer = new Scene(100, 100, string.Empty)
        {
            Uri = new Uri(Path.Combine(_basePath, "outer.scene"))
        };
        for (int i = 0; i < overridesPerInstance.Length; i++)
        {
            var drawable = new SceneDrawable();
            drawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(outer, template);
            foreach (SceneParameterOverride parameterOverride in overridesPerInstance[i])
            {
                drawable.ParameterOverrides.Add(parameterOverride);
            }

            SceneDrawableTestHelpers.AddElement(outer, _basePath, drawable, zIndex: i);
        }

        return outer;
    }

    private static (string? Text, float Size, bool Tabular, float Width, Color Tint) ReadInner(SceneDrawable.Resource resource)
    {
        CompositionFrame frame = resource.Frame!.Value;
        var text = frame.Objects.OfType<TextBlock.Resource>().Single();
        var rect = frame.Objects.OfType<RectShape.Resource>().Single();
        var brush = rect.Fill as SolidColorBrush.Resource;
        Assert.That(brush, Is.Not.Null);
        return (text.Text, text.Size, text.SplitByCharacters, rect.Width, brush!.Color);
    }

    // The compositor owns the resources it reconciled, so assertions run inside its lifetime.
    private void EvaluateInstances(Scene outer, Action<SceneDrawable.Resource[]> assertions)
    {
        using var compositor = new SceneCompositor(outer, RenderServices);
        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.FromSeconds(0.5));
        assertions(frame.Objects.OfType<SceneDrawable.Resource>().ToArray());
    }

    [Test]
    public void TwoInstances_OfOneScene_EvaluateWithDifferentOverridesAtTheSameTime()
    {
        Template template = CreateTemplate();
        Scene outer = CreateOuter(template.Scene,
            [
                SceneParameterOverride.Create("title", "Alpha"),
                SceneParameterOverride.Create("width", 30f),
                SceneParameterOverride.Create("tint", Colors.Blue),
                SceneParameterOverride.Create("tabular", true),
                SceneParameterOverride.Create("scale", 3d)
            ],
            [
                SceneParameterOverride.Create("title", "Beta"),
                SceneParameterOverride.Create("width", 60),
                SceneParameterOverride.Create("tint", Colors.Green),
                SceneParameterOverride.Create("scale", 5d)
            ]);

        // Evaluate twice on one compositor: the second frame reconciles the same resources
        // again, so any cross-talk between the instances would show in either reading.
        using (var compositor = new SceneCompositor(outer, RenderServices))
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.FromSeconds(0.5));
                SceneDrawable.Resource[] resources = frame.Objects.OfType<SceneDrawable.Resource>().ToArray();
                Assert.That(resources, Has.Length.EqualTo(2));
                Assert.Multiple(() =>
                {
                    var first = ReadInner(resources[0]);
                    Assert.That(first.Text, Is.EqualTo("Alpha"));
                    Assert.That(first.Width, Is.EqualTo(30f));
                    Assert.That(first.Tint, Is.EqualTo(Colors.Blue));
                    Assert.That(first.Tabular, Is.True);
                    Assert.That(first.Size, Is.EqualTo(30f), "GetProp reads the instance's scale.");

                    var second = ReadInner(resources[1]);
                    Assert.That(second.Text, Is.EqualTo("Beta"));
                    Assert.That(second.Width, Is.EqualTo(60f));
                    Assert.That(second.Tint, Is.EqualTo(Colors.Green));
                    Assert.That(second.Tabular, Is.False, "Unset for this instance: the template default applies.");
                    Assert.That(second.Size, Is.EqualTo(50f));
                });
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(template.Text.Text.Value, Is.EqualTo("Stored"), "Rendering never writes the referenced scene.");
            Assert.That(template.Text.SplitByCharacters.Value, Is.False);
            Assert.That(template.Rect.Width.Value, Is.EqualTo(10f));
            Assert.That(template.Brush.Color.Value, Is.EqualTo(Colors.Red));
        });
    }

    [Test]
    public void InstanceWithoutOverrides_FallsBackToTheTemplateDefaults()
    {
        Template template = CreateTemplate();
        Scene outer = CreateOuter(template.Scene, Array.Empty<SceneParameterOverride>());

        EvaluateInstances(outer, resources =>
        {
            Assert.That(resources, Has.Length.EqualTo(1));
            var inner = ReadInner(resources[0]);
            Assert.Multiple(() =>
            {
                Assert.That(inner.Text, Is.EqualTo("Default"), "The parameter default, not the stored text.");
                Assert.That(inner.Width, Is.EqualTo(10f));
                Assert.That(inner.Tint, Is.EqualTo(Colors.Red));
                Assert.That(inner.Tabular, Is.False);
                Assert.That(inner.Size, Is.EqualTo(20f));
                Assert.That(template.Text.Text.Value, Is.EqualTo("Stored"));
            });
        });
    }

    [Test]
    public void TemplateScene_OnItsOwn_EvaluatesWithItsParameterDefaults()
    {
        Template template = CreateTemplate();
        using var compositor = new SceneCompositor(template.Scene, RenderServices);
        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.FromSeconds(0.5));

        var text = frame.Objects.OfType<TextBlock.Resource>().Single();
        var rect = frame.Objects.OfType<RectShape.Resource>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(text.Text, Is.EqualTo("Default"));
            Assert.That(text.Size, Is.EqualTo(20f));
            Assert.That(rect.Width, Is.EqualTo(10f));
            Assert.That((rect.Fill as SolidColorBrush.Resource)?.Color, Is.EqualTo(Colors.Red));
            Assert.That(template.Text.Text.Value, Is.EqualTo("Stored"));
        });
    }

    [Test]
    public void SceneWithParameters_SerializesAndReadsBack()
    {
        Template template = CreateTemplate();
        var options = new CoreSerializerOptions { Mode = CoreSerializationMode.EmbedReferencedObjects };
        JsonObject json = CoreSerializer.SerializeToJsonObject(template.Scene, options);

        Assert.That(json["Parameters"], Is.Not.Null);
        Assert.That(json["Parameters"]!.AsArray(), Has.Count.EqualTo(5));

        var read = (Scene)CoreSerializer.DeserializeFromJsonObject(json, typeof(Scene), new CoreSerializerOptions
        {
            Mode = CoreSerializationMode.Read | CoreSerializationMode.EmbedReferencedObjects
        });

        Assert.Multiple(() =>
        {
            Assert.That(read.Parameters, Has.Count.EqualTo(5));
            SceneParameter title = read.Parameters.Single(parameter => parameter.ParameterName.Value == "title");
            Assert.That(title.Kind.Value, Is.EqualTo(SceneParameterValueKind.String));
            Assert.That(title.StringValue.Value, Is.EqualTo("Default"));
            Assert.That(title.TargetObjectId.Value, Is.EqualTo(template.Text.Id.Value));
            Assert.That(title.TargetPropertyName.Value, Is.EqualTo("Text"));

            SceneParameter width = read.Parameters.Single(parameter => parameter.ParameterName.Value == "width");
            Assert.That(width.Kind.Value, Is.EqualTo(SceneParameterValueKind.Number));
            Assert.That(width.NumberValue.Value, Is.EqualTo(10d));

            SceneParameter tint = read.Parameters.Single(parameter => parameter.ParameterName.Value == "tint");
            Assert.That(tint.Kind.Value, Is.EqualTo(SceneParameterValueKind.Color));
            Assert.That(tint.ColorValue.Value, Is.EqualTo(Colors.Red));

            SceneParameter scale = read.Parameters.Single(parameter => parameter.ParameterName.Value == "scale");
            Assert.That(scale.TargetObjectId.Value, Is.Null, "An unbound parameter stays readable from expressions only.");
        });
    }

    [Test]
    public void InstanceOverrides_SerializeAndReadBack()
    {
        Template template = CreateTemplate();
        Scene outer = CreateOuter(template.Scene,
            [
                SceneParameterOverride.Create("title", "Alpha"),
                SceneParameterOverride.Create("width", 42d),
                SceneParameterOverride.Create("tint", Colors.Blue),
                SceneParameterOverride.Create("tabular", true)
            ]);

        JsonObject json = CoreSerializer.SerializeToJsonObject(outer,
            new CoreSerializerOptions { Mode = CoreSerializationMode.EmbedReferencedObjects });
        var read = (Scene)CoreSerializer.DeserializeFromJsonObject(json, typeof(Scene), new CoreSerializerOptions
        {
            Mode = CoreSerializationMode.Read | CoreSerializationMode.EmbedReferencedObjects
        });

        SceneDrawable drawable = read.Children.SelectMany(element => element.Objects).OfType<SceneDrawable>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(drawable.ParameterOverrides, Has.Count.EqualTo(4));
            Assert.That(drawable.ParameterOverrides.Single(o => o.ParameterName.Value == "title").StringValue.Value,
                Is.EqualTo("Alpha"));
            Assert.That(drawable.ParameterOverrides.Single(o => o.ParameterName.Value == "width").NumberValue.Value,
                Is.EqualTo(42d));
            Assert.That(drawable.ParameterOverrides.Single(o => o.ParameterName.Value == "tint").ColorValue.Value,
                Is.EqualTo(Colors.Blue));
            Assert.That(drawable.ParameterOverrides.Single(o => o.ParameterName.Value == "tabular").BoolValue.Value,
                Is.True);
        });
    }
}
