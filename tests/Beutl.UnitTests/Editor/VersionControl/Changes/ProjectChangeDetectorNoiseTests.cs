using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Editor.VersionControl.Changes;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using static Beutl.UnitTests.Editor.VersionControl.Changes.ProjectChangeDetectorTesting;

namespace Beutl.UnitTests.Editor.VersionControl.Changes;

// What differs between two files without being an edit: the version fields, the formatting, and members that one
// build saves and another does not.
[TestFixture]
public class ProjectChangeDetectorNoiseTests
{
    [Test]
    public void A_member_only_the_new_side_has_with_its_default_value_is_not_a_change()
    {
        (Element element, _) = CreateElement();
        JsonObject before = ToJson(element);
        Assert.That(FirstObject(before).Remove("Opacity"), Is.True);

        ProjectChangeSet changes = DetectElement(before, ToJson(element));

        Assert.That(changes.IsEmpty, Is.True);
    }

    [Test]
    public void A_member_only_the_new_side_has_with_another_value_changes_from_the_default()
    {
        (Element element, RectShape shape) = CreateElement();
        shape.Opacity.Value = 50;
        JsonObject before = ToJson(element);
        FirstObject(before).Remove("Opacity");

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToJson(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.PropertyChanged));
            Assert.That(items[0].ObjectPath, Is.EqualTo(new[] { shape.Id.Value }));
            Assert.That(items[0].PropertyName, Is.EqualTo("Opacity"));
            Assert.That(items[0].OldValue?.Text, Is.EqualTo(100f.ToString(CultureInfo.CurrentCulture)));
            Assert.That(items[0].NewValue?.Text, Is.EqualTo(50f.ToString(CultureInfo.CurrentCulture)));
        });
    }

    [Test]
    public void A_member_only_the_old_side_has_is_not_a_change()
    {
        (Element element, RectShape shape) = CreateElement();
        shape.Opacity.Value = 50;
        JsonObject after = ToJson(element);
        FirstObject(after).Remove("Opacity");

        ProjectChangeSet changes = DetectElement(ToJson(element), after);

        Assert.That(changes.IsEmpty, Is.True);
    }

    // A fresh rectangle has a white brush of its own, with an Id of its own.
    [Test]
    public void An_object_member_only_the_new_side_has_is_compared_with_the_default_without_ids()
    {
        (Element element, RectShape shape) = CreateElement();
        JsonObject before = ToJson(element);
        FirstObject(before).Remove("Fill");

        ProjectChangeSet unchanged = DetectElement(before, ToJson(element));
        shape.Fill.Value = new SolidColorBrush(Colors.Red);
        IReadOnlyList<ProjectChange> items = DetectItems(before, ToJson(element));

        Assert.That(unchanged.IsEmpty, Is.True);
        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.PropertyChanged));
            Assert.That(items[0].ObjectPath, Is.EqualTo(new[] { shape.Id.Value }));
            Assert.That(items[0].PropertyName, Is.EqualTo("Fill"));
        });
    }

    [Test]
    public void The_version_fields_of_a_file_are_not_changes()
    {
        (Element element, _) = CreateElement();
        JsonObject before = ToJson(element);
        JsonObject after = ToJson(element);
        before["minAppVersion"] = "2.0.0-preview.1";
        after["minAppVersion"] = "2.0.0-preview.17";
        after["appVersion"] = "2.0.0";

        ProjectChangeSet changes = DetectElement(before, after);

        Assert.That(changes.IsEmpty, Is.True);
    }

    [Test]
    public void Key_order_whitespace_and_the_spelling_of_numbers_are_not_changes()
    {
        (Element element, RectShape shape) = CreateElement();
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(
            new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = 10 } }
        );
        shape.Width.SetKeyFrameAnimation(animation);
        shape.Height.Expression = Expression.Create<float>("Time * 10");
        byte[] before = ToBytes(element);
        string reformatted = Reverse(ToJson(element))!
            .ToJsonString(new JsonSerializerOptions { WriteIndented = true })
            .Replace("\"Opacity\": 100", "\"Opacity\": 1.0E2", StringComparison.Ordinal);
        Assert.That(reformatted, Does.Contain("1.0E2"));

        ProjectChangeSet changes = DetectElement(before, Encoding.UTF8.GetBytes(reformatted));

        Assert.That(changes.IsEmpty, Is.True);
    }

    // The same tree with the members of every object in reverse order.
    private static JsonNode? Reverse(JsonNode? node) =>
        node switch
        {
            JsonObject obj => new JsonObject(
                obj.Reverse().Select(member => KeyValuePair.Create(member.Key, Reverse(member.Value)))
            ),
            JsonArray array => new JsonArray(array.Select(Reverse).ToArray()),
            _ => node?.DeepClone(),
        };
}
