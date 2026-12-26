using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Beutl.Agents;

namespace Beutl.Agents.Tests;

public sealed class AgentUiSurfaceTests
{
    // Written at schema version 1's limits with every kind and never rewritten: a rule that rejects it needs a version bump.
    [Test]
    public void CardsSavedAtTheLimitsOfVersion1StillRestore()
    {
        string path = Path.Combine(
            TestContext.CurrentContext.TestDirectory,
            "Fixtures",
            "generative-ui-v1-limits.json"
        );
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        var kinds = new HashSet<Type>();
        int index = 0;
        foreach (JsonElement element in document.RootElement.EnumerateArray())
        {
            Assert.That(AgentUiSurfaceCodec.TryReadPersisted(element, out AgentUiSurface? surface), Is.True, () =>
                $"surface {index}: "
                + string.Join(
                    "; ",
                    AgentUiSurfaceValidator.Validate(element.Deserialize<AgentUiSurface>(AgentJson.Options))
                )
            );
            CollectKinds(surface!, kinds);
            index++;
        }

        Type[] all = [.. KindsOf<AgentUiNode>(), .. KindsOf<AgentUiFormField>(), .. KindsOf<AgentUiAction>()];
        Assert.That(
            all.Except(kinds),
            Is.Empty,
            "add a card holding the new kind to the fixture of the version that has it"
        );
    }

    private static void CollectKinds(AgentUiSurface surface, HashSet<Type> kinds)
    {
        foreach (AgentUiAction action in surface.Actions ?? [])
            kinds.Add(action.GetType());
        Visit(surface.Body);

        void Visit(AgentUiNode node)
        {
            kinds.Add(node.GetType());
            switch (node)
            {
                case AgentUiStackNode stack:
                    foreach (AgentUiNode child in stack.Children)
                        Visit(child);
                    break;
                case AgentUiActionListNode list:
                    foreach (AgentUiActionListItem item in list.Items)
                        AddAction(item.Action);
                    break;
                case AgentUiOptionGalleryNode gallery:
                    foreach (AgentUiOption option in gallery.Options)
                        AddAction(option.Action);
                    break;
                case AgentUiFormNode form:
                    foreach (AgentUiFormField field in form.Fields)
                        kinds.Add(field.GetType());
                    break;
            }
        }

        void AddAction(AgentUiAction? action)
        {
            if (action is not null)
                kinds.Add(action.GetType());
        }
    }

    private static IEnumerable<Type> KindsOf<T>() =>
        typeof(T)
            .GetCustomAttributes(typeof(JsonDerivedTypeAttribute), false)
            .Cast<JsonDerivedTypeAttribute>()
            .Select(attribute => attribute.DerivedType);

    [Test]
    public void RoundTripsValidSurfaceWithAllBuiltInNodesAndActions()
    {
        var surface = new AgentUiSurface(
            SurfaceId: "surface-review-1",
            Title: "Color & timing review",
            Subtitle: "3 highlights detected",
            Badge: "Ready",
            Body: new AgentUiStackNode(
                [
                    new AgentUiTextNode("Review summary", AgentUiTextTone.Heading),
                    new AgentUiMetricListNode([
                        new AgentUiMetricItem("Clips", "12", "4 adjusted"),
                        new AgentUiMetricItem("Duration", "0:42.5"),
                    ]),
                    new AgentUiCalloutNode(
                        "Highlights clip slightly at 0:12.",
                        AgentUiSeverity.Warning,
                        "Exposure check"
                    ),
                    new AgentUiDividerNode(),
                    new AgentUiActionListNode([
                        new AgentUiActionListItem(
                            "Opening title",
                            "0:00.00 – 0:03.00",
                            "Layer 1",
                            new AgentUiNavigateAction("Jump", "beutl://time/1.5")
                        ),
                    ]),
                ],
                AgentUiOrientation.Vertical,
                8
            ),
            Actions:
            [
                new AgentUiNavigateAction("Go to 12s", "beutl://time/12", Primary: true),
                new AgentUiPromptAction("Fix exposure", "Lower highlights on the main clip by 10%"),
                new AgentUiCopyAction("Copy notes", "Highlights clip at 0:12"),
            ]
        );

        Assert.That(AgentUiSurfaceValidator.Validate(surface), Is.Empty);

        string json = AgentUiSurfaceCodec.ToJsonElement(surface).GetRawText();
        Assert.That(AgentUiSurfaceCodec.TryDeserialize(json, out AgentUiSurface? restored), Is.True);
        Assert.That(restored, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(restored!.SurfaceId, Is.EqualTo(surface.SurfaceId));
            Assert.That(restored.Title, Is.EqualTo(surface.Title));
            Assert.That(restored.Subtitle, Is.EqualTo(surface.Subtitle));
            Assert.That(restored.Badge, Is.EqualTo(surface.Badge));
            Assert.That(restored.Actions, Has.Count.EqualTo(3));
            Assert.That(restored.Body, Is.InstanceOf<AgentUiStackNode>());
            var stack = (AgentUiStackNode)restored.Body;
            Assert.That(stack.Children, Has.Count.EqualTo(5));
        });
    }

    [Test]
    public void ExtractsSurfaceFromToolResultEnvelopeAndRejectsErrorEnvelope()
    {
        var surface = new AgentUiSurface("s-1", "Status", new AgentUiTextNode("Everything looks good."));
        string envelope = JsonSerializer.Serialize(
            new
            {
                isSuccess = true,
                value = new { uiVersion = 1, surface = AgentUiSurfaceCodec.ToJsonElement(surface) },
            }
        );

        Assert.That(AgentUiSurfaceCodec.TryParseFromToolOutput(envelope, out AgentUiSurface? parsed, out _), Is.True);
        Assert.That(parsed!.SurfaceId, Is.EqualTo("s-1"));
        Assert.That(parsed.Title, Is.EqualTo("Status"));

        string errorEnvelope = JsonSerializer.Serialize(
            new { isSuccess = false, error = new { code = "validation_rejected", message = "Bad schema" } }
        );
        Assert.That(AgentUiSurfaceCodec.TryParseFromToolOutput(errorEnvelope, out _, out _), Is.False);
    }

    [TestCase("https://example.com/evil")]
    [TestCase("file:///etc/passwd")]
    [TestCase("javascript:alert(1)")]
    [TestCase("beutl://unknown/123")]
    [TestCase("beutl://time/1.0#frag")]
    public void ValidatorRejectsUnsafeNavigationUris(string uri)
    {
        var surface = new AgentUiSurface(
            "unsafe-nav",
            "Test",
            new AgentUiTextNode("Body"),
            Actions: [new AgentUiNavigateAction("Open", uri)]
        );

        IReadOnlyList<string> errors = AgentUiSurfaceValidator.Validate(surface);
        Assert.That(errors, Is.Not.Empty);
        Assert.That(errors.Any(error => error.Contains("beutl://", StringComparison.Ordinal)), Is.True);
    }

    [Test]
    public void ValidatorRejectsExcessiveNestingDepthAndNodeCount()
    {
        AgentUiNode deep = new AgentUiTextNode("leaf");
        for (int i = 0; i <= AgentUiSurfaceLimits.MaxDepth + 1; i++)
            deep = new AgentUiStackNode([deep]);

        var deepSurface = new AgentUiSurface("deep", "Deep", deep);
        Assert.That(AgentUiSurfaceValidator.Validate(deepSurface), Has.Some.Contains("maximum nesting depth"));

        AgentUiNode[] manyChildren = Enumerable
            .Range(0, AgentUiSurfaceLimits.MaxNodeCount + 2)
            .Select(i => (AgentUiNode)new AgentUiTextNode($"Item {i}"))
            .ToArray();
        var wideSurface = new AgentUiSurface("wide", "Wide", new AgentUiStackNode(manyChildren));
        Assert.That(AgentUiSurfaceValidator.Validate(wideSurface), Has.Some.Contains("maximum of"));
    }

    [TestCase("""{"surfaceId":"s","title":"T","body":{}}""")]
    [TestCase("""{"surfaceId":"s","title":"T","body":{"kind":"text","text":"Body"},"actions":[{"label":"Go"}]}""")]
    public void TryDeserializeReturnsFalseForMissingDiscriminators(string json)
    {
        Assert.That(AgentUiSurfaceCodec.TryDeserialize(json, out AgentUiSurface? surface), Is.False);
        Assert.That(surface, Is.Null);
        Assert.That(AgentUiSurfaceCodec.TryParseFromToolOutput(json, out _, out _), Is.False);
    }

    [Test]
    public void ValidatorLimitsMetricAndActionListText()
    {
        string longTitle = new('t', AgentUiSurfaceLimits.MaxTitleLength + 1);
        string longText = new('x', AgentUiSurfaceLimits.MaxTextLength + 1);
        var surface = new AgentUiSurface(
            "long-text",
            "Long text",
            new AgentUiStackNode([
                new AgentUiMetricListNode([new AgentUiMetricItem(longTitle, longText, longText)]),
                new AgentUiActionListNode([new AgentUiActionListItem(longTitle, longText, longTitle)]),
            ])
        );

        IReadOnlyList<string> errors = AgentUiSurfaceValidator.Validate(surface);
        Assert.Multiple(() =>
        {
            Assert.That(errors, Has.Some.Contains("body.children[0].items[0].label exceeds"));
            Assert.That(errors, Has.Some.Contains("body.children[0].items[0].value exceeds"));
            Assert.That(errors, Has.Some.Contains("body.children[0].items[0].detail exceeds"));
            Assert.That(errors, Has.Some.Contains("body.children[1].items[0].title exceeds"));
            Assert.That(errors, Has.Some.Contains("body.children[1].items[0].detail exceeds"));
            Assert.That(errors, Has.Some.Contains("body.children[1].items[0].badge exceeds"));
        });

        var shortSurface = new AgentUiSurface(
            "short-text",
            "Short text",
            new AgentUiStackNode([
                new AgentUiMetricListNode([new AgentUiMetricItem("Clips", "12")]),
                new AgentUiActionListNode([new AgentUiActionListItem("Opening title")]),
            ])
        );
        Assert.That(AgentUiSurfaceValidator.Validate(shortSurface), Is.Empty);
    }

    private static string SurfaceJson(int? version, string bodyKind = "text")
    {
        var surface = new JsonObject
        {
            ["surfaceId"] = "persisted",
            ["title"] = "Persisted card",
            ["body"] = new JsonObject { ["kind"] = bodyKind, ["text"] = "Saved by an earlier build." },
        };
        if (version is { } value)
            surface["version"] = value;
        return surface.ToJsonString();
    }

    [Test]
    public void ReadPathAcceptsSupportedVersionsWhileStrictPathAcceptsOnlyTheCurrentOne()
    {
        using var current = JsonDocument.Parse(SurfaceJson(AgentUiSurfaceLimits.CurrentSchemaVersion));
        using var unversioned = JsonDocument.Parse(SurfaceJson(null));
        using var newer = JsonDocument.Parse(SurfaceJson(AgentUiSurfaceLimits.CurrentSchemaVersion + 98));
        using var older = JsonDocument.Parse(SurfaceJson(AgentUiSurfaceLimits.MinSupportedSchemaVersion - 1));
        using var unknownKind = JsonDocument.Parse(SurfaceJson(AgentUiSurfaceLimits.CurrentSchemaVersion, "hologram"));

        Assert.Multiple(() =>
        {
            Assert.That(AgentUiSurfaceCodec.TryReadPersisted(current.RootElement, out AgentUiSurface? read), Is.True);
            Assert.That(read?.Version, Is.EqualTo(AgentUiSurfaceLimits.CurrentSchemaVersion));
            // Every build writes the version, so a surface without one is not read.
            Assert.That(AgentUiSurfaceCodec.TryReadPersisted(unversioned.RootElement, out _), Is.False);
            Assert.That(AgentUiSurfaceCodec.TryReadPersisted(newer.RootElement, out _), Is.False);
            Assert.That(AgentUiSurfaceCodec.TryReadPersisted(older.RootElement, out _), Is.False);
            Assert.That(AgentUiSurfaceCodec.TryReadPersisted(unknownKind.RootElement, out _), Is.False);

            Assert.That(AgentUiSurfaceCodec.TryDeserialize(current.RootElement, out _), Is.True);
            Assert.That(AgentUiSurfaceCodec.TryDeserialize(newer.RootElement, out _), Is.False);
            Assert.That(AgentUiSurfaceCodec.TryDeserialize(older.RootElement, out _), Is.False);
        });

        // New surfaces from an agent stay strict: only the current version validates.
        var body = new AgentUiTextNode("Body");
        Assert.Multiple(() =>
        {
            Assert.That(AgentUiSurfaceValidator.Validate(new AgentUiSurface("s", "T", body)), Is.Empty);
            Assert.That(
                AgentUiSurfaceValidator.Validate(
                    new AgentUiSurface("s", "T", body, Version: AgentUiSurfaceLimits.MinSupportedSchemaVersion - 1)
                ),
                Has.Some.Contains("Unsupported uiVersion")
            );
            Assert.That(
                AgentUiSurfaceValidator.Validate(
                    new AgentUiSurface("s", "T", body, Version: AgentUiSurfaceLimits.CurrentSchemaVersion + 1)
                ),
                Has.Some.Contains("Unsupported uiVersion")
            );
        });
    }

    [Test]
    public void EverySupportedOlderVersionHasAMigrationStep()
    {
        // Raising CurrentSchemaVersion without a step from the previous version would drop every saved card.
        for (
            int version = AgentUiSurfaceLimits.MinSupportedSchemaVersion;
            version < AgentUiSurfaceLimits.CurrentSchemaVersion;
            version++
        )
            Assert.That(
                AgentUiSurfaceMigrations.Steps.ContainsKey(version),
                Is.True,
                $"No migration step from version {version}."
            );
    }

    [Test]
    public void MigrationUpgradesOlderJsonOneStepAtATime()
    {
        var calls = new List<int>();
        var steps = new Dictionary<int, Func<JsonObject, JsonObject>>
        {
            [1] = surface =>
            {
                calls.Add(1);
                surface["subtitle"] = "added by step 1";
                return surface;
            },
            [2] = surface =>
            {
                calls.Add(2);
                surface["badge"] = surface["subtitle"]!
                    .GetValue<string>()
                    .Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return surface;
            },
        };

        JsonObject upgraded = AgentUiSurfaceMigrations.Upgrade(
            JsonNode.Parse(SurfaceJson(1))!.AsObject(),
            1,
            3,
            steps
        )!;
        Assert.Multiple(() =>
        {
            Assert.That(calls, Is.EqualTo(new[] { 1, 2 }));
            Assert.That(upgraded["version"]!.GetValue<int>(), Is.EqualTo(3));
            Assert.That(upgraded["subtitle"]!.GetValue<string>(), Is.EqualTo("added by step 1"));
            Assert.That(upgraded["badge"]!.GetValue<string>(), Is.EqualTo("15"));
            Assert.That(
                AgentUiSurfaceMigrations.Upgrade(JsonNode.Parse(SurfaceJson(1))!.AsObject(), 1, 4, steps),
                Is.Null
            );
        });
    }

    [Test]
    public void ToolOutputReportsAnUnreadableSurfacePayload()
    {
        static string Envelope(int uiVersion, string surfaceJson) =>
            $$$"""{"isSuccess":true,"value":{"uiVersion":{{{uiVersion}}},"surface":{{{surfaceJson}}}}}""";

        int current = AgentUiSurfaceLimits.CurrentSchemaVersion;
        (string Output, bool Parsed, bool HasPayload)[] cases =
        [
            (Envelope(current, SurfaceJson(current)), true, true),
            (Envelope(99, SurfaceJson(99)), false, true),
            (Envelope(99, SurfaceJson(current)), false, true),
            (Envelope(current, SurfaceJson(current, "hologram")), false, true),
            (Envelope(current, """{"surfaceId":"s","title":"","body":{"kind":"divider"}}"""), false, true),
            ("""{"isSuccess":true,"value":{"uiVersion":"two"}}""", false, true),
            ("""{"isSuccess":false,"error":{"code":"validation_rejected","message":"Bad schema"}}""", false, false),
            ("""{"isSuccess":true,"value":{"gaps":[]}}""", false, false),
            ("not json", false, false),
        ];

        Assert.Multiple(() =>
        {
            foreach (var (output, parsed, hasPayload) in cases)
            {
                Assert.That(
                    AgentUiSurfaceCodec.TryParseFromToolOutput(output, out AgentUiSurface? surface, out bool payload),
                    Is.EqualTo(parsed),
                    output
                );
                Assert.That(payload, Is.EqualTo(hasPayload), output);
                Assert.That(surface is not null, Is.EqualTo(parsed), output);
            }
        });
    }

    [Test]
    public void PropertyEditorNodeRoundTripsThroughStrictAndPersistedPaths()
    {
        string objectId = Guid.NewGuid().ToString("D");
        string elementId = Guid.NewGuid().ToString("D");
        string sceneId = Guid.NewGuid().ToString("D");
        var surface = new AgentUiSurface(
            "tune-title",
            "Fine-tune the title",
            new AgentUiPropertyEditorNode([
                new AgentUiPropertyTarget(objectId, "Opacity", elementId, sceneId, "Title opacity"),
                new AgentUiPropertyTarget(objectId, "Width"),
            ])
        );
        Assert.That(AgentUiSurfaceValidator.Validate(surface), Is.Empty);

        string json = AgentUiSurfaceCodec.ToJsonElement(surface).GetRawText();
        JsonObject body = JsonNode.Parse(json)!["body"]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(body["kind"]!.GetValue<string>(), Is.EqualTo("propertyEditor"));
            Assert.That(body["targets"]![0]!["objectId"]!.GetValue<string>(), Is.EqualTo(objectId));
            Assert.That(body["targets"]![0]!["propertyName"]!.GetValue<string>(), Is.EqualTo("Opacity"));
            // Nothing but the ids, the names and the label is stored.
            Assert.That(
                body["targets"]![0]!.AsObject().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "objectId", "propertyName", "elementId", "sceneId", "label" })
            );
            Assert.That(
                body["targets"]![1]!.AsObject().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "objectId", "propertyName" })
            );
        });

        using var doc = JsonDocument.Parse(json);
        Assert.That(AgentUiSurfaceCodec.TryDeserialize(json, out AgentUiSurface? strict), Is.True);
        Assert.That(AgentUiSurfaceCodec.TryReadPersisted(doc.RootElement, out AgentUiSurface? persisted), Is.True);
        string envelope =
            $$$"""{"isSuccess":true,"value":{"uiVersion":{{{AgentUiSurfaceLimits.CurrentSchemaVersion}}},"surface":{{{json}}}}}""";
        Assert.That(AgentUiSurfaceCodec.TryParseFromToolOutput(envelope, out AgentUiSurface? fromTool, out _), Is.True);
        foreach (AgentUiSurface? restored in new[] { strict, persisted, fromTool })
        {
            var node = (AgentUiPropertyEditorNode)restored!.Body;
            Assert.That(node.Targets, Is.EqualTo(((AgentUiPropertyEditorNode)surface.Body).Targets));
        }
    }

    [Test]
    public void ValidatorRejectsMalformedPropertyEditorTargets()
    {
        string id = Guid.NewGuid().ToString("D");
        string longText = new('x', AgentUiSurfaceLimits.MaxTitleLength + 1);

        IReadOnlyList<string> Errors(params AgentUiPropertyTarget[] targets) =>
            AgentUiSurfaceValidator.Validate(new AgentUiSurface("s", "T", new AgentUiPropertyEditorNode(targets)));

        Assert.Multiple(() =>
        {
            Assert.That(Errors(), Has.Some.Contains("targets must contain at least one target"));
            Assert.That(
                AgentUiSurfaceValidator.Validate(new AgentUiSurface("s", "T", new AgentUiPropertyEditorNode(null!))),
                Has.Some.Contains("targets must contain at least one target")
            );
            Assert.That(
                Errors(
                    Enumerable
                        .Repeat(new AgentUiPropertyTarget(id, "Opacity"), AgentUiSurfaceLimits.MaxPropertyEditorTargets)
                        .ToArray()
                ),
                Is.Empty
            );
            Assert.That(
                Errors(
                    Enumerable
                        .Repeat(
                            new AgentUiPropertyTarget(id, "Opacity"),
                            AgentUiSurfaceLimits.MaxPropertyEditorTargets + 1
                        )
                        .ToArray()
                ),
                Has.Some.Contains($"exceeds maximum of {AgentUiSurfaceLimits.MaxPropertyEditorTargets}")
            );
            Assert.That(
                Errors(new AgentUiPropertyTarget("not-a-guid", "Opacity")),
                Has.Some.Contains("targets[0].objectId")
            );
            Assert.That(
                Errors(new AgentUiPropertyTarget(Guid.Empty.ToString(), "Opacity")),
                Has.Some.Contains("targets[0].objectId")
            );
            Assert.That(Errors(new AgentUiPropertyTarget(null!, "Opacity")), Has.Some.Contains("targets[0].objectId"));
            Assert.That(
                Errors(new AgentUiPropertyTarget(id, "Opacity", ElementId: "12")),
                Has.Some.Contains("targets[0].elementId")
            );
            Assert.That(
                Errors(new AgentUiPropertyTarget(id, "Opacity", SceneId: "")),
                Has.Some.Contains("targets[0].sceneId")
            );
            Assert.That(
                Errors(new AgentUiPropertyTarget(id, " ")),
                Has.Some.Contains("targets[0].propertyName must not be empty")
            );
            Assert.That(
                Errors(new AgentUiPropertyTarget(id, longText)),
                Has.Some.Contains("targets[0].propertyName exceeds")
            );
            Assert.That(
                Errors(new AgentUiPropertyTarget(id, "Fill.Color")),
                Has.Some.Contains("targets[0].propertyName must be a property name")
            );
            Assert.That(
                Errors(new AgentUiPropertyTarget(id, "1Width")),
                Has.Some.Contains("targets[0].propertyName must be a property name")
            );
            Assert.That(
                Errors(new AgentUiPropertyTarget(id, "Opacity", Label: " ")),
                Has.Some.Contains("targets[0].label must not be blank")
            );
            Assert.That(
                Errors(new AgentUiPropertyTarget(id, "Opacity", Label: longText)),
                Has.Some.Contains("targets[0].label exceeds")
            );
            Assert.That(
                Errors(new AgentUiPropertyTarget(id, "Opacity"), null!),
                Has.Some.Contains("targets[1] must not be null")
            );
        });

        // An invalid card from an agent is rejected on both read paths rather than shown half-bound.
        string invalid =
            """{"surfaceId":"s","title":"T","version":1,"body":{"kind":"propertyEditor","targets":[{"objectId":"x","propertyName":"Opacity"}]}}""";
        using var doc = JsonDocument.Parse(invalid);
        Assert.Multiple(() =>
        {
            Assert.That(AgentUiSurfaceCodec.TryDeserialize(invalid, out _), Is.False);
            Assert.That(AgentUiSurfaceCodec.TryReadPersisted(doc.RootElement, out _), Is.False);
        });
    }

    private static AgentUiOption Option(
        string id,
        string? image = "/renders/option.png",
        AgentUiAction? action = null
    ) => new(id, $"Option {id}", image!, Action: action);

    [Test]
    public void OptionGalleryAndCompareNodesRoundTripThroughStrictAndPersistedPaths()
    {
        var surface = new AgentUiSurface(
            "title-looks",
            "Title card looks",
            new AgentUiStackNode([
                new AgentUiOptionGalleryNode([
                    new AgentUiOption(
                        "warm",
                        "Warm",
                        "/renders/warm.png",
                        "Orange glow",
                        "A",
                        new AgentUiPromptAction("Use warm", "Apply the warm title look.")
                    ),
                    new AgentUiOption(
                        "cool",
                        "Cool",
                        "file:///renders/cool.png",
                        Action: new AgentUiNavigateAction("Show", "beutl://time/2")
                    ),
                    new AgentUiOption("mono", "Mono", "renders/mono.png"),
                ]),
                new AgentUiCompareNode(
                    new AgentUiCompareImage("/renders/before.png", "Original"),
                    new AgentUiCompareImage("/renders/after.png"),
                    AgentUiCompareMode.SideBySide
                ),
            ])
        );
        Assert.That(AgentUiSurfaceValidator.Validate(surface), Is.Empty);

        string json = AgentUiSurfaceCodec.ToJsonElement(surface).GetRawText();
        JsonArray children = JsonNode.Parse(json)!["body"]!["children"]!.AsArray();
        Assert.Multiple(() =>
        {
            Assert.That(children[0]!["kind"]!.GetValue<string>(), Is.EqualTo("optionGallery"));
            Assert.That(
                children[0]!["options"]![0]!.AsObject().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "id", "title", "image", "detail", "badge", "action" })
            );
            Assert.That(children[1]!["kind"]!.GetValue<string>(), Is.EqualTo("compare"));
            Assert.That(children[1]!["mode"]!.GetValue<string>(), Is.EqualTo("sideBySide"));
            Assert.That(children[1]!["after"]!.AsObject().Select(pair => pair.Key), Is.EquivalentTo(new[] { "image" }));
        });

        using var doc = JsonDocument.Parse(json);
        Assert.That(AgentUiSurfaceCodec.TryDeserialize(json, out AgentUiSurface? strict), Is.True);
        Assert.That(AgentUiSurfaceCodec.TryReadPersisted(doc.RootElement, out AgentUiSurface? persisted), Is.True);
        string envelope =
            $$$"""{"isSuccess":true,"value":{"uiVersion":{{{AgentUiSurfaceLimits.CurrentSchemaVersion}}},"surface":{{{json}}}}}""";
        Assert.That(AgentUiSurfaceCodec.TryParseFromToolOutput(envelope, out AgentUiSurface? fromTool, out _), Is.True);
        var expected = (AgentUiStackNode)surface.Body;
        foreach (AgentUiSurface? restored in new[] { strict, persisted, fromTool })
        {
            var stack = (AgentUiStackNode)restored!.Body;
            Assert.That(
                ((AgentUiOptionGalleryNode)stack.Children[0]).Options,
                Is.EqualTo(((AgentUiOptionGalleryNode)expected.Children[0]).Options)
            );
            Assert.That(stack.Children[1], Is.EqualTo(expected.Children[1]));
        }

        // A saved surface with only the required members reads the new kinds with their defaults.
        string minimal =
            """{"surfaceId":"s","title":"T","version":1,"body":{"kind":"compare","before":{"image":"/a.png"},"after":{"image":"/b.png"}}}""";
        using var saved = JsonDocument.Parse(minimal);
        Assert.That(AgentUiSurfaceCodec.TryReadPersisted(saved.RootElement, out AgentUiSurface? savedSurface), Is.True);
        Assert.That(((AgentUiCompareNode)savedSurface!.Body).Mode, Is.EqualTo(AgentUiCompareMode.Split));
    }

    [Test]
    public void ValidatorRejectsMalformedOptionGalleries()
    {
        string longText = new('x', AgentUiSurfaceLimits.MaxTitleLength + 1);

        IReadOnlyList<string> Errors(params AgentUiOption[] options) =>
            AgentUiSurfaceValidator.Validate(new AgentUiSurface("s", "T", new AgentUiOptionGalleryNode(options)));

        AgentUiOption[] Options(int count) => Enumerable.Range(0, count).Select(i => Option($"o{i}")).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(Errors(Options(AgentUiSurfaceLimits.MinGalleryOptions)), Is.Empty);
            Assert.That(Errors(Options(AgentUiSurfaceLimits.MaxGalleryOptions)), Is.Empty);
            Assert.That(
                Errors(Options(AgentUiSurfaceLimits.MinGalleryOptions - 1)),
                Has.Some.Contains($"options must contain at least {AgentUiSurfaceLimits.MinGalleryOptions} options")
            );
            Assert.That(
                AgentUiSurfaceValidator.Validate(new AgentUiSurface("s", "T", new AgentUiOptionGalleryNode(null!))),
                Has.Some.Contains("options must contain at least")
            );
            Assert.That(
                Errors(Options(AgentUiSurfaceLimits.MaxGalleryOptions + 1)),
                Has.Some.Contains($"options exceeds maximum of {AgentUiSurfaceLimits.MaxGalleryOptions}")
            );

            Assert.That(
                Errors(Option("a"), Option("a")),
                Has.Some.Contains("options[1].id 'a' is used by another option")
            );
            Assert.That(Errors(Option(" "), Option("b")), Has.Some.Contains("options[0].id must not be empty"));
            Assert.That(Errors(Option(longText), Option("b")), Has.Some.Contains("options[0].id exceeds"));
            Assert.That(
                Errors(Option("a") with { Title = "" }, Option("b")),
                Has.Some.Contains("options[0].title must not be empty")
            );
            Assert.That(
                Errors(
                    Option("a") with
                    {
                        Detail = new string('x', AgentUiSurfaceLimits.MaxTextLength + 1),
                    },
                    Option("b")
                ),
                Has.Some.Contains("options[0].detail exceeds")
            );
            Assert.That(Errors(Option("a"), null!), Has.Some.Contains("options[1] must not be null"));

            // Every option needs a local image; the Agent tab never fetches remote or inline images.
            Assert.That(
                Errors(Option("a", image: null), Option("b")),
                Has.Some.Contains("options[0].image must not be empty")
            );
            Assert.That(
                Errors(Option("a", image: ""), Option("b")),
                Has.Some.Contains("options[0].image must not be empty")
            );
            Assert.That(
                Errors(Option("a", image: "https://example.com/a.png"), Option("b")),
                Has.Some.Contains("options[0].image must be a local image file path")
            );
            Assert.That(
                Errors(Option("a", image: "data:image/png;base64,AAAA"), Option("b")),
                Has.Some.Contains("options[0].image must be a local image file path")
            );
            Assert.That(
                Errors(Option("a", image: @"C:\renders\a.png"), Option("b", image: "file:///renders/b.png")),
                Is.Empty
            );

            Assert.That(
                Errors(Option("a", action: new AgentUiCopyAction("Copy", "x")), Option("b")),
                Has.Some.Contains("options[0].action must be a navigate or sendPrompt action")
            );
            Assert.That(
                Errors(Option("a", action: new AgentUiNavigateAction("Go", "https://example.com")), Option("b")),
                Has.Some.Contains("options[0].action.uri")
            );
        });

        // Option ids are unique across the surface, so a stored choice names one option.
        var twoGalleries = new AgentUiSurface(
            "s",
            "T",
            new AgentUiStackNode([
                new AgentUiOptionGalleryNode([Option("a"), Option("b")]),
                new AgentUiOptionGalleryNode([Option("b"), Option("c")]),
            ])
        );
        Assert.That(AgentUiSurfaceValidator.Validate(twoGalleries), Has.Some.Contains("children[1].options[0].id 'b'"));

        string invalid =
            """{"surfaceId":"s","title":"T","version":1,"body":{"kind":"optionGallery","options":[{"id":"a","title":"A","image":"/a.png"}]}}""";
        using var doc = JsonDocument.Parse(invalid);
        Assert.Multiple(() =>
        {
            Assert.That(AgentUiSurfaceCodec.TryDeserialize(invalid, out _), Is.False);
            Assert.That(AgentUiSurfaceCodec.TryReadPersisted(doc.RootElement, out _), Is.False);
        });
    }

    [Test]
    public void ValidatorRejectsMalformedCompareNodes()
    {
        IReadOnlyList<string> Errors(AgentUiCompareImage? before, AgentUiCompareImage? after) =>
            AgentUiSurfaceValidator.Validate(new AgentUiSurface("s", "T", new AgentUiCompareNode(before!, after!)));

        var valid = new AgentUiCompareImage("/renders/a.png");
        Assert.Multiple(() =>
        {
            Assert.That(Errors(valid, valid with { Label = "Graded" }), Is.Empty);
            Assert.That(Errors(null, valid), Has.Some.Contains("body.before is required"));
            Assert.That(
                Errors(valid, new AgentUiCompareImage("")),
                Has.Some.Contains("body.after.image must not be empty")
            );
            Assert.That(
                Errors(valid, new AgentUiCompareImage("http://example.com/b.png")),
                Has.Some.Contains("body.after.image must be a local image file path")
            );
            Assert.That(
                Errors(valid with { Label = " " }, valid),
                Has.Some.Contains("body.before.label must not be blank")
            );
            Assert.That(
                Errors(valid with { Label = new string('x', AgentUiSurfaceLimits.MaxTitleLength + 1) }, valid),
                Has.Some.Contains("body.before.label exceeds")
            );
        });
    }

    [Test]
    public void EasingNodeRoundTripsThroughStrictAndPersistedPaths()
    {
        string objectId = Guid.NewGuid().ToString("D");
        string elementId = Guid.NewGuid().ToString("D");
        var surface = new AgentUiSurface(
            "title-motion",
            "Title motion",
            new AgentUiStackNode([
                new AgentUiEasingNode(
                    Spline: [0.22, 1, 0.36, 1],
                    Target: new AgentUiEasingTarget(objectId, "Width", elementId, KeyFrameIndex: 1),
                    Label: "Title slide-in"
                ),
                new AgentUiEasingNode(
                    "BackEaseOut",
                    Target: new AgentUiEasingTarget(objectId, "Height", KeyTimeSeconds: 0.4)
                ),
                new AgentUiEasingNode("LinearEasing"),
            ])
        );
        Assert.That(AgentUiSurfaceValidator.Validate(surface), Is.Empty);

        string json = AgentUiSurfaceCodec.ToJsonElement(surface).GetRawText();
        JsonArray children = JsonNode.Parse(json)!["body"]!["children"]!.AsArray();
        Assert.Multiple(() =>
        {
            Assert.That(children.Select(child => child!["kind"]!.GetValue<string>()), Has.All.EqualTo("easing"));
            Assert.That(
                children[0]!.AsObject().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "kind", "spline", "target", "label" })
            );
            Assert.That(
                children[0]!["spline"]!.AsArray().Select(value => value!.GetValue<double>()),
                Is.EqualTo(new[] { 0.22, 1, 0.36, 1 })
            );
            // Only the ids, the name and which keyframe are stored; nothing live.
            Assert.That(
                children[0]!["target"]!.AsObject().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "objectId", "propertyName", "elementId", "keyFrameIndex" })
            );
            Assert.That(children[1]!["preset"]!.GetValue<string>(), Is.EqualTo("BackEaseOut"));
            Assert.That(children[1]!["target"]!["keyTimeSeconds"]!.GetValue<double>(), Is.EqualTo(0.4));
            Assert.That(children[2]!.AsObject().Select(pair => pair.Key), Is.EquivalentTo(new[] { "kind", "preset" }));
        });

        using var doc = JsonDocument.Parse(json);
        Assert.That(AgentUiSurfaceCodec.TryDeserialize(json, out AgentUiSurface? strict), Is.True);
        Assert.That(AgentUiSurfaceCodec.TryReadPersisted(doc.RootElement, out AgentUiSurface? persisted), Is.True);
        string envelope =
            $$$"""{"isSuccess":true,"value":{"uiVersion":{{{AgentUiSurfaceLimits.CurrentSchemaVersion}}},"surface":{{{json}}}}}""";
        Assert.That(AgentUiSurfaceCodec.TryParseFromToolOutput(envelope, out AgentUiSurface? fromTool, out _), Is.True);
        var expected = ((AgentUiStackNode)surface.Body).Children.Cast<AgentUiEasingNode>().ToArray();
        foreach (AgentUiSurface? restored in new[] { strict, persisted, fromTool })
        {
            var nodes = ((AgentUiStackNode)restored!.Body).Children.Cast<AgentUiEasingNode>().ToArray();
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.That(nodes[i] with { Spline = null }, Is.EqualTo(expected[i] with { Spline = null }));
                Assert.That(nodes[i].Spline, Is.EqualTo(expected[i].Spline));
            }
        }

        // A saved surface with only the required members reads the new kind as well.
        string minimal =
            """{"surfaceId":"s","title":"T","version":1,"body":{"kind":"easing","preset":"SineEaseInOut"}}""";
        using var saved = JsonDocument.Parse(minimal);
        Assert.That(AgentUiSurfaceCodec.TryReadPersisted(saved.RootElement, out AgentUiSurface? savedSurface), Is.True);
        Assert.That(((AgentUiEasingNode)savedSurface!.Body).Preset, Is.EqualTo("SineEaseInOut"));
    }

    [Test]
    public void ValidatorRejectsMalformedEasingNodes()
    {
        string id = Guid.NewGuid().ToString("D");
        string longText = new('x', AgentUiSurfaceLimits.MaxTitleLength + 1);
        var target = new AgentUiEasingTarget(id, "Opacity", KeyFrameIndex: 0);

        IReadOnlyList<string> Errors(AgentUiEasingNode node) =>
            AgentUiSurfaceValidator.Validate(new AgentUiSurface("s", "T", node));

        Assert.Multiple(() =>
        {
            Assert.That(Errors(new AgentUiEasingNode("CubicEaseOut", Target: target)), Is.Empty);
            Assert.That(
                Errors(
                    new AgentUiEasingNode(
                        "HoldEasing",
                        Target: target with
                        {
                            KeyFrameIndex = null,
                            KeyTimeSeconds = -1.5,
                        }
                    )
                ),
                Is.Empty
            );
            Assert.That(Errors(new AgentUiEasingNode("SpringEasing", Target: target)), Is.Empty);
            Assert.That(Errors(new AgentUiEasingNode(Spline: [0, -2, 1, 3])), Is.Empty);

            // The curve: exactly one of a known preset or four spline numbers.
            Assert.That(
                Errors(new AgentUiEasingNode()),
                Has.Some.Contains("body must give the curve as a preset or a spline")
            );
            Assert.That(
                Errors(new AgentUiEasingNode("CubicEaseOut", [0, 0, 1, 1])),
                Has.Some.Contains("either a preset or a spline, not both")
            );
            Assert.That(
                Errors(new AgentUiEasingNode("EaseOutCubic")),
                Has.Some.Contains("body.preset 'EaseOutCubic' is not a Beutl easing")
            );
            Assert.That(Errors(new AgentUiEasingNode("cubicEaseOut")), Has.Some.Contains("is not a Beutl easing"));
            Assert.That(Errors(new AgentUiEasingNode("SplineEasing")), Has.Some.Contains("is not a Beutl easing"));
            Assert.That(
                Errors(new AgentUiEasingNode("Beutl.Animation.Easings.CubicEaseOut")),
                Has.Some.Contains("is not a Beutl easing")
            );
            Assert.That(
                Errors(new AgentUiEasingNode(Spline: [0.2, 0.1, 0.3])),
                Has.Some.Contains("body.spline must be four numbers")
            );
            Assert.That(
                Errors(new AgentUiEasingNode(Spline: [0.2, 0.1, 0.3, 1, 0])),
                Has.Some.Contains("body.spline must be four numbers")
            );
            Assert.That(
                Errors(new AgentUiEasingNode(Spline: [1.2, 0, 0.5, 1])),
                Has.Some.Contains("body.spline[0] is an x coordinate")
            );
            Assert.That(
                Errors(new AgentUiEasingNode(Spline: [0.2, 0, -0.1, 1])),
                Has.Some.Contains("body.spline[2] is an x coordinate")
            );
            Assert.That(
                Errors(new AgentUiEasingNode(Spline: [0.2, double.NaN, 0.5, 1])),
                Has.Some.Contains("body.spline[1] must be a finite number")
            );
            Assert.That(
                Errors(new AgentUiEasingNode(Spline: [0.2, 0, 0.5, double.PositiveInfinity])),
                Has.Some.Contains("body.spline[3] must be a finite number")
            );
            Assert.That(
                Errors(new AgentUiEasingNode(Spline: [0.2, 11, 0.5, 1])),
                Has.Some.Contains("body.spline[1] must be between")
            );
            Assert.That(
                Errors(new AgentUiEasingNode("LinearEasing", Label: " ")),
                Has.Some.Contains("body.label must not be blank")
            );
            Assert.That(
                Errors(new AgentUiEasingNode("LinearEasing", Label: longText)),
                Has.Some.Contains("body.label exceeds")
            );

            // The target: ids, a property name, and exactly one way to name the keyframe.
            Assert.That(
                Errors(new AgentUiEasingNode("LinearEasing", Target: target with { ObjectId = "x" })),
                Has.Some.Contains("body.target.objectId")
            );
            Assert.That(
                Errors(new AgentUiEasingNode("LinearEasing", Target: target with { ObjectId = Guid.Empty.ToString() })),
                Has.Some.Contains("body.target.objectId")
            );
            Assert.That(
                Errors(new AgentUiEasingNode("LinearEasing", Target: target with { ElementId = "12" })),
                Has.Some.Contains("body.target.elementId")
            );
            Assert.That(
                Errors(new AgentUiEasingNode("LinearEasing", Target: target with { SceneId = "" })),
                Has.Some.Contains("body.target.sceneId")
            );
            Assert.That(
                Errors(new AgentUiEasingNode("LinearEasing", Target: target with { PropertyName = " " })),
                Has.Some.Contains("body.target.propertyName must not be empty")
            );
            Assert.That(
                Errors(new AgentUiEasingNode("LinearEasing", Target: target with { PropertyName = "Transform.X" })),
                Has.Some.Contains("body.target.propertyName must be a property name")
            );
            Assert.That(
                Errors(new AgentUiEasingNode("LinearEasing", Target: target with { KeyFrameIndex = null })),
                Has.Some.Contains("with keyFrameIndex or keyTimeSeconds")
            );
            Assert.That(
                Errors(new AgentUiEasingNode("LinearEasing", Target: target with { KeyTimeSeconds = 1 })),
                Has.Some.Contains("not both")
            );
            Assert.That(
                Errors(new AgentUiEasingNode("LinearEasing", Target: target with { KeyFrameIndex = -1 })),
                Has.Some.Contains("body.target.keyFrameIndex must be between")
            );
            Assert.That(
                Errors(
                    new AgentUiEasingNode(
                        "LinearEasing",
                        Target: target with
                        {
                            KeyFrameIndex = AgentUiSurfaceLimits.MaxKeyFrameIndex + 1,
                        }
                    )
                ),
                Has.Some.Contains("body.target.keyFrameIndex must be between")
            );
            Assert.That(
                Errors(
                    new AgentUiEasingNode(
                        "LinearEasing",
                        Target: target with
                        {
                            KeyFrameIndex = null,
                            KeyTimeSeconds = double.NaN,
                        }
                    )
                ),
                Has.Some.Contains("body.target.keyTimeSeconds")
            );
            Assert.That(
                Errors(
                    new AgentUiEasingNode(
                        "LinearEasing",
                        Target: target with
                        {
                            KeyFrameIndex = null,
                            KeyTimeSeconds = 1e9,
                        }
                    )
                ),
                Has.Some.Contains("body.target.keyTimeSeconds")
            );
        });

        // An invalid card from an agent is rejected on both read paths rather than drawn with a guessed curve.
        string invalid =
            """{"surfaceId":"s","title":"T","version":1,"body":{"kind":"easing","preset":"EaseOutQuint"}}""";
        using var doc = JsonDocument.Parse(invalid);
        Assert.Multiple(() =>
        {
            Assert.That(AgentUiSurfaceCodec.TryDeserialize(invalid, out _), Is.False);
            Assert.That(AgentUiSurfaceCodec.TryReadPersisted(doc.RootElement, out _), Is.False);
        });
    }

    [Test]
    public async Task SurfaceStateEventRoundTripsThroughTheThreadStore()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-ui-state-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            var store = new AgentThreadStore(directory.FullName);
            var thread = await store.CreateAsync(project, "claude", "Looks", AgentPermissionMode.Auto);
            var surfaceTurn = Guid.NewGuid();
            var entry = new AgentUiSurfaceStateChanged(
                thread.Id,
                null,
                DateTimeOffset.UtcNow,
                surfaceTurn,
                "toolu_1",
                "title-looks",
                "warm"
            );

            string json = JsonSerializer.Serialize<AgentTimelineEvent>(entry, AgentJson.Options);
            Assert.That(JsonNode.Parse(json)!["type"]!.GetValue<string>(), Is.EqualTo("uiSurfaceStateChanged"));
            Assert.That(JsonSerializer.Deserialize<AgentTimelineEvent>(json, AgentJson.Options), Is.EqualTo(entry));

            await store.AppendAsync(project, entry);
            var read = await new AgentThreadStore(directory.FullName).ReadTimelineAsync(project, thread.Id);
            Assert.That(read, Is.EqualTo(new AgentTimelineEvent[] { entry }));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static AgentUiFormNode EveryFieldForm() =>
        new(
            [
                new AgentUiChoiceField(
                    "look",
                    "Look",
                    [
                        new AgentUiChoiceOption("warm", "Warm", "Orange glow", Image: "/renders/warm.png"),
                        new AgentUiChoiceOption("cool", "Cool", Color: "#3A73D0"),
                        new AgentUiChoiceOption("wide", "Wide", Aspect: "16:9"),
                        new AgentUiChoiceOption("plain", "Plain"),
                    ],
                    Default: ["cool"],
                    Help: "Pick one",
                    Required: true
                ),
                new AgentUiChoiceField(
                    "formats",
                    "Formats",
                    [
                        new AgentUiChoiceOption("landscape", "Landscape", Aspect: "16:9"),
                        new AgentUiChoiceOption("portrait", "Portrait", Aspect: "9:16"),
                        new AgentUiChoiceOption("square", "Square", Aspect: "1:1"),
                        new AgentUiChoiceOption("scope", "Scope", Aspect: "2.39:1"),
                    ],
                    Multiple: true,
                    Default: ["landscape", "square"]
                ),
                new AgentUiNumberField("threshold", "Silence threshold", -60, 0, 1, "dB", -40, Required: true),
                new AgentUiColorField("accent", "Accent", "#80FF0000"),
                new AgentUiPaletteField("palette", "Palette", ["#112233", "#FF445566"], 4),
                new AgentUiDurationField("hold", "Hold", 2.5, 0.5, 10),
                new AgentUiFontField("font", "Title font", ["Noto Sans", "Inter"], "Inter"),
                new AgentUiToggleField("captions", "Burn in captions", true),
            ],
            "Apply",
            "Not now"
        );

    [Test]
    public void ToolNodeRoundTripsThroughStrictAndPersistedPaths()
    {
        string objectId = Guid.NewGuid().ToString("D");
        string elementId = Guid.NewGuid().ToString("D");
        using var config = JsonDocument.Parse(
            """{"scopeType":"vectorscope","colorSpace":"linear","zebraHighThreshold":0.9}"""
        );
        var surface = new AgentUiSurface(
            "color-workbench",
            "Color workbench",
            new AgentUiStackNode([
                new AgentUiToolNode(
                    AgentUiEmbeddableTools.ColorScopes,
                    config.RootElement.Clone(),
                    Label: "Vectorscope"
                ),
                new AgentUiToolNode(
                    AgentUiEmbeddableTools.ColorGrading,
                    Target: new AgentUiToolTarget(objectId, elementId)
                ),
            ])
        );
        Assert.That(AgentUiSurfaceValidator.Validate(surface), Is.Empty);

        string json = AgentUiSurfaceCodec.ToJsonElement(surface).GetRawText();
        JsonArray children = JsonNode.Parse(json)!["body"]!["children"]!.AsArray();
        Assert.Multiple(() =>
        {
            Assert.That(children.Select(child => child!["kind"]!.GetValue<string>()), Has.All.EqualTo("tool"));
            Assert.That(children[0]!["toolId"]!.GetValue<string>(), Is.EqualTo("color_scopes"));
            Assert.That(children[0]!["config"]!["scopeType"]!.GetValue<string>(), Is.EqualTo("vectorscope"));
            Assert.That(
                children[0]!.AsObject().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "kind", "toolId", "config", "followSelection", "label" })
            );
            // Only ids are stored for the target; nothing live.
            Assert.That(
                children[1]!["target"]!.AsObject().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "objectId", "elementId" })
            );
        });

        using var doc = JsonDocument.Parse(json);
        Assert.That(AgentUiSurfaceCodec.TryDeserialize(json, out AgentUiSurface? strict), Is.True);
        Assert.That(AgentUiSurfaceCodec.TryReadPersisted(doc.RootElement, out AgentUiSurface? persisted), Is.True);
        string envelope =
            $$$"""{"isSuccess":true,"value":{"uiVersion":{{{AgentUiSurfaceLimits.CurrentSchemaVersion}}},"surface":{{{json}}}}}""";
        Assert.That(AgentUiSurfaceCodec.TryParseFromToolOutput(envelope, out AgentUiSurface? fromTool, out _), Is.True);
        var expected = ((AgentUiStackNode)surface.Body).Children.Cast<AgentUiToolNode>().ToArray();
        foreach (AgentUiSurface? restored in new[] { strict, persisted, fromTool })
        {
            var nodes = ((AgentUiStackNode)restored!.Body).Children.Cast<AgentUiToolNode>().ToArray();
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.That(nodes[i] with { Config = null }, Is.EqualTo(expected[i] with { Config = null }));
                Assert.That(nodes[i].Config?.GetRawText(), Is.EqualTo(expected[i].Config?.GetRawText()));
            }
        }

        // A saved surface with only the required members reads the new kind as well.
        string minimal =
            """{"surfaceId":"s","title":"T","version":1,"body":{"kind":"tool","toolId":"audio_visualizer","config":{"mode":2}}}""";
        using var saved = JsonDocument.Parse(minimal);
        Assert.That(AgentUiSurfaceCodec.TryReadPersisted(saved.RootElement, out AgentUiSurface? savedSurface), Is.True);
        Assert.That(((AgentUiToolNode)savedSurface!.Body).Config!.Value.GetProperty("mode").GetInt32(), Is.EqualTo(2));
    }

    [Test]
    public void ValidatorRejectsMalformedToolNodes()
    {
        string id = Guid.NewGuid().ToString("D");
        var target = new AgentUiToolTarget(id);
        var scopes = new AgentUiToolNode(AgentUiEmbeddableTools.ColorScopes);
        var grading = new AgentUiToolNode(AgentUiEmbeddableTools.ColorGrading, Target: target);

        IReadOnlyList<string> Errors(AgentUiNode node) =>
            AgentUiSurfaceValidator.Validate(new AgentUiSurface("s", "T", node));

        static JsonElement Json(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }

        Assert.Multiple(() =>
        {
            Assert.That(Errors(scopes), Is.Empty);
            Assert.That(Errors(grading), Is.Empty);
            Assert.That(
                Errors(new AgentUiToolNode(AgentUiEmbeddableTools.ColorGrading, FollowSelection: true)),
                Is.Empty
            );
            Assert.That(
                Errors(
                    new AgentUiToolNode(
                        AgentUiEmbeddableTools.AudioVisualizer,
                        Json("""{"mode":"meter","fftSize":4096,"live":true}""")
                    )
                ),
                Is.Empty
            );

            // Only the fixed tool ids, spelled exactly.
            Assert.That(
                Errors(scopes with { ToolId = "node_graph" }),
                Has.Some.Contains("body.toolId 'node_graph' is not an embeddable tool")
            );
            Assert.That(
                Errors(scopes with { ToolId = "Color_Scopes" }),
                Has.Some.Contains("is not an embeddable tool")
            );
            Assert.That(Errors(scopes with { ToolId = " " }), Has.Some.Contains("body.toolId must not be empty"));

            // A config is a small flat object of strings, numbers and booleans.
            Assert.That(
                Errors(scopes with { Config = Json("[1]") }),
                Has.Some.Contains("body.config must be a JSON object")
            );
            Assert.That(
                Errors(scopes with { Config = Json("\"waveform\"") }),
                Has.Some.Contains("body.config must be a JSON object")
            );
            Assert.That(
                Errors(scopes with { Config = Json("""{"scopeType":{"name":"waveform"}}""") }),
                Has.Some.Contains("body.config.scopeType must be a string, a number or a boolean")
            );
            Assert.That(
                Errors(scopes with { Config = Json("""{"scopeType":null}""") }),
                Has.Some.Contains("body.config.scopeType must be")
            );
            Assert.That(
                Errors(
                    scopes with
                    {
                        Config = Json($$"""{"note":"{{new string('x', AgentUiSurfaceLimits.MaxToolConfigLength)}}"}"""),
                    }
                ),
                Has.Some.Contains("body.config exceeds 1024 characters")
            );
            string many =
                "{"
                + string.Join(
                    ",",
                    Enumerable.Range(0, AgentUiSurfaceLimits.MaxToolConfigProperties + 1).Select(i => $"\"k{i}\":{i}")
                )
                + "}";
            Assert.That(
                Errors(scopes with { Config = Json(many) }),
                Has.Some.Contains("body.config exceeds the maximum of 16 settings")
            );

            // Only a target-bound tool takes a target or follows the selection, and it needs one or the other.
            Assert.That(
                Errors(scopes with { Target = target }),
                Has.Some.Contains("body.target is not taken by color_scopes")
            );
            Assert.That(
                Errors(scopes with { FollowSelection = true }),
                Has.Some.Contains("body.followSelection is not taken by color_scopes")
            );
            Assert.That(
                Errors(grading with { Target = null }),
                Has.Some.Contains("needs a target to edit, or followSelection: true")
            );
            Assert.That(
                Errors(grading with { Target = target with { ObjectId = "x" } }),
                Has.Some.Contains("body.target.objectId must be a non-empty GUID")
            );
            Assert.That(
                Errors(grading with { Target = target with { ObjectId = Guid.Empty.ToString() } }),
                Has.Some.Contains("body.target.objectId")
            );
            Assert.That(
                Errors(grading with { Target = target with { ElementId = "12" } }),
                Has.Some.Contains("body.target.elementId")
            );
            Assert.That(
                Errors(grading with { Target = target with { SceneId = "" } }),
                Has.Some.Contains("body.target.sceneId")
            );
            Assert.That(Errors(grading with { Label = " " }), Has.Some.Contains("body.label must not be blank"));
            Assert.That(
                Errors(grading with { Label = new string('x', AgentUiSurfaceLimits.MaxTitleLength + 1) }),
                Has.Some.Contains("body.label exceeds")
            );

            // At most two tools per card, wherever they are nested.
            Assert.That(Errors(new AgentUiStackNode([scopes, grading])), Is.Empty);
            Assert.That(
                Errors(new AgentUiStackNode([scopes, new AgentUiStackNode([grading, scopes])])),
                Has.Some.Contains("body.children[1].children[1] exceeds the maximum of 2 tool nodes per surface")
            );
        });

        // An invalid card from an agent is rejected on both read paths rather than drawn with a guessed tool.
        string invalid = """{"surfaceId":"s","title":"T","version":1,"body":{"kind":"tool","toolId":"equalizer"}}""";
        using var doc = JsonDocument.Parse(invalid);
        Assert.Multiple(() =>
        {
            Assert.That(AgentUiSurfaceCodec.TryDeserialize(invalid, out _), Is.False);
            Assert.That(AgentUiSurfaceCodec.TryReadPersisted(doc.RootElement, out _), Is.False);
        });
    }

    [Test]
    public void FormNodeRoundTripsThroughStrictAndPersistedPaths()
    {
        AgentUiFormNode form = EveryFieldForm() with
        {
            Fields =
            [
                .. EveryFieldForm().Fields.Take(7),
                new AgentUiTextField("note", "Note", "Hi", "Anything else?", 40),
            ],
        };
        var surface = new AgentUiSurface(
            "questions",
            "A few questions",
            new AgentUiStackNode([new AgentUiTextNode("Answer these."), form])
        );
        Assert.That(AgentUiSurfaceValidator.Validate(surface), Is.Empty);

        string json = AgentUiSurfaceCodec.ToJsonElement(surface).GetRawText();
        JsonNode body = JsonNode.Parse(json)!["body"]!["children"]![1]!;
        Assert.Multiple(() =>
        {
            Assert.That(body["kind"]!.GetValue<string>(), Is.EqualTo("form"));
            Assert.That(
                body["fields"]!.AsArray().Select(field => field!["type"]!.GetValue<string>()),
                Is.EqualTo(new[] { "choice", "choice", "number", "color", "palette", "duration", "font", "text" })
            );
            Assert.That(
                body["fields"]![0]!["default"]!.AsArray().Select(id => id!.GetValue<string>()),
                Is.EqualTo(new[] { "cool" })
            );
            Assert.That(
                body["fields"]![2]!.AsObject().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "type", "id", "label", "min", "max", "step", "unit", "default", "required" })
            );
            Assert.That(body["submitLabel"]!.GetValue<string>(), Is.EqualTo("Apply"));
        });

        using var doc = JsonDocument.Parse(json);
        Assert.That(AgentUiSurfaceCodec.TryDeserialize(json, out AgentUiSurface? strict), Is.True);
        Assert.That(AgentUiSurfaceCodec.TryReadPersisted(doc.RootElement, out AgentUiSurface? persisted), Is.True);
        string envelope =
            $$$"""{"isSuccess":true,"value":{"uiVersion":{{{AgentUiSurfaceLimits.CurrentSchemaVersion}}},"surface":{{{json}}}}}""";
        Assert.That(AgentUiSurfaceCodec.TryParseFromToolOutput(envelope, out AgentUiSurface? fromTool, out _), Is.True);
        foreach (AgentUiSurface? restored in new[] { strict, persisted, fromTool })
        {
            Assert.That(AgentUiSurfaceCodec.ToJsonElement(restored!).GetRawText(), Is.EqualTo(json));
            var fields = ((AgentUiFormNode)((AgentUiStackNode)restored!.Body).Children[1]).Fields;
            Assert.That(
                fields.Select(field => field.GetType()),
                Is.EqualTo(form.Fields.Select(field => field.GetType()))
            );
        }

        // An agent may give a single choice's default as a bare id, and the toggle field reads too.
        string bare = """
            {"surfaceId":"s","title":"T","version":1,"body":{"kind":"form","fields":[
              {"type":"choice","id":"size","label":"Size","options":[{"id":"s","label":"S"},{"id":"m","label":"M"}],"default":"m"},
              {"type":"toggle","id":"loop","label":"Loop","default":true}]}}
            """;
        Assert.That(AgentUiSurfaceCodec.TryDeserialize(bare, out AgentUiSurface? bareSurface), Is.True);
        var bareFields = ((AgentUiFormNode)bareSurface!.Body).Fields;
        Assert.Multiple(() =>
        {
            Assert.That(((AgentUiChoiceField)bareFields[0]).Default, Is.EqualTo(new[] { "m" }));
            Assert.That(((AgentUiToggleField)bareFields[1]).Default, Is.True);
        });
    }

    [Test]
    public void ValidatorRejectsMalformedForms()
    {
        IReadOnlyList<string> Errors(params AgentUiFormField[] fields) =>
            AgentUiSurfaceValidator.Validate(new AgentUiSurface("s", "T", new AgentUiFormNode(fields)));

        AgentUiChoiceOption[] Options(params AgentUiChoiceOption[] extra) =>
            [new AgentUiChoiceOption("a", "A"), new AgentUiChoiceOption("b", "B"), .. extra];

        AgentUiChoiceField Choice(params AgentUiChoiceOption[] extra) => new("c", "Choice", Options(extra));

        Assert.Multiple(() =>
        {
            Assert.That(AgentUiSurfaceValidator.Validate(new AgentUiSurface("s", "T", EveryFieldForm())), Is.Empty);

            // Field count, ids and labels.
            Assert.That(Errors(), Has.Some.Contains("fields must contain at least 1 field"));
            Assert.That(
                Errors(
                    Enumerable
                        .Range(0, AgentUiSurfaceLimits.MaxFormFields + 1)
                        .Select(i => (AgentUiFormField)new AgentUiToggleField($"t{i}", "T"))
                        .ToArray()
                ),
                Has.Some.Contains($"fields exceeds maximum of {AgentUiSurfaceLimits.MaxFormFields}")
            );
            Assert.That(
                Errors(new AgentUiToggleField("a", "A"), new AgentUiTextField("a", "B")),
                Has.Some.Contains("fields[1].id 'a' is used by another field")
            );
            Assert.That(Errors(new AgentUiToggleField("1st", "A")), Has.Some.Contains("fields[0].id must be"));
            Assert.That(Errors(new AgentUiToggleField("has space", "A")), Has.Some.Contains("fields[0].id must be"));
            Assert.That(
                Errors(new AgentUiToggleField(new string('a', AgentUiSurfaceLimits.MaxFormFieldIdLength + 1), "A")),
                Has.Some.Contains("fields[0].id must be")
            );
            Assert.That(
                Errors(new AgentUiToggleField("a", " ")),
                Has.Some.Contains("fields[0].label must not be empty")
            );
            Assert.That(
                Errors(new AgentUiToggleField("a", "A", Help: " ")),
                Has.Some.Contains("fields[0].help must not be blank")
            );
            Assert.That(Errors((AgentUiFormField)null!), Has.Some.Contains("fields[0] must not be null"));

            // Choices: option counts and ids, one visual each, valid colors and aspect chips, defaults that exist.
            Assert.That(
                Errors(new AgentUiChoiceField("c", "C", [new AgentUiChoiceOption("a", "A")])),
                Has.Some.Contains("options must contain at least 2 options")
            );
            Assert.That(
                Errors(
                    new AgentUiChoiceField(
                        "c",
                        "C",
                        Enumerable
                            .Range(0, AgentUiSurfaceLimits.MaxFormChoiceOptions + 1)
                            .Select(i => new AgentUiChoiceOption($"o{i}", "O"))
                            .ToArray()
                    )
                ),
                Has.Some.Contains($"options exceeds maximum of {AgentUiSurfaceLimits.MaxFormChoiceOptions}")
            );
            Assert.That(
                Errors(Choice(new AgentUiChoiceOption("a", "Again"))),
                Has.Some.Contains("options[2].id 'a' is used by another option")
            );
            Assert.That(
                Errors(Choice(new AgentUiChoiceOption("x", "X", Image: "/x.png", Color: "#FFFFFF"))),
                Has.Some.Contains("options[2] may show only one of image, color and aspect")
            );
            Assert.That(
                Errors(Choice(new AgentUiChoiceOption("x", "X", Image: "https://example.com/x.png"))),
                Has.Some.Contains("options[2].image must be a local image file path")
            );
            foreach (string color in new[] { "red", "#FFF", "#GG0000", "FF0000", "#FF00000", "#1234567890" })
                Assert.That(
                    Errors(Choice(new AgentUiChoiceOption("x", "X", Color: color))),
                    Has.Some.Contains("options[2].color must be a color"),
                    color
                );
            foreach (
                string aspect in new[]
                {
                    "16x9",
                    "16:",
                    ":9",
                    "0:1",
                    "16:0",
                    "-16:9",
                    "100:1",
                    "1:100",
                    "16:9:1",
                    "wide",
                }
            )
                Assert.That(
                    Errors(Choice(new AgentUiChoiceOption("x", "X", Aspect: aspect))),
                    Has.Some.Contains("options[2].aspect must be a ratio"),
                    aspect
                );
            foreach (string aspect in new[] { "16:9", "9:16", "1:1", "4:5", "2.39:1", "10:1" })
                Assert.That(Errors(Choice(new AgentUiChoiceOption("x", "X", Aspect: aspect))), Is.Empty, aspect);
            Assert.That(
                Errors(Choice() with { Default = ["z"] }),
                Has.Some.Contains("default[0] must be the id of one of the field's options")
            );
            Assert.That(
                Errors(Choice() with { Default = ["a", "b"] }),
                Has.Some.Contains("default may name only one option unless multiple is true")
            );
            Assert.That(Errors(Choice() with { Multiple = true, Default = ["a", "b"] }), Is.Empty);
            Assert.That(
                Errors(Choice() with { Multiple = true, Default = ["a", "a"] }),
                Has.Some.Contains("default[1] names 'a' twice")
            );

            // Numbers: finite bounds in order, a positive step that fits, a default in range.
            Assert.That(Errors(new AgentUiNumberField("n", "N", 0, 0)), Has.Some.Contains("min must be less than max"));
            Assert.That(Errors(new AgentUiNumberField("n", "N", 5, 1)), Has.Some.Contains("min must be less than max"));
            Assert.That(
                Errors(new AgentUiNumberField("n", "N", double.NaN, 1)),
                Has.Some.Contains("min must be a finite number")
            );
            Assert.That(
                Errors(new AgentUiNumberField("n", "N", 0, 1e10)),
                Has.Some.Contains("max must be a finite number")
            );
            Assert.That(
                Errors(new AgentUiNumberField("n", "N", 0, 10, 0)),
                Has.Some.Contains("step must be a positive number")
            );
            Assert.That(
                Errors(new AgentUiNumberField("n", "N", 0, 10, -1)),
                Has.Some.Contains("step must be a positive number")
            );
            Assert.That(
                Errors(new AgentUiNumberField("n", "N", 0, 10, 11)),
                Has.Some.Contains("step must not be larger than max - min")
            );
            Assert.That(
                Errors(new AgentUiNumberField("n", "N", 0, 10, Default: 11)),
                Has.Some.Contains("default must be between min and max")
            );
            Assert.That(
                Errors(new AgentUiNumberField("n", "N", 0, 10, Default: -1)),
                Has.Some.Contains("default must be between min and max")
            );
            Assert.That(
                Errors(
                    new AgentUiNumberField(
                        "n",
                        "N",
                        0,
                        10,
                        Unit: new string('u', AgentUiSurfaceLimits.MaxFormUnitLength + 1)
                    )
                ),
                Has.Some.Contains("unit exceeds")
            );
            Assert.That(Errors(new AgentUiNumberField("n", "N", -60, 0, 0.5, "dB", 0)), Is.Empty);

            // Colors and palettes.
            Assert.That(
                Errors(new AgentUiColorField("c", "C", "#12345")),
                Has.Some.Contains("default must be a color")
            );
            Assert.That(Errors(new AgentUiColorField("c", "C", "#AABBCCDD")), Is.Empty);
            Assert.That(
                Errors(new AgentUiPaletteField("p", "P", MaxColors: 0)),
                Has.Some.Contains("maxColors must be between 1 and")
            );
            Assert.That(
                Errors(new AgentUiPaletteField("p", "P", MaxColors: AgentUiSurfaceLimits.MaxFormPaletteColors + 1)),
                Has.Some.Contains("maxColors must be between 1 and")
            );
            Assert.That(
                Errors(new AgentUiPaletteField("p", "P", ["#111111", "#222222", "#333333"], 2)),
                Has.Some.Contains("default has more colors than maxColors")
            );
            Assert.That(
                Errors(new AgentUiPaletteField("p", "P", ["#111111", "blue"])),
                Has.Some.Contains("default[1] must be a color")
            );

            // Durations are seconds from zero, with min below max and the default between them.
            Assert.That(
                Errors(new AgentUiDurationField("d", "D", Min: 5, Max: 2)),
                Has.Some.Contains("min must be less than max")
            );
            Assert.That(
                Errors(new AgentUiDurationField("d", "D", Min: -1)),
                Has.Some.Contains("min must be a number of seconds")
            );
            Assert.That(
                Errors(new AgentUiDurationField("d", "D", Max: AgentUiSurfaceLimits.MaxKeyTimeSeconds + 1)),
                Has.Some.Contains("max must be a number of seconds")
            );
            Assert.That(
                Errors(new AgentUiDurationField("d", "D", 12, 0, 10)),
                Has.Some.Contains("default must be between min and max")
            );
            Assert.That(
                Errors(new AgentUiDurationField("d", "D", 0.2, 0.5)),
                Has.Some.Contains("default must be between min and max")
            );
            Assert.That(
                Errors(new AgentUiDurationField("d", "D", double.PositiveInfinity)),
                Has.Some.Contains("default must be a number of seconds")
            );

            // Fonts and text.
            Assert.That(
                Errors(new AgentUiFontField("f", "F", ["Inter"])),
                Has.Some.Contains("options must contain at least 2 font family names")
            );
            Assert.That(
                Errors(new AgentUiFontField("f", "F", ["Inter", "Inter"])),
                Has.Some.Contains("options[1] names 'Inter' twice")
            );
            Assert.That(
                Errors(new AgentUiFontField("f", "F", ["Inter", " "])),
                Has.Some.Contains("options[1] must not be empty")
            );
            Assert.That(
                Errors(new AgentUiFontField("f", "F", ["Inter", "Noto Sans"], "Arial")),
                Has.Some.Contains("default must be one of the field's options")
            );
            Assert.That(
                Errors(new AgentUiTextField("t", "T", MaxLength: 0)),
                Has.Some.Contains("maxLength must be between 1 and")
            );
            Assert.That(
                Errors(new AgentUiTextField("t", "T", MaxLength: AgentUiSurfaceLimits.MaxFormTextLength + 1)),
                Has.Some.Contains("maxLength must be between 1 and")
            );
            Assert.That(
                Errors(new AgentUiTextField("t", "T", "too long", MaxLength: 3)),
                Has.Some.Contains("default is longer than maxLength")
            );

            // Button labels.
            Assert.That(
                AgentUiSurfaceValidator.Validate(
                    new AgentUiSurface("s", "T", new AgentUiFormNode([new AgentUiToggleField("a", "A")], " "))
                ),
                Has.Some.Contains("submitLabel must not be blank")
            );
            Assert.That(
                AgentUiSurfaceValidator.Validate(
                    new AgentUiSurface(
                        "s",
                        "T",
                        new AgentUiFormNode(
                            [new AgentUiToggleField("a", "A")],
                            SkipLabel: new string('x', AgentUiSurfaceLimits.MaxFormLabelLength + 1)
                        )
                    )
                ),
                Has.Some.Contains("skipLabel exceeds")
            );
        });

        // One form per surface, so a stored answer names the only form.
        var twoForms = new AgentUiSurface(
            "s",
            "T",
            new AgentUiStackNode([
                new AgentUiFormNode([new AgentUiToggleField("a", "A")]),
                new AgentUiFormNode([new AgentUiToggleField("b", "B")]),
            ])
        );
        Assert.That(AgentUiSurfaceValidator.Validate(twoForms), Has.Some.Contains("children[1] is a second form"));

        string invalid =
            """{"surfaceId":"s","title":"T","version":1,"body":{"kind":"form","fields":[{"type":"number","id":"n","label":"N","min":1,"max":0}]}}""";
        string unknownType =
            """{"surfaceId":"s","title":"T","version":1,"body":{"kind":"form","fields":[{"type":"password","id":"p","label":"P"}]}}""";
        using var doc = JsonDocument.Parse(invalid);
        Assert.Multiple(() =>
        {
            Assert.That(AgentUiSurfaceCodec.TryDeserialize(invalid, out _), Is.False);
            Assert.That(AgentUiSurfaceCodec.TryReadPersisted(doc.RootElement, out _), Is.False);
            Assert.That(AgentUiSurfaceCodec.TryDeserialize(unknownType, out _), Is.False);
        });
    }

    [Test]
    public async Task SurfaceStateEventReadsOptionLinesFromOlderBuildsAndFormLines()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-ui-form-state-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            var store = new AgentThreadStore(directory.FullName);
            var thread = await store.CreateAsync(project, "claude", "Questions", AgentPermissionMode.Auto);
            var surfaceTurn = Guid.NewGuid();

            // A line as builds before forms wrote it reads as an option choice with no form state.
            string older =
                $$"""{"type":"uiSurfaceStateChanged","threadId":"{{thread.Id}}","turnId":null,"timestamp":"2026-11-28T10:00:00+00:00","surfaceTurnId":"{{surfaceTurn}}","toolCallId":"toolu_1","surfaceId":"looks","selectedOptionId":"warm"}""";
            var olderEntry = (AgentUiSurfaceStateChanged)
                JsonSerializer.Deserialize<AgentTimelineEvent>(older, AgentJson.Options)!;
            Assert.Multiple(() =>
            {
                Assert.That(olderEntry.SelectedOptionId, Is.EqualTo("warm"));
                Assert.That(olderEntry.FormValues, Is.Null);
                Assert.That(olderEntry.FormSkipped, Is.False);
                Assert.That(olderEntry.IsFormCompletion, Is.False);
            });

            // An option line is still written as it was.
            var option = new AgentUiSurfaceStateChanged(
                thread.Id,
                null,
                DateTimeOffset.UtcNow,
                surfaceTurn,
                "toolu_1",
                "looks",
                "cool"
            );
            Assert.That(
                JsonNode
                    .Parse(JsonSerializer.Serialize<AgentTimelineEvent>(option, AgentJson.Options))!
                    .AsObject()
                    .Select(pair => pair.Key),
                Is.EquivalentTo(
                    new[]
                    {
                        "type",
                        "threadId",
                        "timestamp",
                        "surfaceTurnId",
                        "toolCallId",
                        "surfaceId",
                        "selectedOptionId",
                    }
                )
            );

            using var values = JsonDocument.Parse(
                """{"threshold":-40,"accent":"#80FF0000","formats":["landscape"],"hold":2.5,"captions":true,"note":null}"""
            );
            var submitted = new AgentUiSurfaceStateChanged(
                thread.Id,
                null,
                DateTimeOffset.UtcNow,
                surfaceTurn,
                "toolu_2",
                "questions",
                null
            )
            {
                FormValues = values.RootElement.Clone(),
            };
            var skipped = new AgentUiSurfaceStateChanged(
                thread.Id,
                null,
                DateTimeOffset.UtcNow,
                surfaceTurn,
                "toolu_3",
                "later",
                null
            )
            {
                FormSkipped = true,
            };
            JsonObject submittedJson = JsonNode
                .Parse(JsonSerializer.Serialize<AgentTimelineEvent>(submitted, AgentJson.Options))!
                .AsObject();
            Assert.Multiple(() =>
            {
                Assert.That(submittedJson.ContainsKey("selectedOptionId"), Is.False);
                Assert.That(submittedJson.ContainsKey("formSkipped"), Is.False);
                Assert.That(submittedJson["formValues"]!["hold"]!.GetValue<double>(), Is.EqualTo(2.5));
                Assert.That(submitted.IsFormCompletion && skipped.IsFormCompletion, Is.True);
                // Answers compare by their JSON, not by the document holding them.
                Assert.That(
                    submitted with
                    {
                        FormValues = JsonDocument.Parse(values.RootElement.GetRawText()).RootElement,
                    },
                    Is.EqualTo(submitted)
                );
                Assert.That(
                    submitted with
                    {
                        FormValues = JsonDocument.Parse("""{"threshold":-41}""").RootElement,
                    },
                    Is.Not.EqualTo(submitted)
                );
            });

            await store.AppendAsync(project, submitted);
            string log = directory.GetFiles("*.jsonl", SearchOption.AllDirectories).Single().FullName;
            await File.AppendAllTextAsync(log, older + "\n");
            await store.AppendAsync(project, skipped);
            var read = await new AgentThreadStore(directory.FullName).ReadTimelineAsync(project, thread.Id);
            Assert.That(read, Is.EqualTo(new AgentTimelineEvent[] { submitted, olderEntry, skipped }));
            Assert.That(((AgentUiSurfaceStateChanged)read[2]).FormSkipped, Is.True);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
