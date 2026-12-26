using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Reconciliation;

// An element saves its markers itself, and only when it has any, so the applier reconciles them by Id as it does the
// scene's: an edit keeps the marker objects, and a document without them means none.
[TestFixture]
public sealed class ElementMarkerApplyTests
{
    [Test]
    public void Document_roundtrip_preserves_the_marker_instances()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        (Element element, RectShape shape, ElementMarker marker) = AddMarkedElement(session);

        JsonObject desired = session.Documents.Read(session.Scene);
        session.Documents.Write(session.Scene, desired);

        Assert.Multiple(() =>
        {
            Assert.That(element.Markers, Has.Count.EqualTo(1));
            Assert.That(element.Markers[0], Is.SameAs(marker));
            Assert.That(marker.IsOn(shape.Width), Is.True);
            Assert.That(marker.Time.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        });
    }

    [Test]
    public void Apply_edit_patch_updates_a_marker_in_place()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        (Element element, RectShape shape, ElementMarker marker) = AddMarkedElement(session);
        var manager = new AgentSessionManager();
        manager.UseSource(source);
        var tools = new EditTools(manager);

        JsonObject patch = new()
        {
            ["Elements"] = new JsonArray(
                new JsonObject
                {
                    [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                    [nameof(Element.Markers)] = new JsonArray(
                        new JsonObject
                        {
                            [nameof(CoreObject.Id)] = marker.Id.Value.ToString(),
                            [nameof(Marker.Note)] = "tuned on purpose",
                        }
                    ),
                }
            ),
        };

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
            Assert.That(element.Markers, Has.Count.EqualTo(1));
            Assert.That(element.Markers[0], Is.SameAs(marker));
            Assert.That(marker.Note.Value, Is.EqualTo("tuned on purpose"));
            Assert.That(marker.IsOn(shape.Width), Is.True);
        });
    }

    // A patch merges into the document, which holds the markers, so leaving them out of the patch keeps them.
    [Test]
    public void Apply_edit_patch_that_leaves_the_markers_out_keeps_them()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        (Element element, _, ElementMarker marker) = AddMarkedElement(session);
        var manager = new AgentSessionManager();
        manager.UseSource(source);
        var tools = new EditTools(manager);

        JsonObject patch = new()
        {
            ["Elements"] = new JsonArray(
                new JsonObject
                {
                    [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                    [nameof(CoreObject.Name)] = "renamed",
                }
            ),
        };

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
            Assert.That(element.Name.Value, Is.EqualTo("renamed"));
            Assert.That(element.Markers, Has.Count.EqualTo(1));
            Assert.That(element.Markers[0], Is.SameAs(marker));
        });
    }

    [Test]
    public void Full_document_omitting_the_markers_clears_them()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        (Element element, _, _) = AddMarkedElement(session);

        JsonObject desired = session.Documents.Read(session.Scene);
        var elementJson = (JsonObject)
            desired["Elements"]!
                .AsArray()
                .Single(item => item?[nameof(CoreObject.Id)]?.GetValue<string>() == element.Id.Value.ToString())!;
        Assert.That(elementJson.ContainsKey(nameof(Element.Markers)), Is.True);
        elementJson.Remove(nameof(Element.Markers));

        session.Documents.Write(session.Scene, desired);

        Assert.That(element.Markers, Is.Empty);
    }

    [Test]
    public void An_invalid_retained_element_is_rejected_before_removed_siblings_go()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        (Element element, _, _) = AddMarkedElement(session);
        Element sibling = TestWorkspace.AddElement(
            session.Scene,
            MediaTime.Zero,
            MediaTime.FromSeconds(2),
            "sibling.belm"
        );
        JsonObject desired = session.Documents.Read(session.Scene);
        JsonArray elements = desired["Elements"]!.AsArray();
        JsonObject elementJson = elements
            .OfType<JsonObject>()
            .Single(item => item[nameof(CoreObject.Id)]?.GetValue<string>() == element.Id.Value.ToString());
        JsonObject siblingJson = elements
            .OfType<JsonObject>()
            .Single(item => item[nameof(CoreObject.Id)]?.GetValue<string>() == sibling.Id.Value.ToString());
        elements.Remove(siblingJson);
        elementJson[nameof(Element.Markers)] = JsonNode.Parse("[null]");

        Assert.That(() => session.Documents.Write(session.Scene, desired), Throws.InstanceOf<ReconcileException>());
        Assert.That(session.Scene.Children, Is.EqualTo(new[] { element, sibling }).Using<Element>(ReferenceEquals));
    }

    [Test]
    public void Apply_edit_patch_adding_first_marker_mints_id_and_reports_created_ids()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        Element element = TestWorkspace.AddElement(
            session.Scene,
            MediaTime.Zero,
            MediaTime.FromSeconds(2),
            "fresh.belm"
        );
        var shape = new RectShape();
        element.AddObject(shape);
        var manager = new AgentSessionManager();
        manager.UseSource(source);
        var tools = new EditTools(manager);

        JsonObject patch = new()
        {
            ["Elements"] = new JsonArray(
                new JsonObject
                {
                    [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                    [nameof(Element.Markers)] = new JsonArray(
                        new JsonObject
                        {
                            [nameof(Marker.Time)] = "00:00:01",
                            [nameof(CoreObject.Name)] = "first",
                            [nameof(Marker.Note)] = "check width",
                            [nameof(ElementMarker.ObjectId)] = shape.Id.Value.ToString(),
                            [nameof(ElementMarker.PropertyName)] = nameof(RectShape.Width),
                        }
                    ),
                }
            ),
        };

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
            Assert.That(element.Markers, Has.Count.EqualTo(1));
            Assert.That(element.Markers[0].IsOn(shape.Width), Is.True);
            Assert.That(
                apply.Value!.CreatedIds.Select(entry => entry.Id),
                Does.Contain(element.Markers[0].Id.Value.ToString())
            );
        });
    }

    [Test]
    public void Apply_edit_patch_clears_property_target_with_null()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        (Element element, _, ElementMarker marker) = AddMarkedElement(session);
        var manager = new AgentSessionManager();
        manager.UseSource(source);
        var tools = new EditTools(manager);

        JsonObject patch = new()
        {
            ["Elements"] = new JsonArray(
                new JsonObject
                {
                    [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                    [nameof(Element.Markers)] = new JsonArray(
                        new JsonObject
                        {
                            [nameof(CoreObject.Id)] = marker.Id.Value.ToString(),
                            [nameof(ElementMarker.ObjectId)] = null,
                            [nameof(ElementMarker.PropertyName)] = null,
                        }
                    ),
                }
            ),
        };

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
            Assert.That(element.Markers[0], Is.SameAs(marker));
            Assert.That(marker.ObjectId.Value, Is.Null);
            Assert.That(marker.PropertyName.Value, Is.Null);
            Assert.That(marker.TargetsProperty, Is.False);
        });
    }

    [Test]
    public void Apply_edit_rejects_broken_new_property_target_while_keeping_preexisting_orphan()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        (Element element, RectShape shape, ElementMarker orphan) = AddMarkedElement(session);
        element.RemoveObject(shape);
        var manager = new AgentSessionManager();
        manager.UseSource(source);
        var tools = new EditTools(manager);

        // Editing an unrelated field on an element with an existing orphaned marker still succeeds.
        ToolResult<ApplyEditResponse> rename = tools.ApplyEdit(
            patch: new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject
                    {
                        [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                        [nameof(CoreObject.Name)] = "renamed",
                    }
                ),
            },
            schemaVersion: SchemaVersion.Current
        );

        // Adding a new marker pointing to a missing object/property is rejected.
        ToolResult<ApplyEditResponse> invalidNew = tools.ApplyEdit(
            patch: new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject
                    {
                        [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                        [nameof(Element.Markers)] = new JsonArray(
                            new JsonObject
                            {
                                [nameof(Marker.Time)] = "00:00:01",
                                [nameof(ElementMarker.ObjectId)] = Guid.NewGuid().ToString(),
                                [nameof(ElementMarker.PropertyName)] = "Width",
                            }
                        ),
                    }
                ),
            },
            schemaVersion: SchemaVersion.Current
        );

        Assert.Multiple(() =>
        {
            Assert.That(rename.IsSuccess, Is.True, rename.Error?.Message);
            Assert.That(element.Markers.Single(), Is.SameAs(orphan));
            Assert.That(invalidNew.IsSuccess, Is.False);
            Assert.That(invalidNew.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
        });
    }

    [Test]
    public void Apply_edit_rejects_stale_id_in_first_marker_replace_and_out_of_clip_times()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        Element element = TestWorkspace.AddElement(
            session.Scene,
            MediaTime.Zero,
            MediaTime.FromSeconds(2),
            "clip.belm"
        );
        var manager = new AgentSessionManager();
        manager.UseSource(source);
        var tools = new EditTools(manager);

        ToolResult<ApplyEditResponse> staleReplace = tools.ApplyEdit(
            patch: new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject
                    {
                        [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                        [nameof(Element.Markers)] = new JsonArray(
                            new JsonObject { ["$replace"] = true },
                            new JsonObject
                            {
                                [nameof(CoreObject.Id)] = Guid.NewGuid().ToString(),
                                [nameof(Marker.Time)] = "00:00:01",
                            }
                        ),
                    }
                ),
            },
            schemaVersion: SchemaVersion.Current
        );

        ToolResult<ApplyEditResponse> outOfClipNew = tools.ApplyEdit(
            patch: new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject
                    {
                        [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                        [nameof(Element.Markers)] = new JsonArray(
                            new JsonObject
                            {
                                [nameof(Marker.Time)] = "00:00:05",
                                [nameof(CoreObject.Name)] = "past end",
                            }
                        ),
                    }
                ),
            },
            schemaVersion: SchemaVersion.Current
        );

        // Pre-existing out-of-range marker (e.g. after a trim) still allows note-only edits.
        var trimmed = new ElementMarker(MediaTime.FromSeconds(4), "trimmed");
        element.Markers.Add(trimmed);
        ToolResult<ApplyEditResponse> noteOnly = tools.ApplyEdit(
            patch: new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject
                    {
                        [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                        [nameof(Element.Markers)] = new JsonArray(
                            new JsonObject
                            {
                                [nameof(CoreObject.Id)] = trimmed.Id.Value.ToString(),
                                [nameof(Marker.Note)] = "kept after trim",
                            }
                        ),
                    }
                ),
            },
            schemaVersion: SchemaVersion.Current
        );

        Assert.Multiple(() =>
        {
            Assert.That(staleReplace.Error?.Code, Is.EqualTo(ErrorCode.StaleHandle));
            Assert.That(outOfClipNew.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(noteOnly.IsSuccess, Is.True, noteOnly.Error?.Message);
            Assert.That(trimmed.Note.Value, Is.EqualTo("kept after trim"));
        });
    }

    [Test]
    public void Unchanged_out_of_clip_marker_from_another_frame_rate_does_not_block_unrelated_edits()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        Element element = TestWorkspace.AddElement(
            session.Scene,
            MediaTime.Zero,
            MediaTime.FromSeconds(1),
            "trimmed.belm"
        );
        // Frame 31 at 30 fps (31/30 s) lies past the 1 s clip length and is not representable on a 24 fps grid.
        MediaTime frame31At30 = MediaTime.FromFrames(31, new Rational(30));
        var marker = new ElementMarker(frame31At30, "trimmed");
        element.Markers.Add(marker);
        session.Scene.FrameRate.Value = new Rational(24);

        var manager = new AgentSessionManager();
        manager.UseSource(source);
        var tools = new EditTools(manager);

        ToolResult<ApplyEditResponse> unrelated = tools.ApplyEdit(
            patch: new JsonObject { [nameof(CoreObject.Name)] = "renamed scene" },
            schemaVersion: SchemaVersion.Current
        );

        Assert.Multiple(() =>
        {
            Assert.That(unrelated.IsSuccess, Is.True, unrelated.Error?.Message);
            Assert.That(session.Scene.Name.Value, Is.EqualTo("renamed scene"));
            Assert.That(element.Markers.Single().Time.Value, Is.EqualTo(frame31At30));
        });
    }

    private static (Element Element, RectShape Shape, ElementMarker Marker) AddMarkedElement(FileEditingSession session)
    {
        Element element = TestWorkspace.AddElement(
            session.Scene,
            MediaTime.Zero,
            MediaTime.FromSeconds(2),
            "marked.belm"
        );
        var shape = new RectShape();
        element.AddObject(shape);
        var marker = new ElementMarker(MediaTime.FromSeconds(1), "keep");
        marker.SetTarget(shape.Width);
        element.Markers.Add(marker);
        return (element, shape, marker);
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
