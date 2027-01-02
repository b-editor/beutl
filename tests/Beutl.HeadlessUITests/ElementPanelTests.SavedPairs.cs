using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.Animation;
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
    public async Task A_joined_size_removes_a_keyframe_from_every_selected_element()
    {
        using Panel_ panel = await Panel_.OpenAsync(Animated, Animated);
        var shown = (RectShape)panel.Object;
        PropertyPair.Find(shown.Width)!.SetKeepsSeparated(false);
        HeadlessTestHelpers.Render(3);
        RectShape[] shapes = [.. panel.Elements.Select(element => (RectShape)element.Objects[0])];
        int changes = 0;
        IDisposable[] watchers = [.. shapes.Select(shape =>
            PropertyPair.Find(shape.Width)!.IsSeparated.Subscribe(separated => changes += separated ? 0 : 1))];

        panel.Editor(shown.Width).RemoveKeyFrame(MediaTime.FromSeconds(0.5));
        HeadlessTestHelpers.Render(3);
        foreach (IDisposable watcher in watchers) watcher.Dispose();
        Assert.That(changes, Is.Zero, "What shows the other elements keeps their properties apart.");
        Assert.That(shapes.SelectMany(shape => new[] { shape.Width, shape.Height })
            .Select(property => ((IKeyFrameAnimation)property.GetPropertyAnimation()!).KeyFrames.Count), Is.All.EqualTo(1));
        Assert.That(shapes.Select(shape => PropertyPair.Find(shape.Width)!.IsSeparated.Value), Is.All.True,
            "The other elements keep their own choice.");

        static RectShape Animated()
        {
            var shape = new RectShape();
            Animate(shape.Width, (0, 100), (0.5, 60));
            Animate(shape.Height, (0, 100), (0.5, 60));
            return shape;
        }
    }

    [AvaloniaTest]
    public async Task A_flip_leaves_an_axis_that_follows_another_property()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new RectShape());
        var shape = (RectShape)panel.Object;
        var scale = panel.Transforms.OfType<ScaleTransform>().Single();
        var link = new ReferenceExpression<float>(shape.Id.Value, nameof(RectShape.Width));
        scale.ScaleX.Expression = link;
        panel.History.Commit("test setup");
        HeadlessTestHelpers.Render(3);

        panel.Placement.FlipHorizontally();
        panel.Placement.FlipVertically();
        Assert.That(scale.ScaleX.Value, Is.EqualTo(100));
        Assert.That(scale.ScaleX.Expression, Is.SameAs(link));
        Assert.That(scale.ScaleY.Value, Is.EqualTo(-100));
    }
}
