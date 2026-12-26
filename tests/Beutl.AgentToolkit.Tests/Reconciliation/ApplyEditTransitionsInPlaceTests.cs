using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Editor.Operations;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Reconciliation;

// #5801: a full desired document that changes an Element's transition updates the transition the Element holds when the
// document means the same one (the same type and Id), as it updates a changed object of an Element. The transition stays the
// same object and keeps the values its entry leaves out; one of another type replaces it, and one the document omits is cleared.
public sealed class ApplyEditTransitionsInPlaceTests
{
    private sealed class Fixture
    {
        public required Scene Scene { get; init; }

        public required Element Element { get; init; }

        public required WipeTransition Enter { get; init; }

        public required DipToColorTransition Exit { get; init; }

        // What the element holds now, which a replacement would have changed.
        public WipeTransition CurrentEnter => (WipeTransition)Element.EnterTransition.Value!;

        public DipToColorTransition CurrentExit => (DipToColorTransition)Element.ExitTransition.Value!;
    }

    // An element with a transition on each side that has values of its own: a duration that is not the default, and a direction
    // and a color that are not the defaults.
    private static Fixture CreateFixture()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(4));
        element.AddObject(new RectShape());
        var enter = new WipeTransition
        {
            Duration = { Value = MediaTime.FromSeconds(2) },
            Direction = { Value = ClipTransitionDirection.RightToLeft },
        };
        var exit = new DipToColorTransition
        {
            Duration = { Value = MediaTime.FromSeconds(1.5) },
            Color = { Value = Colors.Red },
        };
        element.EnterTransition.Value = enter;
        element.ExitTransition.Value = exit;
        return new Fixture
        {
            Scene = scene,
            Element = element,
            Enter = enter,
            Exit = exit,
        };
    }

    // The document as an agent sends it back: the text of what it read.
    private static JsonObject ReadAsText(AgentToolkitTestSession session, Scene scene) =>
        (JsonObject)JsonNode.Parse(session.Documents.Read(scene).ToJsonString())!;

    private static JsonObject ElementEntry(JsonObject document) => document["Elements"]![0]!.AsObject();

    // What the newest undo entry changed, as owner and property.
    private static (CoreObject Owner, string Property)[] UpdatedProperties(AgentToolkitTestSession session)
    {
        return
        [
            .. session
                .History.PeekUndo()
                ?.Operations.OfType<IUpdatePropertyValueOperation>()
                .Select(update => (update.Object, update.PropertyPath.Split('.')[^1]))
                ?? [],
        ];
    }

    // The issue's steps as written: a CrossDissolveTransition of 2 s whose entry has the same $type and leaves Duration out, with
    // the transition's Id and without it (the sibling match of the Element gives it back), and the document read back after.
    [TestCase(true)]
    [TestCase(false)]
    public void The_issues_steps_keep_the_same_transition_and_its_duration(bool carryId)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(4));
        element.AddObject(new RectShape());
        var transition = new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(2) } };
        element.EnterTransition.Value = transition;
        using var session = new AgentToolkitTestSession(scene);
        JsonObject desired = ReadAsText(session, scene);
        JsonObject entry = ElementEntry(desired)[nameof(Element.EnterTransition)]!.AsObject();
        JsonNode? id = entry["Id"]?.DeepClone();
        entry.Remove(nameof(ClipTransition.Duration));
        if (!carryId)
        {
            entry.Remove("Id");
        }

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        JsonObject readBack = ElementEntry(ReadAsText(session, scene))[nameof(Element.EnterTransition)]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(element.EnterTransition.Value, Is.SameAs(transition));
            Assert.That(readBack[nameof(ClipTransition.Duration)]!.GetValue<string>(), Is.EqualTo("00:00:02"));
            Assert.That(JsonNode.DeepEquals(readBack["Id"], id), Is.True, "The transition kept its Id.");
            Assert.That(session.History.PeekUndo()?.Operations ?? [], Is.Empty);
        });
    }

    // The issue's steps: the entry has the same $type and leaves Duration out, with the transition's Id and without it, which the
    // sibling match of the Element gives back. It changes a value of its own, so there is something to apply.
    [TestCase("Enter", true)]
    [TestCase("Enter", false)]
    [TestCase("Exit", true)]
    [TestCase("Exit", false)]
    public void A_transition_is_the_same_object_and_keeps_the_values_its_entry_leaves_out(string side, bool carryId)
    {
        Fixture fixture = CreateFixture();
        bool enter = side == "Enter";
        ClipTransition transition = enter ? fixture.Enter : fixture.Exit;
        ClipTransition other = enter ? fixture.Exit : fixture.Enter;
        string member = enter ? nameof(Element.EnterTransition) : nameof(Element.ExitTransition);
        MediaTime duration = transition.Duration.Value;
        using var session = new AgentToolkitTestSession(fixture.Scene);
        JsonObject desired = ReadAsText(session, fixture.Scene);
        JsonObject entry = ElementEntry(desired)[member]!.AsObject();
        entry.Remove(nameof(ClipTransition.Duration));
        if (!carryId)
        {
            entry.Remove("Id");
        }

        if (enter)
        {
            entry[nameof(WipeTransition.Direction)] = (int)ClipTransitionDirection.TopToBottom;
        }
        else
        {
            entry[nameof(DipToColorTransition.Color)] = "Blue";
        }

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(
                enter ? fixture.Element.EnterTransition.Value : fixture.Element.ExitTransition.Value,
                Is.SameAs(transition)
            );
            Assert.That(
                enter ? fixture.Element.ExitTransition.Value : fixture.Element.EnterTransition.Value,
                Is.SameAs(other)
            );
            ClipTransition held = enter ? fixture.CurrentEnter : fixture.CurrentExit;
            Assert.That(held.Duration.Value, Is.EqualTo(duration), "Duration was left out.");
            Assert.That(held.TimeRange.Value, Is.EqualTo(fixture.Element.Range));
            if (enter)
            {
                Assert.That(fixture.CurrentEnter.Direction.Value, Is.EqualTo(ClipTransitionDirection.TopToBottom));
            }
            else
            {
                Assert.That(fixture.CurrentExit.Color.Value, Is.EqualTo(Colors.Blue));
            }

            // Only the value the entry changes is recorded, on the transition itself.
            Assert.That(
                UpdatedProperties(session),
                Is.EqualTo(
                    new (CoreObject, string)[]
                    {
                        (transition, enter ? nameof(WipeTransition.Direction) : nameof(DipToColorTransition.Color)),
                    }
                )
            );
            Assert.That(session.History.PeekUndo()!.Operations, Has.Count.EqualTo(1));
        });

        Assert.That(session.History.Undo(), Is.True);
        Assert.That(
            enter ? fixture.Element.EnterTransition.Value : fixture.Element.ExitTransition.Value,
            Is.SameAs(transition)
        );
        if (enter)
        {
            Assert.That(fixture.CurrentEnter.Direction.Value, Is.EqualTo(ClipTransitionDirection.RightToLeft));
        }
        else
        {
            Assert.That(fixture.CurrentExit.Color.Value, Is.EqualTo(Colors.Red));
        }

        Assert.That(session.History.Redo(), Is.True);
        Assert.That(
            enter ? fixture.Element.EnterTransition.Value : fixture.Element.ExitTransition.Value,
            Is.SameAs(transition)
        );
        Assert.That(
            enter
                ? fixture.CurrentEnter.Direction.Value == ClipTransitionDirection.TopToBottom
                : fixture.CurrentExit.Color.Value == Colors.Blue,
            Is.True
        );
    }

    // The issue's other outcome: nothing differs but the left out value, so nothing is applied and nothing is recorded.
    [Test]
    public void An_entry_that_only_leaves_a_value_out_changes_nothing()
    {
        Fixture fixture = CreateFixture();
        using var session = new AgentToolkitTestSession(fixture.Scene);
        JsonObject desired = ReadAsText(session, fixture.Scene);
        ElementEntry(desired)[nameof(Element.EnterTransition)]!.AsObject().Remove(nameof(ClipTransition.Duration));

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(fixture.Element.EnterTransition.Value, Is.SameAs(fixture.Enter));
            Assert.That(fixture.CurrentEnter.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(session.History.PeekUndo()?.Operations ?? [], Is.Empty);
        });
    }

    // The values an entry writes change on the same transition, and an edit of both sides records one operation each.
    [Test]
    public void A_value_the_entry_writes_changes_on_the_same_transition_and_both_sides_can_change()
    {
        Fixture fixture = CreateFixture();
        int edited = 0;
        fixture.Element.Edited += (_, _) => edited++;
        using var session = new AgentToolkitTestSession(fixture.Scene);
        JsonObject desired = ReadAsText(session, fixture.Scene);
        ElementEntry(desired)[nameof(Element.EnterTransition)]![nameof(ClipTransition.Duration)] = "00:00:01";
        ElementEntry(desired)[nameof(Element.ExitTransition)]![nameof(ClipTransition.Duration)] = "00:00:03";

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(fixture.Element.EnterTransition.Value, Is.SameAs(fixture.Enter));
            Assert.That(fixture.Element.ExitTransition.Value, Is.SameAs(fixture.Exit));
            Assert.That(fixture.CurrentEnter.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(fixture.CurrentExit.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(
                UpdatedProperties(session),
                Is.EquivalentTo(
                    new (CoreObject, string)[]
                    {
                        (fixture.Enter, nameof(ClipTransition.Duration)),
                        (fixture.Exit, nameof(ClipTransition.Duration)),
                    }
                )
            );
            Assert.That(session.History.PeekUndo()!.Operations, Has.Count.EqualTo(2));
            Assert.That(edited, Is.GreaterThan(0), "The element raised no Edited, so a preview would not refresh.");
        });

        Assert.That(session.History.Undo(), Is.True);
        Assert.That(fixture.CurrentEnter.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        Assert.That(fixture.CurrentExit.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(1.5)));
        Assert.That(session.History.Redo(), Is.True);
        Assert.That(fixture.CurrentEnter.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        Assert.That(fixture.CurrentExit.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
    }

    // A merge patch writes every value into the document, so it keeps working: it changes what it names, on the same transition.
    [Test]
    public void A_merge_patch_changes_the_transition_it_names_and_nothing_else()
    {
        Fixture fixture = CreateFixture();
        using var session = new AgentToolkitTestSession(fixture.Scene);

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(
                patch: new JsonObject
                {
                    ["Elements"] = new JsonArray(
                        new JsonObject
                        {
                            ["Id"] = fixture.Element.Id.Value.ToString(),
                            [nameof(Element.ExitTransition)] = new JsonObject
                            {
                                [nameof(ClipTransition.Duration)] = "00:00:01",
                            },
                        }
                    ),
                },
                schemaVersion: SchemaVersion.Current
            );

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(fixture.Element.ExitTransition.Value, Is.SameAs(fixture.Exit));
            Assert.That(fixture.Element.EnterTransition.Value, Is.SameAs(fixture.Enter));
            Assert.That(fixture.CurrentExit.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(fixture.CurrentExit.Color.Value, Is.EqualTo(Colors.Red));
            Assert.That(
                UpdatedProperties(session),
                Is.EqualTo(new (CoreObject, string)[] { (fixture.Exit, nameof(ClipTransition.Duration)) })
            );
            Assert.That(session.History.PeekUndo()!.Operations, Has.Count.EqualTo(1));
        });
    }

    // A transition of another type is not the one the Element holds, so it replaces it.
    [TestCase("Enter")]
    [TestCase("Exit")]
    public void A_transition_of_another_type_replaces_the_old_one(string side)
    {
        Fixture fixture = CreateFixture();
        bool enter = side == "Enter";
        string member = enter ? nameof(Element.EnterTransition) : nameof(Element.ExitTransition);
        ClipTransition old = enter ? fixture.Enter : fixture.Exit;
        ClipTransition other = enter ? fixture.Exit : fixture.Enter;
        using var session = new AgentToolkitTestSession(fixture.Scene);
        JsonObject desired = ReadAsText(session, fixture.Scene);
        ElementEntry(desired)[member] = new JsonObject
        {
            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(CrossDissolveTransition)),
            [nameof(ClipTransition.Duration)] = "00:00:01",
        };

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        ClipTransition? applied = enter ? fixture.Element.EnterTransition.Value : fixture.Element.ExitTransition.Value;
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(applied, Is.TypeOf<CrossDissolveTransition>());
            Assert.That(applied, Is.Not.SameAs(old));
            Assert.That(applied!.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(
                enter ? fixture.Element.ExitTransition.Value : fixture.Element.EnterTransition.Value,
                Is.SameAs(other)
            );
            Assert.That(session.History.PeekUndo()!.Operations, Has.Count.EqualTo(1));
        });

        Assert.That(session.History.Undo(), Is.True);
        Assert.That(
            enter ? fixture.Element.EnterTransition.Value : fixture.Element.ExitTransition.Value,
            Is.SameAs(old)
        );
        Assert.That(session.History.Redo(), Is.True);
        Assert.That(
            enter ? fixture.Element.EnterTransition.Value : fixture.Element.ExitTransition.Value,
            Is.SameAs(applied)
        );
    }

    // A transition the document leaves out is cleared, and undo puts the same transition back.
    [TestCase("Enter")]
    [TestCase("Exit")]
    public void A_transition_the_document_omits_is_cleared(string side)
    {
        Fixture fixture = CreateFixture();
        bool enter = side == "Enter";
        string member = enter ? nameof(Element.EnterTransition) : nameof(Element.ExitTransition);
        ClipTransition old = enter ? fixture.Enter : fixture.Exit;
        ClipTransition other = enter ? fixture.Exit : fixture.Enter;
        using var session = new AgentToolkitTestSession(fixture.Scene);
        JsonObject desired = ReadAsText(session, fixture.Scene);
        ElementEntry(desired).Remove(member);

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(enter ? fixture.Element.EnterTransition.Value : fixture.Element.ExitTransition.Value, Is.Null);
            Assert.That(
                enter ? fixture.Element.ExitTransition.Value : fixture.Element.EnterTransition.Value,
                Is.SameAs(other)
            );
            Assert.That(session.History.PeekUndo()!.Operations, Has.Count.EqualTo(1));
        });

        Assert.That(session.History.Undo(), Is.True);
        Assert.That(
            enter ? fixture.Element.EnterTransition.Value : fixture.Element.ExitTransition.Value,
            Is.SameAs(old)
        );
        Assert.That(session.History.Redo(), Is.True);
        Assert.That(enter ? fixture.Element.EnterTransition.Value : fixture.Element.ExitTransition.Value, Is.Null);
    }

    // A document that holds both transitions as they are records nothing and keeps both.
    [Test]
    public void Unchanged_transitions_are_kept()
    {
        Fixture fixture = CreateFixture();
        using var session = new AgentToolkitTestSession(fixture.Scene);

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(desired: ReadAsText(session, fixture.Scene), schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(fixture.Element.EnterTransition.Value, Is.SameAs(fixture.Enter));
            Assert.That(fixture.Element.ExitTransition.Value, Is.SameAs(fixture.Exit));
            Assert.That(session.History.PeekUndo()?.Operations ?? [], Is.Empty);
        });
    }

    // An edit that moves the element and changes its transition in one document: the transition is updated in place and still
    // lies over the element's new range.
    [Test]
    public void A_transition_changed_with_its_element_follows_the_new_range()
    {
        Fixture fixture = CreateFixture();
        using var session = new AgentToolkitTestSession(fixture.Scene);
        JsonObject desired = ReadAsText(session, fixture.Scene);
        ElementEntry(desired)[nameof(Element.Start)] = "00:00:01";
        ElementEntry(desired)[nameof(Element.EnterTransition)]![nameof(ClipTransition.Duration)] = "00:00:01";

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(fixture.Element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(fixture.Element.EnterTransition.Value, Is.SameAs(fixture.Enter));
            Assert.That(fixture.CurrentEnter.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(fixture.CurrentEnter.TimeRange.Value, Is.EqualTo(fixture.Element.Range));
            Assert.That(fixture.CurrentExit.TimeRange.Value, Is.EqualTo(fixture.Element.Range));
        });
    }
}
