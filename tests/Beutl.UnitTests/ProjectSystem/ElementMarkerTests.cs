using System.Text.Json.Nodes;
using Beutl.Editor.Services;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.UnitTests.ProjectSystem;

[TestFixture]
public class ElementMarkerTests
{
    private static (Element Element, RectShape Shape, ElementMarker Marker) CreateMarkedElement()
    {
        var shape = new RectShape();
        var element = new Element();
        element.AddObject(shape);
        var marker = new ElementMarker(MediaTime.FromSeconds(2), "tuned", Colors.Red, "on purpose");
        marker.SetTarget(shape.Width);
        element.Markers.Add(marker);
        return (element, shape, marker);
    }

    [Test]
    public void An_element_without_markers_saves_no_Markers_key()
    {
        JsonObject json = CoreSerializer.SerializeToJsonObject(new Element());

        Assert.That(json.ContainsKey(nameof(Element.Markers)), Is.False);
    }

    [Test]
    public void Markers_keep_what_they_are_on_through_a_save()
    {
        (Element element, RectShape shape, _) = CreateMarkedElement();
        element.Markers.Add(new ElementMarker(MediaTime.FromSeconds(1), "whole clip"));

        JsonObject json = CoreSerializer.SerializeToJsonObject(element);
        var read = (Element)CoreSerializer.DeserializeFromJsonObject(json, typeof(Element));

        ElementMarker onProperty = read.Markers[0];
        ElementMarker onElement = read.Markers[1];
        Assert.Multiple(() =>
        {
            Assert.That(read.Markers, Has.Count.EqualTo(2));
            Assert.That(onProperty.Time.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(onProperty.Name.Value, Is.EqualTo("tuned"));
            Assert.That(onProperty.Color.Value, Is.EqualTo(Colors.Red));
            Assert.That(onProperty.Note.Value, Is.EqualTo("on purpose"));
            Assert.That(onProperty.ObjectId.Value, Is.EqualTo(shape.Id.Value));
            Assert.That(onProperty.PropertyName.Value, Is.EqualTo(nameof(RectShape.Width)));
            Assert.That(onProperty.FindTarget(read), Is.SameAs(((RectShape)read.Objects.Single()).Width));
            Assert.That(onElement.TargetsProperty, Is.False);
            Assert.That(onElement.FindTarget(read), Is.Null);
        });
    }

    [Test]
    public void A_copy_of_the_element_points_its_markers_at_its_own_objects()
    {
        (Element element, RectShape shape, ElementMarker marker) = CreateMarkedElement();

        ObjectRegenerator.Regenerate(element, out Element copy);

        var copiedShape = (RectShape)copy.Objects.Single();
        ElementMarker copiedMarker = copy.Markers.Single();
        Assert.Multiple(() =>
        {
            Assert.That(copiedShape.Id.Value, Is.Not.EqualTo(shape.Id.Value));
            Assert.That(copiedMarker.Id.Value, Is.Not.EqualTo(marker.Id.Value));
            Assert.That(copiedMarker.ObjectId.Value, Is.EqualTo(copiedShape.Id.Value));
            Assert.That(copiedMarker.FindTarget(copy), Is.SameAs(copiedShape.Width));
            Assert.That(marker.FindTarget(element), Is.SameAs(shape.Width), "the original keeps its target");
        });
    }

    [Test]
    public void A_marker_whose_object_was_removed_finds_no_target()
    {
        (Element element, RectShape shape, ElementMarker marker) = CreateMarkedElement();

        element.RemoveObject(shape);

        Assert.Multiple(() =>
        {
            Assert.That(marker.TargetsProperty, Is.True);
            Assert.That(marker.FindTarget(element), Is.Null);
        });
    }

    [Test]
    public void The_target_is_looked_up_in_the_marker_element_alone()
    {
        (Element element, RectShape shape, ElementMarker marker) = CreateMarkedElement();
        // Ids need not be unique in a scene: another clip can hold an object with the same Id.
        var other = new Element();
        var twin = new RectShape { Id = { Value = shape.Id.Value } };
        other.AddObject(twin);
        element.RemoveObject(shape);

        Assert.That(marker.FindTarget(other), Is.SameAs(twin.Width), "FindTarget searches the element it is given");
        Assert.That(marker.FindTarget(element), Is.Null);
    }

    [Test]
    public void IsOn_compares_the_owner_and_the_property_name()
    {
        (_, RectShape shape, ElementMarker marker) = CreateMarkedElement();

        Assert.Multiple(() =>
        {
            Assert.That(marker.IsOn(shape.Width), Is.True);
            Assert.That(marker.IsOn(shape.Height), Is.False);
            Assert.That(marker.IsOn(new RectShape().Width), Is.False);
        });
    }

    [Test]
    public void Editing_markers_does_not_raise_Edited()
    {
        var element = new Element();
        int edits = 0;
        element.Edited += (_, _) => edits++;

        var marker = new ElementMarker(MediaTime.FromSeconds(1));
        element.Markers.Add(marker);
        marker.Color.Value = Colors.Blue;
        marker.Note.Value = "note";
        marker.Name.Value = "name";
        marker.Time.Value = MediaTime.FromSeconds(2);
        element.Markers.Remove(marker);

        Assert.That(edits, Is.Zero);
    }

    [Test]
    public void Time_is_never_negative()
    {
        var marker = new ElementMarker { Time = { Value = MediaTime.FromSeconds(-1) } };

        Assert.That(marker.Time.Value, Is.EqualTo(MediaTime.Zero));
    }
}
