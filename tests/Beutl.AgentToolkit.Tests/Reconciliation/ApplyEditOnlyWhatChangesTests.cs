using System.Collections.Immutable;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Editor;
using Beutl.Editor.Operations;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Shapes;
using Beutl.IO;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Tests.Reconciliation;

// #5829: a merge patch that changes one property of one Element reaches the applier as a whole document. The groups, the
// expressions and the values of an extension's types that the document holds as they already are must stay as they
// are, so the undo entry holds the edit and nothing else, and no file of an Element that nobody edited is saved.
public sealed class ApplyEditOnlyWhatChangesTests
{
    // Like the character file of an extension (PsdTachie's TachieFileSource): a class that has no value equality and is
    // saved as a text, so reading the text again gives a new object that equals the old one.
    [JsonConverter(typeof(FileSourceJsonConverter))]
    public sealed class CharacterFile : IFileSource, INotifyEdited
    {
        private Uri? _uri;

        public CharacterFile() { }

        public CharacterFile(Uri uri) => ReadFrom(uri);

        public Uri Uri => _uri ?? throw new InvalidOperationException("No character file has been selected.");

        public event EventHandler? Edited;

        public void ReadFrom(Uri uri)
        {
            _uri = uri;
            Edited?.Invoke(this, EventArgs.Empty);
        }
    }

    // Like the lip-sync expressions of an extension (Voice's): a class of its own that is saved with its members and a
    // $type, over the expression it replaced.
    public sealed class LinkedOffsetExpression : IExpression<MediaTime>
    {
        public Guid GroupId { get; init; }

        public JsonNode? PreviousExpression { get; init; }

        [JsonIgnore]
        public string ExpressionString => "linked offset";

        public bool Validate(out string? error)
        {
            error = null;
            return true;
        }

        public MediaTime Evaluate(ExpressionContext context) => MediaTime.Zero;
    }

    // Like PsdTachie's drawable: a character file that is a value, and an offset that an extension's expression fills.
    [SuppressResourceClassGeneration]
    public sealed class CharacterHolder : EngineObject
    {
        public CharacterHolder() => ScanProperties<CharacterHolder>();

        public IExpressionProperty<CharacterFile?> Source { get; } = Property.CreateExpression<CharacterFile?>();

        public IExpressionProperty<MediaTime> LipSyncOffset { get; } = Property.CreateExpression(MediaTime.Zero);
    }

    // A scene of the kinds the issue names: two groups, an element whose properties have expressions, and an element that
    // holds a value of an extension's type with an extension's expression on another property.
    private sealed class Fixture
    {
        public required Scene Scene { get; init; }

        public required Element[] Plain { get; init; }

        public required RectShape[] Rects { get; init; }

        public required Element Character { get; init; }

        public required CharacterHolder Holder { get; init; }

        public required Element Unrelated { get; init; }

        public required ImmutableHashSet<Guid>[] Groups { get; init; }

        public required CharacterFile File { get; init; }

        public IEnumerable<Element> Elements => Scene.Children;
    }

    private static Fixture CreateFixture(Scene? existing = null)
    {
        Scene scene = existing ?? TestWorkspace.CreateScene();
        string directory = Path.GetDirectoryName(scene.Uri!.LocalPath)!;

        var plain = new Element[4];
        var rects = new RectShape[4];
        for (int i = 0; i < plain.Length; i++)
        {
            plain[i] = TestWorkspace.AddElement(
                scene,
                MediaTime.FromSeconds(i * 2),
                MediaTime.FromSeconds(1),
                $"plain{i}.belm"
            );
            plain[i].Name.Value = $"plain{i}";
            plain[i].ZIndex.Value = i;
            rects[i] = new RectShape { Name = { Value = $"rect{i}" } };
            plain[i].AddObject(rects[i]);
        }

        // Expressions of the kinds Beutl has: a reference to another object's property, and a script.
        rects[0].Width.Expression = Expression.CreateReference<float>(rects[1].Id.Value, nameof(RectShape.Width));
        rects[0].Opacity.Expression = Expression.Create<float>("50");

        Element character = TestWorkspace.AddElement(
            scene,
            MediaTime.FromSeconds(8),
            MediaTime.FromSeconds(1),
            "character.belm"
        );
        character.Name.Value = "character";
        character.ZIndex.Value = 4;
        var holder = new CharacterHolder { Name = { Value = "holder" } };
        var file = new CharacterFile(new Uri(Path.Combine(directory, "character.psd")));
        holder.Source.Value = file;
        holder.LipSyncOffset.Expression = new LinkedOffsetExpression
        {
            GroupId = Guid.NewGuid(),
            PreviousExpression = JsonValue.Create("1 + 1"),
        };
        character.AddObject(holder);

        Element unrelated = TestWorkspace.AddElement(
            scene,
            MediaTime.FromSeconds(10),
            MediaTime.FromSeconds(1),
            "unrelated.belm"
        );
        unrelated.Name.Value = "unrelated";
        unrelated.ZIndex.Value = 5;
        unrelated.AddObject(new RectShape { Name = { Value = "unrelated rect" } });

        ImmutableHashSet<Guid>[] groups =
        [
            ImmutableHashSet.Create(plain[0].Id.Value, plain[1].Id.Value),
            ImmutableHashSet.Create(plain[2].Id.Value, plain[3].Id.Value),
        ];
        foreach (ImmutableHashSet<Guid> group in groups)
        {
            scene.Groups.Add(group);
        }

        return new Fixture
        {
            Scene = scene,
            Plain = plain,
            Rects = rects,
            Character = character,
            Holder = holder,
            Unrelated = unrelated,
            Groups = groups,
            File = file,
        };
    }

    private static JsonObject AccentColorPatch(Element element, Color color) =>
        new()
        {
            ["Elements"] = new JsonArray(
                new JsonObject
                {
                    [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                    [nameof(Element.AccentColor)] = CoreSerializer.SerializeToJsonNode(color),
                }
            ),
        };

    // A patch of one object of an element.
    private static JsonObject ObjectPatch(Element element, EngineObject target, JsonObject properties)
    {
        properties[nameof(CoreObject.Id)] = target.Id.Value.ToString();
        return new JsonObject
        {
            ["Elements"] = new JsonArray(
                new JsonObject
                {
                    [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                    [nameof(Element.Objects)] = new JsonArray(properties),
                }
            ),
        };
    }

    // A reference expression as an agent sends it: parsed from text, as the ids of a document are.
    private static JsonNode ReferenceNode(RectShape target, string propertyPath) =>
        JsonNode.Parse($$"""{"ObjectId":"{{target.Id.Value}}","PropertyPath":"{{propertyPath}}"}""")!;

    private static JsonObject GroupsPatch(params string[] groups) =>
        new() { ["Groups"] = new JsonArray([.. groups.Select(group => (JsonNode?)JsonValue.Create(group))]) };

    private static string GroupText(params Element[] elements) =>
        string.Join(':', elements.Select(element => element.Id.Value));

    // The object of the document with the Id, wherever it is in it.
    private static JsonObject FindById(JsonNode? node, Guid id)
    {
        return Find(node, id) ?? throw new InvalidOperationException($"{id} is not in the document.");

        static JsonObject? Find(JsonNode? node, Guid id)
        {
            switch (node)
            {
                case JsonObject obj:
                    if (obj[nameof(CoreObject.Id)]?.GetValue<string>() == id.ToString())
                    {
                        return obj;
                    }

                    return obj.Select(pair => Find(pair.Value, id)).FirstOrDefault(found => found is not null);
                case JsonArray array:
                    return array.Select(item => Find(item, id)).FirstOrDefault(found => found is not null);
                default:
                    return null;
            }
        }
    }

    // What read_history reports for the newest undo entry.
    private static async Task<HistoryEntrySummary> ReadLastEntry(AgentToolkitTestSession session)
    {
        var history = new HistoryTools(session.CreateManager());
        ToolResult<HistoryStateResponse> state = await history.ReadHistory(limit: 1, includeChanges: true);
        Assert.That(state.IsSuccess, Is.True, state.Error?.Message);
        return state.Value!.Entries!.Single();
    }

    // The operations of the newest undo entry by kind and path.
    private static string[] DescribeOperations(HistoryTransaction? transaction)
    {
        return
        [
            .. transaction?.Operations.Select(operation =>
            {
                string kind = operation.GetType().Name.Split('`')[0].Replace("Operation", string.Empty);
                return operation is IPropertyPathProvider provider ? $"{kind} {provider.PropertyPath}" : kind;
            })
                ?? [],
        ];
    }

    // What is recorded by the edit, as the instances before it, so a test can tell a new, equal object from the old one.
    private sealed class Held(Fixture fixture)
    {
        private readonly ImmutableHashSet<Guid>[] _groups = [.. fixture.Scene.Groups];
        private readonly IExpression<float>? _width = fixture.Rects[0].Width.Expression;
        private readonly IExpression<float>? _opacity = fixture.Rects[0].Opacity.Expression;
        private readonly IExpression<MediaTime>? _offset = fixture.Holder.LipSyncOffset.Expression;
        private readonly CharacterFile? _source = fixture.Holder.Source.Value;

        public int GroupChanges { get; private set; }

        public int ExpressionChanges { get; private set; }

        public int ValueChanges { get; private set; }

        public void Watch()
        {
            fixture.Scene.Groups.CollectionChanged += (_, _) => GroupChanges++;
            fixture.Rects[0].Width.ExpressionChanged += _ => ExpressionChanges++;
            fixture.Rects[0].Opacity.ExpressionChanged += _ => ExpressionChanges++;
            fixture.Holder.LipSyncOffset.ExpressionChanged += _ => ExpressionChanges++;
            fixture.Holder.Source.ValueChanged += (_, _) => ValueChanges++;
        }

        public void AssertGroupsKept()
        {
            Assert.That(fixture.Scene.Groups, Has.Count.EqualTo(_groups.Length));
            for (int i = 0; i < _groups.Length; i++)
            {
                Assert.That(fixture.Scene.Groups[i], Is.SameAs(_groups[i]), $"Group {i} was replaced.");
            }
        }

        public void AssertExpressionsKept()
        {
            Assert.That(fixture.Rects[0].Width.Expression, Is.SameAs(_width), "Width.Expression was replaced.");
            Assert.That(fixture.Rects[0].Opacity.Expression, Is.SameAs(_opacity), "Opacity.Expression was replaced.");
            Assert.That(
                fixture.Holder.LipSyncOffset.Expression,
                Is.SameAs(_offset),
                "LipSyncOffset.Expression was replaced."
            );
        }

        public void AssertValueKept()
        {
            Assert.That(fixture.Holder.Source.Value, Is.SameAs(_source), "Source was replaced.");
        }
    }

    // The issue's edit: one property of one element that has nothing to do with the groups, the expressions or the character.
    [TestCase(false)]
    [TestCase(true)]
    public async Task An_edit_of_one_property_records_that_property_alone(bool fullDocument)
    {
        Fixture fixture = CreateFixture();
        var held = new Held(fixture);
        held.Watch();
        using var session = new AgentToolkitTestSession(fixture.Scene);
        Color original = fixture.Unrelated.AccentColor.Value;

        ToolResult<ApplyEditResponse> result;
        if (fullDocument)
        {
            // As an agent sends it: the text of the document it read, with the one value changed.
            var desired = (JsonObject)JsonNode.Parse(session.Documents.Read(fixture.Scene).ToJsonString())!;
            FindById(desired, fixture.Unrelated.Id.Value)[nameof(Element.AccentColor)] = "Coral";
            result = session.CreateEditTools().ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);
        }
        else
        {
            result = session
                .CreateEditTools()
                .ApplyEdit(
                    patch: AccentColorPatch(fixture.Unrelated, Colors.Coral),
                    schemaVersion: SchemaVersion.Current
                );
        }

        HistoryEntrySummary entry = await ReadLastEntry(session);
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(entry.OperationCount, Is.EqualTo(1));
            Assert.That(entry.Changes, Has.Count.EqualTo(1));
            Assert.That(entry.Changes![0].Property, Is.EqualTo(nameof(Element.AccentColor)));
            Assert.That(entry.Changes[0].TargetId, Is.EqualTo(fixture.Unrelated.Id.Value.ToString()));
            Assert.That(
                DescribeOperations(session.History.PeekUndo()),
                Is.EqualTo(new[] { "UpdatePropertyValue Children.AccentColor" })
            );
            Assert.That(fixture.Unrelated.AccentColor.Value, Is.EqualTo(Colors.Coral));
            Assert.That(held.GroupChanges, Is.Zero, "Scene.Groups changed.");
            Assert.That(held.ExpressionChanges, Is.Zero, "An expression was set.");
            Assert.That(held.ValueChanges, Is.Zero, "Source was set.");
            held.AssertGroupsKept();
            held.AssertExpressionsKept();
            held.AssertValueKept();
        });

        // Undo and redo move that one property, and the rest stays as it was.
        Assert.That(session.History.Undo(), Is.True);
        Assert.That(fixture.Unrelated.AccentColor.Value, Is.EqualTo(original));
        Assert.That(session.History.Redo(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Unrelated.AccentColor.Value, Is.EqualTo(Colors.Coral));
            Assert.That(held.GroupChanges, Is.Zero);
            Assert.That(held.ExpressionChanges, Is.Zero);
            Assert.That(held.ValueChanges, Is.Zero);
            held.AssertGroupsKept();
            held.AssertExpressionsKept();
            held.AssertValueKept();
        });
    }

    [Test]
    public void A_document_that_holds_everything_as_it_is_records_nothing()
    {
        Fixture fixture = CreateFixture();
        var held = new Held(fixture);
        held.Watch();
        using var session = new AgentToolkitTestSession(fixture.Scene);

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(
                desired: (JsonObject)JsonNode.Parse(session.Documents.Read(fixture.Scene).ToJsonString())!,
                schemaVersion: SchemaVersion.Current
            );

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(result.Value?.ChangeCount, Is.Zero);
            Assert.That(DescribeOperations(session.History.PeekUndo()), Is.Empty);
            Assert.That(held.GroupChanges, Is.Zero);
            Assert.That(held.ExpressionChanges, Is.Zero);
            Assert.That(held.ValueChanges, Is.Zero);
            held.AssertGroupsKept();
            held.AssertExpressionsKept();
            held.AssertValueKept();
        });
    }

    // One test for each of the three, so a fix of one that is taken back fails its own test.
    [Test]
    public void An_unchanged_group_is_not_applied_again()
    {
        Fixture fixture = CreateFixture();
        var held = new Held(fixture);
        held.Watch();
        using var session = new AgentToolkitTestSession(fixture.Scene);

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(patch: AccentColorPatch(fixture.Unrelated, Colors.Coral), schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(held.GroupChanges, Is.Zero, "Scene.Groups changed.");
            Assert.That(
                DescribeOperations(session.History.PeekUndo()).Where(operation => operation.EndsWith(" Groups")),
                Is.Empty
            );
            held.AssertGroupsKept();
        });
    }

    [Test]
    public void An_unchanged_expression_is_not_applied_again()
    {
        Fixture fixture = CreateFixture();
        var held = new Held(fixture);
        held.Watch();
        using var session = new AgentToolkitTestSession(fixture.Scene);

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(patch: AccentColorPatch(fixture.Unrelated, Colors.Coral), schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(held.ExpressionChanges, Is.Zero, "An expression was set.");
            Assert.That(
                DescribeOperations(session.History.PeekUndo()).Where(operation => operation.EndsWith(".Expression")),
                Is.Empty
            );
            held.AssertExpressionsKept();
        });
    }

    [Test]
    public void An_unchanged_value_of_an_extensions_type_is_not_applied_again()
    {
        Fixture fixture = CreateFixture();
        var held = new Held(fixture);
        held.Watch();
        using var session = new AgentToolkitTestSession(fixture.Scene);

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(patch: AccentColorPatch(fixture.Unrelated, Colors.Coral), schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(held.ValueChanges, Is.Zero, "Source was set.");
            Assert.That(
                DescribeOperations(session.History.PeekUndo()).Where(operation => operation.EndsWith(".Source")),
                Is.Empty
            );
            held.AssertValueKept();
        });
    }

    // Each way to change the groups records that change and no other, and undo and redo move it back and forth.
    [TestCase("add", new[] { "InsertCollectionRange Groups" })]
    [TestCase("remove", new[] { "RemoveCollectionRange Groups" })]
    [TestCase("replace", new[] { "RemoveCollectionRange Groups", "InsertCollectionRange Groups" })]
    [TestCase("reorder", new[] { "MoveCollectionRange Groups" })]
    [TestCase("clear", new[] { "RemoveCollectionRange Groups" })]
    public void A_changed_group_is_the_only_change_recorded(string edit, string[] expectedOperations)
    {
        Fixture fixture = CreateFixture();
        ImmutableHashSet<Guid>[] before = [.. fixture.Scene.Groups];
        using var session = new AgentToolkitTestSession(fixture.Scene);
        // The texts of the groups as the document writes them.
        string[] written =
        [
            .. session.Documents.Read(fixture.Scene)["Groups"]!.AsArray().Select(node => node!.GetValue<string>()),
        ];
        ImmutableHashSet<Guid> added = ImmutableHashSet.Create(fixture.Unrelated.Id.Value, fixture.Character.Id.Value);
        ImmutableHashSet<Guid> replaced = before[1].Add(fixture.Unrelated.Id.Value);
        (JsonObject Patch, ImmutableHashSet<Guid>[] Expected) change = edit switch
        {
            "add" => (GroupsPatch(written[0], written[1], string.Join(':', added)), [before[0], before[1], added]),
            "remove" => (GroupsPatch(written[1]), [before[1]]),
            "replace" => (GroupsPatch(written[0], string.Join(':', replaced)), [before[0], replaced]),
            "reorder" => (GroupsPatch(written[1], written[0]), [before[1], before[0]]),
            _ => (new JsonObject { ["Groups"] = null }, []),
        };
        ImmutableHashSet<Guid>[] expected = change.Expected;

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(patch: change.Patch, schemaVersion: SchemaVersion.Current);

        ImmutableHashSet<Guid>[] applied = [.. fixture.Scene.Groups];
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(DescribeOperations(session.History.PeekUndo()), Is.EqualTo(expectedOperations));
            Assert.That(applied, Has.Length.EqualTo(expected.Length));
            for (int i = 0; i < expected.Length && i < applied.Length; i++)
            {
                // A group the document still holds is the same object, in the document's place.
                Assert.That(
                    applied[i],
                    before.Any(group => ReferenceEquals(group, expected[i]))
                        ? Is.SameAs(expected[i])
                        : Is.EquivalentTo(expected[i]),
                    $"Group {i}."
                );
            }
        });

        Assert.That(session.History.Undo(), Is.True);
        Assert.That(fixture.Scene.Groups, Has.Count.EqualTo(before.Length));
        for (int i = 0; i < before.Length; i++)
        {
            Assert.That(fixture.Scene.Groups[i], Is.SameAs(before[i]), $"Group {i} after undo.");
        }

        Assert.That(session.History.Redo(), Is.True);
        Assert.That(fixture.Scene.Groups, Has.Count.EqualTo(applied.Length));
        for (int i = 0; i < applied.Length; i++)
        {
            Assert.That(fixture.Scene.Groups[i], Is.SameAs(applied[i]), $"Group {i} after redo.");
        }
    }

    // A group the document names with an element that is not in the scene, or with one element, is no group, as before.
    [Test]
    public void A_group_that_holds_fewer_than_two_elements_of_the_scene_is_not_added()
    {
        Fixture fixture = CreateFixture();
        using var session = new AgentToolkitTestSession(fixture.Scene);
        string[] written =
        [
            .. session.Documents.Read(fixture.Scene)["Groups"]!.AsArray().Select(node => node!.GetValue<string>()),
        ];

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(
                patch: GroupsPatch(
                    written[0],
                    written[1],
                    $"{fixture.Unrelated.Id.Value}:{Guid.NewGuid()}",
                    fixture.Character.Id.Value.ToString()
                ),
                schemaVersion: SchemaVersion.Current
            );

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(
                fixture.Scene.Groups,
                Is.EqualTo(fixture.Groups).Using<ImmutableHashSet<Guid>>(ReferenceEquals)
            );
            Assert.That(DescribeOperations(session.History.PeekUndo()), Is.Empty);
        });
    }

    // Each way to change an expression records that change and no other, and undo and redo move it back and forth.
    [TestCase("reference")]
    [TestCase("text")]
    [TestCase("extension")]
    [TestCase("remove")]
    [TestCase("add")]
    public void A_changed_expression_is_the_only_change_recorded(string edit)
    {
        Fixture fixture = CreateFixture();
        using var session = new AgentToolkitTestSession(fixture.Scene);
        JsonObject document = session.Documents.Read(fixture.Scene);
        var slots = new Dictionary<string, Func<object?>>
        {
            ["Width"] = () => fixture.Rects[0].Width.Expression,
            ["Opacity"] = () => fixture.Rects[0].Opacity.Expression,
            ["Height"] = () => fixture.Rects[0].Height.Expression,
            ["LipSyncOffset"] = () => fixture.Holder.LipSyncOffset.Expression,
        };
        var original = slots.ToDictionary(slot => slot.Key, slot => slot.Value());

        (string Property, Element Element, EngineObject Target, JsonNode? Node) change = edit switch
        {
            "reference" => (
                "Width",
                fixture.Plain[0],
                fixture.Rects[0],
                ReferenceNode(fixture.Rects[2], nameof(RectShape.Width))
            ),
            "text" => ("Opacity", fixture.Plain[0], fixture.Rects[0], JsonValue.Create("75")),
            "extension" => (
                "LipSyncOffset",
                fixture.Character,
                fixture.Holder,
                ChangedLinkedExpression(document, fixture)
            ),
            "remove" => ("Width", fixture.Plain[0], fixture.Rects[0], null),
            _ => (
                "Height",
                fixture.Plain[0],
                fixture.Rects[0],
                ReferenceNode(fixture.Rects[3], nameof(RectShape.Height))
            ),
        };
        string property = change.Property;

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(
                patch: ObjectPatch(
                    change.Element,
                    change.Target,
                    new JsonObject { ["Expressions"] = new JsonObject { [property] = change.Node } }
                ),
                schemaVersion: SchemaVersion.Current
            );

        object? applied = slots[property]();
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(
                DescribeOperations(session.History.PeekUndo()),
                Is.EqualTo(new[] { $"UpdatePropertyValue Children.Objects.{property}.Expression" })
            );
            Assert.That(applied, edit == "remove" ? Is.Null : Is.Not.Null.And.Not.SameAs(original[property]));
            foreach ((string name, object? expression) in original.Where(pair => pair.Key != property))
            {
                Assert.That(slots[name](), Is.SameAs(expression), $"{name}.Expression was replaced.");
            }
        });

        Assert.That(session.History.Undo(), Is.True);
        Assert.That(slots[property](), Is.SameAs(original[property]));
        Assert.That(session.History.Redo(), Is.True);
        Assert.That(slots[property](), Is.SameAs(applied));
    }

    // The expression the document writes for the extension's, with another group.
    private static JsonNode ChangedLinkedExpression(JsonObject document, Fixture fixture)
    {
        var node = (JsonObject)
            FindById(document, fixture.Holder.Id.Value)["Expressions"]!["LipSyncOffset"]!.DeepClone();
        node["GroupId"] = Guid.NewGuid().ToString();
        return node;
    }

    [TestCase(false)]
    [TestCase(true)]
    public void A_changed_value_of_an_extensions_type_is_the_only_change_recorded(bool remove)
    {
        Fixture fixture = CreateFixture();
        var held = new Held(fixture);
        held.Watch();
        using var session = new AgentToolkitTestSession(fixture.Scene);

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(
                patch: ObjectPatch(
                    fixture.Character,
                    fixture.Holder,
                    new JsonObject { [nameof(CharacterHolder.Source)] = remove ? null : "other.psd" }
                ),
                schemaVersion: SchemaVersion.Current
            );

        CharacterFile? applied = fixture.Holder.Source.Value;
        string expectedPath = Path.Combine(Path.GetDirectoryName(fixture.Character.Uri!.LocalPath)!, "other.psd");
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(
                DescribeOperations(session.History.PeekUndo()),
                Is.EqualTo(new[] { "UpdatePropertyValue Children.Objects.Source" })
            );
            if (remove)
            {
                Assert.That(applied, Is.Null);
            }
            else
            {
                Assert.That(applied, Is.Not.SameAs(fixture.File));
                Assert.That(applied!.Uri.LocalPath, Is.EqualTo(expectedPath));
            }

            Assert.That(held.ValueChanges, Is.EqualTo(1));
            Assert.That(held.ExpressionChanges, Is.Zero);
            held.AssertExpressionsKept();
            held.AssertGroupsKept();
        });

        Assert.That(session.History.Undo(), Is.True);
        Assert.That(fixture.Holder.Source.Value, Is.SameAs(fixture.File));
        Assert.That(session.History.Redo(), Is.True);
        Assert.That(fixture.Holder.Source.Value, Is.SameAs(applied));
    }

    // A document that changes several of the three at once records each of them once, and nothing else.
    [Test]
    public void Several_changes_are_recorded_once_each()
    {
        Fixture fixture = CreateFixture();
        using var session = new AgentToolkitTestSession(fixture.Scene);
        string[] written =
        [
            .. session.Documents.Read(fixture.Scene)["Groups"]!.AsArray().Select(node => node!.GetValue<string>()),
        ];
        JsonObject groups = GroupsPatch(written[0], written[1], GroupText(fixture.Unrelated, fixture.Character));
        JsonObject widthPatch = ObjectPatch(
            fixture.Plain[0],
            fixture.Rects[0],
            new JsonObject
            {
                ["Expressions"] = new JsonObject
                {
                    [nameof(RectShape.Width)] = ReferenceNode(fixture.Rects[2], nameof(RectShape.Width)),
                },
            }
        );
        JsonObject sourcePatch = ObjectPatch(
            fixture.Character,
            fixture.Holder,
            new JsonObject { [nameof(CharacterHolder.Source)] = "other.psd" }
        );
        JsonObject colorPatch = AccentColorPatch(fixture.Unrelated, Colors.Coral);
        var patch = new JsonObject
        {
            ["Groups"] = groups["Groups"]!.DeepClone(),
            ["Elements"] = new JsonArray(
                widthPatch["Elements"]![0]!.DeepClone(),
                sourcePatch["Elements"]![0]!.DeepClone(),
                colorPatch["Elements"]![0]!.DeepClone()
            ),
        };

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(
                DescribeOperations(session.History.PeekUndo()),
                Is.EquivalentTo(
                    new[]
                    {
                        "UpdatePropertyValue Children.Objects.Width.Expression",
                        "UpdatePropertyValue Children.Objects.Source",
                        "UpdatePropertyValue Children.AccentColor",
                        "InsertCollectionRange Groups",
                    }
                )
            );
            Assert.That(fixture.Scene.Groups, Has.Count.EqualTo(3));
            Assert.That(fixture.Scene.Groups[0], Is.SameAs(fixture.Groups[0]));
            Assert.That(fixture.Scene.Groups[1], Is.SameAs(fixture.Groups[1]));
        });
    }

    // An autosave writes the file of each object that a recorded operation touched, with the files above it.
    [Test]
    public void The_files_an_autosave_of_the_edit_writes_are_the_edited_elements_and_the_scene()
    {
        Fixture fixture = CreateFixture();
        using var session = new AgentToolkitTestSession(fixture.Scene);

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(patch: AccentColorPatch(fixture.Unrelated, Colors.Coral), schemaVersion: SchemaVersion.Current);

        IReadOnlyList<string> files = AutoSaveService.FilesToWrite(session.History.PeekUndo()!.Operations);
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(
                files,
                Is.EquivalentTo(new[] { fixture.Unrelated.Uri!.LocalPath, fixture.Scene.Uri!.LocalPath })
            );
        });
    }

    // The editor's save writes the elements that the recorded operations touched since the last one.
    [Test]
    public void The_elements_a_save_of_the_editor_writes_are_the_edited_ones()
    {
        Fixture fixture = CreateFixture();
        using var session = new AgentToolkitTestSession(fixture.Scene);
        var unsaved = new EditedElements(fixture.Scene);
        unsaved.Clear();

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(patch: AccentColorPatch(fixture.Unrelated, Colors.Coral), schemaVersion: SchemaVersion.Current);
        foreach (ChangeOperation operation in session.History.PeekUndo()!.Operations)
        {
            unsaved.Add(operation);
        }

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(unsaved.All, Is.False);
            Assert.That(fixture.Elements.Where(unsaved.Contains), Is.EquivalentTo(new[] { fixture.Unrelated }));
        });
    }

    // The issue as it showed: the files of the characters were written by an older Beutl, and the autosave of an edit
    // elsewhere brought them up to the current format.
    [Test]
    public void The_autosave_of_the_edit_leaves_the_files_of_the_elements_nobody_edited_as_they_are()
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(
                Path.Combine(root, "demo.bep"),
                640,
                360,
                new Rational(30),
                TimeSpan.FromSeconds(20)
            )
        );
        Fixture fixture = CreateFixture(session.Scene);
        session.Save(skipConflictCheck: true);

        // An older format: a member of the current one is not there, and the version that is needed is lower.
        var olderFiles = new Dictionary<string, byte[]>();
        foreach (Element element in fixture.Elements.Where(element => element != fixture.Unrelated))
        {
            string path = element.Uri!.LocalPath;
            JsonObject json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            json.Remove("IsVisibleInOutput");
            json["minAppVersion"] = "2.0.0-preview.1";
            File.WriteAllText(path, json.ToJsonString());
            olderFiles[path] = File.ReadAllBytes(path);
        }

        var manager = new AgentSessionManager();
        manager.UseSource(source);
        ToolResult<ApplyEditResponse> result = new EditTools(manager).ApplyEdit(
            patch: AccentColorPatch(fixture.Unrelated, Colors.Coral),
            schemaVersion: SchemaVersion.Current
        );
        using var autoSave = new AutoSaveService();
        autoSave.AutoSave(session.History.PeekUndo()!.Operations);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            foreach ((string path, byte[] bytes) in olderFiles)
            {
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes), $"{Path.GetFileName(path)} was written.");
            }

            Assert.That(
                JsonNode.Parse(File.ReadAllText(fixture.Unrelated.Uri!.LocalPath))![
                    nameof(Element.AccentColor)
                ]!.GetValue<string>(),
                Is.EqualTo("Coral")
            );
        });
    }

    // A file session saves the whole project, and an element file is written when its bytes differ from what the element
    // saves as. The edit leaves the others saving as they were, so only the edited element's file is written.
    [Test]
    public void The_project_save_after_the_edit_writes_only_the_edited_elements_file()
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        FileEditingSession session = TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(
                Path.Combine(root, "demo.bep"),
                640,
                360,
                new Rational(30),
                TimeSpan.FromSeconds(20)
            )
        );
        Fixture fixture = CreateFixture(session.Scene);
        session.Save(skipConflictCheck: true);
        string[] files =
        [
            .. fixture.Elements.Select(element => element.Uri!.LocalPath).Append(fixture.Scene.Uri!.LocalPath),
        ];
        var before = files.ToDictionary(
            file => file,
            file => (Bytes: File.ReadAllBytes(file), Stamp: File.GetLastWriteTimeUtc(file))
        );

        var manager = new AgentSessionManager();
        manager.UseSource(source);
        ToolResult<ApplyEditResponse> result = new EditTools(manager).ApplyEdit(
            patch: AccentColorPatch(fixture.Unrelated, Colors.Coral),
            schemaVersion: SchemaVersion.Current
        );
        ToolResult<SaveProjectResponse> saved = TestSessions.CreateSessionTools(source, manager).SaveProject();

        string unrelated = fixture.Unrelated.Uri!.LocalPath;
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(saved.IsSuccess, Is.True, saved.Error?.Message);
            Assert.That(File.ReadAllBytes(unrelated), Is.Not.EqualTo(before[unrelated].Bytes));
            foreach ((string file, (byte[] bytes, DateTime stamp)) in before.Where(pair => pair.Key != unrelated))
            {
                Assert.That(File.ReadAllBytes(file), Is.EqualTo(bytes), $"{Path.GetFileName(file)} changed.");
                Assert.That(
                    File.GetLastWriteTimeUtc(file),
                    Is.EqualTo(stamp),
                    $"{Path.GetFileName(file)} was written."
                );
            }
        });
    }
}
