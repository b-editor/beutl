using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Reconciliation;

// Scene.Markers is [NotAutoSerialized] but custom-serialized, so it must flow through the
// applier's explicit handler rather than the generic registered-property pass.
[TestFixture]
public sealed class SceneMarkerApplyTests
{
    [Test]
    public void Apply_edit_patch_updates_scene_markers()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        var manager = new AgentSessionManager();
        manager.UseSource(source);
        var tools = new EditTools(manager);

        JsonObject markerJson = DocumentJson.Serialize(new SceneMarker(MediaTime.FromSeconds(2), "beat", note: "drop"));
        markerJson.Remove(nameof(CoreObject.Id));
        JsonObject patch = new() { [nameof(Scene.Markers)] = new JsonArray(markerJson) };

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
            Assert.That(session.Scene.Markers, Has.Count.EqualTo(1));
            Assert.That(session.Scene.Markers[0].Time.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(session.Scene.Markers[0].Name.Value, Is.EqualTo("beat"));
            Assert.That(session.Scene.Markers[0].Note.Value, Is.EqualTo("drop"));
        });
    }

    // No current markers: the array is replaced wholesale, so the applier-level check rejects.
    [Test]
    public void Null_marker_entry_is_rejected_without_mutation()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        var manager = new AgentSessionManager();
        manager.UseSource(source);
        var tools = new EditTools(manager);

        JsonObject patch = new() { [nameof(Scene.Markers)] = new JsonArray((JsonNode?)null) };

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.False);
            Assert.That(apply.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(session.Scene.Markers, Is.Empty);
        });
    }

    // Existing markers give the array identity syntax, so this exercises the merge-patch-level
    // rejection (the identity merge must not silently drop the null before the applier runs).
    [Test]
    public void Null_marker_entry_with_existing_markers_is_rejected_without_mutation()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        session.Scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(1), "keep"));
        var manager = new AgentSessionManager();
        manager.UseSource(source);
        var tools = new EditTools(manager);

        JsonObject patch = new() { [nameof(Scene.Markers)] = new JsonArray((JsonNode?)null) };

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.False);
            Assert.That(apply.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(session.Scene.Markers, Has.Count.EqualTo(1));
            Assert.That(session.Scene.Markers[0].Name.Value, Is.EqualTo("keep"));
        });
    }

    [Test]
    public void Explicit_null_markers_member_is_rejected_without_mutation()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        session.Scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(1), "keep"));

        JsonObject desired = session.Documents.Read(session.Scene);
        desired[nameof(Scene.Markers)] = null;

        Assert.Multiple(() =>
        {
            Assert.That(() => session.Documents.Write(session.Scene, desired), Throws.InstanceOf<ReconcileException>());
            Assert.That(session.Scene.Markers, Has.Count.EqualTo(1));
            Assert.That(session.Scene.Markers[0].Name.Value, Is.EqualTo("keep"));
        });
    }

    [Test]
    public void Full_document_omitting_markers_clears_them()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        session.Scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(1), "stale"));

        JsonObject desired = session.Documents.Read(session.Scene);
        desired.Remove(nameof(Scene.Markers));

        session.Documents.Write(session.Scene, desired);

        Assert.That(session.Scene.Markers, Is.Empty);
    }

    [Test]
    public void Document_roundtrip_preserves_marker_instances()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        var marker = new SceneMarker(MediaTime.FromSeconds(3), "keep");
        session.Scene.Markers.Add(marker);

        JsonObject desired = session.Documents.Read(session.Scene);
        session.Documents.Write(session.Scene, desired);

        Assert.Multiple(() =>
        {
            Assert.That(session.Scene.Markers, Has.Count.EqualTo(1));
            Assert.That(session.Scene.Markers[0], Is.SameAs(marker));
            Assert.That(session.Scene.Markers[0].Time.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(session.Scene.Markers[0].Name.Value, Is.EqualTo("keep"));
        });
    }

    // Object-shaped but undeserializable payloads pass the applier's structural pre-check; the
    // reconciler's validation sandbox is what keeps them from mutating the live scene.
    [Test]
    public void Undeserializable_marker_payload_is_rejected_without_mutating_the_live_scene()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        var marker = new SceneMarker(MediaTime.FromSeconds(1), "keep");
        session.Scene.Markers.Add(marker);
        int originalWidth = session.Scene.FrameSize.Value.Width;
        var manager = new AgentSessionManager();
        manager.UseSource(source);
        var tools = new EditTools(manager);

        JsonObject patch = new()
        {
            ["Width"] = originalWidth + 100,
            [nameof(Scene.Markers)] = new JsonArray(
                new JsonObject
                {
                    [nameof(CoreObject.Id)] = marker.Id.Value.ToString(),
                    [nameof(SceneMarker.Time)] = "not-a-timespan",
                }
            ),
        };

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.False);
            Assert.That(apply.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(session.Scene.FrameSize.Value.Width, Is.EqualTo(originalWidth));
            Assert.That(session.Scene.Markers, Has.Count.EqualTo(1));
            Assert.That(session.Scene.Markers[0], Is.SameAs(marker));
            Assert.That(session.Scene.Markers[0].Time.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        });
    }

    [Test]
    public void Invalid_markers_member_rejects_before_other_scene_changes_apply()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        session.Scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(1), "keep"));
        int originalWidth = session.Scene.FrameSize.Value.Width;

        JsonObject desired = session.Documents.Read(session.Scene);
        desired["Width"] = originalWidth + 100;
        desired[nameof(Scene.Markers)] = new JsonArray((JsonNode?)null);

        Assert.Multiple(() =>
        {
            Assert.That(() => session.Documents.Write(session.Scene, desired), Throws.InstanceOf<ReconcileException>());
            Assert.That(session.Scene.FrameSize.Value.Width, Is.EqualTo(originalWidth));
            Assert.That(session.Scene.Markers, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void Apply_edit_patch_unpins_scene_marker_with_null_position_and_reports_created_ids()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        var manager = new AgentSessionManager();
        manager.UseSource(source);
        var tools = new EditTools(manager);

        ToolResult<ApplyEditResponse> add = tools.ApplyEdit(
            patch: new JsonObject
            {
                [nameof(Scene.Markers)] = new JsonArray(
                    new JsonObject
                    {
                        [nameof(Marker.Time)] = "00:00:02",
                        [nameof(CoreObject.Name)] = "pin",
                        [nameof(SceneMarker.Position)] = "120, 64",
                    }
                ),
            },
            schemaVersion: SchemaVersion.Current
        );

        Assert.Multiple(() =>
        {
            Assert.That(add.IsSuccess, Is.True, add.Error?.Message);
            Assert.That(session.Scene.Markers, Has.Count.EqualTo(1));
            Assert.That(session.Scene.Markers[0].IsPinned, Is.True);
            Assert.That(
                add.Value!.CreatedIds.Select(entry => entry.Id),
                Does.Contain(session.Scene.Markers[0].Id.Value.ToString())
            );
        });

        SceneMarker marker = session.Scene.Markers[0];
        ToolResult<ApplyEditResponse> unpin = tools.ApplyEdit(
            patch: new JsonObject
            {
                [nameof(Scene.Markers)] = new JsonArray(
                    new JsonObject
                    {
                        [nameof(CoreObject.Id)] = marker.Id.Value.ToString(),
                        [nameof(SceneMarker.Position)] = null,
                    }
                ),
            },
            schemaVersion: SchemaVersion.Current
        );

        Assert.Multiple(() =>
        {
            Assert.That(unpin.IsSuccess, Is.True, unpin.Error?.Message);
            Assert.That(session.Scene.Markers[0], Is.SameAs(marker));
            Assert.That(marker.Position.Value, Is.Null);
            Assert.That(marker.IsPinned, Is.False);
        });
    }

    [Test]
    public void Apply_edit_rejects_new_off_frame_pin_while_allowing_unrelated_edits_on_existing_off_frame_pin()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        var manager = new AgentSessionManager();
        manager.UseSource(source);
        var tools = new EditTools(manager);

        ToolResult<ApplyEditResponse> offFrameNew = tools.ApplyEdit(
            patch: new JsonObject
            {
                [nameof(Scene.Markers)] = new JsonArray(
                    new JsonObject { [nameof(Marker.Time)] = "00:00:01", [nameof(SceneMarker.Position)] = "700, 100" }
                ),
            },
            schemaVersion: SchemaVersion.Current
        );

        // An existing pin left off-frame after a frame resize can still have its note edited or be unpinned.
        var existing = new SceneMarker(MediaTime.FromSeconds(1), "resized")
        {
            Position = { Value = new Beutl.Graphics.Point(700, 100) },
        };
        session.Scene.Markers.Add(existing);

        ToolResult<ApplyEditResponse> editNote = tools.ApplyEdit(
            patch: new JsonObject
            {
                [nameof(Scene.Markers)] = new JsonArray(
                    new JsonObject
                    {
                        [nameof(CoreObject.Id)] = existing.Id.Value.ToString(),
                        [nameof(Marker.Note)] = "still editable",
                    }
                ),
            },
            schemaVersion: SchemaVersion.Current
        );

        ToolResult<ApplyEditResponse> unpin = tools.ApplyEdit(
            patch: new JsonObject
            {
                [nameof(Scene.Markers)] = new JsonArray(
                    new JsonObject
                    {
                        [nameof(CoreObject.Id)] = existing.Id.Value.ToString(),
                        [nameof(SceneMarker.Position)] = null,
                    }
                ),
            },
            schemaVersion: SchemaVersion.Current
        );

        Assert.Multiple(() =>
        {
            Assert.That(offFrameNew.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(editNote.IsSuccess, Is.True, editNote.Error?.Message);
            Assert.That(existing.Note.Value, Is.EqualTo("still editable"));
            Assert.That(unpin.IsSuccess, Is.True, unpin.Error?.Message);
            Assert.That(existing.Position.Value, Is.Null);
        });
    }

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
