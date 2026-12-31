using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Reconciliation;

// Scene.Inputs is [NotAutoSerialized] but custom-serialized by Scene, so the applier reconciles it by Id like the
// scene's markers: an edit keeps the input objects, and a document without them means none.
[TestFixture]
public sealed class SceneInputApplyTests
{
    [Test]
    public void Document_roundtrip_preserves_the_input_instances()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        (SceneInput input, TextBlock holder, _, TextBlock text) = AddLinkedInput(session);

        JsonObject desired = session.Documents.Read(session.Scene);
        session.Documents.Write(session.Scene, desired);

        Assert.Multiple(() =>
        {
            Assert.That(session.Scene.Inputs, Has.Count.EqualTo(1));
            Assert.That(session.Scene.Inputs[0], Is.SameAs(input));
            Assert.That(input.Holder.Value, Is.SameAs(holder));
            Assert.That(holder.Text.Value, Is.EqualTo("hello"));
            Assert.That(((IReferenceExpression)text.Text.Expression!).ObjectId, Is.EqualTo(holder.Id.Value));
            Assert.That(text.Text.Evaluate(new EvaluationContext(MediaTime.Zero)), Is.EqualTo("hello"));
        });
    }

    [Test]
    public void Apply_edit_patch_adds_an_input_and_links_a_property_in_one_patch()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        (Element element, TextBlock text) = AddTextElement(session);
        Guid holderId = Guid.NewGuid();
        var manager = new AgentSessionManager();
        manager.UseSource(source);
        var tools = new EditTools(manager);

        JsonObject patch = new()
        {
            [nameof(Scene.Inputs)] = new JsonArray(new JsonObject
            {
                [nameof(CoreObject.Name)] = "Title",
                [nameof(SceneInput.Holder)] = new JsonObject
                {
                    ["$type"] = IdentityHelper.WriteDiscriminator(typeof(TextBlock)),
                    [nameof(CoreObject.Id)] = holderId.ToString(),
                    [nameof(TextBlock.Text)] = "Hello from input",
                },
                [nameof(SceneInput.PropertyNames)] = new JsonArray(nameof(TextBlock.Text)),
            }),
            ["Elements"] = new JsonArray(new JsonObject
            {
                [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                ["Objects"] = new JsonArray(new JsonObject
                {
                    [nameof(CoreObject.Id)] = text.Id.Value.ToString(),
                    ["Expressions"] = new JsonObject
                    {
                        [nameof(TextBlock.Text)] = new JsonObject
                        {
                            ["ObjectId"] = JsonValue.Create(holderId),
                            ["PropertyPath"] = nameof(TextBlock.Text),
                        },
                    },
                }),
            }),
        };

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
            Assert.That(session.Scene.Inputs, Has.Count.EqualTo(1));
            var holder = (TextBlock)session.Scene.Inputs[0].Holder.Value!;
            Assert.That(holder.Id.Value, Is.EqualTo(holderId));
            Assert.That(holder.Text.Value, Is.EqualTo("Hello from input"));
            Assert.That(text.Text.Evaluate(new EvaluationContext(MediaTime.Zero)), Is.EqualTo("Hello from input"));
            var reference = (ReferenceExpression<string?>)text.Text.Expression!;
            Assert.That(reference.ObjectId, Is.EqualTo(holderId));
            Assert.That(reference.PropertyPath, Is.EqualTo(nameof(TextBlock.Text)));
            Assert.That(apply.Value!.CreatedIds.Select(entry => entry.Id),
                Does.Contain(session.Scene.Inputs[0].Id.Value.ToString()));
        });
    }

    [Test]
    public void Apply_edit_patch_changes_the_input_value_in_place()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        (SceneInput input, TextBlock holder, _, TextBlock text) = AddLinkedInput(session);
        Beutl.Media.Brush? fill = holder.Fill.Value;
        Assert.That(fill, Is.Not.Null);
        var manager = new AgentSessionManager();
        manager.UseSource(source);
        var tools = new EditTools(manager);

        JsonObject patch = new()
        {
            [nameof(Scene.Inputs)] = new JsonArray(new JsonObject
            {
                [nameof(CoreObject.Id)] = input.Id.Value.ToString(),
                [nameof(SceneInput.Holder)] = new JsonObject
                {
                    [nameof(TextBlock.Text)] = "Updated",
                },
            }),
        };

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
            Assert.That(session.Scene.Inputs.Single(), Is.SameAs(input));
            Assert.That(input.Holder.Value, Is.SameAs(holder));
            Assert.That(holder.Text.Value, Is.EqualTo("Updated"));
            Assert.That(holder.Fill.Value, Is.SameAs(fill), "The properties an input does not use stay as they are.");
            Assert.That(((IReferenceExpression)text.Text.Expression!).ObjectId, Is.EqualTo(holder.Id.Value));
            Assert.That(text.Text.Evaluate(new EvaluationContext(MediaTime.Zero)), Is.EqualTo("Updated"));
        });
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    [TestCase(true, true, true)]
    [TestCase(true, true, false)]
    public void Apply_edit_input_holder_distinguishes_null_from_omission(
        bool placement, bool populated, bool? typeFirst = null)
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        var manager = new AgentSessionManager();
        manager.UseSource(source);
        var tools = new EditTools(manager);
        var input = new SceneInput { Holder = { Value = new TextBlock { Text = { Value = "hello" } } } };
        input.PropertyNames.Add(nameof(TextBlock.Text));
        session.Scene.Inputs.Add(input);
        (Element element, SceneDrawable drawable) = AddSceneDrawableElement(session);
        SceneInputContent entry = placement ? AddPlacementValue(drawable, input.Id.Value) : input;
        var holder = (TextBlock)entry.Holder.Value!;
        if (!populated) entry.Holder.Value = null;
        string list = placement ? nameof(SceneDrawable.InputValues) : nameof(Scene.Inputs);
        JsonObject item = new() { ["Id"] = entry.Id.Value.ToString(), ["Holder"] = null };
        string original = session.Scene.Name.Value;
        JsonObject patch = new() { ["Name"] = "Changed" };
        if (placement)
        {
            JsonObject obj = new() { ["Id"] = drawable.Id.Value.ToString(), [list] = new JsonArray(item) };
            // Removing $type before InputValues must not hide the existing drawable's type from validation.
            if (typeFirst.HasValue) obj.Insert(typeFirst.Value ? 1 : 2, "$type", null);
            patch["Elements"] = new JsonArray(new JsonObject
            {
                ["Id"] = element.Id.Value.ToString(),
                ["Objects"] = new JsonArray(obj),
            });
        }
        else
        {
            patch[list] = new JsonArray(item);
        }

        var undo = session.History.PeekUndo();
        ToolResult<ApplyEditResponse> Apply() => tools.ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);
        ToolResult<ApplyEditResponse> result = Apply();
        if (!populated)
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(session.Scene.Name.Value, Is.EqualTo("Changed"));
            Assert.That(entry.Holder.Value, Is.Null);
            return;
        }

        Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
        Assert.That(result.Error!.Target, Does.Contain(list).And.EndWith("/Holder"));
        Assert.That(result.Error.Hint, Does.Contain("$delete").And.Contain(list));

        string path = Path.Combine(TestWorkspace.CreateDirectory(), "patch.json");
        File.WriteAllText(path, patch.ToJsonString());
        var mixed = tools.ApplyEdit(patchPath: path, schemaVersion: SchemaVersion.Current);
        Assert.That(mixed.Error, Is.EqualTo(result.Error));
        Assert.That(session.Scene.Name.Value, Is.EqualTo(original));
        Assert.That(session.History.PeekUndo(), Is.SameAs(undo));
        Assert.That(entry.Holder.Value, Is.SameAs(holder));

        if (typeFirst.HasValue) return;

        item.Remove("Holder");
        Assert.That(Apply().IsSuccess, Is.True);
        Assert.That(session.Scene.Name.Value, Is.EqualTo("Changed"));
        Assert.That(entry.Holder.Value, Is.SameAs(holder));
        Assert.That(holder.Text.Value, Is.EqualTo("hello"));

        item["Holder"] = new JsonObject { ["Text"] = "Updated" };
        Assert.That(Apply().IsSuccess, Is.True);
        Assert.That(holder.Text.Value, Is.EqualTo("Updated"));

        item.Remove("Holder");
        item["$delete"] = true;
        Assert.That(Apply().IsSuccess, Is.True);
        Assert.That(placement ? drawable.InputValues.Count : session.Scene.Inputs.Count, Is.Zero);
    }

    // A patch merges into the document, which holds the inputs, so leaving them out of the patch keeps them.
    [TestCase(false)]
    [TestCase(true)]
    public void A_document_gives_an_input_and_its_value_no_file_of_their_own(bool isNew)
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        AddLinkedInput(session);
        JsonObject desired = session.Documents.Read(session.Scene);
        var inputJson = (JsonObject)desired[nameof(Scene.Inputs)]![0]!;
        var holderJson = (JsonObject)inputJson[nameof(SceneInput.Holder)]!;
        if (isNew)
        {
            inputJson[nameof(CoreObject.Id)] = Guid.NewGuid().ToString();
            holderJson[nameof(CoreObject.Id)] = Guid.NewGuid().ToString();
        }

        inputJson["Uri"] = "/tmp/outside-workspace/input.json";
        holderJson["Uri"] = "/tmp/outside-workspace/holder.json";
        holderJson[nameof(TextBlock.Text)] = "Updated";
        session.Documents.Write(session.Scene, desired);

        SceneInput applied = session.Scene.Inputs.Single();
        Assert.Multiple(() =>
        {
            Assert.That(applied.Uri, Is.Null);
            Assert.That(applied.Holder.Value!.Uri, Is.Null);
            Assert.That(((TextBlock)applied.Holder.Value).Text.Value, Is.EqualTo("Updated"));
        });
    }

    [Test]
    public void Apply_edit_patch_that_leaves_the_inputs_out_keeps_them()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        (SceneInput input, TextBlock holder, Element element, TextBlock text) = AddLinkedInput(session);
        var manager = new AgentSessionManager();
        manager.UseSource(source);
        var tools = new EditTools(manager);

        JsonObject patch = new()
        {
            ["Elements"] = new JsonArray(new JsonObject
            {
                [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                [nameof(CoreObject.Name)] = "renamed",
            }),
        };

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
            Assert.That(element.Name.Value, Is.EqualTo("renamed"));
            Assert.That(session.Scene.Inputs.Single(), Is.SameAs(input));
            Assert.That(input.Holder.Value, Is.SameAs(holder));
            Assert.That(text.Text.Evaluate(new EvaluationContext(MediaTime.Zero)), Is.EqualTo("hello"));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Removing_an_input_names_only_the_links_left_in_the_result(bool unlink)
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        (_, _, _, TextBlock text) = AddLinkedInput(session);
        var manager = new AgentSessionManager();
        manager.UseSource(source);
        JsonObject desired = session.Documents.Read(session.Scene);
        desired.Remove(nameof(Scene.Inputs));
        if (unlink) desired["Elements"]![0]!["Objects"]![0]!.AsObject().Remove("Expressions");

        var result = new EditTools(manager).ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current, quiet: false);
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(session.Scene.Inputs, Is.Empty);
        Assert.That(result.Value!.Validation!.Any(v => v.Status == ValidationStatus.Warning
            && v.Message!.Contains($"{text.Id.Value}.Text")), Is.EqualTo(!unlink));
    }

    [Test]
    public void Removing_an_input_warns_about_a_string_form_property_link()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        (_, TextBlock holder, _, TextBlock text) = AddLinkedInput(session);
        text.Text.Expression = Expression.Create<string>(
            $"GetProperty<string>(\"{{{holder.Id.Value}}}.{nameof(TextBlock.Text)}\")");
        var manager = new AgentSessionManager();
        manager.UseSource(source);
        JsonObject desired = session.Documents.Read(session.Scene);
        desired.Remove(nameof(Scene.Inputs));

        var result = new EditTools(manager).ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current, quiet: false);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(result.Value!.Validation!.Any(v => v.Status == ValidationStatus.Warning
            && v.Message!.Contains($"{text.Id.Value}.Text")), Is.True);
    }

    [Test]
    public void Full_document_omitting_the_inputs_clears_them()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        AddLinkedInput(session);

        JsonObject desired = session.Documents.Read(session.Scene);
        Assert.That(desired.ContainsKey(nameof(Scene.Inputs)), Is.True);
        desired.Remove(nameof(Scene.Inputs));

        session.Documents.Write(session.Scene, desired);

        Assert.That(session.Scene.Inputs, Is.Empty);
    }

    [TestCase("null")]
    [TestCase("{\"Holder\": \"/tmp/outside-workspace/holder.json\"}")]
    public void Invalid_inputs_member_rejects_before_other_scene_changes_apply(string entry)
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        int originalWidth = session.Scene.FrameSize.Value.Width;
        JsonObject desired = session.Documents.Read(session.Scene);
        desired["Width"] = originalWidth + 100;
        desired[nameof(Scene.Inputs)] = new JsonArray(JsonNode.Parse(entry));

        Assert.Multiple(() =>
        {
            Assert.That(
                () => session.Documents.Write(session.Scene, desired),
                Throws.InstanceOf<ReconcileException>());
            Assert.That(session.Scene.FrameSize.Value.Width, Is.EqualTo(originalWidth));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Apply_edit_patch_adds_changes_and_removes_a_placement_value(bool ofSound)
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        Element element = TestWorkspace.AddElement(session.Scene, MediaTime.Zero, MediaTime.FromSeconds(2), "placed.belm");
        EngineObject placement = ofSound ? new SceneSound() : new SceneDrawable();
        element.AddObject(placement);
        IListProperty<SceneInputValue> values = ((IScenePlacement)placement).InputValues;
        Guid inputId = Guid.NewGuid();
        var manager = new AgentSessionManager();
        manager.UseSource(source);
        var tools = new EditTools(manager);

        JsonObject addPatch = new()
        {
            ["Elements"] = new JsonArray(new JsonObject
            {
                [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                ["Objects"] = new JsonArray(new JsonObject
                {
                    [nameof(CoreObject.Id)] = placement.Id.Value.ToString(),
                    [nameof(SceneDrawable.InputValues)] = new JsonArray(new JsonObject
                    {
                        [nameof(SceneInputValue.InputId)] = inputId.ToString(),
                        [nameof(SceneInputContent.Holder)] = new JsonObject
                        {
                            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(TextBlock)),
                            [nameof(TextBlock.Text)] = "Hello from value",
                        },
                        [nameof(SceneInputContent.PropertyNames)] = new JsonArray(nameof(TextBlock.Text)),
                    }),
                }),
            }),
        };

        ToolResult<ApplyEditResponse> add = tools.ApplyEdit(patch: addPatch, schemaVersion: SchemaVersion.Current);

        SceneInputValue value = values.Single();
        var holder = (TextBlock)value.Holder.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(add.IsSuccess, Is.True, add.Error?.Message);
            Assert.That(value.Id.Value, Is.Not.EqualTo(Guid.Empty));
            Assert.That(value.InputId.Value, Is.EqualTo(inputId));
            Assert.That(holder.Text.Value, Is.EqualTo("Hello from value"));
            Assert.That(value.PropertyNames, Is.EqualTo(new[] { nameof(TextBlock.Text) }));
            Assert.That(add.Value!.CreatedIds.Select(entry => entry.Id), Does.Contain(value.Id.Value.ToString()));
        });

        JsonObject changePatch = new()
        {
            ["Elements"] = new JsonArray(new JsonObject
            {
                [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                ["Objects"] = new JsonArray(new JsonObject
                {
                    [nameof(CoreObject.Id)] = placement.Id.Value.ToString(),
                    [nameof(SceneDrawable.InputValues)] = new JsonArray(new JsonObject
                    {
                        [nameof(CoreObject.Id)] = value.Id.Value.ToString(),
                        [nameof(SceneInputContent.Holder)] = new JsonObject
                        {
                            [nameof(TextBlock.Text)] = "Updated",
                        },
                    }),
                }),
            }),
        };

        ToolResult<ApplyEditResponse> change = tools.ApplyEdit(patch: changePatch, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(change.IsSuccess, Is.True, change.Error?.Message);
            Assert.That(values.Single(), Is.SameAs(value));
            Assert.That(value.Holder.Value, Is.SameAs(holder));
            Assert.That(holder.Text.Value, Is.EqualTo("Updated"));
        });

        JsonObject removePatch = new()
        {
            ["Elements"] = new JsonArray(new JsonObject
            {
                [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                ["Objects"] = new JsonArray(new JsonObject
                {
                    [nameof(CoreObject.Id)] = placement.Id.Value.ToString(),
                    [nameof(SceneDrawable.InputValues)] = new JsonArray(new JsonObject
                    {
                        [nameof(CoreObject.Id)] = value.Id.Value.ToString(),
                        ["$delete"] = true,
                    }),
                }),
            }),
        };

        ToolResult<ApplyEditResponse> remove = tools.ApplyEdit(patch: removePatch, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(remove.IsSuccess, Is.True, remove.Error?.Message);
            Assert.That(values, Is.Empty);
        });
    }

    [Test]
    public void Document_roundtrip_preserves_the_placement_value_instances()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        (_, SceneDrawable drawable) = AddSceneDrawableElement(session);
        SceneInputValue value = AddPlacementValue(drawable, Guid.NewGuid());
        var holder = (TextBlock)value.Holder.Value!;

        JsonObject desired = session.Documents.Read(session.Scene);
        var elementJson = (JsonObject)((JsonArray)desired["Elements"]!)[0]!;
        var drawableJson = (JsonObject)elementJson["Objects"]!.AsArray()[0]!;
        session.Documents.Write(session.Scene, desired);

        Assert.Multiple(() =>
        {
            Assert.That(drawableJson.ContainsKey(nameof(SceneDrawable.InputValues)), Is.True);
            Assert.That(drawable.InputValues.Single(), Is.SameAs(value));
            Assert.That(value.Holder.Value, Is.SameAs(holder));
            Assert.That(holder.Text.Value, Is.EqualTo("hello"));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void A_document_gives_a_placement_value_and_its_holder_no_file_of_their_own(bool isNew)
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        (_, SceneDrawable drawable) = AddSceneDrawableElement(session);
        SceneInputValue original = AddPlacementValue(drawable, Guid.NewGuid());
        JsonObject desired = session.Documents.Read(session.Scene);
        var elementJson = (JsonObject)((JsonArray)desired["Elements"]!)[0]!;
        var drawableJson = (JsonObject)elementJson["Objects"]!.AsArray()[0]!;
        var valueJson = (JsonObject)drawableJson[nameof(SceneDrawable.InputValues)]!.AsArray()[0]!;
        var holderJson = (JsonObject)valueJson[nameof(SceneInputContent.Holder)]!;
        Guid valueId = Guid.NewGuid();
        Guid holderId = Guid.NewGuid();
        if (isNew)
        {
            valueJson[nameof(CoreObject.Id)] = valueId.ToString();
            holderJson[nameof(CoreObject.Id)] = holderId.ToString();
        }

        valueJson["Uri"] = "/tmp/outside-workspace/value.json";
        holderJson["Uri"] = "/tmp/outside-workspace/holder.json";
        holderJson[nameof(TextBlock.Text)] = "Updated";
        session.Documents.Write(session.Scene, desired);

        SceneInputValue applied = drawable.InputValues.Single();
        Assert.Multiple(() =>
        {
            Assert.That(applied.Uri, Is.Null);
            Assert.That(applied.Holder.Value!.Uri, Is.Null);
            Assert.That(((TextBlock)applied.Holder.Value).Text.Value, Is.EqualTo("Updated"));
            if (isNew)
            {
                Assert.That(applied.Id.Value, Is.EqualTo(valueId));
                Assert.That(applied.Holder.Value!.Id.Value, Is.EqualTo(holderId));
                Assert.That(applied, Is.Not.SameAs(original));
            }
            else
            {
                Assert.That(applied, Is.SameAs(original));
            }
        });
    }

    [TestCase("null")]
    [TestCase("{\"Holder\": \"/tmp/outside-workspace/holder.json\"}")]
    public void An_invalid_placement_value_is_rejected(string entry)
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        (_, SceneDrawable drawable) = AddSceneDrawableElement(session);
        SceneInputValue value = AddPlacementValue(drawable, Guid.NewGuid());
        JsonObject desired = session.Documents.Read(session.Scene);
        desired["Elements"]![0]!["Objects"]![0]![nameof(SceneDrawable.InputValues)] = new JsonArray(JsonNode.Parse(entry));

        Assert.Multiple(() =>
        {
            Assert.That(
                () => session.Documents.Write(session.Scene, desired),
                Throws.InstanceOf<ReconcileException>());
            Assert.That(drawable.InputValues, Is.EqualTo(new[] { value }));
        });
    }

    private static (Element Element, SceneDrawable Drawable) AddSceneDrawableElement(FileEditingSession session)
    {
        Element element = TestWorkspace.AddElement(session.Scene, MediaTime.Zero, MediaTime.FromSeconds(2), "drawable.belm");
        var drawable = new SceneDrawable();
        element.AddObject(drawable);
        return (element, drawable);
    }

    private static SceneInputValue AddPlacementValue(SceneDrawable drawable, Guid inputId, string text = "hello")
    {
        var holder = new TextBlock { Text = { Value = text } };
        var value = new SceneInputValue { InputId = { Value = inputId } };
        value.PropertyNames.Add(nameof(TextBlock.Text));
        value.Holder.Value = holder;
        drawable.InputValues.Add(value);
        return value;
    }

    private static (Element Element, TextBlock Text) AddTextElement(FileEditingSession session)
    {
        Element element = TestWorkspace.AddElement(session.Scene, MediaTime.Zero, MediaTime.FromSeconds(2), "linked.belm");
        var text = new TextBlock();
        element.AddObject(text);
        return (element, text);
    }

    private static (SceneInput Input, TextBlock Holder, Element Element, TextBlock Text) AddLinkedInput(
        FileEditingSession session)
    {
        (Element element, TextBlock text) = AddTextElement(session);
        var holder = new TextBlock { Text = { Value = "hello" } };
        var input = new SceneInput { Name = { Value = "Title" } };
        input.PropertyNames.Add(nameof(TextBlock.Text));
        input.Holder.Value = holder;
        session.Scene.Inputs.Add(input);
        text.Text.Expression = new ReferenceExpression<string?>(holder.Id.Value, nameof(TextBlock.Text));
        return (input, holder, element, text);
    }

    private static FileEditingSession CreateSession(FileSessionSource source)
    {
        string root = TestWorkspace.CreateDirectory();
        return TestWorkspace.CreateFileSession(source, new ProjectCreateOptions(
            Path.Combine(root, "demo.bep"), 640, 360, new Rational(30), TimeSpan.FromSeconds(6)));
    }
}
