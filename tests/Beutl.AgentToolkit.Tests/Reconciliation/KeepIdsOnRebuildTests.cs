using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Reconciliation;

// A script that builds a whole scene writes its elements and objects without Ids, so every rebuild would give all of them new
// ones (#5779). The markers, the links and the Ids an agent kept from an earlier answer then point at nothing. An entry of a
// full desired document that omits Id takes the Id of the sibling with its type and Name. These read the response as the client
// sees it, so the same tests tell what the edit did before the change and after it.
public sealed class KeepIdsOnRebuildTests
{
    private static readonly string s_element = IdentityHelper.WriteDiscriminator(typeof(Element));
    private static readonly string s_rect = IdentityHelper.WriteDiscriminator(typeof(RectShape));
    private static readonly string s_text = IdentityHelper.WriteDiscriminator(typeof(TextBlock));

    [Test]
    public void A_rebuild_without_ids_keeps_the_ids_of_every_named_element_and_object()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);

        JsonObject first = Read(Rebuild(session, scene, Build()));
        Element[] elements = [.. scene.Children];
        EngineObject[] objects = [.. elements.SelectMany(element => element.Objects)];
        Guid[] before = IdsOf(scene);

        JsonObject second = Read(Rebuild(session, scene, Build(headline: "Hello again")));

        Assert.Multiple(() =>
        {
            Assert.That(IdsOf(scene), Is.EqualTo(before));
            Assert.That(scene.Children, Is.EqualTo(elements), "The same elements, updated in place.");
            Assert.That(scene.Children.SelectMany(element => element.Objects), Is.EqualTo(objects));
            Assert.That(((TextBlock)scene.Children[0].Objects[1]).Text.Value, Is.EqualTo("Hello again"));

            // Nothing was inserted, removed or moved.
            Assert.That(
                second["operations"]!.AsObject().Select(pair => pair.Key),
                Does.Not.Contain("insert-child").And.Not.Contain("remove-child").And.Not.Contain("move-child")
            );
            Assert.That(second["createdIds"]!.AsArray(), Is.Empty);
            Assert.That(second["createdIdCount"]!.GetValue<int>(), Is.EqualTo(0));

            // A scene that had nothing to match keeps nothing, and says so by leaving the members out.
            Assert.That(first.ContainsKey("keptIds"), Is.False);
            Assert.That(first.ContainsKey("keptIdCount"), Is.False);
        });
    }

    // The entries that kept an Id, in the order of the document, with their types and names.
    [Test]
    public void A_rebuild_lists_the_entries_that_kept_their_ids()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        Read(Rebuild(session, scene, Build()));
        Guid[] before = IdsOf(scene);

        JsonObject second = Read(Rebuild(session, scene, Build()));

        JsonArray kept = second["keptIds"]!.AsArray();
        Assert.Multiple(() =>
        {
            Assert.That(second["keptIdCount"]!.GetValue<int>(), Is.EqualTo(6));
            Assert.That(
                kept.Select(item => item!["id"]!.GetValue<string>()),
                Is.EqualTo(before.Select(id => id.ToString()))
            );
            Assert.That(
                kept.Select(item => item!["name"]!.GetValue<string>()),
                Is.EqualTo(new[] { "Intro", "Backdrop", "Headline", "Caption", "Outro", "Headline" })
            );
            Assert.That(
                kept.Select(item => item!["type"]!.GetValue<string>()),
                Is.EqualTo(new[] { s_element, s_rect, s_text, s_text, s_element, s_text })
            );
        });
    }

    [Test]
    public void A_marker_reference_survives_a_rebuild()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        Read(Rebuild(session, scene, Build()));
        Element intro = scene.Children[0];
        var backdrop = (RectShape)intro.Objects[0];
        var marker = new ElementMarker(MediaTime.FromSeconds(1), "beat");
        marker.SetTarget(backdrop.Width);
        intro.Markers.Add(marker);

        // The script writes the markers it holds, which name the backdrop by the Id it got back.
        JsonObject[] elements = Build();
        elements[0]["Markers"] = session.Documents.Read(scene)["Elements"]![0]!["Markers"]!.DeepClone();
        Read(Rebuild(session, scene, elements));

        Assert.Multiple(() =>
        {
            Assert.That(scene.Children[0], Is.SameAs(intro));
            Assert.That(intro.Objects[0], Is.SameAs(backdrop));
            Assert.That(intro.Markers.Single(), Is.SameAs(marker));
            Assert.That(marker.IsOn(backdrop.Width), Is.True);
            Assert.That(marker.FindTarget(intro), Is.Not.Null);
        });
    }

    // The input and its holder keep the Id the links name; the input may be written with or without its own Id.
    [TestCase(false)]
    [TestCase(true)]
    public void A_scene_input_link_survives_a_rebuild(bool inputOmitsId)
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        Read(Rebuild(session, scene, Build()));
        var headline = (TextBlock)scene.Children[0].Objects[1];
        var holder = new TextBlock { Text = { Value = "From the input" } };
        var input = new SceneInput { Name = { Value = "Title" } };
        input.PropertyNames.Add(nameof(TextBlock.Text));
        input.Holder.Value = holder;
        scene.Inputs.Add(input);
        headline.Text.Expression = new ReferenceExpression<string?>(holder.Id.Value, nameof(TextBlock.Text));

        // The script writes the link it holds, which names the holder by its Id.
        JsonObject[] elements = Build();
        elements[0]["Objects"]![1]!["Expressions"] = session.Documents.Read(scene)["Elements"]![0]!["Objects"]![1]![
            "Expressions"
        ]!.DeepClone();
        JsonObject desired = session.Documents.Read(scene);
        desired["Elements"] = new JsonArray([.. elements]);
        if (inputOmitsId)
        {
            desired["Inputs"]![0]!.AsObject().Remove("Id");
        }

        Read(session.CreateEditTools().ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current));

        Assert.Multiple(() =>
        {
            Assert.That(scene.Children[0].Objects[1], Is.SameAs(headline));
            Assert.That(scene.Inputs.Single(), Is.SameAs(input), "The input keeps its Id when it is written by name.");
            Assert.That(input.Holder.Value, Is.SameAs(holder));
            Assert.That(((IReferenceExpression)headline.Text.Expression!).ObjectId, Is.EqualTo(holder.Id.Value));
            Assert.That(headline.Text.Evaluate(new EvaluationContext(MediaTime.Zero)), Is.EqualTo("From the input"));
        });
    }

    [Test]
    public void The_children_of_a_group_inside_an_object_keep_their_ids()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        JsonObject[] Elements() =>
            [Card("Intro", 0, WithTransform(Rect("Backdrop"), Translate("shift", 0, 120), Translate("lift", 0, -40)))];

        Read(Rebuild(session, scene, Elements()));
        var group = (TransformGroup)((RectShape)scene.Children[0].Objects[0]).Transform.Value!;
        Guid[] before = [.. group.Children.Select(child => child.Id.Value)];

        JsonObject second = Read(Rebuild(session, scene, Elements()));

        var rebuilt = (TransformGroup)((RectShape)scene.Children[0].Objects[0]).Transform.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(rebuilt.Children.Select(child => child.Id.Value), Is.EqualTo(before));
            Assert.That(
                second["keptIds"]!.AsArray().Select(item => item!["name"]!.GetValue<string>()),
                Is.EqualTo(new[] { "Intro", "Backdrop", "shift", "lift" })
            );
        });
    }

    // A group held in a member without an Id is the one the scene holds there, so it is updated in place with the children
    // that keep their Ids: a plain value the document leaves out of one of them keeps what it was, as in every kept entry.
    [Test]
    public void A_group_held_in_a_member_is_updated_in_place_with_its_children()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        Read(Rebuild(session, scene, [Card("Intro", 0, WithTransform(Rect("Backdrop"), Translate("shift", 30, 120)))]));
        var group = (TransformGroup)((RectShape)scene.Children[0].Objects[0]).Transform.Value!;
        var shift = (TranslateTransform)group.Children[0];

        // The second build leaves the shift's X out.
        JsonObject[] elements = [Card("Intro", 0, WithTransform(Rect("Backdrop"), Translate("shift", 30, 120)))];
        elements[0]["Objects"]![0]!["Transform"]!["Children"]![0]!.AsObject().Remove("X");
        Read(Rebuild(session, scene, elements));

        var rebuilt = (TransformGroup)((RectShape)scene.Children[0].Objects[0]).Transform.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(rebuilt, Is.SameAs(group));
            Assert.That(rebuilt.Children.Single(), Is.SameAs(shift));
            Assert.That(shift.X.Value, Is.EqualTo(30));
        });
    }

    // Matching by place would hand each entry the Id of whatever stood there before; the name decides.
    [Test]
    public void A_rebuild_in_another_order_keeps_each_id_with_its_name()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        Read(Rebuild(session, scene, Build()));
        Element intro = scene.Children[0];
        Element outro = scene.Children[1];
        Guid introHeadline = intro.Objects[1].Id.Value;
        Guid outroHeadline = outro.Objects[0].Id.Value;

        JsonObject response = Read(Rebuild(session, scene, [.. Enumerable.Reverse(Build())]));

        Assert.Multiple(() =>
        {
            Assert.That(scene.Children, Is.EqualTo(new[] { outro, intro }));
            Assert.That(intro.Objects[1].Id.Value, Is.EqualTo(introHeadline));
            Assert.That(outro.Objects[0].Id.Value, Is.EqualTo(outroHeadline));
            Assert.That(
                response["operations"]!.AsObject().Select(pair => pair.Key),
                Does.Contain("move-child").And.Not.Contain("insert-child").And.Not.Contain("remove-child")
            );
            Assert.That(
                response["keptIds"]!.AsArray().Select(item => item!["name"]!.GetValue<string>()),
                Is.EqualTo(new[] { "Outro", "Headline", "Intro", "Backdrop", "Headline", "Caption" })
            );
        });
    }

    // An entry that keeps its Id is the same object, updated in place as one that carries its Id is: a plain value the document
    // leaves out keeps what it was, where an entry that is new starts from the default.
    [Test]
    public void An_entry_that_keeps_its_id_keeps_the_plain_values_the_document_leaves_out()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        Read(Rebuild(session, scene, Build()));
        var headline = (TextBlock)scene.Children[0].Objects[1];
        float defaultSize = new TextBlock().Size.Value;
        headline.Size.Value = defaultSize + 40;

        // The script does not write Size.
        Read(Rebuild(session, scene, Build()));
        Assert.Multiple(() =>
        {
            Assert.That(scene.Children[0].Objects[1], Is.SameAs(headline));
            Assert.That(headline.Size.Value, Is.EqualTo(defaultSize + 40));
        });

        JsonObject[] renamed = Build();
        renamed[0]["Objects"]![1]!["Name"] = "Title";
        Read(Rebuild(session, scene, renamed));
        Assert.Multiple(() =>
        {
            Assert.That(scene.Children[0].Objects[1], Is.Not.SameAs(headline));
            Assert.That(((TextBlock)scene.Children[0].Objects[1]).Size.Value, Is.EqualTo(defaultSize));
        });
    }

    [Test]
    public void A_renamed_entry_gets_a_new_id_and_the_others_keep_theirs()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        Read(Rebuild(session, scene, Build()));
        Element intro = scene.Children[0];
        Element outro = scene.Children[1];
        Guid[] introIds = [intro.Id.Value, .. intro.Objects.Select(obj => obj.Id.Value)];
        Guid signOffBefore = outro.Objects[0].Id.Value;

        // The first card is renamed, and with it the line of the second.
        JsonObject[] renamed = Build();
        renamed[0]["Name"] = "Opening";
        renamed[1]["Objects"]![0]!["Name"] = "Sign-off";
        JsonObject response = Read(Rebuild(session, scene, renamed));

        Assert.Multiple(() =>
        {
            Assert.That(scene.Children[1], Is.SameAs(outro));
            Assert.That(scene.Children[0].Id.Value, Is.Not.EqualTo(intro.Id.Value));
            Assert.That(scene.Children[0].Name.Value, Is.EqualTo("Opening"));
            // What is inside a new entry cannot match, since its place is new.
            Assert.That(scene.Children[0].Objects.Select(obj => obj.Id.Value).Intersect(introIds), Is.Empty);
            Assert.That(outro.Objects[0].Id.Value, Is.Not.EqualTo(signOffBefore));
            Assert.That(outro.Objects[0].Name.Value, Is.EqualTo("Sign-off"));

            Assert.That(
                response["keptIds"]!.AsArray().Select(item => item!["name"]!.GetValue<string>()),
                Is.EqualTo(new[] { "Outro" })
            );
            Assert.That(
                response["createdIds"]!.AsArray().Select(item => item!["name"]?.GetValue<string>()),
                Does.Contain("Opening").And.Contain("Sign-off")
            );
        });
    }

    [Test]
    public void Siblings_with_the_same_name_match_in_order()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        Read(Rebuild(session, scene, Card("Intro", 0, Text("Line", "a"), Text("Line", "b"), Text("Line", "c"))));
        Guid[] lines = [.. scene.Children[0].Objects.Select(obj => obj.Id.Value)];

        JsonObject response = Read(
            Rebuild(session, scene, Card("Intro", 0, Text("Line", "c2"), Text("Line", "a2"), Text("Line", "b2")))
        );

        // The first entry of the document is the first line of the scene, whatever either says.
        Assert.Multiple(() =>
        {
            Assert.That(scene.Children[0].Objects.Select(obj => obj.Id.Value), Is.EqualTo(lines));
            Assert.That(
                scene.Children[0].Objects.Cast<TextBlock>().Select(text => text.Text.Value),
                Is.EqualTo(new[] { "c2", "a2", "b2" })
            );
            Assert.That(
                response["validationStatuses"]!.AsObject().Select(pair => pair.Key),
                Does.Not.Contain("Warning")
            );
        });
    }

    [Test]
    public void An_entry_of_another_type_with_the_same_name_does_not_match()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        Read(Rebuild(session, scene, Card("Intro", 0, Rect("Label"))));
        Element intro = scene.Children[0];
        Guid rect = intro.Objects[0].Id.Value;

        JsonObject response = Read(Rebuild(session, scene, Card("Intro", 0, Text("Label", "now a text"))));

        Assert.Multiple(() =>
        {
            Assert.That(scene.Children[0], Is.SameAs(intro));
            Assert.That(intro.Objects.Single(), Is.TypeOf<TextBlock>());
            Assert.That(intro.Objects[0].Id.Value, Is.Not.EqualTo(rect));
            Assert.That(
                response["keptIds"]!.AsArray().Select(item => item!["name"]!.GetValue<string>()),
                Is.EqualTo(new[] { "Intro" })
            );
        });
    }

    [Test]
    public void An_entry_with_an_id_is_the_entry_it_names_and_is_never_matched_by_name()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        Read(Rebuild(session, scene, Card("Intro", 0, Text("Line", "a"))));
        Element intro = scene.Children[0];

        // The first entry names the scene's element, under another name. The second has the name of that element and no Id:
        // the element is taken by the first, so the second is a new one.
        JsonObject named = Card("Opening", 0, Text("Line", "a"));
        named["Id"] = intro.Id.Value.ToString();
        JsonObject response = Read(Rebuild(session, scene, named, Card("Intro", 3, Text("Line", "b"))));

        Assert.Multiple(() =>
        {
            Assert.That(scene.Children, Has.Count.EqualTo(2));
            Assert.That(scene.Children[0], Is.SameAs(intro));
            Assert.That(intro.Name.Value, Is.EqualTo("Opening"));
            Assert.That(scene.Children[1].Name.Value, Is.EqualTo("Intro"));
            Assert.That(scene.Children[1].Id.Value, Is.Not.EqualTo(intro.Id.Value));
            Assert.That(
                response["createdIds"]!.AsArray().Select(item => item!["name"]?.GetValue<string>()),
                Does.Contain("Intro")
            );
        });
    }

    // The same name held a different number of times: which entries were meant is a guess, so the match is reported.
    [TestCase(3, 2)]
    [TestCase(1, 3)]
    public void A_name_held_a_different_number_of_times_is_matched_in_order_and_reported(int inScene, int inDocument)
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        Read(
            Rebuild(
                session,
                scene,
                Card("Intro", 0, [.. Enumerable.Range(0, inScene).Select(index => Text("Line", $"scene {index}"))])
            )
        );
        Guid[] lines = [.. scene.Children[0].Objects.Select(obj => obj.Id.Value)];

        // quiet:false asks for the validation, which a response this size would otherwise leave out.
        JsonObject response = Read(
            Rebuild(
                session,
                scene,
                [
                    Card(
                        "Intro",
                        0,
                        [.. Enumerable.Range(0, inDocument).Select(index => Text("Line", $"document {index}"))]
                    ),
                ],
                quiet: false
            )
        );

        JsonObject[] warnings =
        [
            .. response["validation"]!
                .AsArray()
                .Select(item => item!.AsObject())
                .Where(item => item["status"]!.GetValue<string>() == "Warning"),
        ];
        Guid[] after = [.. scene.Children[0].Objects.Select(obj => obj.Id.Value)];
        int matched = Math.Min(inScene, inDocument);
        Assert.Multiple(() =>
        {
            Assert.That(after, Has.Length.EqualTo(inDocument));
            Assert.That(after.Take(matched), Is.EqualTo(lines.Take(matched)), "The first ones match, in order.");
            Assert.That(after.Skip(matched).Intersect(lines), Is.Empty, "The rest are new.");
            Assert.That(warnings, Has.Length.EqualTo(1));
            Assert.That(warnings.Select(item => item["message"]!.GetValue<string>()), Has.All.Contain("'Line'"));
            Assert.That(warnings.Select(item => item["hint"]!.GetValue<string>()), Has.All.Contain("Id"));
            Assert.That(response["validationStatuses"]!["Warning"]!.GetValue<int>(), Is.EqualTo(1));
            // The element and the matched lines kept their Ids.
            Assert.That(response["keptIdCount"]!.GetValue<int>(), Is.EqualTo(1 + matched));
        });
    }

    // A merge patch merges by Id and inserts what omits it, as it always did, and its response has nothing to say about kept Ids.
    [Test]
    public void A_patch_that_omits_an_id_still_inserts_a_new_entry()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        Read(Rebuild(session, scene, Card("Intro", 0, Text("Line", "a"))));
        Element intro = scene.Children[0];

        JsonObject response = Read(
            session
                .CreateEditTools()
                .ApplyEdit(
                    patch: new JsonObject { ["Elements"] = new JsonArray(Card("Intro", 5, Text("Line", "b"))) },
                    schemaVersion: SchemaVersion.Current
                )
        );

        Assert.Multiple(() =>
        {
            Assert.That(scene.Children, Has.Count.EqualTo(2));
            Assert.That(scene.Children[0], Is.SameAs(intro));
            Assert.That(scene.Children[1].Id.Value, Is.Not.EqualTo(intro.Id.Value));
            Assert.That(response.ContainsKey("keptIds"), Is.False);
            Assert.That(response.ContainsKey("keptIdCount"), Is.False);
        });
    }

    // quiet is for the counts and the named Ids, which every kept entry is.
    [Test]
    public void The_quiet_response_lists_the_kept_ids()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        Read(Rebuild(session, scene, Build()));

        JsonObject response = Read(Rebuild(session, scene, Build(), quiet: true));

        Assert.Multiple(() =>
        {
            Assert.That(response.Select(pair => pair.Key), Does.Contain("keptIds").And.Contain("keptIdCount"));
            Assert.That(response.Select(pair => pair.Key), Does.Not.Contain("changes").And.Not.Contain("validation"));
            Assert.That(response["keptIds"]!.AsArray(), Has.Count.EqualTo(6));
        });
    }

    // What a script does: the whole document, with the elements written from its own model and no Ids.
    private static ToolResult<ApplyEditResponse> Rebuild(
        AgentToolkitTestSession session,
        Scene scene,
        params JsonObject[] elements
    ) => Rebuild(session, scene, elements, quiet: null);

    private static ToolResult<ApplyEditResponse> Rebuild(
        AgentToolkitTestSession session,
        Scene scene,
        JsonObject[] elements,
        bool? quiet
    )
    {
        JsonObject desired = session.Documents.Read(scene);
        desired["Elements"] = new JsonArray([.. elements]);
        return session
            .CreateEditTools()
            .ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current, quiet: quiet);
    }

    // The response as the client receives it.
    private static JsonObject Read(ToolResult<ApplyEditResponse> result)
    {
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        string json = JsonSerializer.Serialize(result, ToolResultExtensions.ToolSerializerOptions);
        return JsonNode.Parse(json)!["value"]!.AsObject();
    }

    private static Guid[] IdsOf(Scene scene) =>
        [
            .. scene.Children.SelectMany(element =>
                new[] { element.Id.Value }.Concat(element.Objects.Select(obj => obj.Id.Value))
            ),
        ];

    // Two cards, as a script writes them.
    private static JsonObject[] Build(string headline = "Hello") =>
        [
            Card("Intro", 0, Rect("Backdrop"), Text("Headline", headline), Text("Caption", "world")),
            Card("Outro", 3, Text("Headline", "Bye")),
        ];

    private static JsonObject Card(string name, int startSeconds, params JsonObject[] objects) =>
        new()
        {
            ["$type"] = s_element,
            ["Name"] = name,
            ["Start"] = TimeSpan.FromSeconds(startSeconds).ToString("c"),
            ["Length"] = TimeSpan.FromSeconds(2).ToString("c"),
            ["Objects"] = new JsonArray([.. objects]),
        };

    private static JsonObject Rect(string name) =>
        new()
        {
            ["$type"] = s_rect,
            ["Name"] = name,
            ["Width"] = 400,
            ["Height"] = 100,
        };

    private static JsonObject Text(string name, string text) =>
        new()
        {
            ["$type"] = s_text,
            ["Name"] = name,
            ["Text"] = text,
        };

    private static JsonObject Translate(string name, float x, float y) =>
        new()
        {
            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(TranslateTransform)),
            ["Name"] = name,
            ["X"] = x,
            ["Y"] = y,
        };

    private static JsonObject WithTransform(JsonObject obj, params JsonObject[] children)
    {
        obj["Transform"] = new JsonObject
        {
            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(TransformGroup)),
            ["Children"] = new JsonArray([.. children]),
        };
        return obj;
    }
}
