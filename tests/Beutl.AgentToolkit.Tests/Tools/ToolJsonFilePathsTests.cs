using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.NodeGraphs;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tests.NodeGraphs;
using Beutl.AgentToolkit.Tools;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Beutl.AgentToolkit.Tests.Tools;

public sealed class ToolJsonFilePathsTests
{
    private Beutl.Services.LibraryService _library = null!;

    [SetUp]
    public void SetUp() => _library = TypeRegistration.CreateLibraryService();

    [TearDown]
    public void TearDown() => _library.Dispose();

    [Test]
    public void Read_document_writes_full_scene_to_output_path_and_omits_inline_document()
    {
        string dir = TestWorkspace.CreateDirectory();
        var scene = new Scene(640, 360, "日本語シーン")
        {
            Duration = { Value = MediaTime.FromSeconds(3) },
            Uri = new Uri(Path.Combine(dir, "Scene.scene")),
        };
        var element = new Element
        {
            Name = { Value = "タイトル" },
            Length = { Value = MediaTime.FromSeconds(2) },
            Uri = new Uri(Path.Combine(dir, "title.belm")),
        };
        element.AddObject(new TextBlock { Text = { Value = "こんにちは" } });
        scene.Children.Add(element);

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager manager = session.CreateManager();
        var query = new QueryTools(manager, new SchemaGenerator(_library), TestFonts.Manager);

        string outputPath = Path.Combine(dir, "nested", "document.json");
        ToolResult<ReadDocumentResponse> written = query.ReadDocument(outputPath: outputPath);
        ToolResult<ReadDocumentResponse> inline = query.ReadDocument();

        Assert.That(written.IsSuccess, Is.True, written.Error?.Message);
        Assert.That(inline.IsSuccess, Is.True, inline.Error?.Message);

        ReadDocumentResponse response = written.Value!;
        string raw = File.ReadAllText(response.OutputPath!, Encoding.UTF8);
        JsonObject? parsed = JsonNode.Parse(raw)?.AsObject();

        Assert.Multiple(() =>
        {
            Assert.That(response.Document, Is.Null);
            Assert.That(response.SchemaVersion, Is.EqualTo(SchemaVersion.Current));
            Assert.That(response.OutputPath, Is.Not.Null);
            Assert.That(File.Exists(response.OutputPath!), Is.True);
            Assert.That(response.ByteCount, Is.EqualTo(Encoding.UTF8.GetByteCount(raw)));
            Assert.That(raw, Does.Contain("こんにちは"));
            Assert.That(JsonNode.DeepEquals(parsed, inline.Value!.Document), Is.True);
        });

        string serialized = JsonSerializer.Serialize(written, JsonSerializerOptions.Web);
        JsonObject envelope = JsonNode.Parse(serialized)!.AsObject();
        JsonObject value = envelope["value"]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(value.ContainsKey("document"), Is.False);
            Assert.That(value["outputPath"]!.GetValue<string>(), Is.EqualTo(response.OutputPath));
            Assert.That(value["byteCount"]!.GetValue<long>(), Is.EqualTo(response.ByteCount));
        });
    }

    [Test]
    public void Read_document_output_path_supports_root_id_and_enforces_overwrite_guard()
    {
        string dir = TestWorkspace.CreateDirectory();
        var scene = new Scene(640, 360, "Scene") { Uri = new Uri(Path.Combine(dir, "Scene.scene")) };
        var element = new Element
        {
            Name = { Value = "target" },
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(Path.Combine(dir, "target.belm")),
        };
        element.AddObject(new TextBlock { Text = { Value = "Scoped" } });
        scene.Children.Add(element);
        scene.Children.Add(
            new Element
            {
                Name = { Value = "sibling" },
                Length = { Value = MediaTime.FromSeconds(1) },
                Uri = new Uri(Path.Combine(dir, "sibling.belm")),
            }
        );

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager manager = session.CreateManager();
        var query = new QueryTools(manager, new SchemaGenerator(_library), TestFonts.Manager);

        string outputPath = Path.Combine(dir, "element.json");
        File.WriteAllText(outputPath, "existing", Encoding.UTF8);

        ToolResult<ReadDocumentResponse> blocked = query.ReadDocument(
            rootId: element.Id.Value.ToString(),
            outputPath: outputPath
        );
        Assert.Multiple(() =>
        {
            Assert.That(blocked.IsSuccess, Is.False);
            Assert.That(blocked.Error!.Code, Is.EqualTo(ErrorCode.DestructiveIntent));
            Assert.That(File.ReadAllText(outputPath, Encoding.UTF8), Is.EqualTo("existing"));
        });

        ToolResult<ReadDocumentResponse> overwritten = query.ReadDocument(
            rootId: element.Id.Value.ToString(),
            outputPath: outputPath,
            confirmOverwrite: true
        );
        Assert.That(overwritten.IsSuccess, Is.True, overwritten.Error?.Message);
        JsonObject parsed = JsonNode.Parse(File.ReadAllText(outputPath, Encoding.UTF8))!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(parsed["Id"]!.GetValue<string>(), Is.EqualTo(element.Id.Value.ToString()));
            Assert.That(parsed.ToJsonString(), Does.Not.Contain("sibling"));
        });
    }

    [Test]
    public void Read_document_with_unknown_root_id_does_not_create_output_file()
    {
        string dir = TestWorkspace.CreateDirectory();
        using var session = new AgentToolkitTestSession(new Scene(640, 360, "Scene"));
        var query = new QueryTools(session.CreateManager(), new SchemaGenerator(_library), TestFonts.Manager);
        string outputPath = Path.Combine(dir, "uncreated", "doc.json");

        ToolResult<ReadDocumentResponse> result = query.ReadDocument(
            rootId: Guid.NewGuid().ToString(),
            outputPath: outputPath
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.StaleHandle));
            Assert.That(File.Exists(outputPath), Is.False);
            Assert.That(Directory.Exists(Path.GetDirectoryName(outputPath)!), Is.False);
        });
    }

    [Test]
    public void Read_document_rejects_relative_or_directory_output_path()
    {
        string dir = TestWorkspace.CreateDirectory();
        using var session = new AgentToolkitTestSession(new Scene(640, 360, "Scene"));
        var query = new QueryTools(session.CreateManager(), new SchemaGenerator(_library), TestFonts.Manager);

        ToolResult<ReadDocumentResponse> relative = query.ReadDocument(outputPath: "relative.json");
        ToolResult<ReadDocumentResponse> directory = query.ReadDocument(outputPath: dir);

        Assert.Multiple(() =>
        {
            Assert.That(relative.IsSuccess, Is.False);
            Assert.That(relative.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(directory.IsSuccess, Is.False);
            Assert.That(directory.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
        });
    }

    [Test]
    public void Apply_edit_patch_path_applies_atomically_with_single_undo_and_handles_utf8_bom()
    {
        string dir = TestWorkspace.CreateDirectory();
        var scene = new Scene(640, 360, "Scene")
        {
            Duration = { Value = MediaTime.FromSeconds(5) },
            Uri = new Uri(Path.Combine(dir, "Scene.scene")),
        };
        using var session = new AgentToolkitTestSession(scene);
        EditTools edits = session.CreateEditTools();
        int undoBefore = session.History.UndoCount;

        string patchPath = Path.Combine(dir, "patch.json");
        var patch = new JsonObject
        {
            ["Elements"] = new JsonArray(
                new JsonObject
                {
                    ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Element)),
                    ["Name"] = "FromFile1",
                    ["Start"] = "00:00:00",
                    ["Length"] = "00:00:02",
                    ["ZIndex"] = 0,
                    ["Objects"] = new JsonArray(
                        new JsonObject
                        {
                            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(TextBlock)),
                            ["Text"] = "Hello 1",
                        }
                    ),
                },
                new JsonObject
                {
                    ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Element)),
                    ["Name"] = "FromFile2",
                    ["Start"] = "00:00:02",
                    ["Length"] = "00:00:02",
                    ["ZIndex"] = 0,
                    ["Objects"] = new JsonArray(
                        new JsonObject
                        {
                            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(TextBlock)),
                            ["Text"] = "Hello 2",
                        }
                    ),
                }
            ),
        };
        File.WriteAllText(patchPath, patch.ToJsonString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        ToolResult<ApplyEditResponse> result = edits.ApplyEdit(
            patchPath: patchPath,
            schemaVersion: SchemaVersion.Current
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.Valid, Is.True);
            Assert.That(scene.Children, Has.Count.EqualTo(2));
            Assert.That(scene.Children.Select(e => e.Name.Value), Is.EquivalentTo(new[] { "FromFile1", "FromFile2" }));
            Assert.That(session.History.UndoCount, Is.EqualTo(undoBefore + 1));
        });

        Assert.That(session.History.Undo(), Is.True);
        Assert.That(scene.Children, Is.Empty);
        Assert.That(session.History.Redo(), Is.True);
        Assert.That(scene.Children, Has.Count.EqualTo(2));
    }

    [Test]
    public void Apply_edit_desired_path_round_trips_read_document_output_file()
    {
        string dir = TestWorkspace.CreateDirectory();
        var scene = new Scene(640, 360, "Original")
        {
            Duration = { Value = MediaTime.FromSeconds(5) },
            Uri = new Uri(Path.Combine(dir, "Scene.scene")),
        };
        var element = new Element
        {
            Name = { Value = "Before" },
            Length = { Value = MediaTime.FromSeconds(2) },
            Uri = new Uri(Path.Combine(dir, "el.belm")),
        };
        scene.Children.Add(element);

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager manager = session.CreateManager();
        var query = new QueryTools(manager, new SchemaGenerator(_library), TestFonts.Manager);
        var edits = new EditTools(manager);

        string docPath = Path.Combine(dir, "scene.json");
        ToolResult<ReadDocumentResponse> read = query.ReadDocument(outputPath: docPath);
        Assert.That(read.IsSuccess, Is.True, read.Error?.Message);

        JsonObject desired = JsonNode.Parse(File.ReadAllText(docPath, Encoding.UTF8))!.AsObject();
        desired["Elements"]![0]!["Name"] = "After";
        string desiredPath = Path.Combine(dir, "desired.json");
        File.WriteAllText(desiredPath, desired.ToJsonString(), Encoding.UTF8);

        ToolResult<ApplyEditResponse> applied = edits.ApplyEdit(desiredPath: desiredPath);

        Assert.That(applied.IsSuccess, Is.True, applied.Error?.Message);
        Assert.That(scene.Children.Single().Name.Value, Is.EqualTo("After"));
    }

    [Test]
    public void Apply_edit_patch_path_still_enforces_element_locks()
    {
        string dir = TestWorkspace.CreateDirectory();
        var scene = new Scene(640, 360, "Scene")
        {
            Duration = { Value = MediaTime.FromSeconds(5) },
            Uri = new Uri(Path.Combine(dir, "Scene.scene")),
        };
        var locked = new Element
        {
            Name = { Value = "Locked" },
            IsLocked = { Value = true },
            Length = { Value = MediaTime.FromSeconds(2) },
            Uri = new Uri(Path.Combine(dir, "locked.belm")),
        };
        scene.Children.Add(locked);

        using var session = new AgentToolkitTestSession(scene);
        EditTools edits = session.CreateEditTools();

        string patchPath = Path.Combine(dir, "unlock.json");
        var patch = new JsonObject
        {
            ["Elements"] = new JsonArray(
                new JsonObject
                {
                    ["Id"] = locked.Id.Value.ToString(),
                    ["IsLocked"] = false,
                    ["Name"] = "Tampered",
                }
            ),
        };
        File.WriteAllText(patchPath, patch.ToJsonString(), Encoding.UTF8);

        ToolResult<ApplyEditResponse> result = edits.ApplyEdit(
            patchPath: patchPath,
            schemaVersion: SchemaVersion.Current
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(locked.IsLocked.Value, Is.True);
            Assert.That(locked.Name.Value, Is.EqualTo("Locked"));
        });
    }

    [Test]
    public void Apply_edit_validates_exclusivity_paths_and_json_shape()
    {
        string dir = TestWorkspace.CreateDirectory();
        using var session = new AgentToolkitTestSession(new Scene(640, 360, "Scene"));
        EditTools edits = session.CreateEditTools();

        string arrayPath = Path.Combine(dir, "array.json");
        File.WriteAllText(arrayPath, "[]", Encoding.UTF8);

        string malformedPath = Path.Combine(dir, "bad.json");
        File.WriteAllText(malformedPath, "{ invalid", Encoding.UTF8);

        string invalidUtf8Path = Path.Combine(dir, "invalid-utf8.json");
        File.WriteAllBytes(invalidUtf8Path, [.. "{\"a"u8, 0xFF, .. "\":1}"u8]);

        string missingPath = Path.Combine(dir, "missing.json");

        ToolResult<ApplyEditResponse> none = edits.ApplyEdit(schemaVersion: SchemaVersion.Current);
        ToolResult<ApplyEditResponse> bothInlineAndPath = edits.ApplyEdit(
            patch: new JsonObject(),
            patchPath: arrayPath,
            schemaVersion: SchemaVersion.Current
        );
        ToolResult<ApplyEditResponse> bothPaths = edits.ApplyEdit(
            desiredPath: arrayPath,
            patchPath: arrayPath,
            schemaVersion: SchemaVersion.Current
        );
        ToolResult<ApplyEditResponse> relative = edits.ApplyEdit(
            patchPath: "patch.json",
            schemaVersion: SchemaVersion.Current
        );
        ToolResult<ApplyEditResponse> missing = edits.ApplyEdit(
            patchPath: missingPath,
            schemaVersion: SchemaVersion.Current
        );
        ToolResult<ApplyEditResponse> directory = edits.ApplyEdit(patchPath: dir, schemaVersion: SchemaVersion.Current);
        ToolResult<ApplyEditResponse> wrongRoot = edits.ApplyEdit(
            patchPath: arrayPath,
            schemaVersion: SchemaVersion.Current
        );
        ToolResult<ApplyEditResponse> malformed = edits.ApplyEdit(
            desiredPath: malformedPath,
            schemaVersion: SchemaVersion.Current
        );
        ToolResult<ApplyEditResponse> invalidUtf8 = edits.ApplyEdit(
            patchPath: invalidUtf8Path,
            schemaVersion: SchemaVersion.Current
        );

        Assert.Multiple(() =>
        {
            Assert.That(none.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(bothInlineAndPath.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(bothPaths.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(relative.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(missing.Error?.Code, Is.EqualTo(ErrorCode.MediaNotFound));
            Assert.That(directory.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(wrongRoot.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(malformed.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(invalidUtf8.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(invalidUtf8.Error?.Target, Is.EqualTo("patchPath"));
        });
    }

    [Test]
    public void Edit_node_graph_operations_path_applies_and_validates_like_inline_operations()
    {
        string dir = TestWorkspace.CreateDirectory();
        using var scene = new NodeGraphTestScene();
        int undoBefore = scene.Session.History.UndoCount;

        NodeGraphOperation[] ops = NodeGraphTestScene.OnePass(
            NodeGraphTestScene.TintCode,
            new JsonObject { ["In.params.tint"] = "1,0.5,0.25,1", ["In.params.amount"] = 0.5 }
        );
        string opsPath = Path.Combine(dir, "ops.json");
        File.WriteAllText(
            opsPath,
            JsonSerializer.Serialize(ops, JsonSerializerOptions.Web),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)
        );

        ToolResult<EditNodeGraphResponse> preview = scene.Tools.EditNodeGraph(
            scene.GraphId,
            validateOnly: true,
            operationsPath: opsPath
        );
        Assert.Multiple(() =>
        {
            Assert.That(preview.IsSuccess, Is.True, preview.Error?.Message);
            Assert.That(preview.Value!.Applied, Is.False);
            Assert.That(preview.Value.Valid, Is.True);
            Assert.That(scene.Graph.Nodes, Is.Empty);
        });

        ToolResult<EditNodeGraphResponse> applied = scene.Tools.EditNodeGraph(scene.GraphId, operationsPath: opsPath);
        Assert.That(applied.IsSuccess, Is.True, applied.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(applied.Value!.Applied, Is.True);
            Assert.That(applied.Value.Created.Select(n => n.Ref), Is.EqualTo(new[] { "input", "pass", "output" }));
            Assert.That(scene.Graph.Nodes, Has.Count.EqualTo(3));
            Assert.That(scene.Graph.AllConnections, Has.Count.EqualTo(2));
            Assert.That(scene.Session.History.UndoCount, Is.EqualTo(undoBefore + 1));
        });

        Assert.That(scene.Session.History.Undo(), Is.True);
        Assert.That(scene.Graph.Nodes, Is.Empty);
    }

    [Test]
    public void Edit_node_graph_operations_path_validates_exclusivity_missing_files_and_operation_shape()
    {
        string dir = TestWorkspace.CreateDirectory();
        using var scene = new NodeGraphTestScene();

        string emptyPath = Path.Combine(dir, "empty.json");
        File.WriteAllText(emptyPath, "[]", Encoding.UTF8);

        string objectRootPath = Path.Combine(dir, "object.json");
        File.WriteAllText(objectRootPath, "{}", Encoding.UTF8);

        string nullItemPath = Path.Combine(dir, "null-item.json");
        File.WriteAllText(nullItemPath, "[null]", Encoding.UTF8);

        string badFieldTypePath = Path.Combine(dir, "bad-type.json");
        File.WriteAllText(
            badFieldTypePath,
            "[{\"op\":\"add\",\"type\":\"TimeNode\",\"position\":\"nope\"}]",
            Encoding.UTF8
        );

        string unknownFieldPath = Path.Combine(dir, "unknown-field.json");
        File.WriteAllText(unknownFieldPath, "[{\"op\":\"add\",\"ref\":\"t\",\"typ\":\"TimeNode\"}]", Encoding.UTF8);

        ToolResult<EditNodeGraphResponse> empty = scene.Tools.EditNodeGraph(scene.GraphId, operationsPath: emptyPath);
        ToolResult<EditNodeGraphResponse> neither = scene.Tools.EditNodeGraph(scene.GraphId);
        ToolResult<EditNodeGraphResponse> both = scene.Tools.EditNodeGraph(
            scene.GraphId,
            operations: [],
            operationsPath: emptyPath
        );
        ToolResult<EditNodeGraphResponse> relative = scene.Tools.EditNodeGraph(
            scene.GraphId,
            operationsPath: "ops.json"
        );
        ToolResult<EditNodeGraphResponse> missing = scene.Tools.EditNodeGraph(
            scene.GraphId,
            operationsPath: Path.Combine(dir, "missing.json")
        );
        ToolResult<EditNodeGraphResponse> objectRoot = scene.Tools.EditNodeGraph(
            scene.GraphId,
            operationsPath: objectRootPath
        );
        ToolResult<EditNodeGraphResponse> nullItem = scene.Tools.EditNodeGraph(
            scene.GraphId,
            operationsPath: nullItemPath
        );
        ToolResult<EditNodeGraphResponse> badFieldType = scene.Tools.EditNodeGraph(
            scene.GraphId,
            operationsPath: badFieldTypePath
        );
        ToolResult<EditNodeGraphResponse> unknownField = scene.Tools.EditNodeGraph(
            scene.GraphId,
            operationsPath: unknownFieldPath
        );

        Assert.Multiple(() =>
        {
            Assert.That(empty.IsSuccess, Is.True, empty.Error?.Message);
            Assert.That(empty.Value!.Applied, Is.False);
            Assert.That(neither.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(both.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(relative.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(missing.Error?.Code, Is.EqualTo(ErrorCode.MediaNotFound));
            Assert.That(objectRoot.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(nullItem.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(nullItem.Error?.Target, Is.EqualTo("operations[0]"));
            Assert.That(badFieldType.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(badFieldType.Error?.Target, Is.EqualTo("operations[0]"));
            Assert.That(unknownField.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(unknownField.Error?.Message, Does.Contain("'typ'"));
        });
    }

    [Test]
    public void Tool_json_files_rejects_oversized_file()
    {
        string dir = TestWorkspace.CreateDirectory();
        string path = Path.Combine(dir, "oversized.json");
        File.WriteAllText(path, "{\"data\":\"" + new string('a', 256) + "\"}", Encoding.UTF8);

        ToolError error = Assert
            .Throws<ReconcileException>(() => ToolJsonFiles.ReadObject(path, "patchPath", maxBytes: 64))!
            .Error;

        Assert.Multiple(() =>
        {
            Assert.That(error.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(error.Target, Is.EqualTo("patchPath"));
            Assert.That(error.Message, Does.Contain("64 bytes"));
        });
    }

    [Test]
    public async Task Mcp_round_trip_supports_read_document_output_path_apply_edit_paths_and_edit_node_graph_operations_path()
    {
        string workspace = TestWorkspace.CreateDirectory();
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(
            TestWorkspace.CreateDirectory()
        );
        McpClient client = server.Client;

        IList<McpClientTool> tools = await client.ListToolsAsync();
        Assert.Multiple(() =>
        {
            JsonElement applyProps = tools.Single(t => t.Name == "apply_edit").JsonSchema.GetProperty("properties");
            Assert.That(applyProps.TryGetProperty("desiredPath", out _), Is.True);
            Assert.That(applyProps.TryGetProperty("patchPath", out _), Is.True);

            JsonElement graphProps = tools
                .Single(t => t.Name == "edit_node_graph")
                .JsonSchema.GetProperty("properties");
            Assert.That(graphProps.TryGetProperty("operationsPath", out _), Is.True);

            JsonElement readProps = tools.Single(t => t.Name == "read_document").JsonSchema.GetProperty("properties");
            Assert.That(readProps.TryGetProperty("outputPath", out _), Is.True);
            Assert.That(readProps.TryGetProperty("confirmOverwrite", out _), Is.True);
        });

        CallToolResult created = await client.CallToolAsync(
            "create_project",
            new Dictionary<string, object?>
            {
                ["path"] = Path.Combine(workspace, "file-paths.bep"),
                ["width"] = 320,
                ["height"] = 180,
                ["frameRate"] = 30,
                ["duration"] = "00:00:03",
            }
        );
        ToolResult<JsonObject> createResult = ToolResultReader.Read<JsonObject>(created);
        Assert.That(createResult.IsSuccess, Is.True, createResult.Error?.Message);

        string readPath = Path.Combine(workspace, "scene-read.json");
        ToolResult<ReadDocumentResponse> read = ToolResultReader.Read<ReadDocumentResponse>(
            await client.CallToolAsync("read_document", new Dictionary<string, object?> { ["outputPath"] = readPath })
        );
        Assert.That(read.IsSuccess, Is.True, read.Error?.Message);
        Assert.That(read.Value!.Document, Is.Null);
        Assert.That(File.Exists(read.Value.OutputPath!), Is.True);

        string patchPath = Path.Combine(workspace, "add-graph.json");
        var addGraphPatch = new JsonObject
        {
            ["Elements"] = new JsonArray(
                new JsonObject
                {
                    ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Element)),
                    ["Name"] = "Layer",
                    ["Start"] = "00:00:00",
                    ["Length"] = "00:00:03",
                    ["ZIndex"] = 0,
                    ["Objects"] = new JsonArray(
                        new JsonObject
                        {
                            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(RectShape)),
                            ["Width"] = 200,
                            ["Height"] = 100,
                            ["FilterEffect"] = new JsonObject
                            {
                                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(NodeGraphFilterEffect)),
                            },
                        }
                    ),
                }
            ),
        };
        File.WriteAllText(patchPath, addGraphPatch.ToJsonString(), Encoding.UTF8);

        ToolResult<ApplyEditResponse> applied = ToolResultReader.Read<ApplyEditResponse>(
            await client.CallToolAsync(
                "apply_edit",
                new Dictionary<string, object?> { ["patchPath"] = patchPath, ["schemaVersion"] = SchemaVersion.Current }
            )
        );
        Assert.That(applied.IsSuccess, Is.True, applied.Error?.Message);
        string graphId = applied.Value!.CreatedIds.Single(id => id.Type?.Contains("NodeGraphFilterEffect") == true).Id;

        string opsPath = Path.Combine(workspace, "graph-ops.json");
        File.WriteAllText(
            opsPath,
            JsonSerializer.Serialize(
                new[]
                {
                    new NodeGraphOperation
                    {
                        Op = "add",
                        Ref = "time",
                        Type = "TimeNode",
                    },
                },
                JsonSerializerOptions.Web
            ),
            Encoding.UTF8
        );

        ToolResult<EditNodeGraphResponse> editedGraph = ToolResultReader.Read<EditNodeGraphResponse>(
            await client.CallToolAsync(
                "edit_node_graph",
                new Dictionary<string, object?> { ["graphId"] = graphId, ["operationsPath"] = opsPath }
            )
        );

        Assert.That(editedGraph.IsSuccess, Is.True, editedGraph.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(editedGraph.Value!.Applied, Is.True);
            Assert.That(editedGraph.Value.Created.Select(n => n.Ref), Is.EqualTo(new[] { "time" }));
        });
    }
}
