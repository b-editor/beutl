using System.Text.Json;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Beutl.AgentToolkit.Tests.Tools;

[TestFixture]
public sealed class MarkerToolsTests
{
    [Test]
    public async Task Add_list_edit_and_remove_all_four_marker_scopes_with_undo_and_save()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        session.Scene.Start.Value = MediaTime.FromSeconds(1);
        Element element = TestWorkspace.AddElement(
            session.Scene,
            MediaTime.FromSeconds(2),
            MediaTime.FromSeconds(4),
            "clip.belm"
        );
        element.Name.Value = "Hero";
        var fill = new SolidColorBrush(Colors.CornflowerBlue) { Name = { Value = "HeroFill" } };
        var shape = new RectShape { Name = { Value = "Card" }, Fill = { Value = fill } };
        element.AddObject(shape);

        var manager = new AgentSessionManager();
        manager.UseSource(source);
        var tools = new MarkerTools(manager);

        // 1. Scene timeline marker
        ToolResult<AddMarkerResponse> sceneAdd = await tools.AddMarker(
            timeSeconds: 1.5,
            name: "Intro beat",
            note: "Sync title",
            color: "Red"
        );
        // 2. Frame-pinned marker
        ToolResult<AddMarkerResponse> frameAdd = await tools.AddMarker(
            timeSeconds: 2.0,
            name: "Logo corner",
            note: "Align here",
            color: "#FF00FF88",
            position: new MarkerPoint(320.5, 180)
        );
        // 3. Element marker (using elementTimeSeconds)
        ToolResult<AddMarkerResponse> elementAdd = await tools.AddMarker(
            elementTimeSeconds: 1.0,
            name: "Mid clip",
            note: "Check pacing",
            elementId: element.Id.Value.ToString()
        );
        // 4. Property marker on nested Fill.Color (omitting elementId so objectId resolves uniquely)
        ToolResult<AddMarkerResponse> propertyAdd = await tools.AddMarker(
            timeSeconds: 3.5,
            name: "Brand blue",
            note: "Tuned on purpose",
            objectId: fill.Id.Value.ToString(),
            propertyName: nameof(SolidColorBrush.Color)
        );

        Assert.Multiple(() =>
        {
            Assert.That(sceneAdd.IsSuccess, Is.True, sceneAdd.Error?.Message);
            Assert.That(frameAdd.IsSuccess, Is.True, frameAdd.Error?.Message);
            Assert.That(elementAdd.IsSuccess, Is.True, elementAdd.Error?.Message);
            Assert.That(propertyAdd.IsSuccess, Is.True, propertyAdd.Error?.Message);
            Assert.That(sceneAdd.Value!.Marker.Scope, Is.EqualTo("scene"));
            Assert.That(frameAdd.Value!.Marker.Scope, Is.EqualTo("frame"));
            Assert.That(frameAdd.Value.Marker.Position, Is.EqualTo(new MarkerPoint(320.5, 180)));
            Assert.That(elementAdd.Value!.Marker.Scope, Is.EqualTo("element"));
            Assert.That(elementAdd.Value.Marker.TimeSeconds, Is.EqualTo(3.0).Within(1e-6));
            Assert.That(elementAdd.Value.Marker.ElementTimeSeconds, Is.EqualTo(1.0).Within(1e-6));
            Assert.That(propertyAdd.Value!.Marker.Scope, Is.EqualTo("property"));
            Assert.That(propertyAdd.Value.Marker.ElementId, Is.EqualTo(element.Id.Value.ToString()));
            Assert.That(propertyAdd.Value.Marker.ElementTimeSeconds, Is.EqualTo(1.5).Within(1e-6));
            Assert.That(propertyAdd.Value.Marker.ObjectName, Is.EqualTo("HeroFill"));
            Assert.That(propertyAdd.Value.Marker.ObjectType, Is.EqualTo(nameof(SolidColorBrush)));
            Assert.That(propertyAdd.Value.Marker.TargetResolved, Is.True);
            Assert.That(session.History.PeekUndo()?.DisplayName, Is.EqualTo(CommandNames.AddMarker));
            Assert.That(session.IsDirty, Is.True);
        });

        // List all + filter checks
        ToolResult<ListMarkersResponse> all = tools.ListMarkers();
        Assert.Multiple(() =>
        {
            Assert.That(all.IsSuccess, Is.True, all.Error?.Message);
            Assert.That(all.Value!.SceneStartSeconds, Is.EqualTo(1.0).Within(1e-6));
            Assert.That(
                all.Value.Markers.Select(m => m.Scope),
                Is.EqualTo(new[] { "scene", "frame", "element", "property" })
            );
        });

        ToolResult<ListMarkersResponse> onlyProps = tools.ListMarkers(
            scopes: ["property"],
            propertyName: nameof(SolidColorBrush.Color)
        );
        ToolResult<ListMarkersResponse> window = tools.ListMarkers(startSeconds: 2.0, endSeconds: 3.0);
        Assert.Multiple(() =>
        {
            Assert.That(onlyProps.Value!.Markers.Select(m => m.Id), Is.EqualTo(new[] { propertyAdd.Value!.Marker.Id }));
            Assert.That(window.Value!.Markers.Select(m => m.Scope), Is.EqualTo(new[] { "frame", "element" }));
        });

        // Edit: unpin frame marker, re-target property marker to shape.Width, and verify no-op does not record undo.
        ToolResult<EditMarkerResponse> unpin = await tools.EditMarker(
            markerId: frameAdd.Value!.Marker.Id,
            clearPosition: true,
            note: "Unpinned"
        );
        ToolResult<EditMarkerResponse> retarget = await tools.EditMarker(
            markerId: propertyAdd.Value!.Marker.Id,
            objectId: shape.Id.Value.ToString(),
            propertyName: nameof(RectShape.Width),
            elementTimeSeconds: 2.0
        );
        int undoCountBeforeNoOp = session.History.UndoCount;
        ToolResult<EditMarkerResponse> noop = await tools.EditMarker(
            markerId: unpin.Value!.Marker.Id,
            note: "Unpinned"
        );

        Assert.Multiple(() =>
        {
            Assert.That(unpin.IsSuccess, Is.True, unpin.Error?.Message);
            Assert.That(unpin.Value.Changed, Is.True);
            Assert.That(unpin.Value.Marker.Scope, Is.EqualTo("scene"));
            Assert.That(unpin.Value.Marker.Position, Is.Null);
            Assert.That(retarget.IsSuccess, Is.True, retarget.Error?.Message);
            Assert.That(retarget.Value!.Marker.ObjectId, Is.EqualTo(shape.Id.Value.ToString()));
            Assert.That(retarget.Value.Marker.ObjectType, Is.EqualTo(nameof(RectShape)));
            Assert.That(retarget.Value.Marker.PropertyName, Is.EqualTo(nameof(RectShape.Width)));
            Assert.That(retarget.Value.Marker.TimeSeconds, Is.EqualTo(4.0).Within(1e-6));
            Assert.That(noop.IsSuccess, Is.True);
            Assert.That(noop.Value!.Changed, Is.False);
            Assert.That(session.History.UndoCount, Is.EqualTo(undoCountBeforeNoOp));
            Assert.That(session.History.PeekUndo()?.DisplayName, Is.EqualTo(CommandNames.EditMarker));
        });

        // Detach property marker back to element marker
        ToolResult<EditMarkerResponse> detach = await tools.EditMarker(
            markerId: propertyAdd.Value!.Marker.Id,
            clearPropertyTarget: true
        );
        Assert.Multiple(() =>
        {
            Assert.That(detach.IsSuccess, Is.True, detach.Error?.Message);
            Assert.That(detach.Value!.Marker.Scope, Is.EqualTo("element"));
            Assert.That(detach.Value.Marker.ObjectId, Is.Null);
            Assert.That(detach.Value.Marker.PropertyName, Is.Null);
        });

        // Remove and undo
        ToolResult<RemoveMarkerResponse> removed = await tools.RemoveMarker(elementAdd.Value!.Marker.Id);
        Assert.Multiple(() =>
        {
            Assert.That(removed.IsSuccess, Is.True, removed.Error?.Message);
            Assert.That(removed.Value!.Scope, Is.EqualTo("element"));
            Assert.That(removed.Value.ElementId, Is.EqualTo(element.Id.Value.ToString()));
            Assert.That(element.Markers, Has.Count.EqualTo(1));
            Assert.That(session.History.PeekUndo()?.DisplayName, Is.EqualTo(CommandNames.RemoveMarker));
        });

        session.History.Undo();
        Assert.That(element.Markers, Has.Count.EqualTo(2));

        // Save and reload preserves all markers
        session.Save(skipConflictCheck: false);
        string projectPath = session.Project.Uri!.LocalPath;
        using var reloadedSource = new FileSessionSource(TestFonts.Manager);
        reloadedSource.OpenProject(projectPath);
        var reloadedManager = new AgentSessionManager();
        reloadedManager.UseSource(reloadedSource);
        ToolResult<ListMarkersResponse> reloaded = new MarkerTools(reloadedManager).ListMarkers();
        Assert.Multiple(() =>
        {
            Assert.That(reloaded.IsSuccess, Is.True, reloaded.Error?.Message);
            Assert.That(reloaded.Value!.Markers, Has.Count.EqualTo(4));
        });
    }

    [Test]
    public async Task List_markers_flags_orphaned_property_markers_and_out_of_range_markers()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        Element element = TestWorkspace.AddElement(
            session.Scene,
            MediaTime.Zero,
            MediaTime.FromSeconds(2),
            "clip.belm"
        );
        var shape = new RectShape();
        element.AddObject(shape);
        var orphaned = new ElementMarker(MediaTime.FromSeconds(1), "orphaned");
        orphaned.SetTarget(shape.Width);
        element.Markers.Add(orphaned);
        element.RemoveObject(shape);

        var trimmed = new ElementMarker(MediaTime.FromSeconds(5), "after trim");
        element.Markers.Add(trimmed);

        var partialTarget = new ElementMarker(MediaTime.FromSeconds(0.5), "partial")
        {
            ObjectId = { Value = shape.Id.Value },
        };
        element.Markers.Add(partialTarget);

        var manager = new AgentSessionManager();
        manager.UseSource(source);
        var tools = new MarkerTools(manager);

        ToolResult<ListMarkersResponse> list = tools.ListMarkers();
        ToolResult<ListMarkersResponse> filteredByObject = tools.ListMarkers(objectId: shape.Id.Value.ToString());
        MarkerEntry orphanEntry = list.Value!.Markers.Single(m => m.Id == orphaned.Id.Value.ToString());
        MarkerEntry trimmedEntry = list.Value.Markers.Single(m => m.Id == trimmed.Id.Value.ToString());

        Assert.Multiple(() =>
        {
            Assert.That(orphanEntry.Scope, Is.EqualTo("property"));
            Assert.That(orphanEntry.TargetResolved, Is.False);
            Assert.That(orphanEntry.ObjectType, Is.Null);
            Assert.That(trimmedEntry.OutOfElementRange, Is.True);
            Assert.That(
                filteredByObject.Value!.Markers.Select(m => m.Id),
                Is.EqualTo(new[] { orphaned.Id.Value.ToString() })
            );
        });

        // Editing note on an out-of-range marker without changing time succeeds.
        ToolResult<EditMarkerResponse> editNote = await tools.EditMarker(
            markerId: trimmed.Id.Value.ToString(),
            note: "still editable"
        );
        Assert.Multiple(() =>
        {
            Assert.That(editNote.IsSuccess, Is.True, editNote.Error?.Message);
            Assert.That(trimmed.Note.Value, Is.EqualTo("still editable"));
        });
    }

    [Test]
    public async Task Add_edit_and_remove_reject_locked_elements_and_invalid_inputs()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        Element element = TestWorkspace.AddElement(
            session.Scene,
            MediaTime.FromSeconds(1),
            MediaTime.FromSeconds(2),
            "clip.belm"
        );
        var shape = new RectShape();
        element.AddObject(shape);
        var existing = new ElementMarker(MediaTime.FromSeconds(0.5), "keep");
        element.Markers.Add(existing);

        Element other = TestWorkspace.AddElement(
            session.Scene,
            MediaTime.FromSeconds(3),
            MediaTime.FromSeconds(2),
            "other.belm"
        );
        var otherShape = new RectShape();
        other.AddObject(otherShape);

        var manager = new AgentSessionManager();
        manager.UseSource(source);
        var tools = new MarkerTools(manager);

        // Invalid frame position (outside 640x360)
        ToolResult<AddMarkerResponse> offFrame = await tools.AddMarker(
            timeSeconds: 1.0,
            position: new MarkerPoint(700, 100)
        );
        // Out-of-element time
        ToolResult<AddMarkerResponse> outOfClip = await tools.AddMarker(
            timeSeconds: 5.0,
            elementId: element.Id.Value.ToString()
        );
        // Object belongs to a different element
        ToolResult<AddMarkerResponse> wrongOwner = await tools.AddMarker(
            elementTimeSeconds: 0.5,
            elementId: element.Id.Value.ToString(),
            objectId: otherShape.Id.Value.ToString(),
            propertyName: nameof(RectShape.Width)
        );
        // Nonexistent property name
        ToolResult<AddMarkerResponse> badProp = await tools.AddMarker(
            elementTimeSeconds: 0.5,
            elementId: element.Id.Value.ToString(),
            objectId: shape.Id.Value.ToString(),
            propertyName: "NoSuchProperty"
        );
        // Invalid color
        ToolResult<AddMarkerResponse> badColor = await tools.AddMarker(timeSeconds: 1.0, color: "not-a-color");
        // Cross-scope edit (position on element marker)
        ToolResult<EditMarkerResponse> wrongScope = await tools.EditMarker(
            markerId: existing.Id.Value.ToString(),
            position: new MarkerPoint(10, 10)
        );

        // Lock element: add, edit, and remove on element must be rejected, while scene marker still succeeds.
        element.IsLocked.Value = true;
        ToolResult<AddMarkerResponse> lockedAdd = await tools.AddMarker(
            elementTimeSeconds: 0.5,
            elementId: element.Id.Value.ToString()
        );
        ToolResult<EditMarkerResponse> lockedEdit = await tools.EditMarker(
            markerId: existing.Id.Value.ToString(),
            note: "blocked"
        );
        ToolResult<RemoveMarkerResponse> lockedRemove = await tools.RemoveMarker(existing.Id.Value.ToString());
        ToolResult<AddMarkerResponse> sceneWhileLocked = await tools.AddMarker(timeSeconds: 1.0, name: "ok");

        Assert.Multiple(() =>
        {
            Assert.That(offFrame.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(outOfClip.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(wrongOwner.Error?.Code, Is.EqualTo(ErrorCode.StaleHandle));
            Assert.That(badProp.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(badColor.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(wrongScope.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(lockedAdd.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(lockedEdit.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(lockedRemove.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(sceneWhileLocked.IsSuccess, Is.True, sceneWhileLocked.Error?.Message);
            Assert.That(element.Markers, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task Mcp_server_exposes_and_executes_marker_tools()
    {
        string workspace = TestWorkspace.CreateDirectory();
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(
            TestWorkspace.CreateDirectory()
        );
        McpClient client = server.Client;

        CallToolResult created = await client.CallToolAsync(
            "create_project",
            new Dictionary<string, object?>
            {
                ["path"] = Path.Combine(workspace, "markers.bep"),
                ["width"] = 640,
                ["height"] = 360,
                ["frameRate"] = 30,
                ["duration"] = "00:00:05",
            }
        );
        Assert.That(ReadRoot(created).GetProperty("isSuccess").GetBoolean(), Is.True);

        CallToolResult added = await client.CallToolAsync(
            "add_marker",
            new Dictionary<string, object?>
            {
                ["timeSeconds"] = 1.0,
                ["name"] = "Pin",
                ["note"] = "Check framing",
                ["position"] = new Dictionary<string, object?> { ["x"] = 120, ["y"] = 80 },
            }
        );
        JsonElement addedValue = ReadRoot(added).GetProperty("value").GetProperty("marker");
        string markerId = addedValue.GetProperty("id").GetString()!;

        CallToolResult listed = await client.CallToolAsync("list_markers");
        JsonElement markers = ReadRoot(listed).GetProperty("value").GetProperty("markers");

        CallToolResult edited = await client.CallToolAsync(
            "edit_marker",
            new Dictionary<string, object?>
            {
                ["markerId"] = markerId,
                ["clearPosition"] = true,
                ["note"] = "Resolved",
            }
        );

        CallToolResult removed = await client.CallToolAsync(
            "remove_marker",
            new Dictionary<string, object?> { ["markerId"] = markerId }
        );

        Assert.Multiple(() =>
        {
            Assert.That(addedValue.GetProperty("scope").GetString(), Is.EqualTo("frame"));
            Assert.That(markers.GetArrayLength(), Is.EqualTo(1));
            Assert.That(
                ReadRoot(edited).GetProperty("value").GetProperty("marker").GetProperty("scope").GetString(),
                Is.EqualTo("scene")
            );
            Assert.That(ReadRoot(removed).GetProperty("isSuccess").GetBoolean(), Is.True);
        });
    }

    private static JsonElement ReadRoot(CallToolResult result) =>
        JsonDocument.Parse(((TextContentBlock)result.Content[0]).Text).RootElement;

    private static FileEditingSession CreateSession(FileSessionSource source)
    {
        string root = TestWorkspace.CreateDirectory();
        return TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(
                Path.Combine(root, "demo.bep"),
                640,
                360,
                new Rational(30),
                TimeSpan.FromSeconds(6)
            )
        );
    }
}
