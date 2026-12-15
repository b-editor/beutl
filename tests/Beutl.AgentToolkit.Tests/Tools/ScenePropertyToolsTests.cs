using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Tools;

public sealed class ScenePropertyToolsTests
{
    [Test]
    public async Task Reads_source_schema_and_overrides_only_the_target_placement()
    {
        var source = new Scene(640, 360, "Lower third");
        var label = new TextBlock { Text = { Value = "Template" } };
        Element clip = Add(source, label);
        SceneExposedProperty slot = Expose(source, clip, label);
        var outer = new Scene(640, 360, "Parent");
        var first = new SceneDrawable { ReferencedScene = { Value = source } };
        var second = new SceneDrawable { ReferencedScene = { Value = source } };
        Add(outer, first);
        Add(outer, second);
        using var session = new AgentToolkitTestSession(outer);
        var manager = session.CreateManager();
        var tools = new ScenePropertyTools(manager);
        using var sourceSession = new AgentToolkitTestSession(source);
        var sourceTools = new ScenePropertyTools(sourceSession.CreateManager());

        ScenePropertyDescriptor template = sourceTools.ReadSceneProperties().Value!.Properties.Single();
        Assert.Multiple(() =>
        {
            Assert.That(template.Id, Is.EqualTo(slot.Id.Value));
            Assert.That(template.Name, Is.EqualTo("Title"));
            Assert.That(template.DefaultValue!.GetValue<string>(), Is.EqualTo("Template"));
            Assert.That(template.IsOverridden, Is.False);
        });

        string id = slot.Id.Value.ToString();
        string placement = first.Id.Value.ToString();
        var edited = await tools.SetScenePropertyOverride(placement, id, new JsonObject { ["value"] = "First" });
        Assert.That(edited.IsSuccess, Is.True, edited.Error?.Message);
        ScenePropertyDescriptor changed = tools.ReadSceneProperties(placement).Value!.Properties.Single();
        Assert.Multiple(() =>
        {
            Assert.That(changed.IsOverridden, Is.True);
            Assert.That(changed.OverrideValue!.GetValue<string>(), Is.EqualTo("First"));
            Assert.That(edited.Value!.Changed, Is.True);
            Assert.That(changed.DefaultValue!.GetValue<string>(), Is.EqualTo("Template"));
            Assert.That(tools.ReadSceneProperties(second.Id.Value.ToString()).Value!.Properties.Single().IsOverridden, Is.False);
            Assert.That(label.Text.Value, Is.EqualTo("Template"));
        });

        Assert.That((await tools.SetScenePropertyOverride(placement, id, new JsonObject { ["value"] = "First" })).Value!.Changed, Is.False);
        Assert.That((await tools.SetScenePropertyOverride(placement, id, new JsonObject { ["reset"] = true })).Value!.IsOverridden, Is.False);
        Assert.That(first.PropertyOverrides, Is.Empty);
        Assert.That((await new HistoryTools(manager).Undo()).IsSuccess, Is.True);
        Assert.That(tools.ReadSceneProperties(placement).Value!.Properties.Single().OverrideValue!.GetValue<string>(),
            Is.EqualTo("First"));
    }

    [Test]
    public async Task Rejects_missing_properties_invalid_types_and_locked_placements()
    {
        var source = new Scene(640, 360, "Source");
        var label = new TextBlock { Text = { Value = "Default" } };
        Element clip = Add(source, label);
        SceneExposedProperty slot = Expose(source, clip, label);
        var outer = new Scene(640, 360, "Outer");
        var drawable = new SceneDrawable { ReferencedScene = { Value = source } };
        Element placement = Add(outer, drawable);
        using var session = new AgentToolkitTestSession(outer);
        var tools = new ScenePropertyTools(session.CreateManager());
        string id = slot.Id.Value.ToString();
        string target = drawable.Id.Value.ToString();

        var invalid = await tools.SetScenePropertyOverride(target, id, new JsonObject { ["value"] = new JsonArray() });
        Assert.That(invalid.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
        var stale = await tools.SetScenePropertyOverride(target, Guid.NewGuid().ToString(), new JsonObject { ["value"] = "No" });
        Assert.That(stale.Error?.Code, Is.EqualTo(ErrorCode.StaleHandle));
        placement.IsLocked.Value = true;
        var locked = await tools.SetScenePropertyOverride(target, id, new JsonObject { ["value"] = "No" });
        Assert.Multiple(() =>
        {
            Assert.That(locked.IsSuccess, Is.False);
            Assert.That(drawable.PropertyOverrides, Is.Empty);
            Assert.That(label.Text.Value, Is.EqualTo("Default"));
        });
    }

    private static Element Add(Scene scene, Beutl.Engine.EngineObject child)
    {
        var element = new Element { Length = { Value = MediaTime.FromSeconds(2) } };
        element.AddObject(child);
        scene.Children.Add(element);
        return element;
    }

    private static SceneExposedProperty Expose(Scene scene, Element clip, TextBlock label)
    {
        var exposure = new SceneExposedProperty
        {
            ElementId = { Value = clip.Id.Value },
            ObjectId = { Value = label.Id.Value },
            PropertyName = { Value = nameof(TextBlock.Text) },
            DisplayName = { Value = "Title" }
        };
        scene.ExposedProperties.Add(exposure);
        return exposure;
    }
}
