using System.Reflection;
using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.AudioVisualizers;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Particles;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Primitives;
using Beutl.Graphics3D.Textures;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using PointRow = Beutl.Editor.Components.PropertyEditors.ViewModels.CombinedEditorViewModel<float, Beutl.Graphics.Point, (float, float)>;

namespace Beutl.HeadlessUITests;

// Whether the properties of a CombinedEditorAttribute start apart or as one row.
[TestFixture]
public sealed class CombinedEditorDefaultTests
{
    [TestCase(typeof(RectShape), true)]
    [TestCase(typeof(RectGeometry), true)]
    [TestCase(typeof(EllipseShape), true)]
    [TestCase(typeof(EllipseGeometry), true)]
    [TestCase(typeof(RoundedRectShape), true)]
    [TestCase(typeof(RoundedRectGeometry), true)]
    [TestCase(typeof(TranslateTransform), true)]
    [TestCase(typeof(SkewTransform), true)]
    [TestCase(typeof(ScaleTransform), true)]
    [TestCase(typeof(DisplacementMapTranslateTransform), true)]
    [TestCase(typeof(DisplacementMapScaleTransform), true)]
    [TestCase(typeof(DisplacementMapRotationTransform), true)]
    [TestCase(typeof(Plane3D), true)]
    [TestCase(typeof(PlaneMesh), true)]
    [TestCase(typeof(AudioVisualizerDrawable), true)]
    [TestCase(typeof(CSharpScriptDrawable), true)]
    [TestCase(typeof(HtmlClip), true)]
    [TestCase(typeof(Erode), false)]
    [TestCase(typeof(Dilate), false)]
    [TestCase(typeof(ShakeEffect), false)]
    [TestCase(typeof(ParticleEmitter), false)]
    [TestCase(typeof(Scene3D), false)]
    [TestCase(typeof(DrawableTextureSource), false)]
    [TestCase(typeof(Rotation3DTransform), false)]
    public void The_attribute_says_how_the_properties_start(Type type, bool separated)
    {
        CombinedEditorAttribute[] attributes =
            [.. type.GetProperties().Select(property => property.GetCustomAttribute<CombinedEditorAttribute>()).OfType<CombinedEditorAttribute>()];
        Assert.That(attributes, Is.Not.Empty);
        Assert.That(attributes.Select(attribute => attribute.IsSeparatedByDefault), Is.All.EqualTo(separated));
    }

    [AvaloniaTest]
    public void Properties_that_start_apart_can_be_joined_and_the_choice_is_saved()
    {
        using PointRow row = Create(new TranslateTransform());
        Assert.That(IsSeparated(row), Is.True);
        Assert.That(row.CanUnseparateComponents.Value, Is.True);

        var unchosen = new JsonObject();
        row.WriteToJson(unchosen);
        Assert.That(unchosen, Is.Empty, "Only a choice is saved.");

        row.UnseparateComponents();
        Assert.That(IsSeparated(row), Is.False);
        var chosen = new JsonObject();
        row.WriteToJson(chosen);

        using PointRow restored = Create(new TranslateTransform());
        restored.ReadFromJson(new JsonObject { ["KeepsSeparated"] = false });
        Assert.That(IsSeparated(restored), Is.True, "What earlier versions saved for every row is no choice.");
        restored.ReadFromJson(chosen);
        Assert.That(IsSeparated(restored), Is.False);
    }

    [AvaloniaTest]
    public void Properties_with_one_shared_expression_start_as_one()
    {
        var transform = new TranslateTransform();
        Assert.That(ComponentExpression<Point, float>.TryParse("new Point(1, 2)", out IExpression<float>[]? expressions, out _), Is.True);
        transform.X.Expression = expressions![0];
        transform.Y.Expression = expressions[1];

        PropertyPair pair = PropertyPair.Find(transform.X)!;
        Assert.That(pair.IsSeparated.Value, Is.False);
        using PointRow row = Create(transform);
        row.ReadFromJson(new JsonObject { ["KeepsSeparated"] = true });
        Assert.That(pair.IsSeparated.Value, Is.True, "The user's choice holds, also one that an earlier version saved.");
    }

    [AvaloniaTest]
    public void A_scene_input_that_holds_the_properties_starts_as_one()
    {
        var shape = new RectShape();
        var input = new SceneInput { Holder = { Value = shape } };
        input.PropertyNames.Add(nameof(RectShape.Width));
        input.PropertyNames.Add(nameof(RectShape.Height));
        Assert.That(PropertyPair.Find(shape.Width)!.IsSeparated.Value, Is.False);
    }

    private static PointRow Create(EngineObject owner)
    {
        var contexts = new List<IPropertyEditorContext>();
        PropertyEditorResolver.CreateContexts(
            PropertyAdapterFactory.CreateAdapters(owner), [PropertyEditorExtension.Instance], PropertyEditorSurface.Panel, contexts.Add);
        PointRow row = contexts.OfType<PointRow>().Single();
        foreach (IPropertyEditorContext context in contexts)
        {
            if (!ReferenceEquals(context, row)) context.Dispose();
        }

        return row;
    }

    private static bool IsSeparated(PropertyEditorViewModel row)
    {
        HeadlessTestHelpers.Settle();
        return row.IsSeparated;
    }
}
