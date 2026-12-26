using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;

namespace Beutl.AgentToolkit.Tests.Reconciliation;

// apply_edit lists every change of an edit, which costs tens of thousands of characters once an edit inserts a handful of
// elements. A large edit answers with a summary, a small one keeps the full response, and quiet says which is wanted.
// These read the response as the client sees it, so the shape and the size are what is checked.
public sealed class ApplyEditResponseSizeTests
{
    // The members of the full response a small edit has always returned.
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

    [Test]
    public void A_small_edit_keeps_the_full_response()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);

        (JsonObject response, int length) = Read(
            session.CreateEditTools().ApplyEdit(patch: InsertPatch(1), schemaVersion: SchemaVersion.Current)
        );

        Assert.Multiple(() =>
        {
            Assert.That(response.Select(pair => pair.Key), Is.EquivalentTo(s_fullMembers));
            Assert.That(response["changes"]!.AsArray(), Has.Count.EqualTo(1));
            Assert.That(response["appliedChangeSet"]!.AsArray(), Has.Count.EqualTo(1));
            Assert.That(response["validation"]!.AsArray(), Is.Not.Empty);
            // Every Id the edit created, nested brushes and transforms included, as it has always listed them.
            Assert.That(
                response["createdIds"]!.AsArray(),
                Has.Count.EqualTo(response["createdIdCount"]!.GetValue<int>())
            );
            Assert.That(length, Is.LessThan(EditTools.SummaryThresholdCharacters));
        });
    }

    [Test]
    public void A_rename_keeps_the_full_response_whatever_the_scene_holds()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        Assert.That(
            tools.ApplyEdit(patch: InsertPatch(30), schemaVersion: SchemaVersion.Current, quiet: true).IsSuccess,
            Is.True
        );

        (JsonObject response, _) = Read(
            tools.ApplyEdit(
                patch: new JsonObject
                {
                    ["Elements"] = new JsonArray(
                        new JsonObject { ["Id"] = scene.Children[4].Id.Value.ToString(), ["Name"] = "Renamed" }
                    ),
                },
                schemaVersion: SchemaVersion.Current
            )
        );

        Assert.That(response.Select(pair => pair.Key), Is.EquivalentTo(s_fullMembers));
    }

    [Test]
    public void A_large_edit_returns_a_summary_and_is_applied_in_full()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);

        (JsonObject response, int length) = Read(
            session.CreateEditTools().ApplyEdit(patch: InsertPatch(10), schemaVersion: SchemaVersion.Current)
        );

        JsonArray createdIds = response["createdIds"]!.AsArray();
        JsonArray firstChanges = response["firstChanges"]!.AsArray();
        Assert.Multiple(() =>
        {
            Assert.That(response.Select(pair => pair.Key), Is.EquivalentTo(s_summaryMembers));
            Assert.That(response["valid"]!.GetValue<bool>(), Is.True);
            Assert.That(response["operations"]!["insert-child"]!.GetValue<int>(), Is.EqualTo(10));
            Assert.That(response["changeCount"]!.GetValue<int>(), Is.EqualTo(10));
            Assert.That(response["validationCount"]!.GetValue<int>(), Is.GreaterThan(0));
            Assert.That(scene.Children, Has.Count.EqualTo(10));

            // The Elements the edit inserted, by name; what is nested in them is only counted.
            Assert.That(
                createdIds.Select(item => item!["name"]!.GetValue<string>()),
                Is.EquivalentTo(Enumerable.Range(0, 10).Select(index => $"Shot {index:00} card"))
            );
            Assert.That(
                createdIds.Select(item => item!["id"]!.GetValue<string>()),
                Is.EquivalentTo(scene.Children.Select(element => element.Id.Value.ToString()))
            );
            Assert.That(
                createdIds.Select(item => item!["path"]!.GetValue<string>()),
                Has.All.StartsWith("$/Elements[Id=")
            );
            Assert.That(response["createdIdCount"]!.GetValue<int>(), Is.EqualTo(90));

            Assert.That(response["warnings"]!.AsArray(), Is.Empty);
            Assert.That(
                firstChanges,
                Has.Count.EqualTo(int.Parse(EditTools.SummaryChangeLimitText, CultureInfo.InvariantCulture))
            );
            Assert.That(
                firstChanges.Select(change => change!["operation"]!.GetValue<string>()),
                Has.All.EqualTo("insert-child")
            );
            Assert.That(
                firstChanges.Select(change => change!["targetId"]!.GetValue<string>()),
                Is.EqualTo(createdIds.Take(5).Select(item => item!["id"]!.GetValue<string>()))
            );
            // An inserted subtree is the bulk of a change and stays out of the first changes, absent rather than null.
            Assert.That(
                firstChanges.Select(change => change!.AsObject().Select(pair => pair.Key)),
                Has.All.EquivalentTo(new[] { "operation", "path", "targetId", "index" })
            );
            Assert.That(response["hint"]!.GetValue<string>(), Does.Contain("quiet:false"));
            Assert.That(length, Is.LessThan(6_000));
        });
    }

    [Test]
    public void Include_document_adds_the_document_to_a_summary()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);

        (JsonObject response, _) = Read(
            session
                .CreateEditTools()
                .ApplyEdit(patch: InsertPatch(10), schemaVersion: SchemaVersion.Current, includeDocument: true)
        );

        Assert.Multiple(() =>
        {
            Assert.That(response.Select(pair => pair.Key), Is.EquivalentTo(s_summaryMembers.Append("document")));
            Assert.That(response["document"]!["Elements"]!.AsArray(), Has.Count.EqualTo(10));
        });
    }

    [Test]
    public void A_large_rebuild_of_a_scene_stays_compact()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        Assert.That(
            tools.ApplyEdit(patch: InsertPatch(90), schemaVersion: SchemaVersion.Current, quiet: true).IsSuccess,
            Is.True
        );

        // A desired document written without Ids replaces every element that no sibling of the scene has the name of: 90 removed,
        // 90 inserted. An element with the name of one of the scene keeps its Id instead, which a test below covers.
        JsonObject desired = session.Documents.Read(scene);
        JsonArray rebuilt = InsertPatch(90)["Elements"]!.AsArray();
        foreach (JsonNode? element in rebuilt)
        {
            element!["Name"] = $"{element["Name"]!.GetValue<string>()} again";
        }

        desired["Elements"] = rebuilt.DeepClone();
        (JsonObject response, int length) = Read(
            tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current)
        );

        Assert.Multiple(() =>
        {
            Assert.That(response.Select(pair => pair.Key), Is.EquivalentTo(s_summaryMembers));
            Assert.That(response["operations"]!["insert-child"]!.GetValue<int>(), Is.EqualTo(90));
            Assert.That(response["operations"]!["remove-child"]!.GetValue<int>(), Is.EqualTo(90));
            Assert.That(response["createdIds"]!.AsArray(), Has.Count.EqualTo(90));
            Assert.That(scene.Children, Has.Count.EqualTo(90));
            Assert.That(length, Is.LessThan(30_000), $"{length} characters");
        });
    }

    // A desired document that leaves the Ids out of what it rebuilds keeps them (#5779), and says which entries kept theirs.
    [Test]
    public void A_rebuild_lists_the_entries_that_kept_their_ids_in_the_full_response()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        Assert.That(
            tools.ApplyEdit(patch: InsertPatch(2), schemaVersion: SchemaVersion.Current, quiet: true).IsSuccess,
            Is.True
        );
        string[] before =
        [
            .. scene.Children.SelectMany(element =>
                element.Objects.Select(obj => obj.Id.Value.ToString()).Prepend(element.Id.Value.ToString())
            ),
        ];

        JsonObject desired = session.Documents.Read(scene);
        desired["Elements"] = InsertPatch(2)["Elements"]!.DeepClone();
        (JsonObject response, _) = Read(
            tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current, quiet: false)
        );

        JsonArray kept = response["keptIds"]!.AsArray();
        Assert.Multiple(() =>
        {
            Assert.That(
                response.Select(pair => pair.Key),
                Is.EquivalentTo(s_fullMembers.Append("keptIds").Append("keptIdCount"))
            );
            // The two cards and the three objects of each, with nothing inserted.
            Assert.That(response["keptIdCount"]!.GetValue<int>(), Is.EqualTo(8));
            Assert.That(kept.Select(item => item!["id"]!.GetValue<string>()), Is.EqualTo(before));
            Assert.That(kept[0]!.AsObject().Select(pair => pair.Key), Is.EquivalentTo(new[] { "id", "type", "name" }));
            Assert.That(
                kept.Select(item => item!["name"]!.GetValue<string>()).Take(4),
                Is.EqualTo(new[] { "Shot 00 card", "Shot 00 background", "Shot 00 title", "Shot 00 caption" })
            );
            // What the cards hold without a name, such as the children of a transform and the keyframes, is inserted as it was.
            Assert.That(
                response["createdIds"]!.AsArray().Select(item => item!["id"]!.GetValue<string>()).Intersect(before),
                Is.Empty
            );
        });
    }

    [Test]
    public void A_summary_of_a_large_rebuild_holds_the_first_kept_ids_and_says_so()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        Assert.That(
            tools.ApplyEdit(patch: InsertPatch(30), schemaVersion: SchemaVersion.Current, quiet: true).IsSuccess,
            Is.True
        );
        Guid[] before = [.. scene.Children.Select(element => element.Id.Value)];

        JsonObject desired = session.Documents.Read(scene);
        desired["Elements"] = InsertPatch(30)["Elements"]!.DeepClone();
        (JsonObject response, _) = Read(tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current));

        Assert.Multiple(() =>
        {
            Assert.That(
                response.Select(pair => pair.Key),
                Is.EquivalentTo(s_summaryMembers.Append("keptIds").Append("keptIdCount"))
            );
            Assert.That(scene.Children.Select(element => element.Id.Value), Is.EqualTo(before));
            // Thirty cards and their ninety objects kept their Ids; the summary holds the first hundred, as createdIds does.
            Assert.That(response["keptIdCount"]!.GetValue<int>(), Is.EqualTo(120));
            Assert.That(response["keptIds"]!.AsArray(), Has.Count.EqualTo(100));
            Assert.That(
                response["hint"]!.GetValue<string>(),
                Does.Contain("first 100 of the 120 entries that kept their Ids")
            );
            // The cards and their objects were not inserted, so createdIds holds none of them.
            Assert.That(
                response["createdIds"]!
                    .AsArray()
                    .Select(item => item!["id"]!.GetValue<string>())
                    .Intersect(before.Select(id => id.ToString())),
                Is.Empty
            );
        });
    }

    // A summary that lists every kept Id has nothing to say about a cut.
    [Test]
    public void A_summary_of_a_small_number_of_kept_ids_lists_them_all()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        Assert.That(
            tools.ApplyEdit(patch: InsertPatch(2), schemaVersion: SchemaVersion.Current, quiet: true).IsSuccess,
            Is.True
        );

        // Two kept cards, and a text so long that the response is a summary.
        JsonObject desired = session.Documents.Read(scene);
        JsonArray rebuilt = InsertPatch(2)["Elements"]!.AsArray();
        rebuilt[0]!["Objects"]![1]!["Text"] = new string('x', 20_000);
        desired["Elements"] = rebuilt.DeepClone();
        (JsonObject response, _) = Read(tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current));

        Assert.Multiple(() =>
        {
            Assert.That(
                response.Select(pair => pair.Key),
                Is.EquivalentTo(s_summaryMembers.Append("keptIds").Append("keptIdCount"))
            );
            Assert.That(response["keptIds"]!.AsArray(), Has.Count.EqualTo(8));
            Assert.That(response["keptIdCount"]!.GetValue<int>(), Is.EqualTo(8));
            Assert.That(
                response["hint"]!.GetValue<string>(),
                Does.Contain("keptIds lists").And.Not.Contain("keptIds holds")
            );
        });
    }

    [Test]
    public void Quiet_false_returns_every_change_of_a_large_edit()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);

        (JsonObject response, int length) = Read(
            session
                .CreateEditTools()
                .ApplyEdit(patch: InsertPatch(10), schemaVersion: SchemaVersion.Current, quiet: false)
        );

        Assert.Multiple(() =>
        {
            Assert.That(response.Select(pair => pair.Key), Is.EquivalentTo(s_fullMembers));
            Assert.That(response["changes"]!.AsArray(), Has.Count.EqualTo(10));
            Assert.That(response["appliedChangeSet"]!.AsArray(), Has.Count.EqualTo(10));
            Assert.That(response["createdIds"]!.AsArray(), Has.Count.EqualTo(90));
            Assert.That(length, Is.GreaterThan(EditTools.SummaryThresholdCharacters));
        });
    }

    [Test]
    public void Quiet_true_keeps_the_quiet_response_of_a_large_edit()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);

        (JsonObject response, _) = Read(
            session
                .CreateEditTools()
                .ApplyEdit(patch: InsertPatch(10), schemaVersion: SchemaVersion.Current, quiet: true)
        );

        Assert.Multiple(() =>
        {
            Assert.That(response.Select(pair => pair.Key), Is.EquivalentTo(s_quietMembers));
            // Named entities at every depth: the 10 elements and their 30 objects.
            Assert.That(response["createdIds"]!.AsArray(), Has.Count.EqualTo(40));
            Assert.That(response["createdIdCount"]!.GetValue<int>(), Is.EqualTo(90));
        });
    }

    [Test]
    public void The_size_of_the_response_decides_not_the_number_of_changes()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        Assert.That(
            tools.ApplyEdit(patch: InsertPatch(20), schemaVersion: SchemaVersion.Current, quiet: true).IsSuccess,
            Is.True
        );

        // Fifteen changes that are each a few words stay under the limit.
        (JsonObject renames, int renamesLength) = Read(
            tools.ApplyEdit(
                patch: new JsonObject
                {
                    ["Elements"] = new JsonArray(
                        scene
                            .Children.Take(15)
                            .Select(
                                (element, index) =>
                                    (JsonNode)
                                        new JsonObject
                                        {
                                            ["Id"] = element.Id.Value.ToString(),
                                            ["Name"] = $"Renamed {index}",
                                        }
                            )
                            .ToArray()
                    ),
                },
                schemaVersion: SchemaVersion.Current
            )
        );

        // One change that inserts a long text does not.
        JsonObject longText = InsertPatch(1);
        longText["Elements"]![0]!["Start"] = TimeSpan.FromSeconds(100).ToString("c");
        longText["Elements"]![0]!["Objects"]![1]!["Text"] = new string('x', 20_000);
        (JsonObject insert, _) = Read(tools.ApplyEdit(patch: longText, schemaVersion: SchemaVersion.Current));

        Assert.Multiple(() =>
        {
            Assert.That(renames["changeCount"]!.GetValue<int>(), Is.EqualTo(15));
            Assert.That(renames.Select(pair => pair.Key), Is.EquivalentTo(s_fullMembers));
            Assert.That(renamesLength, Is.LessThan(EditTools.SummaryThresholdCharacters));
            Assert.That(insert["changeCount"]!.GetValue<int>(), Is.EqualTo(1));
            Assert.That(insert.Select(pair => pair.Key), Is.EquivalentTo(s_summaryMembers));
        });
    }

    [Test]
    public void A_summary_lists_each_distinct_warning_once()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        JsonObject patch = InsertPatch(10);
        foreach (JsonNode? element in patch["Elements"]!.AsArray())
        {
            element!["Objects"]![1]!["FontFamily"] = "No Such Family 5778";
        }

        (JsonObject response, _) = Read(
            session.CreateEditTools().ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current)
        );

        JsonArray warnings = response["warnings"]!.AsArray();
        Assert.Multiple(() =>
        {
            Assert.That(response["validationStatuses"]!["Warning"]!.GetValue<int>(), Is.EqualTo(10));
            Assert.That(warnings, Has.Count.EqualTo(1));
            Assert.That(warnings[0]!["status"]!.GetValue<string>(), Is.EqualTo("Warning"));
            Assert.That(warnings[0]!["message"]!.GetValue<string>(), Does.Contain("No Such Family 5778"));
            Assert.That(warnings[0]!["hint"]!.GetValue<string>(), Does.Contain("list_fonts"));
        });
    }

    // Twelve families that are not installed are twelve distinct warnings; the summary lists ten and says there are more.
    [Test]
    public void A_summary_of_more_distinct_warnings_than_it_lists_says_so()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        JsonObject patch = InsertPatch(12);
        int family = 0;
        foreach (JsonNode? element in patch["Elements"]!.AsArray())
        {
            element!["Objects"]![1]!["FontFamily"] = $"No Such Family 5778-{family++}";
        }

        (JsonObject response, _) = Read(
            session.CreateEditTools().ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current)
        );

        Assert.Multiple(() =>
        {
            Assert.That(response["validationStatuses"]!["Warning"]!.GetValue<int>(), Is.EqualTo(12));
            Assert.That(response["warnings"]!.AsArray(), Has.Count.EqualTo(10));
            Assert.That(response["hint"]!.GetValue<string>(), Does.Contain("first 10 of the 12 distinct warnings"));
        });
    }

    [Test]
    public void A_summary_lists_a_coerced_value_once_with_the_value_it_became()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        JsonObject patch = InsertPatch(10);
        foreach (JsonNode? element in patch["Elements"]!.AsArray())
        {
            element!["Objects"]![1]!["Opacity"] = 250;
        }

        (JsonObject response, _) = Read(
            session.CreateEditTools().ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current)
        );

        JsonArray warnings = response["warnings"]!.AsArray();
        Assert.Multiple(() =>
        {
            Assert.That(response["validationStatuses"]!["Coerced"]!.GetValue<int>(), Is.EqualTo(10));
            Assert.That(warnings, Has.Count.EqualTo(1));
            Assert.That(warnings[0]!["status"]!.GetValue<string>(), Is.EqualTo("Coerced"));
            Assert.That(warnings[0]!["originalValue"]!.GetValue<int>(), Is.EqualTo(250));
            Assert.That(warnings[0]!["coercedValue"]!.GetValue<int>(), Is.EqualTo(100));
        });
    }

    [Test]
    public void A_summary_of_more_inserts_than_it_lists_says_so()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);

        (JsonObject response, int length) = Read(
            session.CreateEditTools().ApplyEdit(patch: InsertPatch(120), schemaVersion: SchemaVersion.Current)
        );

        Assert.Multiple(() =>
        {
            Assert.That(scene.Children, Has.Count.EqualTo(120));
            Assert.That(response["changeCount"]!.GetValue<int>(), Is.EqualTo(120));
            Assert.That(response["createdIds"]!.AsArray(), Has.Count.EqualTo(100));
            Assert.That(response["createdIdCount"]!.GetValue<int>(), Is.EqualTo(120 * 9));
            Assert.That(response["hint"]!.GetValue<string>(), Does.Contain("first 100 of the 120 entities"));
            Assert.That(length, Is.LessThan(25_000), $"{length} characters");
        });
    }

    [Test]
    public void A_summary_of_inserted_objects_lists_the_objects()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(2));
        using var session = new AgentToolkitTestSession(scene);
        JsonObject text = InsertPatch(1)["Elements"]![0]!["Objects"]![1]!.AsObject();
        var objects = new JsonArray();
        for (int i = 0; i < 10; i++)
        {
            var copy = (JsonObject)text.DeepClone();
            copy["Name"] = $"Line {i}";
            copy["Text"] = new string('x', 2_000);
            objects.Add(copy);
        }

        (JsonObject response, _) = Read(
            session
                .CreateEditTools()
                .ApplyEdit(
                    patch: new JsonObject
                    {
                        ["Elements"] = new JsonArray(
                            new JsonObject { ["Id"] = element.Id.Value.ToString(), ["Objects"] = objects }
                        ),
                    },
                    schemaVersion: SchemaVersion.Current
                )
        );

        JsonArray createdIds = response["createdIds"]!.AsArray();
        Assert.Multiple(() =>
        {
            Assert.That(response.Select(pair => pair.Key), Is.EquivalentTo(s_summaryMembers));
            Assert.That(element.Objects, Has.Count.EqualTo(10));
            Assert.That(
                createdIds.Select(item => item!["name"]!.GetValue<string>()),
                Is.EqualTo(Enumerable.Range(0, 10).Select(index => $"Line {index}"))
            );
            Assert.That(
                createdIds.Select(item => item!["path"]!.GetValue<string>()),
                Has.All.Contain($"$/Elements[Id={element.Id.Value}]/Objects[Id=")
            );
            // Each line's brush is created too, and only counted.
            Assert.That(response["createdIdCount"]!.GetValue<int>(), Is.EqualTo(20));
        });
    }

    [Test]
    public void A_large_edit_that_is_rejected_keeps_its_error()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        JsonObject patch = InsertPatch(10);
        patch["Elements"]![3]!["Start"] = "-00:00:01";

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error?.Message, Does.Contain("Start"));
            Assert.That(scene.Children, Is.Empty);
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
                ["path"] = Path.Combine(workspace, "summary.bep"),
                ["width"] = 320,
                ["height"] = 180,
                ["frameRate"] = 30,
                ["duration"] = "00:00:30",
            }
        );
        Assert.That(create.IsError, Is.Not.True);

        McpClientTool applyEdit = (await client.ListToolsAsync()).Single(tool => tool.Name == "apply_edit");
        JsonElement schema = applyEdit.JsonSchema;
        string[] required = schema.TryGetProperty("required", out JsonElement requiredNames)
            ? [.. requiredNames.EnumerateArray().Select(name => name.GetString()!)]
            : [];

        // Four edits that insert ten elements each, one for every way a client may pass quiet.
        var results = new Dictionary<string, JsonObject>();
        int first = 0;
        foreach (
            (string label, Dictionary<string, object?> extra) in new (string, Dictionary<string, object?>)[]
            {
                ("omitted", []),
                ("null", new() { ["quiet"] = null }),
                ("false", new() { ["quiet"] = false }),
                ("true", new() { ["quiet"] = true }),
            }
        )
        {
            var arguments = new Dictionary<string, object?>
            {
                ["schemaVersion"] = SchemaVersion.Current,
                ["patch"] = InsertPatch(10, first),
            };
            first += 10;
            foreach (KeyValuePair<string, object?> pair in extra)
            {
                arguments[pair.Key] = pair.Value;
            }

            CallToolResult result = await client.CallToolAsync("apply_edit", arguments);
            Assert.That(result.IsError, Is.Not.True, label);
            results[label] = JsonNode.Parse(result.Content.OfType<TextContentBlock>().Single().Text)![
                "value"
            ]!.AsObject();
        }

        Assert.Multiple(() =>
        {
            Assert.That(schema.GetProperty("properties").TryGetProperty("quiet", out _), Is.True);
            Assert.That(required, Does.Not.Contain("quiet"));
            Assert.That(results["omitted"].Select(pair => pair.Key), Is.EquivalentTo(s_summaryMembers));
            Assert.That(results["null"].Select(pair => pair.Key), Is.EquivalentTo(s_summaryMembers));
            Assert.That(results["false"].Select(pair => pair.Key), Is.EquivalentTo(s_fullMembers));
            Assert.That(results["true"].Select(pair => pair.Key), Is.EquivalentTo(s_quietMembers));
        });
    }

    [Test]
    public void The_description_states_the_limits_of_the_summary()
    {
        string description = typeof(EditTools)
            .GetMethod(nameof(EditTools.ApplyEdit))!
            .GetCustomAttribute<DescriptionAttribute>()!
            .Description;
        string quietDescription = typeof(EditTools)
            .GetMethod(nameof(EditTools.ApplyEdit))!
            .GetParameters()
            .Single(parameter => parameter.Name == "quiet")
            .GetCustomAttribute<DescriptionAttribute>()!
            .Description;

        Assert.Multiple(() =>
        {
            Assert.That(
                EditTools.SummaryThresholdText,
                Is.EqualTo(EditTools.SummaryThresholdCharacters.ToString("N0", CultureInfo.InvariantCulture))
            );
            Assert.That(description, Does.Contain($"past {EditTools.SummaryThresholdText} characters"));
            Assert.That(description, Does.Contain($"the first {EditTools.SummaryChangeLimitText} changes"));
            Assert.That(description, Does.Contain("quiet:false"));
            Assert.That(quietDescription, Does.Contain($"under {EditTools.SummaryThresholdText} characters"));
        });
    }

    [Test]
    public void The_description_states_the_matching_rule_and_the_kept_ids()
    {
        string description = typeof(EditTools)
            .GetMethod(nameof(EditTools.ApplyEdit))!
            .GetCustomAttribute<DescriptionAttribute>()!
            .Description;
        string desiredDescription = typeof(EditTools)
            .GetMethod(nameof(EditTools.ApplyEdit))!
            .GetParameters()
            .Single(parameter => parameter.Name == "desired")
            .GetCustomAttribute<DescriptionAttribute>()!
            .Description;

        Assert.Multiple(() =>
        {
            Assert.That(
                description,
                Does.Contain("omits Id").And.Contain("same $type and the same Name").And.Contain("in order")
            );
            Assert.That(description, Does.Contain("keptIds").And.Contain("keptIdCount"));
            Assert.That(desiredDescription, Does.Contain("omits Id").And.Contain("same $type and Name"));
        });
    }

    // The response as the client receives it: the members of the tool's value, and its length in characters.
    private static (JsonObject Response, int Length) Read(ToolResult<ApplyEditResponse> result)
    {
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        string json = JsonSerializer.Serialize(result, ToolResultExtensions.ToolSerializerOptions);
        return (JsonNode.Parse(json)!["value"]!.AsObject(), json.Length);
    }

    // A patch that inserts elements as an agent writes them: a card of a background and two lines of text.
    private static JsonObject InsertPatch(int count, int first = 0) =>
        new()
        {
            ["Elements"] = new JsonArray(
                Enumerable.Range(first, count).Select(index => (JsonNode)CreateElementJson(index)).ToArray()
            ),
        };

    private static JsonObject CreateElementJson(int index)
    {
        string brush = IdentityHelper.WriteDiscriminator(typeof(Beutl.Media.SolidColorBrush));
        string group = IdentityHelper.WriteDiscriminator(typeof(Beutl.Graphics.Transformation.TransformGroup));
        string translate = IdentityHelper.WriteDiscriminator(typeof(Beutl.Graphics.Transformation.TranslateTransform));
        string text = IdentityHelper.WriteDiscriminator(typeof(TextBlock));
        JsonObject Brush(string color) => new() { ["$type"] = brush, ["Color"] = color };

        return new JsonObject
        {
            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Element)),
            ["Name"] = $"Shot {index:00} card",
            ["Start"] = TimeSpan.FromSeconds(index * 2).ToString("c"),
            ["Length"] = TimeSpan.FromSeconds(2).ToString("c"),
            ["ZIndex"] = index % 6,
            ["Objects"] = new JsonArray(
                new JsonObject
                {
                    ["$type"] = IdentityHelper.WriteDiscriminator(typeof(RectShape)),
                    ["Name"] = $"Shot {index:00} background",
                    ["Width"] = 1280,
                    ["Height"] = 320,
                    ["Fill"] = Brush("#e6101820"),
                    ["Transform"] = new JsonObject
                    {
                        ["$type"] = group,
                        ["Children"] = new JsonArray(
                            new JsonObject
                            {
                                ["$type"] = translate,
                                ["X"] = 0,
                                ["Y"] = 120,
                            }
                        ),
                    },
                },
                new JsonObject
                {
                    ["$type"] = text,
                    ["Name"] = $"Shot {index:00} title",
                    ["Text"] = $"Title of shot {index}",
                    ["Size"] = 72,
                    ["Fill"] = Brush("#fff5f5f5"),
                    ["Animations"] = new JsonObject
                    {
                        ["Opacity"] = new JsonObject
                        {
                            ["$kf"] = new JsonArray(new JsonArray(0, 0), new JsonArray(0.4, 100, "CubicEaseOut")),
                        },
                    },
                },
                new JsonObject
                {
                    ["$type"] = text,
                    ["Name"] = $"Shot {index:00} caption",
                    ["Text"] = $"Caption of shot {index}",
                    ["Size"] = 36,
                    ["Fill"] = Brush("#ffb0b8c0"),
                }
            ),
        };
    }
}
