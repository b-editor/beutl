using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;

namespace Beutl.UnitTests.Editor;

[TestFixture]
public sealed class PropertyLinksTests
{
    private BeutlApplication _app = null!;
    private Project _project = null!;
    private Scene _scene = null!;

    [SetUp]
    public void SetUp()
    {
        _scene = new Scene(64, 64, "Scene");
        _project = new Project { Items = { _scene } };
        _app = new BeutlApplication { Projects = { _project } };
    }

    [TearDown]
    public void TearDown()
    {
        _app.Projects.Clear();
    }

    [Test]
    public void Only_the_code_the_link_command_writes_is_a_link()
    {
        RectShape target = AddShape();
        RectShape source = AddShape();
        string code = PropertyPaths.GetPropertyCode(target, target.Opacity);

        Assert.Multiple(() =>
        {
            Assert.That(PropertyLinks.IsLinked(WithExpression(source, code)), Is.True);
            Assert.That(PropertyLinks.IsLinked(WithExpression(source, $"  {code}  ")), Is.True);
            Assert.That(PropertyLinks.IsLinked(WithExpression(source, code.Replace("<float>", "<Single>"))), Is.True);
            Assert.That(
                PropertyLinks.IsLinked(
                    WithExpression(source, $"GetProperty<Single>(\"{{{target.Id.Value}}}.Opacity\")")
                ),
                Is.True
            );
            Assert.That(PropertyLinks.IsLinked(WithExpression(source, $"{code} * 2")), Is.False);
            Assert.That(PropertyLinks.IsLinked(WithExpression(source, $"({code})")), Is.False);
            Assert.That(PropertyLinks.IsLinked(WithExpression(source, $"{code};")), Is.False);
            Assert.That(
                PropertyLinks.IsLinked(
                    WithExpression(source, $"GetProperty<float>(\"{{{target.Id.Value}}}.Opacity\", 1.0)")
                ),
                Is.False
            );
            Assert.That(
                PropertyLinks.IsLinked(
                    WithExpression(source, $"GetProperty<double>(\"{{{target.Id.Value}}}.Opacity\")")
                ),
                Is.False
            );
            Assert.That(
                PropertyLinks.IsLinked(WithExpression(source, "GetProperty<float>(\"not-a-guid.Opacity\")")),
                Is.False
            );
        });
    }

    [Test]
    public void GetPropertyCode_round_trips_for_the_property_types()
    {
        var rect = new RectShape();
        var text = new TextBlock();
        var effect = new DropShadow();
        var image = new SourceImage();

        foreach (
            (CoreObject owner, IProperty property) in new (CoreObject, IProperty)[]
            {
                (rect, rect.Opacity),
                (text, text.Text),
                (effect, effect.Color),
                (text, text.TextAlignment),
                (image, image.Source),
            }
        )
        {
            string code = PropertyPaths.GetPropertyCode(owner, property);

            Assert.That(
                PropertyPaths.TryParseGetPropertyCode(
                    code,
                    property.ValueType,
                    out Guid ownerId,
                    out string? propertyName
                ),
                Is.True,
                code
            );
            Assert.Multiple(() =>
            {
                Assert.That(ownerId, Is.EqualTo(owner.Id.Value));
                Assert.That(propertyName, Is.EqualTo(property.Name));
            });
        }
    }

    [Test]
    public void A_reference_expression_with_a_property_path_is_a_link_and_one_without_is_not()
    {
        RectShape target = AddShape();
        RectShape source = AddShape();

        source.Opacity.Expression = new ReferenceExpression<float>(target.Id.Value, "Opacity");
        Assert.That(PropertyLinks.IsLinked(source.Opacity), Is.True);

        source.Opacity.Expression = new ReferenceExpression<float>(target.Id.Value);
        Assert.That(PropertyLinks.IsLinked(source.Opacity), Is.False);
    }

    [Test]
    public void FindEdited_follows_a_link_a_chain_and_the_property_itself()
    {
        RectShape a = AddShape();
        RectShape b = AddShape();
        RectShape c = AddShape();

        Assert.That(PropertyLinks.FindEdited(a.Opacity), Is.SameAs(a.Opacity));

        Link(a, b);
        Assert.That(PropertyLinks.FindEdited(a.Opacity), Is.SameAs(b.Opacity));
        Assert.That(PropertyLinks.FindEdited(b.Opacity), Is.SameAs(b.Opacity));

        Link(b, c);
        Assert.Multiple(() =>
        {
            Assert.That(PropertyLinks.FindEdited(a.Opacity), Is.SameAs(c.Opacity));
            Assert.That(PropertyLinks.FindEdited(b.Opacity), Is.SameAs(c.Opacity));
            Assert.That(PropertyLinks.FindEdited(c.Opacity), Is.SameAs(c.Opacity));
        });
    }

    [Test]
    public void FindEdited_follows_a_reference_expression_link()
    {
        RectShape a = AddShape();
        RectShape b = AddShape();

        a.Opacity.Expression = new ReferenceExpression<float>(b.Id.Value, "Opacity");

        Assert.That(PropertyLinks.FindEdited(a.Opacity), Is.SameAs(b.Opacity));
    }

    [Test]
    public void FindEdited_returns_null_for_a_cycle_a_missing_object_a_missing_property_another_type_or_another_scene()
    {
        RectShape a = AddShape();
        RectShape b = AddShape();
        Link(a, b);
        Link(b, a);
        Assert.That(PropertyLinks.FindEdited(a.Opacity), Is.Null, "cycle");

        RectShape source = AddShape();
        WithExpression(source, $"GetProperty<float>(\"{{{Guid.NewGuid()}}}.Opacity\")");
        Assert.That(PropertyLinks.FindEdited(source.Opacity), Is.Null, "missing object");

        WithExpression(source, $"GetProperty<float>(\"{{{b.Id.Value}}}.Missing\")");
        Assert.That(PropertyLinks.FindEdited(source.Opacity), Is.Null, "missing property");

        var text = new TextBlock();
        AddElement().AddObject(text);
        WithExpression(source, $"GetProperty<float>(\"{{{text.Id.Value}}}.Text\")");
        Assert.That(PropertyLinks.FindEdited(source.Opacity), Is.Null, "another value type");

        var otherScene = new Scene(64, 64, "Other");
        var otherElement = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(1) },
        };
        var target = new RectShape();
        otherElement.AddObject(target);
        otherScene.Children.Add(otherElement);
        _project.Items.Add(otherScene);
        Link(source, target);
        Assert.That(PropertyLinks.FindEdited(source.Opacity), Is.Null, "another scene");
    }

    [Test]
    public void ObserveEdited_follows_a_changed_link()
    {
        RectShape a = AddShape();
        RectShape b = AddShape();
        RectShape c = AddShape();
        Link(a, b);

        var seen = new List<IProperty?>();
        using IDisposable subscription = PropertyLinks.ObserveEdited(a.Opacity).Subscribe(seen.Add);

        Link(a, c);
        WithExpression(a, null);

        Assert.That(seen, Is.EqualTo(new IProperty?[] { b.Opacity, c.Opacity, a.Opacity }));
    }

    [Test]
    public void ObserveEdited_follows_the_followed_object_being_removed_and_returning()
    {
        RectShape source = AddShape();
        var target = new RectShape();
        Guid targetId = target.Id.Value;
        WithExpression(source, $"GetProperty<float>(\"{{{targetId}}}.Opacity\")");

        var seen = new List<IProperty?>();
        using IDisposable subscription = PropertyLinks.ObserveEdited(source.Opacity).Subscribe(seen.Add);
        Assert.That(seen, Is.EqualTo(new IProperty?[] { null }));

        Element targetElement = AddElement(target);
        Assert.That(seen[^1], Is.SameAs(target.Opacity));

        _scene.Children.Remove(targetElement);
        Assert.That(seen[^1], Is.Null, "detaching the followed element removes it from the search.");

        _scene.Children.Add(targetElement);
        Assert.That(seen[^1], Is.SameAs(target.Opacity), "attaching the followed element brings it back.");
    }

    [Test]
    public void ObserveEdited_follows_the_followed_property_getting_a_link()
    {
        RectShape a = AddShape();
        RectShape b = AddShape();
        RectShape c = AddShape();
        Link(a, b);

        var seen = new List<IProperty?>();
        using IDisposable subscription = PropertyLinks.ObserveEdited(a.Opacity).Subscribe(seen.Add);

        Link(b, c);
        Assert.That(seen[^1], Is.SameAs(c.Opacity));

        WithExpression(b, null);
        Assert.That(seen[^1], Is.SameAs(b.Opacity));
    }

    [Test]
    public void ObserveEdited_does_not_emit_when_only_the_followed_value_changes()
    {
        RectShape a = AddShape();
        RectShape b = AddShape();
        Link(a, b);

        var seen = new List<IProperty?>();
        using IDisposable subscription = PropertyLinks.ObserveEdited(a.Opacity).Subscribe(seen.Add);

        b.Opacity.Value = 42;

        Assert.That(seen, Has.Count.EqualTo(1));
        Assert.That(seen[0], Is.SameAs(b.Opacity));
    }

    private static IProperty WithExpression(RectShape shape, string? code)
    {
        shape.Opacity.Expression = code is null ? null : new StringExpression<float>(code);
        return shape.Opacity;
    }

    private static void Link(RectShape source, RectShape target)
    {
        source.Opacity.Expression = new StringExpression<float>(PropertyPaths.GetPropertyCode(target, target.Opacity));
    }

    private RectShape AddShape()
    {
        var shape = new RectShape();
        AddElement(shape);
        return shape;
    }

    private Element AddElement(params EngineObject[] objects)
    {
        var element = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(1) },
            ZIndex = { Value = _scene.Children.Count },
        };
        foreach (EngineObject obj in objects)
            element.AddObject(obj);
        _scene.Children.Add(element);
        return element;
    }
}
