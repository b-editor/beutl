using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Reconciliation;

// The rule on documents: which entries of a full desired document take the Id of a sibling of the scene, and what is said when
// the same name is held a different number of times. KeepIdsOnRebuildTests runs it through apply_edit.
public sealed class NameIdMatcherTests
{
    private const string Card = "[Test]:Card";
    private const string Line = "[Test]:Line";
    private static readonly string s_timelineLayer = IdentityHelper.WriteDiscriminator(typeof(TimelineLayer));

    [Test]
    public void Entries_take_the_ids_of_the_siblings_with_their_type_and_name_in_order()
    {
        Guid first = Guid.NewGuid();
        Guid second = Guid.NewGuid();
        Guid other = Guid.NewGuid();
        JsonObject current = Doc(Entry(Card, "Title", first), Entry(Card, "Body", other), Entry(Card, "Title", second));
        JsonObject desired = Doc(Entry(Card, "Title"), Entry(Card, "Title"), Entry(Card, "Body"));

        NameIdMatches matches = NameIdMatcher.Match(current, desired);

        Assert.Multiple(() =>
        {
            Assert.That(IdsOf(desired), Is.EqualTo(new[] { first, second, other }));
            Assert.That(matches.Kept.Select(item => item.Id), Is.EqualTo(new[] { first, second, other }));
            Assert.That(matches.Kept.Select(item => item.Name), Is.EqualTo(new[] { "Title", "Title", "Body" }));
            Assert.That(matches.Kept.Select(item => item.Type), Has.All.EqualTo(Card));
            Assert.That(matches.Warnings, Is.Empty);
        });
    }

    [Test]
    public void An_entry_without_a_name_with_a_new_name_or_of_another_type_is_left_alone()
    {
        JsonObject current = Doc(
            Entry(Card, "Title", Guid.NewGuid()),
            Entry(Card, null, Guid.NewGuid()),
            Entry(Line, "Same", Guid.NewGuid())
        );
        JsonObject desired = Doc(Entry(Card, null), Entry(Card, "Renamed"), Entry(Card, "Same"), Entry(Card, ""));

        NameIdMatches matches = NameIdMatcher.Match(current, desired);

        Assert.Multiple(() =>
        {
            Assert.That(
                desired["Elements"]!.AsArray().Select(item => item!.AsObject().ContainsKey("Id")),
                Has.All.False
            );
            Assert.That(matches.Kept, Is.Empty);
            Assert.That(matches.Warnings, Is.Empty);
        });
    }

    [Test]
    public void An_entry_that_has_an_id_is_not_changed_and_its_sibling_is_not_taken()
    {
        Guid title = Guid.NewGuid();
        JsonObject current = Doc(Entry(Card, "Title", title));
        // The first names the sibling under another name, so the second, which has the sibling's name, is a new entry.
        JsonObject desired = Doc(Entry(Card, "Renamed", title), Entry(Card, "Title"));

        NameIdMatches matches = NameIdMatcher.Match(current, desired);

        Assert.Multiple(() =>
        {
            Assert.That(desired["Elements"]![0]!["Id"]!.GetValue<string>(), Is.EqualTo(title.ToString()));
            Assert.That(desired["Elements"]![1]!.AsObject().ContainsKey("Id"), Is.False);
            Assert.That(matches.Kept, Is.Empty);
            Assert.That(matches.Warnings, Is.Empty);
        });
    }

    // An Id the document writes anywhere is taken, so a sibling that the document moves elsewhere by its Id is not matched too.
    [Test]
    public void A_sibling_that_the_document_names_elsewhere_is_not_matched()
    {
        Guid title = Guid.NewGuid();
        JsonObject current = Doc(Entry(Card, "Title", title));
        JsonObject desired = Doc(Entry(Card, "Title"));
        desired["Moved"] = new JsonArray(Entry(Card, "Elsewhere", title));

        NameIdMatches matches = NameIdMatcher.Match(current, desired);

        Assert.Multiple(() =>
        {
            Assert.That(desired["Elements"]![0]!.AsObject().ContainsKey("Id"), Is.False);
            Assert.That(matches.Kept, Is.Empty);
        });
    }

    [Test]
    public void A_sibling_matches_once_even_if_the_scene_repeats_its_id()
    {
        Guid title = Guid.NewGuid();
        JsonObject current = Doc(Entry(Card, "Title", title), Entry(Card, "Title", title));
        JsonObject desired = Doc(Entry(Card, "Title"), Entry(Card, "Title"));

        NameIdMatches matches = NameIdMatcher.Match(current, desired);

        Assert.Multiple(() =>
        {
            Assert.That(matches.Kept.Select(item => item.Id), Is.EqualTo(new[] { title }));
            Assert.That(desired["Elements"]![1]!.AsObject().ContainsKey("Id"), Is.False);
        });
    }

    [Test]
    public void The_lists_inside_a_matched_entry_and_inside_an_entry_with_an_id_are_matched()
    {
        Guid card = Guid.NewGuid();
        Guid named = Guid.NewGuid();
        Guid cardLine = Guid.NewGuid();
        Guid namedLine = Guid.NewGuid();
        JsonObject current = Doc(
            Entry(Card, "Title", card, [Entry(Line, "Line", cardLine)]),
            Entry(Card, "Body", named, [Entry(Line, "Line", namedLine)])
        );
        JsonObject desired = Doc(
            Entry(Card, "Title", children: [Entry(Line, "Line")]),
            Entry(Card, "Body", named, [Entry(Line, "Line")])
        );

        NameIdMatches matches = NameIdMatcher.Match(current, desired);

        Assert.Multiple(() =>
        {
            Assert.That(
                desired["Elements"]![0]!["Objects"]![0]!["Id"]!.GetValue<string>(),
                Is.EqualTo(cardLine.ToString())
            );
            Assert.That(
                desired["Elements"]![1]!["Objects"]![0]!["Id"]!.GetValue<string>(),
                Is.EqualTo(namedLine.ToString())
            );
            Assert.That(matches.Kept.Select(item => item.Id), Is.EqualTo(new[] { card, cardLine, namedLine }));
        });
    }

    // Entries of a new entry have no siblings to be matched against, even when a name in the scene is the same.
    [Test]
    public void The_entries_of_a_new_entry_do_not_match()
    {
        JsonObject current = Doc(Entry(Card, "Title", Guid.NewGuid(), [Entry(Line, "Line", Guid.NewGuid())]));
        JsonObject desired = Doc(Entry(Card, "Renamed", children: [Entry(Line, "Line")]));

        NameIdMatches matches = NameIdMatcher.Match(current, desired);

        Assert.Multiple(() =>
        {
            Assert.That(desired["Elements"]![0]!["Objects"]![0]!.AsObject().ContainsKey("Id"), Is.False);
            Assert.That(matches.Kept, Is.Empty);
        });
    }

    // A group held in a member is looked into when it is the same object: the same Id, or no Id and the same type.
    [TestCase(null, Card, true)]
    [TestCase(null, Line, false)]
    [TestCase("same", Line, true)]
    [TestCase("other", Card, false)]
    public void The_lists_of_an_object_held_in_a_member_are_matched_when_it_is_the_same_object(
        string? id,
        string type,
        bool matched
    )
    {
        Guid group = Guid.NewGuid();
        Guid child = Guid.NewGuid();
        JsonObject current = Doc(Entry(Card, "Title", Guid.NewGuid()));
        current["Elements"]![0]!["Transform"] = Entry(Card, null, group, [Entry(Line, "shift", child)], "Children");
        JsonObject desired = Doc(Entry(Card, "Title"));
        JsonObject held = Entry(type, null, children: [Entry(Line, "shift")], childrenName: "Children");
        if (id is not null)
        {
            held["Id"] = (id == "same" ? group : Guid.NewGuid()).ToString();
        }

        desired["Elements"]![0]!["Transform"] = held;
        string? heldId = held["Id"]?.GetValue<string>();

        NameIdMatches matches = NameIdMatcher.Match(current, desired);

        Assert.Multiple(() =>
        {
            Assert.That(held["Children"]![0]!.AsObject().ContainsKey("Id"), Is.EqualTo(matched));
            Assert.That(
                matches.Kept.Select(item => item.Name),
                matched ? Is.EqualTo(new[] { "Title", "shift" }) : Is.EqualTo(new[] { "Title" })
            );
            // A group that omits its Id and is the same object takes the Id of the one the scene holds there, so it is updated
            // in place; one that carries an Id keeps it, and one of another type takes none.
            Assert.That(held["Id"]?.GetValue<string>(), Is.EqualTo(id is null && matched ? group.ToString() : heldId));
        });
    }

    [Test]
    public void Animations_and_expressions_are_not_looked_into()
    {
        JsonObject current = Doc(Entry(Card, "Title", Guid.NewGuid()));
        current["Elements"]![0]!["Animations"] = new JsonObject
        {
            ["Opacity"] = new JsonObject { ["KeyFrames"] = new JsonArray(Entry(null, "k", Guid.NewGuid())) },
        };
        JsonObject desired = Doc(Entry(Card, "Title"));
        var keyFrame = Entry(null, "k");
        desired["Elements"]![0]!["Animations"] = new JsonObject
        {
            ["Opacity"] = new JsonObject { ["KeyFrames"] = new JsonArray(keyFrame) },
        };

        NameIdMatcher.Match(current, desired);

        Assert.That(keyFrame.ContainsKey("Id"), Is.False);
    }

    [Test]
    public void A_list_of_plain_values_is_not_matched()
    {
        JsonObject current = Doc(Entry(Card, "Title", Guid.NewGuid()));
        current["Groups"] = new JsonArray(Guid.NewGuid().ToString());
        JsonObject desired = Doc(Entry(Card, "Title"));
        desired["Groups"] = new JsonArray("a");

        NameIdMatches matches = NameIdMatcher.Match(current, desired);

        Assert.That(matches.Kept.Select(item => item.Name), Is.EqualTo(new[] { "Title" }));
    }

    // The members of a list of sealed types are written without a type: the name alone decides, within the list.
    [Test]
    public void Entries_written_without_a_type_match_by_name_within_their_list()
    {
        Guid hit = Guid.NewGuid();
        Guid input = Guid.NewGuid();
        JsonObject current = new()
        {
            ["Markers"] = new JsonArray(Entry(null, "hit", hit)),
            ["Inputs"] = new JsonArray(Entry(null, "hit", input)),
        };
        JsonObject desired = new()
        {
            ["Markers"] = new JsonArray(Entry(null, "hit"), Entry(null, "drop")),
            ["Inputs"] = new JsonArray(Entry(null, "hit")),
        };

        NameIdMatches matches = NameIdMatcher.Match(current, desired);

        Assert.Multiple(() =>
        {
            Assert.That(desired["Markers"]![0]!["Id"]!.GetValue<string>(), Is.EqualTo(hit.ToString()));
            Assert.That(desired["Markers"]![1]!.AsObject().ContainsKey("Id"), Is.False);
            Assert.That(desired["Inputs"]![0]!["Id"]!.GetValue<string>(), Is.EqualTo(input.ToString()));
            Assert.That(matches.Kept.Select(item => item.Type), Has.All.Null);
        });
    }

    // Scene.Layers holds TimelineLayer, so an entry of $/Layers that omits $type stands for TimelineLayer, as read_document
    // writes its type.
    [Test]
    public void A_Layers_entry_without_a_type_matches_a_TimelineLayer_by_name()
    {
        Guid music = Guid.NewGuid();
        JsonObject current = LayersDoc(Entry(s_timelineLayer, "Music", music));
        JsonObject desired = LayersDoc(Entry(null, "Music"));

        NameIdMatches matches = NameIdMatcher.Match(current, desired);

        Assert.Multiple(() =>
        {
            Assert.That(desired["Layers"]![0]!["Id"]!.GetValue<string>(), Is.EqualTo(music.ToString()));
            Assert.That(matches.Kept, Has.Count.EqualTo(1));
            Assert.That(matches.Kept[0].Id, Is.EqualTo(music));
            Assert.That(matches.Kept[0].Name, Is.EqualTo("Music"));
            Assert.That(matches.Kept[0].Type, Is.EqualTo(s_timelineLayer));
            Assert.That(matches.Warnings, Is.Empty);
        });
    }

    // An entry written as TimelineLayer and one that omits $type are the same kind of entry, so they share their siblings and
    // match in order.
    [Test]
    public void Typed_and_untyped_Layers_entries_share_their_name_and_match_in_order()
    {
        Guid first = Guid.NewGuid();
        Guid second = Guid.NewGuid();
        JsonObject current = LayersDoc(Entry(s_timelineLayer, "Music", first), Entry(s_timelineLayer, "Music", second));
        JsonObject desired = LayersDoc(Entry(s_timelineLayer, "Music"), Entry(null, "Music"));

        NameIdMatches matches = NameIdMatcher.Match(current, desired);

        Assert.Multiple(() =>
        {
            Assert.That(IdsOfLayers(desired), Is.EqualTo(new[] { first, second }));
            Assert.That(matches.Kept.Select(item => item.Type), Is.EqualTo(new[] { s_timelineLayer, s_timelineLayer }));
            Assert.That(matches.Warnings, Is.Empty);
        });
    }

    // A typed and an untyped entry of the same Name count together, so they make one mismatch warning and not one each.
    [Test]
    public void Typed_and_untyped_Layers_entries_count_together_for_a_mismatch_warning()
    {
        Guid first = Guid.NewGuid();
        Guid second = Guid.NewGuid();
        JsonObject current = LayersDoc(
            Entry(s_timelineLayer, "Music", first),
            Entry(s_timelineLayer, "Music", second),
            Entry(s_timelineLayer, "Music", Guid.NewGuid())
        );
        JsonObject desired = LayersDoc(Entry(s_timelineLayer, "Music"), Entry(null, "Music"));

        NameIdMatches matches = NameIdMatcher.Match(current, desired);

        Assert.Multiple(() =>
        {
            Assert.That(IdsOfLayers(desired), Is.EqualTo(new[] { first, second }));
            Assert.That(matches.Warnings, Has.Count.EqualTo(1));
            Assert.That(
                matches.Warnings.Single().Message,
                Does.Contain("2 entries")
                    .And.Contain("'Music'")
                    .And.Contain("'$/Layers'")
                    .And.Contain("the other 1 in the scene is removed")
            );
        });
    }

    // Only TimelineLayer is the default type of $/Layers: an entry that omits $type matches no derived layer type.
    [Test]
    public void An_untyped_Layers_entry_does_not_match_a_derived_layer_type()
    {
        Guid plugin = Guid.NewGuid();
        JsonObject current = LayersDoc(Entry("[Test]:PluginLayer", "Music", plugin));
        JsonObject desired = LayersDoc(Entry(null, "Music"));

        NameIdMatches matches = NameIdMatcher.Match(current, desired);

        Assert.Multiple(() =>
        {
            Assert.That(desired["Layers"]![0]!.AsObject().ContainsKey("Id"), Is.False);
            Assert.That(matches.Kept, Is.Empty);
            Assert.That(matches.Warnings, Is.Empty);
        });
    }

    [Test]
    public void A_Layers_entry_of_another_type_does_not_match_a_TimelineLayer()
    {
        Guid music = Guid.NewGuid();
        JsonObject current = LayersDoc(Entry(s_timelineLayer, "Music", music));
        JsonObject desired = LayersDoc(Entry("[Test]:Other", "Music"));

        NameIdMatches matches = NameIdMatcher.Match(current, desired);

        Assert.Multiple(() =>
        {
            Assert.That(desired["Layers"]![0]!.AsObject().ContainsKey("Id"), Is.False);
            Assert.That(matches.Kept, Is.Empty);
            Assert.That(matches.Warnings, Is.Empty);
        });
    }

    // Other lists do not default an entry without $type to the type of their siblings.
    [Test]
    public void An_untyped_entry_in_Elements_is_not_matched_to_a_typed_sibling()
    {
        Guid title = Guid.NewGuid();
        JsonObject current = Doc(Entry(Card, "Title", title));
        JsonObject desired = Doc(Entry(null, "Title"));

        NameIdMatches matches = NameIdMatcher.Match(current, desired);

        Assert.Multiple(() =>
        {
            Assert.That(desired["Elements"]![0]!.AsObject().ContainsKey("Id"), Is.False);
            Assert.That(matches.Kept, Is.Empty);
        });
    }

    [Test]
    public void An_untyped_entry_in_Objects_is_not_matched_to_a_typed_sibling()
    {
        Guid card = Guid.NewGuid();
        Guid line = Guid.NewGuid();
        JsonObject current = Doc(Entry(Card, "Title", card, [Entry(Line, "Line", line)]));
        JsonObject desired = Doc(Entry(Card, "Title", children: [Entry(null, "Line")]));

        NameIdMatches matches = NameIdMatcher.Match(current, desired);

        Assert.Multiple(() =>
        {
            Assert.That(desired["Elements"]![0]!["Id"]!.GetValue<string>(), Is.EqualTo(card.ToString()));
            Assert.That(desired["Elements"]![0]!["Objects"]![0]!.AsObject().ContainsKey("Id"), Is.False);
            Assert.That(matches.Kept.Select(item => item.Id), Is.EqualTo(new[] { card }));
        });
    }

    [TestCase(2, 2, null)]
    [TestCase(3, 2, "the other 1 in the scene is removed")]
    [TestCase(5, 2, "the other 3 in the scene are removed")]
    [TestCase(1, 3, "the other 2 are inserted as new")]
    [TestCase(2, 3, "the other 1 is inserted as new")]
    [TestCase(0, 2, null)]
    [TestCase(2, 0, null)]
    public void A_name_held_a_different_number_of_times_is_matched_in_order_and_warned_about(
        int inScene,
        int inDocument,
        string? result
    )
    {
        bool warned = result is not null;
        Guid[] ids = [.. Enumerable.Range(0, inScene).Select(_ => Guid.NewGuid())];
        JsonObject current = Doc(Entry(Card, "Title", Guid.NewGuid(), [.. ids.Select(id => Entry(Line, "Line", id))]));
        JsonObject desired = Doc(
            Entry(Card, "Title", children: [.. Enumerable.Range(0, inDocument).Select(_ => Entry(Line, "Line"))])
        );

        NameIdMatches matches = NameIdMatcher.Match(current, desired);

        Assert.Multiple(() =>
        {
            Assert.That(matches.Kept.Skip(1).Select(item => item.Id), Is.EqualTo(ids.Take(inDocument)));
            Assert.That(matches.Warnings, Has.Count.EqualTo(warned ? 1 : 0));
            if (warned)
            {
                ValidationOutcome warning = matches.Warnings.Single();
                Assert.That(warning.Status, Is.EqualTo(ValidationStatus.Warning));
                Assert.That(
                    warning.Message,
                    Does.Contain("'Line'")
                        .And.Contain($"[Id={current["Elements"]![0]!["Id"]!.GetValue<string>()}]/Objects")
                );
                Assert.That(warning.Message, Does.Contain(result!));
                Assert.That(warning.Hint, Is.Not.Empty);
            }
        });
    }

    // Each name is reported once however many entries hold it.
    [Test]
    public void Each_name_is_reported_once()
    {
        JsonObject current = Doc(
            Entry(Card, "A", Guid.NewGuid()),
            Entry(Card, "B", Guid.NewGuid()),
            Entry(Card, "B", Guid.NewGuid())
        );
        JsonObject desired = Doc(Entry(Card, "A"), Entry(Card, "A"), Entry(Card, "A"), Entry(Card, "B"));

        NameIdMatches matches = NameIdMatcher.Match(current, desired);

        Assert.That(
            matches.Warnings.Select(item => item.OriginalValue!.GetValue<string>()),
            Is.EqualTo(new[] { "A", "B" })
        );
    }

    // Apply is the only path that matches, and only for the reconciler an agent's edit uses: a document that the toolkit builds
    // or merges from a patch keeps the Ids it has.
    [Test]
    public void Only_a_reconciler_that_is_asked_matches_the_entries_of_a_full_document()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(2));
        element.Name.Value = "Intro";
        element.AddObject(new RectShape { Name = { Value = "Backdrop" } });
        using var session = new AgentToolkitTestSession(scene);

        JsonObject Rebuilt()
        {
            JsonObject desired = session.Documents.Read(scene);
            JsonObject card = desired["Elements"]![0]!.AsObject();
            card.Remove("Id");
            card["Objects"]![0]!.AsObject().Remove("Id");
            return desired;
        }

        new Reconciler(TestFonts.Manager).Apply(session, Rebuilt());
        Guid replaced = scene.Children[0].Id.Value;
        new Reconciler(TestFonts.Manager) { KeepsIdsByName = true }.ApplyFromCurrent(session, _ => (Rebuilt(), null));
        Guid mergedFromCurrent = scene.Children[0].Id.Value;
        ReconcileResult kept = new Reconciler(TestFonts.Manager) { KeepsIdsByName = true }.Apply(session, Rebuilt());

        Assert.Multiple(() =>
        {
            Assert.That(replaced, Is.Not.EqualTo(element.Id.Value), "Apply does not match unless asked.");
            Assert.That(mergedFromCurrent, Is.Not.EqualTo(replaced), "ApplyFromCurrent never matches.");
            Assert.That(scene.Children[0].Id.Value, Is.EqualTo(mergedFromCurrent));
            Assert.That(kept.Plan.KeptIds.Select(item => item.Name), Is.EqualTo(new[] { "Intro", "Backdrop" }));
        });
    }

    private static JsonObject Doc(params JsonObject[] elements) =>
        new() { ["Elements"] = new JsonArray([.. elements]) };

    private static JsonObject LayersDoc(params JsonObject[] layers) =>
        new() { ["Layers"] = new JsonArray([.. layers]) };

    // An entry as the document writes it; children go to Objects unless the name says otherwise.
    private static JsonObject Entry(
        string? type,
        string? name,
        Guid? id = null,
        JsonObject[]? children = null,
        string childrenName = "Objects"
    )
    {
        var entry = new JsonObject();
        if (type is not null)
        {
            entry["$type"] = type;
        }

        if (name is not null)
        {
            entry["Name"] = name;
        }

        if (id is { } value)
        {
            entry["Id"] = value.ToString();
        }

        if (children is not null)
        {
            entry[childrenName] = new JsonArray([.. children]);
        }

        return entry;
    }

    private static Guid[] IdsOf(JsonObject document) =>
        [.. document["Elements"]!.AsArray().Select(item => Guid.Parse(item!["Id"]!.GetValue<string>()))];

    private static Guid[] IdsOfLayers(JsonObject document) =>
        [.. document["Layers"]!.AsArray().Select(item => Guid.Parse(item!["Id"]!.GetValue<string>()))];
}
