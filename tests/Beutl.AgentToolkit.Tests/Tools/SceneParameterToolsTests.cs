using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.AgentToolkit.Tests.Tools;

public sealed class SceneParameterToolsTests
{
    [Test]
    public async Task Lists_and_edits_one_named_parameter_for_two_targets_on_one_placement()
    {
        Setup f = CreateSetup();
        using var session = new AgentToolkitTestSession(f.Parent);
        var tools = new SceneParameterTools(session.CreateManager());
        string parameterId = f.Parameter.Id.Value.ToString();
        string firstId = f.First.Id.Value.ToString();
        string secondId = f.Second.Id.Value.ToString();

        SceneParameterInfo initial = tools.ReadSceneParameters(firstId).Value!.Parameters.Single();
        Assert.That(initial.Targets.Select(t => t.ObjectId),
            Is.EquivalentTo(new[] { f.FirstShape.Id.Value.ToString(), f.SecondShape.Id.Value.ToString() }));
        Assert.That(initial.Value?.GetValue<float>(), Is.EqualTo(100f));
        Assert.That(initial.IsOverridden, Is.False);

        ToolResult<SetSceneParameterResponse> set = await tools.SetSceneParameterOverride(firstId, parameterId, "240");
        Assert.That(set.IsSuccess, Is.True, set.Error?.Message);
        Assert.That(set.Value!.Changed, Is.True);
        Assert.That(set.Value.Parameter.Value?.GetValue<float>(), Is.EqualTo(240f));
        Assert.That(set.Value.Parameter.IsOverridden, Is.True);
        Assert.That(f.First.ParameterOverrides, Has.Count.EqualTo(1));
        Assert.That(tools.ReadSceneParameters(secondId).Value!.Parameters.Single().Value?.GetValue<float>(), Is.EqualTo(100f));
        Assert.That(f.FirstShape.Width.Value, Is.EqualTo(100f));
        Assert.That(f.SecondShape.Width.Value, Is.EqualTo(160f));

        Assert.That((await tools.SetSceneParameterOverride(firstId, parameterId, "240.0")).Value!.Changed, Is.False);
        Assert.That(session.History.Undo(), Is.True);
        Assert.That(f.First.ParameterOverrides, Is.Empty);
        Assert.That(session.History.Redo(), Is.True);

        ToolResult<SetSceneParameterResponse> reset = await tools.SetSceneParameterOverride(firstId, parameterId, reset: true);
        Assert.That(reset.Value!.Changed, Is.True);
        Assert.That(reset.Value.Parameter.IsOverridden, Is.False);
        Assert.That(f.First.ParameterOverrides, Is.Empty);
        Assert.That(tools.ReadSceneParameters(secondId).Value!.Parameters.Single().Value?.GetValue<float>(), Is.EqualTo(100f));
    }

    [Test]
    public async Task Rejects_invalid_and_locked_edits_without_creating_an_override()
    {
        Setup f = CreateSetup();
        using var session = new AgentToolkitTestSession(f.Parent);
        var tools = new SceneParameterTools(session.CreateManager());
        string first = f.First.Id.Value.ToString();
        string id = f.Parameter.Id.Value.ToString();
        Assert.That((await tools.SetSceneParameterOverride(first, id, "\"not a number\"")).Error?.Code,
            Is.EqualTo(ErrorCode.ValidationRejected));
        Assert.That((await tools.SetSceneParameterOverride(first, id, "null")).Error?.Code,
            Is.EqualTo(ErrorCode.ValidationRejected));
        Assert.That((await tools.SetSceneParameterOverride(first, Guid.NewGuid().ToString(), "200")).Error?.Code,
            Is.EqualTo(ErrorCode.StaleHandle));
        f.First.FindHierarchicalParent<Element>()!.IsLocked.Value = true;
        Assert.That((await tools.SetSceneParameterOverride(first, id, "200")).IsSuccess, Is.False);
        Assert.That(f.First.ParameterOverrides, Is.Empty);
    }

    [Test]
    public async Task Both_tools_are_registered_and_discover_a_real_placement_over_mcp()
    {
        Setup f = CreateSetup();
        using var session = new AgentToolkitTestSession(f.Parent);
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(
            TestWorkspace.CreateDirectory(), services => services.AddSingleton(session.CreateManager()));
        Assert.That((await server.Client.ListToolsAsync()).Select(t => t.Name),
            Is.SupersetOf(new[] { "read_scene_parameters", "set_scene_parameter_override" }));

        string placementId = f.First.Id.Value.ToString();
        var response = ToolResultReader.Read<ReadSceneParametersResponse>(await server.Client.CallToolAsync(
            "read_scene_parameters", new Dictionary<string, object?> { ["placementId"] = placementId }));
        Assert.That(response.IsSuccess, Is.True, response.Error?.Message);
        Assert.That(response.Value!.Parameters.Single().Id, Is.EqualTo(f.Parameter.Id.Value.ToString()));

        var set = ToolResultReader.Read<SetSceneParameterResponse>(await server.Client.CallToolAsync(
            "set_scene_parameter_override", new Dictionary<string, object?>
            {
                ["placementId"] = placementId,
                ["parameterId"] = f.Parameter.Id.Value.ToString(),
                ["valueJson"] = "250"
            }));
        Assert.That(set.IsSuccess, Is.True, set.Error?.Message);
        Assert.That(set.Value!.Parameter.Value?.GetValue<float>(), Is.EqualTo(250f));
        Assert.That(f.First.ParameterOverrides, Has.Count.EqualTo(1));
    }

    [Test]
    public void Reload_reads_removed_targets_and_last_override_without_resurrecting_them()
    {
        Setup f = CreateSetup();
        Assert.That(f.First.TrySetParameterOverride(f.Parameter, "320"), Is.True);
        CoreSerializer.StoreToUri(f.Parent, f.Parent.Uri!);
        CoreSerializer.StoreToUri(f.Source, f.Source.Uri!);

        Scene onDisk = CoreSerializer.RestoreFromUri<Scene>(f.Parent.Uri!);
        var diskPlacement = (SceneDrawable)onDisk.Children[0].Objects[0];
        Assert.That(diskPlacement.ParameterOverrides, Has.Count.EqualTo(1));
        diskPlacement.ParameterOverrides.Clear();
        CoreSerializer.StoreToUri(onDisk, onDisk.Uri!);

        using var session = new AgentToolkitTestSession(f.Parent);
        ToolResult<ReloadFromDiskResponse> result = session.CreateEditTools().ReloadFromDisk();
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(f.First.ParameterOverrides, Is.Empty);
        Assert.That(session.History.Undo(), Is.True);
        Assert.That(f.First.ParameterOverrides, Has.Count.EqualTo(1));

        Scene sourceOnDisk = CoreSerializer.RestoreFromUri<Scene>(f.Source.Uri!);
        sourceOnDisk.Parameters[0].Targets.Clear();
        CoreSerializer.StoreToUri(sourceOnDisk, sourceOnDisk.Uri!);
        using var sourceSession = new AgentToolkitTestSession(f.Source);
        result = sourceSession.CreateEditTools().ReloadFromDisk();
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(f.Source.Parameters.Single(), Is.SameAs(f.Parameter));
        Assert.That(f.Parameter.Targets, Is.Empty);
    }

    [Test]
    public void Full_document_can_remove_parameters_while_other_changes_preserve_them()
    {
        Setup f = CreateSetup();
        using var session = new AgentToolkitTestSession(f.Source);
        var document = session.Documents.Read(f.Source);
        Assert.That(document[nameof(Scene.Parameters)], Is.TypeOf<JsonArray>());
        document["Name"] = "Updated source";
        session.Documents.Write(f.Source, document);
        Assert.That(f.Parameter.Targets, Has.Count.EqualTo(2));

        document.Remove(nameof(Scene.Parameters));
        session.Documents.Write(f.Source, document);
        Assert.That(f.Source.Parameters, Is.Empty);
    }

    private sealed record Setup(Scene Parent, Scene Source, SceneDrawable First, SceneDrawable Second,
        SceneParameter Parameter, RectShape FirstShape, RectShape SecondShape);

    private static Setup CreateSetup()
    {
        Scene parent = TestWorkspace.CreateScene("Parent");
        Scene source = TestWorkspace.CreateScene("Source");
        var project = new Project();
        project.Items.Add(parent);
        project.Items.Add(source);
        _ = new BeutlApplication { Projects = { project } };

        Element content = TestWorkspace.AddElement(source, MediaTime.Zero, MediaTime.FromSeconds(2));
        var one = new RectShape { Width = { Value = 100 } };
        var two = new RectShape { Width = { Value = 160 } };
        content.AddObject(one);
        content.AddObject(two);
        Assert.That(source.TryCreateParameter(one.Id.Value, nameof(RectShape.Width), "Card width", out SceneParameter? parameter), Is.True);
        Assert.That(source.TryBindParameter(parameter!, two.Id.Value, nameof(RectShape.Width)), Is.True);
        Element placements = TestWorkspace.AddElement(parent, MediaTime.Zero, MediaTime.FromSeconds(2));
        SceneDrawable AddPlacement()
        {
            var drawable = new SceneDrawable();
            drawable.ReferencedScene.Expression = new ReferenceExpression<Scene?>(source.Id.Value);
            placements.AddObject(drawable);
            return drawable;
        }

        return new Setup(parent, source, AddPlacement(), AddPlacement(), parameter!, one, two);
    }
}
