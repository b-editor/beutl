using System.Text.Json.Nodes;
using Beutl.Animation.Easings;
using Beutl.Editor.VersionControl.Changes;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transitions;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using static Beutl.UnitTests.Editor.VersionControl.Changes.ProjectChangeDetectorTesting;

namespace Beutl.UnitTests.Editor.VersionControl.Changes;

// Objects are matched by Id and by their resolved type, and their members are compared one by one.
[TestFixture]
public class ProjectChangeDetectorObjectTests
{
    [Test]
    public void A_fill_color_change_is_a_property_change_on_the_brush()
    {
        (Element element, RectShape shape) = CreateElement();
        var brush = (SolidColorBrush)shape.Fill.Value!;
        byte[] before = ToBytes(element);
        brush.Color.Value = Colors.Red;

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.PropertyChanged));
            Assert.That(items[0].ObjectPath, Is.EqualTo(new[] { shape.Id.Value, brush.Id.Value }));
            Assert.That(items[0].PropertyName, Is.EqualTo("Color"));
            Assert.That(items[0].OldValue?.Color, Is.EqualTo(Colors.White));
            Assert.That(items[0].NewValue?.Color, Is.EqualTo(Colors.Red));
            Assert.That(items[0].Time, Is.Null);
        });
    }

    [Test]
    public void A_brush_of_another_type_replaces_the_fill()
    {
        (Element element, RectShape shape) = CreateElement();
        byte[] before = ToBytes(element);
        shape.Fill.Value = new LinearGradientBrush();

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.ObjectReplaced));
            Assert.That(items[0].ObjectPath, Is.EqualTo(new[] { shape.Id.Value }));
            Assert.That(items[0].PropertyName, Is.EqualTo("Fill"));
            Assert.That(
                items[0].OldValue?.Text,
                Is.EqualTo(TypeDisplayHelpers.GetLocalizedName(typeof(SolidColorBrush)))
            );
            Assert.That(
                items[0].NewValue?.Text,
                Is.EqualTo(TypeDisplayHelpers.GetLocalizedName(typeof(LinearGradientBrush)))
            );
        });
    }

    [Test]
    public void Removing_the_fill_changes_it_to_none()
    {
        (Element element, RectShape shape) = CreateElement();
        byte[] before = ToBytes(element);
        shape.Fill.Value = null;

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.PropertyChanged));
            Assert.That(items[0].ObjectPath, Is.EqualTo(new[] { shape.Id.Value }));
            Assert.That(items[0].PropertyName, Is.EqualTo("Fill"));
            Assert.That(
                items[0].OldValue?.Text,
                Is.EqualTo(TypeDisplayHelpers.GetLocalizedName(typeof(SolidColorBrush)))
            );
            Assert.That(items[0].NewValue?.Text, Is.EqualTo(Strings.VersionChange_None));
        });
    }

    [Test]
    public void A_type_saved_under_its_former_name_is_the_same_type()
    {
        const string FormerName = "[Beutl.Engine]Beutl.Graphics.Transitions:DipToWhiteTransition";
        (Element element, _) = CreateElement();
        element.EnterTransition.Value = new DipToColorTransition { Color = { Value = Colors.Red } };
        JsonObject before = ToJson(element);
        before["EnterTransition"]!["$type"] = FormerName;
        Assert.That(TypeFormat.ToType(FormerName), Is.EqualTo(typeof(DipToColorTransition)));

        ProjectChangeSet changes = DetectElement(before, ToJson(element));

        Assert.That(changes.IsEmpty, Is.True);
    }

    // A transition saves its easing as an object of the easing's type without an Id, which is compared as a value, and
    // both sides would show the type's name.
    [Test]
    public void A_value_object_with_a_changed_member_shows_its_json()
    {
        (Element element, _) = CreateElement();
        var transition = new FadeTransition { Easing = { Value = new SplineEasing(0.1f, 0.2f, 0.3f, 0.4f) } };
        element.EnterTransition.Value = transition;
        byte[] before = ToBytes(element);
        transition.Easing.Value = new SplineEasing(0.1f, 0.2f, 0.3f, 0.9f);

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.PropertyChanged));
            Assert.That(items[0].ObjectPath, Is.EqualTo(new[] { transition.Id.Value }));
            Assert.That(items[0].PropertyName, Is.EqualTo("Easing"));
            Assert.That(items[0].OldValue?.Text, Does.StartWith("{").And.Contain("0.4"));
            Assert.That(items[0].NewValue?.Text, Does.StartWith("{").And.Contain("0.9"));
        });
    }

    [Test]
    public void An_effect_added_to_the_group_is_an_added_object()
    {
        (Element element, RectShape shape) = CreateElement();
        var group = (FilterEffectGroup)shape.FilterEffect.Value!;
        byte[] before = ToBytes(element);
        group.Children.Add(new Blur());

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.ObjectAdded));
            Assert.That(items[0].ObjectPath, Is.EqualTo(new[] { shape.Id.Value, group.Id.Value }));
            Assert.That(items[0].PropertyName, Is.EqualTo("Children"));
        });
    }

    [Test]
    public void An_effect_removed_from_the_group_is_a_removed_object()
    {
        (Element element, RectShape shape) = CreateElement();
        var group = (FilterEffectGroup)shape.FilterEffect.Value!;
        var blur = new Blur();
        group.Children.Add(blur);
        byte[] before = ToBytes(element);
        group.Children.Remove(blur);

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.ObjectRemoved));
            Assert.That(items[0].ObjectPath, Is.EqualTo(new[] { shape.Id.Value, group.Id.Value }));
            Assert.That(items[0].PropertyName, Is.EqualTo("Children"));
        });
    }

    [Test]
    public void Swapping_two_effects_reorders_one_of_them()
    {
        (Element element, RectShape shape) = CreateElement();
        var group = (FilterEffectGroup)shape.FilterEffect.Value!;
        group.Children.Add(new Blur());
        group.Children.Add(new DropShadow());
        byte[] before = ToBytes(element);
        group.Children.Move(1, 0);

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.ObjectReordered));
            Assert.That(items[0].ObjectPath, Is.EqualTo(new[] { shape.Id.Value, group.Id.Value }));
            Assert.That(items[0].PropertyName, Is.EqualTo("Children"));
        });
    }

    [Test]
    public void A_change_inside_an_effect_is_on_that_effect()
    {
        (Element element, RectShape shape) = CreateElement();
        var group = (FilterEffectGroup)shape.FilterEffect.Value!;
        var blur = new Blur();
        group.Children.Add(blur);
        byte[] before = ToBytes(element);
        blur.Sigma.Value = new Size(5, 5);

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.PropertyChanged));
            Assert.That(items[0].ObjectPath, Is.EqualTo(new[] { shape.Id.Value, group.Id.Value, blur.Id.Value }));
            Assert.That(items[0].PropertyName, Is.EqualTo("Sigma"));
        });
    }

    [Test]
    public void An_object_added_to_the_element_is_an_added_object()
    {
        (Element element, _) = CreateElement();
        byte[] before = ToBytes(element);
        element.AddObject(new EllipseShape());

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.ObjectAdded));
            Assert.That(items[0].ObjectPath, Is.Empty);
            Assert.That(items[0].PropertyName, Is.EqualTo("Objects"));
            Assert.That(items[0].Path, Is.Null);
        });
    }

    // A plugin that is not installed leaves its objects' $type unresolved; their members still compare.
    [Test]
    public void A_member_of_an_object_whose_type_does_not_resolve_is_still_compared()
    {
        const string MissingType = "[Missing]Missing:Type";
        (Element element, RectShape shape) = CreateElement();
        var brush = (SolidColorBrush)shape.Fill.Value!;
        JsonObject before = ToJson(element);
        brush.Color.Value = Colors.Red;
        JsonObject after = ToJson(element);
        FirstObject(before)["Fill"]!["$type"] = MissingType;
        FirstObject(after)["Fill"]!["$type"] = MissingType;

        IReadOnlyList<ProjectChange> items = DetectItems(before, after);

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.PropertyChanged));
            Assert.That(items[0].ObjectPath, Is.EqualTo(new[] { shape.Id.Value, brush.Id.Value }));
            Assert.That(items[0].PropertyName, Is.EqualTo("Color"));
        });
    }
}
