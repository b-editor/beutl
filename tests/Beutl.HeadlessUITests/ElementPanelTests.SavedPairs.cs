using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

public sealed partial class ElementPanelTests
{
    [AvaloniaTest]
    public async Task Saved_fields_keep_a_slot_for_each_property_of_a_pair()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        var shape = (RectShape)panel.Object;
        EngineObjectPropertyViewModel item = panel.Tab.Items[0];
        var contexts = item.Fields.Contexts.ToArray();
        Assert.That(((PropertyEditorViewModel)contexts[0]).EngineProperties, Does.Contain(shape.Height));
        TransformEditorViewModel transform = panel.Placement.Transform;
        int index = Array.IndexOf(contexts, transform);
        Assert.That(index, Is.GreaterThan(0));

        var saved = (JsonObject)item.SaveState();
        JsonArray fields = saved["fields"]!.AsArray();
        Assert.That(fields, Has.Count.EqualTo(contexts.Length + 1));

        // As a version with a field for each property saved it.
        bool wasExpanded = transform.IsExpanded.Value;
        fields[0] = new JsonObject();
        fields[index + 1] = new JsonObject { ["IsExpanded"] = !wasExpanded };
        item.RestoreState(saved);
        Assert.That(transform.IsExpanded.Value, Is.EqualTo(!wasExpanded));
    }

    [AvaloniaTest]
    public async Task A_joined_position_stays_joined_when_the_panel_opens_again()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        ((PropertyEditorViewModel)panel.Placement.Fields[0]).UnseparateComponents();
        var saved = new JsonObject();
        panel.Placement.Transform.WriteToJson(saved);
        Assert.That(saved.ContainsKey("Placement"), Is.True);

        using Panel_ other = await Panel_.OpenAsync(() => new RectShape());
        var position = (PropertyEditorViewModel)other.Placement.Fields[0];
        Assert.That(position.IsSeparated, Is.True);
        other.Placement.Transform.ReadFromJson(saved);
        Assert.That(position.IsSeparated, Is.False);
    }

    [AvaloniaTest]
    public async Task A_flip_leaves_an_axis_that_follows_another_property()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        var shape = (RectShape)panel.Object;
        var scale = panel.Transforms.OfType<ScaleTransform>().Single();
        scale.ScaleX.Expression = new ReferenceExpression<float>(shape.Id.Value, nameof(RectShape.Width));
        panel.History.Commit("test setup");
        HeadlessTestHelpers.Render(3);

        panel.Placement.FlipHorizontally();
        panel.Placement.FlipVertically();
        Assert.That(scale.ScaleX.Value, Is.EqualTo(100));
        Assert.That(scale.ScaleY.Value, Is.EqualTo(-100));
    }
}
