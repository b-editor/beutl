using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Editor.Operations;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Reconciliation;

// #5803: a desired document that writes a scene's Layers updates the layers the scene holds by Id, as it does Elements,
// objects and markers. A layer it still holds stays the same object, and a value its entry leaves out keeps what it was.
public sealed class ApplyEditLayersByIdTests
{
    // The values of a layer that an entry can leave out.
    private static readonly string[] s_leftOut =
    [
        nameof(TimelineLayer.IsAudioMuted),
        nameof(TimelineLayer.IsVideoMuted),
        nameof(TimelineLayer.IsSolo),
        nameof(TimelineLayer.Color),
    ];

    private static TimelineLayer CreateLayer(string name, int zIndex, bool everythingSet = true)
    {
        return new TimelineLayer
        {
            Name = { Value = name },
            ZIndex = { Value = zIndex },
            Color = { Value = everythingSet ? Colors.Coral : default },
            IsAudioMuted = { Value = everythingSet },
            IsVideoMuted = { Value = everythingSet },
            IsSolo = { Value = everythingSet },
        };
    }

    // The document as an agent sends it back: the text of what it read.
    private static JsonObject ReadAsText(AgentToolkitTestSession session, Scene scene) =>
        (JsonObject)JsonNode.Parse(session.Documents.Read(scene).ToJsonString())!;

    private static JsonObject EntryOf(JsonObject document, TimelineLayer layer) =>
        document["Layers"]!
            .AsArray()
            .OfType<JsonObject>()
            .Single(entry => entry["Id"]!.GetValue<string>() == layer.Id.Value.ToString());

    private static Scene CreateSceneWithLayers(out TimelineLayer[] layers)
    {
        Scene scene = TestWorkspace.CreateScene();
        TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(1)).ZIndex.Value = 0;
        layers = [CreateLayer("Music", 1), CreateLayer("Voice", 2), CreateLayer("Video", 3)];
        foreach (TimelineLayer layer in layers)
        {
            scene.Layers.Add(layer);
        }

        return scene;
    }

    // A direct write has no rollback: an entry that is not an object is rejected before any layer changes.
    [Test]
    public void A_list_with_an_entry_that_is_not_an_object_is_rejected_before_any_layer_changes()
    {
        Scene scene = CreateSceneWithLayers(out TimelineLayer[] layers);
        using var session = new AgentToolkitTestSession(scene);
        JsonObject desired = ReadAsText(session, scene);
        EntryOf(desired, layers[0])["Name"] = "Changed";
        desired["Layers"]!.AsArray().Add(42);

        Assert.Multiple(() =>
        {
            Assert.That(() => session.Documents.Write(scene, desired), Throws.InstanceOf<ReconcileException>());
            Assert.That(
                scene.Layers.Select(layer => layer.Name.Value),
                Is.EqualTo(new[] { "Music", "Voice", "Video" })
            );
            Assert.That(scene.Layers, Is.EqualTo(layers));
        });
    }

    // The issue's steps: a layer whose entry has its Name and ZIndex but not its flags and color, with the Id of the layer
    // and without it, which the sibling match of a full document gives back.
    [TestCase(true)]
    [TestCase(false)]
    public void A_layer_is_the_same_object_and_keeps_the_values_its_entry_leaves_out(bool carryId)
    {
        Scene scene = TestWorkspace.CreateScene();
        TimelineLayer layer = CreateLayer("Music", 1);
        scene.Layers.Add(layer);
        using var session = new AgentToolkitTestSession(scene);
        JsonObject desired = ReadAsText(session, scene);
        JsonObject entry = EntryOf(desired, layer);
        foreach (string member in s_leftOut)
        {
            entry.Remove(member);
        }

        if (!carryId)
        {
            entry.Remove("Id");
        }

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(scene.Layers, Has.Count.EqualTo(1));
            Assert.That(scene.Layers[0], Is.SameAs(layer));
            Assert.That(result.Value!.ChangeCount, Is.Zero);
            Assert.That(layer.IsAudioMuted.Value, Is.True);
            Assert.That(layer.IsVideoMuted.Value, Is.True);
            Assert.That(layer.IsSolo.Value, Is.True);
            Assert.That(layer.Color.Value, Is.EqualTo(Colors.Coral));
            Assert.That(layer.Name.Value, Is.EqualTo("Music"));
            Assert.That(layer.ZIndex.Value, Is.EqualTo(1));
            Assert.That(
                session.History.PeekUndo()?.Operations.Select(operation => operation.GetType().Name) ?? [],
                Is.Empty,
                "Nothing changed, so nothing is recorded."
            );
            Assert.That(
                result.Value?.KeptIds?.Select(kept => kept.Id) ?? [],
                carryId ? Is.Empty : Is.EqualTo(new[] { layer.Id.Value })
            );
        });
    }

    // A layer that is locked stays locked when its entry leaves IsLocked out; that is no unlocking.
    [TestCase(true)]
    [TestCase(false)]
    public void A_locked_layer_stays_locked_when_its_entry_leaves_IsLocked_out(bool carryId)
    {
        Scene scene = TestWorkspace.CreateScene();
        var layer = new TimelineLayer
        {
            Name = { Value = "Titles" },
            ZIndex = { Value = 2 },
            IsLocked = { Value = true },
        };
        scene.Layers.Add(layer);
        using var session = new AgentToolkitTestSession(scene);
        JsonObject desired = ReadAsText(session, scene);
        JsonObject entry = EntryOf(desired, layer);
        entry.Remove(nameof(TimelineLayer.IsLocked));
        if (!carryId)
        {
            entry.Remove("Id");
        }

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(scene.Layers.Single(), Is.SameAs(layer));
            Assert.That(layer.IsLocked.Value, Is.True);
            Assert.That(scene.IsLayerLocked(2), Is.True);
        });
    }

    // A value the entry does write is changed on the same object, and the rest stays.
    [Test]
    public void A_value_the_entry_writes_changes_on_the_same_layer()
    {
        Scene scene = CreateSceneWithLayers(out TimelineLayer[] layers);
        using var session = new AgentToolkitTestSession(scene);
        JsonObject desired = ReadAsText(session, scene);
        JsonObject entry = EntryOf(desired, layers[1]);
        entry[nameof(TimelineLayer.Name)] = "Narration";
        entry[nameof(TimelineLayer.IsAudioMuted)] = false;
        entry.Remove(nameof(TimelineLayer.Color));

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(scene.Layers, Is.EqualTo(layers).Using<TimelineLayer>(ReferenceEquals));
            Assert.That(layers[1].Name.Value, Is.EqualTo("Narration"));
            Assert.That(layers[1].IsAudioMuted.Value, Is.False);
            Assert.That(layers[1].IsVideoMuted.Value, Is.True);
            Assert.That(layers[1].IsSolo.Value, Is.True);
            Assert.That(layers[1].Color.Value, Is.EqualTo(Colors.Coral));
            Assert.That(
                session
                    .History.PeekUndo()!
                    .Operations.OfType<IUpdatePropertyValueOperation>()
                    .Select(operation => operation.PropertyPath.Split('.')[^1]),
                Is.EquivalentTo(new[] { nameof(TimelineLayer.Name), nameof(TimelineLayer.IsAudioMuted) })
            );
        });

        Assert.That(session.History.Undo(), Is.True);
        Assert.That(layers[1].Name.Value, Is.EqualTo("Voice"));
        Assert.That(layers[1].IsAudioMuted.Value, Is.True);
        Assert.That(session.History.Redo(), Is.True);
        Assert.That(layers[1].Name.Value, Is.EqualTo("Narration"));
        Assert.That(layers[1].IsAudioMuted.Value, Is.False);
    }

    // A layer entry that omits both Id and $type is matched by Name as TimelineLayer, so the same object is updated in place
    // and the values its entry leaves out stay.
    [Test]
    public void An_untyped_layer_entry_without_Id_keeps_the_same_layer_and_its_omitted_values()
    {
        Scene scene = TestWorkspace.CreateScene();
        TimelineLayer layer = CreateLayer("Music", 1);
        scene.Layers.Add(layer);
        using var session = new AgentToolkitTestSession(scene);
        JsonObject desired = ReadAsText(session, scene);
        JsonObject entry = EntryOf(desired, layer);
        entry.Remove("Id");
        entry.Remove("$type");
        foreach (string member in s_leftOut)
        {
            entry.Remove(member);
        }

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(scene.Layers, Has.Count.EqualTo(1));
            Assert.That(scene.Layers[0], Is.SameAs(layer));
            Assert.That(layer.IsAudioMuted.Value, Is.True);
            Assert.That(layer.IsVideoMuted.Value, Is.True);
            Assert.That(layer.IsSolo.Value, Is.True);
            Assert.That(layer.Color.Value, Is.EqualTo(Colors.Coral));
            Assert.That(layer.Name.Value, Is.EqualTo("Music"));
            Assert.That(layer.ZIndex.Value, Is.EqualTo(1));
            Assert.That(
                session.History.PeekUndo()?.Operations.Select(operation => operation.GetType().Name) ?? [],
                Is.Empty,
                "Nothing changed, so nothing is recorded."
            );
            Assert.That(result.Value?.KeptIds?.Select(kept => kept.Id) ?? [], Is.EqualTo(new[] { layer.Id.Value }));
            Assert.That(
                result.Value?.KeptIds?.Select(kept => kept.Type) ?? [],
                Is.EqualTo(new[] { IdentityHelper.WriteDiscriminator(typeof(TimelineLayer)) })
            );
        });
    }

    // A locked layer matched by its untyped entry that leaves IsLocked out stays locked; that is no unlocking.
    [Test]
    public void A_locked_layer_stays_locked_when_its_untyped_entry_omits_Id_and_IsLocked()
    {
        Scene scene = TestWorkspace.CreateScene();
        var layer = new TimelineLayer
        {
            Name = { Value = "Titles" },
            ZIndex = { Value = 2 },
            IsLocked = { Value = true },
        };
        scene.Layers.Add(layer);
        using var session = new AgentToolkitTestSession(scene);
        JsonObject desired = ReadAsText(session, scene);
        desired["Layers"] = new JsonArray(
            new JsonObject { [nameof(TimelineLayer.Name)] = "Titles", [nameof(TimelineLayer.ZIndex)] = 2 }
        );

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(scene.Layers.Single(), Is.SameAs(layer));
            Assert.That(layer.IsLocked.Value, Is.True);
            Assert.That(scene.IsLayerLocked(2), Is.True);
        });
    }

    // The layers the document no longer holds go, a layer it adds comes in, and the order is the document's. The entries of the
    // layers it keeps leave values out, which stay.
    [TestCase(true)]
    [TestCase(false)]
    public void A_dropped_layer_is_removed_a_new_one_is_added_and_the_order_follows_the_document(bool carryIds)
    {
        Scene scene = CreateSceneWithLayers(out TimelineLayer[] layers);
        using var session = new AgentToolkitTestSession(scene);
        JsonObject desired = ReadAsText(session, scene);
        JsonArray entries = desired["Layers"]!.AsArray();
        JsonObject music = EntryOf(desired, layers[0]);
        JsonObject video = EntryOf(desired, layers[2]);
        music.Remove(nameof(TimelineLayer.IsAudioMuted));
        video.Remove(nameof(TimelineLayer.Color));
        // Voice is dropped, Video comes first, and a layer the scene does not have follows Music.
        var added = new JsonObject
        {
            ["$type"] = music["$type"]!.GetValue<string>(),
            [nameof(TimelineLayer.Name)] = "Effects",
            [nameof(TimelineLayer.ZIndex)] = 4,
            [nameof(TimelineLayer.IsSolo)] = true,
        };
        entries.Clear();
        entries.Add(video);
        entries.Add(music);
        entries.Add(added);
        if (!carryIds)
        {
            // Music and Video are found by their Names, and Effects is new either way.
            foreach (JsonObject entry in entries.OfType<JsonObject>())
            {
                entry.Remove("Id");
            }
        }

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        TimelineLayer[] applied = [.. scene.Layers];
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(applied.Select(layer => layer.Name.Value), Is.EqualTo(new[] { "Video", "Music", "Effects" }));
            Assert.That(applied[0], Is.SameAs(layers[2]));
            Assert.That(applied[1], Is.SameAs(layers[0]));
            Assert.That(applied, Has.None.SameAs(layers[1]));
            Assert.That(applied[2], Is.Not.SameAs(layers[0]).And.Not.SameAs(layers[1]).And.Not.SameAs(layers[2]));
            Assert.That(applied[2].ZIndex.Value, Is.EqualTo(4));
            Assert.That(applied[2].IsSolo.Value, Is.True);
            Assert.That(applied[2].IsAudioMuted.Value, Is.False);
            Assert.That(layers[0].IsAudioMuted.Value, Is.True, "Music left IsAudioMuted out.");
            Assert.That(layers[2].Color.Value, Is.EqualTo(Colors.Coral), "Video left Color out.");
        });

        // Undo gives back the layers as they were, the same objects, and redo the document's.
        Assert.That(session.History.Undo(), Is.True);
        Assert.That(scene.Layers, Is.EqualTo(layers).Using<TimelineLayer>(ReferenceEquals));
        Assert.That(session.History.Redo(), Is.True);
        Assert.That(scene.Layers, Is.EqualTo(applied).Using<TimelineLayer>(ReferenceEquals));
    }

    // A document that omits both Id and $type on its layers keeps existing layers by Name, drops, reorders and adds layers,
    // and undoes and redoes to the layers as they were and as the document writes them.
    [Test]
    public void An_untyped_Layers_document_keeps_drops_reorders_and_adds_layers()
    {
        Scene scene = CreateSceneWithLayers(out TimelineLayer[] layers);
        using var session = new AgentToolkitTestSession(scene);
        JsonObject desired = ReadAsText(session, scene);
        desired["Layers"] = new JsonArray(
            new JsonObject { [nameof(TimelineLayer.Name)] = "Video", [nameof(TimelineLayer.ZIndex)] = 3 },
            new JsonObject
            {
                [nameof(TimelineLayer.Name)] = "Music",
                [nameof(TimelineLayer.ZIndex)] = 1,
                [nameof(TimelineLayer.IsAudioMuted)] = false,
            },
            new JsonObject
            {
                [nameof(TimelineLayer.Name)] = "Effects",
                [nameof(TimelineLayer.ZIndex)] = 4,
                [nameof(TimelineLayer.IsSolo)] = true,
            }
        );

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        TimelineLayer[] applied = [.. scene.Layers];
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(applied.Select(layer => layer.Name.Value), Is.EqualTo(new[] { "Video", "Music", "Effects" }));
            Assert.That(applied[0], Is.SameAs(layers[2]));
            Assert.That(applied[1], Is.SameAs(layers[0]));
            Assert.That(applied, Has.None.SameAs(layers[1]));
            Assert.That(applied[2], Is.Not.SameAs(layers[0]).And.Not.SameAs(layers[1]).And.Not.SameAs(layers[2]));
            // Video left its flags and color out, so they stay.
            Assert.That(applied[0].IsAudioMuted.Value, Is.True);
            Assert.That(applied[0].IsVideoMuted.Value, Is.True);
            Assert.That(applied[0].IsSolo.Value, Is.True);
            Assert.That(applied[0].Color.Value, Is.EqualTo(Colors.Coral));
            // Music changed IsAudioMuted in place, and the values it left out stay.
            Assert.That(applied[1].IsAudioMuted.Value, Is.False);
            Assert.That(applied[1].IsVideoMuted.Value, Is.True);
            Assert.That(applied[1].IsSolo.Value, Is.True);
            Assert.That(applied[1].Color.Value, Is.EqualTo(Colors.Coral));
            // Effects is new and has what the document writes.
            Assert.That(applied[2].ZIndex.Value, Is.EqualTo(4));
            Assert.That(applied[2].IsSolo.Value, Is.True);
            Assert.That(applied[2].IsAudioMuted.Value, Is.False);
            Assert.That(
                result.Value?.KeptIds?.Select(kept => kept.Id) ?? [],
                Is.EqualTo(new[] { layers[2].Id.Value, layers[0].Id.Value })
            );
            Assert.That(
                result.Value?.KeptIds?.Select(kept => kept.Type) ?? [],
                Is.EqualTo(
                    new[]
                    {
                        IdentityHelper.WriteDiscriminator(typeof(TimelineLayer)),
                        IdentityHelper.WriteDiscriminator(typeof(TimelineLayer)),
                    }
                )
            );
        });

        Assert.That(session.History.Undo(), Is.True);
        Assert.That(scene.Layers, Is.EqualTo(layers).Using<TimelineLayer>(ReferenceEquals));
        Assert.That(layers[0].IsAudioMuted.Value, Is.True);
        Assert.That(session.History.Redo(), Is.True);
        Assert.That(scene.Layers, Is.EqualTo(applied).Using<TimelineLayer>(ReferenceEquals));
        Assert.That(layers[0].IsAudioMuted.Value, Is.False);
    }

    // A layer the document drops leaves, and the others stay: nothing is replaced, so no layer is inserted again.
    [Test]
    public void Dropping_a_layer_removes_it_and_inserts_nothing()
    {
        Scene scene = CreateSceneWithLayers(out TimelineLayer[] layers);
        using var session = new AgentToolkitTestSession(scene);
        JsonObject desired = ReadAsText(session, scene);
        desired["Layers"]!.AsArray().RemoveAt(1);

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        string[] operations =
        [
            .. session.History.PeekUndo()!.Operations.Select(operation => operation.GetType().Name.Split('`')[0]),
        ];
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(scene.Layers, Is.EqualTo(new[] { layers[0], layers[2] }).Using<TimelineLayer>(ReferenceEquals));
            Assert.That(operations, Is.EqualTo(new[] { "RemoveCollectionRangeOperation" }));
            Assert.That(result.Value!.ChangeCount, Is.EqualTo(1));
            Assert.That(operations, Has.None.EqualTo("InsertCollectionRangeOperation"));
        });

        Assert.That(session.History.Undo(), Is.True);
        Assert.That(scene.Layers, Is.EqualTo(layers).Using<TimelineLayer>(ReferenceEquals));
    }

    [Test]
    public void Swapping_two_layers_records_one_move()
    {
        Scene scene = CreateSceneWithLayers(out TimelineLayer[] layers);
        using var session = new AgentToolkitTestSession(scene);
        JsonObject desired = ReadAsText(session, scene);
        JsonArray entries = desired["Layers"]!.AsArray();
        JsonNode first = entries[0]!.DeepClone();
        entries.RemoveAt(0);
        entries.Insert(1, first);

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(
                scene.Layers.Select(layer => layer.Name.Value),
                Is.EqualTo(new[] { "Voice", "Music", "Video" })
            );
            Assert.That(result.Value!.ChangeCount, Is.EqualTo(1));
        });
    }

    // A merge patch writes every value, so it keeps working as before: it changes what it names, on the same layer.
    [Test]
    public void A_merge_patch_changes_the_layer_it_names_and_nothing_else()
    {
        Scene scene = CreateSceneWithLayers(out TimelineLayer[] layers);
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(
                patch: new JsonObject
                {
                    ["Layers"] = new JsonArray(
                        new JsonObject
                        {
                            ["Id"] = layers[1].Id.Value.ToString(),
                            [nameof(TimelineLayer.IsAudioMuted)] = false,
                        }
                    ),
                },
                schemaVersion: SchemaVersion.Current
            );

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(scene.Layers, Is.EqualTo(layers).Using<TimelineLayer>(ReferenceEquals));
            Assert.That(layers[1].IsAudioMuted.Value, Is.False);
            Assert.That(layers.Select(layer => layer.IsVideoMuted.Value), Is.All.True);
            Assert.That(
                session
                    .History.PeekUndo()!
                    .Operations.OfType<IUpdatePropertyValueOperation>()
                    .Select(operation => operation.PropertyPath.Split('.')[^1]),
                Is.EqualTo(new[] { nameof(TimelineLayer.IsAudioMuted) })
            );
            Assert.That(session.History.PeekUndo()!.Operations, Has.Count.EqualTo(1));
        });
    }

    // An edit that has nothing to do with the layers records no operation on them.
    [TestCase(false)]
    [TestCase(true)]
    public void An_edit_elsewhere_leaves_the_layers_alone(bool fullDocument)
    {
        Scene scene = CreateSceneWithLayers(out TimelineLayer[] layers);
        Element other = scene.Children.Single();
        using var session = new AgentToolkitTestSession(scene);
        int layerChanges = 0;
        scene.Layers.CollectionChanged += (_, _) => layerChanges++;

        ToolResult<ApplyEditResponse> result;
        if (fullDocument)
        {
            JsonObject desired = ReadAsText(session, scene);
            desired["Elements"]![0]![nameof(Element.AccentColor)] = "Coral";
            result = session.CreateEditTools().ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);
        }
        else
        {
            result = session
                .CreateEditTools()
                .ApplyEdit(
                    patch: new JsonObject
                    {
                        ["Elements"] = new JsonArray(
                            new JsonObject
                            {
                                ["Id"] = other.Id.Value.ToString(),
                                [nameof(Element.AccentColor)] = "Coral",
                            }
                        ),
                    },
                    schemaVersion: SchemaVersion.Current
                );
        }

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(layerChanges, Is.Zero, "Scene.Layers changed.");
            Assert.That(scene.Layers, Is.EqualTo(layers).Using<TimelineLayer>(ReferenceEquals));
            Assert.That(session.History.PeekUndo()!.Operations, Has.Count.EqualTo(1));
        });
    }

    // Layer entries that carry neither an Id nor a type are a list of new layers, as a list of entries with no Id is.
    [Test]
    public void Entries_with_no_Id_and_no_type_replace_the_layers()
    {
        Scene scene = CreateSceneWithLayers(out TimelineLayer[] layers);
        using var session = new AgentToolkitTestSession(scene);
        JsonObject desired = ReadAsText(session, scene);
        desired["Layers"] = new JsonArray(
            new JsonObject { [nameof(TimelineLayer.Name)] = "Only", [nameof(TimelineLayer.ZIndex)] = 5 }
        );

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(scene.Layers, Has.Count.EqualTo(1));
            Assert.That(scene.Layers[0].Name.Value, Is.EqualTo("Only"));
            Assert.That(scene.Layers[0].ZIndex.Value, Is.EqualTo(5));
            Assert.That(layers, Has.None.SameAs(scene.Layers[0]));
        });
    }

    // A document that does not write Layers leaves the layers as they are, and one that is not an array is refused before
    // anything changes.
    [Test]
    public void Layers_that_are_not_an_array_are_refused_and_change_nothing()
    {
        Scene scene = CreateSceneWithLayers(out TimelineLayer[] layers);
        using var session = new AgentToolkitTestSession(scene);
        JsonObject desired = ReadAsText(session, scene);
        desired["Layers"] = "none";
        string before = session.Documents.Read(scene).ToJsonString();

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(session.Documents.Read(scene).ToJsonString(), Is.EqualTo(before));
            Assert.That(scene.Layers, Is.EqualTo(layers).Using<TimelineLayer>(ReferenceEquals));
        });
    }
}
