using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.ProjectSystem;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;

namespace Beutl.AgentToolkit.Tests.Reconciliation;

// apply_composition answered with the whole plan and the whole document of the scene, 281,750 characters for
// kinetic-ribbon-title and up to 420,686 for the other templates (#5789). Its result is now what apply_edit answers for
// the same change, so a composition, which is always large, gets the summary of #5778, with the full detail and the
// document on request. These read the response as the client sees it, so the shape and the size are what is checked.
public sealed class ApplyCompositionResponseSizeTests
{
    private const string Template = "kinetic-ribbon-title";

    // The members of the result, as ApplyEditResponseSizeTests lists them for apply_edit.
    private static readonly string[] s_fullMembers =
    [
        "valid",
        "operations",
        "changeCount",
        "validationStatuses",
        "validationCount",
        "createdIds",
        "createdIdCount",
        "changes",
        "validation",
        "appliedChangeSet",
    ];

    private static readonly string[] s_quietMembers =
    [
        "valid",
        "operations",
        "changeCount",
        "validationStatuses",
        "validationCount",
        "createdIds",
        "createdIdCount",
    ];

    private static readonly string[] s_summaryMembers =
    [
        "valid",
        "operations",
        "changeCount",
        "validationStatuses",
        "validationCount",
        "createdIds",
        "createdIdCount",
        "warnings",
        "firstChanges",
        "hint",
    ];

    private static IEnumerable<string> Templates =>
        new CompositionTemplateCatalog().List(null, "templates").Compositions.Select(composition => composition.Name);

    [Test]
    public void A_composition_returns_a_summary_and_is_applied_in_full()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);

        (JsonObject value, JsonObject result, int length) = Read(
            session.CreateEditTools().ApplyComposition(name: Template, seed: "summary-seed")
        );

        JsonArray createdIds = result["createdIds"]!.AsArray();
        JsonArray firstChanges = result["firstChanges"]!.AsArray();
        Assert.Multiple(() =>
        {
            Assert.That(value["composition"]!["name"]!.GetValue<string>(), Is.EqualTo(Template));
            Assert.That(value["composition"]!["seed"]!.GetValue<string>(), Is.EqualTo("summary-seed"));
            Assert.That(value["schemaVersion"]!.GetValue<string>(), Is.EqualTo("1"));
            Assert.That(result.Select(pair => pair.Key), Is.EquivalentTo(s_summaryMembers));
            Assert.That(result["valid"]!.GetValue<bool>(), Is.True);
            Assert.That(result["operations"]!["insert-child"]!.GetValue<int>(), Is.GreaterThan(3));
            Assert.That(scene.Children, Has.Count.GreaterThan(3));
            Assert.That(result["validationCount"]!.GetValue<int>(), Is.GreaterThan(0));

            // What the composition inserted itself, the Elements among it; what is nested in them is only counted.
            Assert.That(
                createdIds,
                Has.Count.LessThanOrEqualTo(result["operations"]!["insert-child"]!.GetValue<int>())
            );
            Assert.That(
                createdIds.Select(item => item!["id"]!.GetValue<string>()),
                Is.SupersetOf(scene.Children.Select(element => element.Id.Value.ToString()))
            );
            Assert.That(result["createdIdCount"]!.GetValue<int>(), Is.GreaterThan(createdIds.Count));

            Assert.That(
                firstChanges,
                Has.Count.EqualTo(int.Parse(EditTools.SummaryChangeLimitText, CultureInfo.InvariantCulture))
            );
            Assert.That(result["hint"]!.GetValue<string>(), Does.Contain("quiet:false"));
            // 281,750 characters before.
            Assert.That(length, Is.LessThan(8_000), $"{length} characters");
        });
    }

    [Test]
    public void Quiet_false_returns_every_change_of_a_composition()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);

        (_, JsonObject result, int length) = Read(
            session.CreateEditTools().ApplyComposition(name: Template, seed: "full-seed", quiet: false)
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.Select(pair => pair.Key), Is.EquivalentTo(s_fullMembers));
            Assert.That(result["changes"]!.AsArray(), Has.Count.EqualTo(result["changeCount"]!.GetValue<int>()));
            Assert.That(
                result["appliedChangeSet"]!.AsArray(),
                Has.Count.EqualTo(result["changeCount"]!.GetValue<int>())
            );
            Assert.That(result["validation"]!.AsArray(), Has.Count.EqualTo(result["validationCount"]!.GetValue<int>()));
            Assert.That(result["createdIds"]!.AsArray(), Has.Count.EqualTo(result["createdIdCount"]!.GetValue<int>()));
            Assert.That(length, Is.GreaterThan(EditTools.SummaryThresholdCharacters));
            Assert.That(scene.Children, Has.Count.GreaterThan(3));
        });
    }

    [Test]
    public void Quiet_true_keeps_the_quiet_response_of_a_composition()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);

        (_, JsonObject result, _) = Read(
            session.CreateEditTools().ApplyComposition(name: Template, seed: "quiet-seed", quiet: true)
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.Select(pair => pair.Key), Is.EquivalentTo(s_quietMembers));
            Assert.That(
                result["createdIds"]!.AsArray().Select(item => item!["name"]!.GetValue<string>()),
                Has.All.Not.Empty
            );
            Assert.That(
                result["createdIdCount"]!.GetValue<int>(),
                Is.GreaterThan(result["createdIds"]!.AsArray().Count)
            );
        });
    }

    [Test]
    public void Include_document_adds_the_document_to_the_result()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        (_, JsonObject without, int withoutLength) = Read(
            tools.ApplyComposition(name: Template, seed: "without-document")
        );
        (_, JsonObject with, int withLength) = Read(
            tools.ApplyComposition(name: Template, seed: "with-document", includeDocument: true)
        );

        Assert.Multiple(() =>
        {
            Assert.That(without.ContainsKey("document"), Is.False);
            Assert.That(with.Select(pair => pair.Key), Is.EquivalentTo(s_summaryMembers.Append("document")));
            // The document is the scene as it is after both applications.
            Assert.That(with["document"]!["Elements"]!.AsArray(), Has.Count.EqualTo(scene.Children.Count));
            Assert.That(withLength, Is.GreaterThan(withoutLength));
        });
    }

    [Test]
    public void A_stored_plan_applies_with_the_same_summary()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        ToolResult<PlanCompositionResponse> plan = tools.PlanComposition(name: Template, seed: "plan-seed");

        (JsonObject value, JsonObject result, int length) = Read(tools.ApplyComposition(planId: plan.Value!.PlanId));

        Assert.Multiple(() =>
        {
            Assert.That(value["appliedPlanId"]!.GetValue<string>(), Is.EqualTo(plan.Value.PlanId));
            Assert.That(result.Select(pair => pair.Key), Is.EquivalentTo(s_summaryMembers));
            Assert.That(scene.Children, Has.Count.GreaterThan(3));
            Assert.That(length, Is.LessThan(8_000), $"{length} characters");
        });
    }

    [Test]
    public void A_stored_plan_returns_every_change_when_asked_to()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        ToolResult<PlanCompositionResponse> plan = tools.PlanComposition(name: Template, seed: "plan-seed");

        (_, JsonObject result, _) = Read(
            tools.ApplyComposition(planId: plan.Value!.PlanId, quiet: false, includeDocument: true)
        );

        Assert.That(result.Select(pair => pair.Key), Is.EquivalentTo(s_fullMembers.Append("document")));
    }

    // Every template is a large change, and every one of them is answered in a size a client shows.
    [TestCaseSource(nameof(Templates))]
    public void Every_template_answers_with_a_summary(string name)
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);

        (_, JsonObject result, int length) = Read(
            session.CreateEditTools().ApplyComposition(name: name, seed: "template-seed")
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.Select(pair => pair.Key), Is.EquivalentTo(s_summaryMembers));
            Assert.That(scene.Children, Is.Not.Empty);
            // 98,601 to 420,686 characters before.
            Assert.That(length, Is.LessThan(8_000), $"{length} characters");
        });
    }

    // Over MCP, quiet is a nullable boolean that a client may leave out, send as null or set either way.
    [Test]
    public async Task A_client_gets_the_summary_unless_it_sets_quiet()
    {
        string workspace = TestWorkspace.CreateDirectory();
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(
            TestWorkspace.CreateDirectory()
        );
        McpClient client = server.Client;
        CallToolResult create = await client.CallToolAsync(
            "create_project",
            new Dictionary<string, object?>
            {
                ["path"] = Path.Combine(workspace, "composition.bep"),
                ["width"] = 320,
                ["height"] = 180,
                ["frameRate"] = 30,
                ["duration"] = "00:00:30",
            }
        );
        Assert.That(create.IsError, Is.Not.True);

        McpClientTool applyComposition = (await client.ListToolsAsync()).Single(tool =>
            tool.Name == "apply_composition"
        );
        JsonElement schema = applyComposition.JsonSchema;
        string[] required = schema.TryGetProperty("required", out JsonElement requiredNames)
            ? [.. requiredNames.EnumerateArray().Select(name => name.GetString()!)]
            : [];

        // Five applications, one for every way a client may pass quiet and includeDocument.
        var results = new Dictionary<string, JsonObject>();
        foreach (
            (string label, Dictionary<string, object?> extra) in new (string, Dictionary<string, object?>)[]
            {
                ("omitted", []),
                ("null", new() { ["quiet"] = null }),
                ("false", new() { ["quiet"] = false }),
                ("true", new() { ["quiet"] = true }),
                ("document", new() { ["includeDocument"] = true }),
            }
        )
        {
            var arguments = new Dictionary<string, object?> { ["name"] = Template, ["seed"] = label };
            foreach (KeyValuePair<string, object?> pair in extra)
            {
                arguments[pair.Key] = pair.Value;
            }

            CallToolResult result = await client.CallToolAsync("apply_composition", arguments);
            Assert.That(result.IsError, Is.Not.True, label);
            JsonNode response = JsonNode.Parse(result.Content.OfType<TextContentBlock>().Single().Text)!;
            Assert.That(response["isSuccess"]!.GetValue<bool>(), Is.True, response.ToJsonString());
            results[label] = response["value"]!["result"]!.AsObject();
        }

        Assert.Multiple(() =>
        {
            Assert.That(schema.GetProperty("properties").TryGetProperty("quiet", out _), Is.True);
            Assert.That(schema.GetProperty("properties").TryGetProperty("includeDocument", out _), Is.True);
            Assert.That(required, Does.Not.Contain("quiet").And.Not.Contain("includeDocument"));
            Assert.That(results["omitted"].Select(pair => pair.Key), Is.EquivalentTo(s_summaryMembers));
            Assert.That(results["null"].Select(pair => pair.Key), Is.EquivalentTo(s_summaryMembers));
            Assert.That(results["false"].Select(pair => pair.Key), Is.EquivalentTo(s_fullMembers));
            Assert.That(results["true"].Select(pair => pair.Key), Is.EquivalentTo(s_quietMembers));
            Assert.That(
                results["document"].Select(pair => pair.Key),
                Is.EquivalentTo(s_summaryMembers.Append("document"))
            );
        });
    }

    [Test]
    public void The_description_states_the_limits_of_the_summary()
    {
        MethodInfo method = typeof(EditTools).GetMethod(nameof(EditTools.ApplyComposition))!;
        string description = method.GetCustomAttribute<DescriptionAttribute>()!.Description;
        string Describe(string parameter) =>
            method
                .GetParameters()
                .Single(item => item.Name == parameter)
                .GetCustomAttribute<DescriptionAttribute>()!
                .Description;

        Assert.Multiple(() =>
        {
            Assert.That(description, Does.Contain("what apply_edit answers"));
            Assert.That(description, Does.Contain($"past {EditTools.SummaryThresholdText} characters"));
            Assert.That(description, Does.Contain($"the first {EditTools.SummaryChangeLimitText} changes"));
            Assert.That(description, Does.Contain("quiet:false").And.Contain("includeDocument=true"));
            Assert.That(Describe("quiet"), Does.Contain($"under {EditTools.SummaryThresholdText} characters"));
            Assert.That(Describe("includeDocument"), Does.Contain("full updated document"));
        });
    }

    // The response as the client receives it: the tool's value, its result, and its length in characters.
    private static (JsonObject Value, JsonObject Result, int Length) Read(ToolResult<ApplyCompositionResponse> result)
    {
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        string json = JsonSerializer.Serialize(result, ToolResultExtensions.ToolSerializerOptions);
        JsonObject value = JsonNode.Parse(json)!["value"]!.AsObject();
        return (value, value["result"]!.AsObject(), json.Length);
    }
}
