using System.Text.Json.Nodes;
using Beutl.Editor.VersionControl.Changes;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using static Beutl.UnitTests.Editor.VersionControl.Changes.ProjectChangeDetectorTesting;

namespace Beutl.UnitTests.Editor.VersionControl.Changes;

// An element's markers are items of the element, at their times in the scene. The element starts at 2 s.
[TestFixture]
public class ProjectChangeDetectorElementMarkerTests
{
    // Element.Serialize writes the markers only when there are any.
    [Test]
    public void Adding_the_first_marker_is_a_marker_added()
    {
        (Element element, _) = CreateElement();
        JsonObject before = ToJson(element);
        var marker = new ElementMarker(MediaTime.FromSeconds(1), "Cue");
        element.Markers.Add(marker);
        Assert.That(before.ContainsKey(nameof(Element.Markers)), Is.False);

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToJson(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.MarkerAdded));
            Assert.That(items[0].MarkerId, Is.EqualTo(marker.Id.Value));
            Assert.That(items[0].Time, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(items[0].Path, Is.EqualTo("Cue"));
            Assert.That(items[0].ObjectPath, Is.Empty);
            Assert.That(items[0].PropertyName, Is.EqualTo("Markers"));
        });
    }

    [Test]
    public void Removing_the_last_marker_is_a_marker_removed()
    {
        (Element element, _) = CreateElement();
        var marker = new ElementMarker(MediaTime.FromSeconds(1), "Cue");
        element.Markers.Add(marker);
        JsonObject before = ToJson(element);
        element.Markers.Remove(marker);

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToJson(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.MarkerRemoved));
            Assert.That(items[0].MarkerId, Is.EqualTo(marker.Id.Value));
            Assert.That(items[0].Time, Is.EqualTo(MediaTime.FromSeconds(3)));
        });
    }

    [Test]
    public void A_marker_moved_in_its_element_is_moved()
    {
        (Element element, _) = CreateElement();
        var marker = new ElementMarker(MediaTime.FromSeconds(1), "Cue");
        element.Markers.Add(marker);
        JsonObject before = ToJson(element);
        marker.Time.Value = MediaTime.FromSeconds(1.5);

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToJson(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.MarkerChanged));
            Assert.That(items[0].PropertyName, Is.EqualTo("Time"));
            Assert.That(items[0].OldValue?.Time, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(items[0].NewValue?.Time, Is.EqualTo(MediaTime.FromSeconds(3.5)));
            Assert.That(items[0].Time, Is.EqualTo(MediaTime.FromSeconds(3.5)));
        });
    }

    [Test]
    public void A_marker_does_not_move_with_its_element()
    {
        (Element element, _) = CreateElement();
        element.Markers.Add(new ElementMarker(MediaTime.FromSeconds(1), "Cue"));
        JsonObject before = ToJson(element);
        element.Start.Value = MediaTime.FromSeconds(3);

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToJson(element));

        Assert.That(items.Select(item => item.Kind), Is.EqualTo(new[] { ProjectChangeKind.Moved }));
    }

    [Test]
    public void A_marker_s_name_note_and_color_are_changes_of_the_marker()
    {
        (Element element, _) = CreateElement();
        var marker = new ElementMarker(MediaTime.FromSeconds(1), "Cue", Colors.Yellow, "first");
        element.Markers.Add(marker);
        JsonObject before = ToJson(element);
        marker.Name.Value = "Drop";
        marker.Note.Value = "second";
        marker.Color.Value = Colors.Red;

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToJson(element));

        Assert.That(items.Select(item => item.PropertyName), Is.EquivalentTo(new[] { "Name", "Note", "Color" }));
        Assert.Multiple(() =>
        {
            Assert.That(items.Select(item => item.Kind), Is.All.EqualTo(ProjectChangeKind.MarkerChanged));
            Assert.That(items.Select(item => item.MarkerId), Is.All.EqualTo(marker.Id.Value));
            Assert.That(items.Select(item => item.Time), Is.All.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(items.Single(item => item.PropertyName == "Color").NewValue?.Color, Is.EqualTo(Colors.Red));
            Assert.That(items.Select(item => item.Path), Is.All.EqualTo("Drop"));
        });
    }

    [Test]
    public void A_marker_on_a_property_is_named_after_the_property()
    {
        (Element element, RectShape shape) = CreateElement();
        JsonObject before = ToJson(element);
        var marker = new ElementMarker(MediaTime.FromSeconds(1), "Peak");
        marker.SetTarget(shape.Width);
        element.Markers.Add(marker);

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToJson(element));

        string width =
            TypeDisplayHelpers.GetLocalizedName(typeof(RectShape))
            + ElementChangeClassifier.PathSeparator
            + PersistedMembers.DisplayName(typeof(RectShape), "Width");
        Assert.That(items.Single().Path, Is.EqualTo(width + ElementChangeClassifier.PathSeparator + "Peak"));
    }

    [Test]
    public void Moving_a_marker_to_another_property_changes_its_target()
    {
        (Element element, RectShape shape) = CreateElement();
        var marker = new ElementMarker(MediaTime.FromSeconds(1));
        marker.SetTarget(shape.Width);
        element.Markers.Add(marker);
        JsonObject before = ToJson(element);
        marker.SetTarget(shape.Height);
        byte[] after = ToBytes(element);
        marker.ObjectId.Value = null;
        marker.PropertyName.Value = null;

        IReadOnlyList<ProjectChange> moved = DetectItems(ToBytes(before), after);
        IReadOnlyList<ProjectChange> toElement = DetectItems(after, ToBytes(element));

        string shapeName =
            TypeDisplayHelpers.GetLocalizedName(typeof(RectShape)) + ElementChangeClassifier.PathSeparator;
        string height = shapeName + PersistedMembers.DisplayName(typeof(RectShape), "Height");
        Assert.That(moved, Has.Count.EqualTo(1));
        Assert.That(toElement, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(moved[0].Kind, Is.EqualTo(ProjectChangeKind.MarkerChanged));
            Assert.That(moved[0].Title, Is.EqualTo(Strings.VersionChange_MarkerTargetChanged));
            Assert.That(moved[0].MarkerId, Is.EqualTo(marker.Id.Value));
            Assert.That(
                moved[0].OldValue?.Text,
                Is.EqualTo(shapeName + PersistedMembers.DisplayName(typeof(RectShape), "Width"))
            );
            Assert.That(moved[0].NewValue?.Text, Is.EqualTo(height));
            Assert.That(moved[0].Path, Is.EqualTo(height));
            Assert.That(toElement[0].NewValue?.Text, Is.EqualTo(Strings.VersionChange_Element));
        });
    }

    [Test]
    public void Markers_added_to_an_element_fold_from_four()
    {
        (Element element, _) = CreateElement();
        JsonObject before = ToJson(element);
        for (int i = 4; i >= 1; i--)
        {
            element.Markers.Add(new ElementMarker(MediaTime.FromSeconds(i), $"Cue {i}"));
        }

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToJson(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.MarkerAdded));
            Assert.That(items[0].Count, Is.EqualTo(4));
            Assert.That(items[0].Time, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(items[0].MarkerId, Is.Null);
            Assert.That(items[0].Path, Is.Null);
        });
    }
}
