using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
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
            [nameof(Scene.Inputs)] = new JsonArray(
                new JsonObject
                {
                    [nameof(CoreObject.Name)] = "Title",
                    [nameof(SceneInput.Holder)] = new JsonObject
                    {
                        ["$type"] = IdentityHelper.WriteDiscriminator(typeof(TextBlock)),
                        [nameof(CoreObject.Id)] = holderId.ToString(),
                        [nameof(TextBlock.Text)] = "Hello from input",
                    },
                    [nameof(SceneInput.PropertyNames)] = new JsonArray(nameof(TextBlock.Text)),
                }
            ),
            ["Elements"] = new JsonArray(
                new JsonObject
                {
                    [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                    ["Objects"] = new JsonArray(
                        new JsonObject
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
                        }
                    ),
                }
            ),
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
            Assert.That(
                apply.Value!.CreatedIds.Select(entry => entry.Id),
                Does.Contain(session.Scene.Inputs[0].Id.Value.ToString())
            );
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
            [nameof(Scene.Inputs)] = new JsonArray(
                new JsonObject
                {
                    [nameof(CoreObject.Id)] = input.Id.Value.ToString(),
                    [nameof(SceneInput.Holder)] = new JsonObject { [nameof(TextBlock.Text)] = "Updated" },
                }
            ),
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
        if (unlink)
            desired["Elements"]![0]!["Objects"]![0]!.AsObject().Remove("Expressions");

        var result = new EditTools(manager).ApplyEdit(
            desired: desired,
            schemaVersion: SchemaVersion.Current,
            quiet: false
        );
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(session.Scene.Inputs, Is.Empty);
        Assert.That(
            result.Value!.Validation!.Any(v =>
                v.Status == ValidationStatus.Warning && v.Message!.Contains($"{text.Id.Value}.Text")
            ),
            Is.EqualTo(!unlink)
        );
    }

    [Test]
    public void Removing_an_input_warns_about_a_string_form_property_link()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = CreateSession(source);
        (_, TextBlock holder, _, TextBlock text) = AddLinkedInput(session);
        text.Text.Expression = Expression.Create<string>(
            $"GetProperty<string>(\"{{{holder.Id.Value}}}.{nameof(TextBlock.Text)}\")"
        );
        var manager = new AgentSessionManager();
        manager.UseSource(source);
        JsonObject desired = session.Documents.Read(session.Scene);
        desired.Remove(nameof(Scene.Inputs));

        var result = new EditTools(manager).ApplyEdit(
            desired: desired,
            schemaVersion: SchemaVersion.Current,
            quiet: false
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(
            result.Value!.Validation!.Any(v =>
                v.Status == ValidationStatus.Warning && v.Message!.Contains($"{text.Id.Value}.Text")
            ),
            Is.True
        );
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
            Assert.That(() => session.Documents.Write(session.Scene, desired), Throws.InstanceOf<ReconcileException>());
            Assert.That(session.Scene.FrameSize.Value.Width, Is.EqualTo(originalWidth));
        });
    }

    private static (Element Element, TextBlock Text) AddTextElement(FileEditingSession session)
    {
        Element element = TestWorkspace.AddElement(
            session.Scene,
            MediaTime.Zero,
            MediaTime.FromSeconds(2),
            "linked.belm"
        );
        var text = new TextBlock();
        element.AddObject(text);
        return (element, text);
    }

    private static (SceneInput Input, TextBlock Holder, Element Element, TextBlock Text) AddLinkedInput(
        FileEditingSession session
    )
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
