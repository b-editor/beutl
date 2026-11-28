using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Agents;

namespace Beutl.Agents.Tests;

public sealed class AgentUiSurfaceTests
{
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
                new AgentUiMetricListNode(
                [
                    new AgentUiMetricItem("Clips", "12", "4 adjusted"),
                    new AgentUiMetricItem("Duration", "0:42.5")
                ]),
                new AgentUiCalloutNode("Highlights clip slightly at 0:12.", AgentUiSeverity.Warning, "Exposure check"),
                new AgentUiDividerNode(),
                new AgentUiActionListNode(
                [
                    new AgentUiActionListItem(
                        "Opening title",
                        "0:00.00 – 0:03.00",
                        "Layer 1",
                        new AgentUiNavigateAction("Jump", "beutl://time/1.5"))
                ])
            ], AgentUiOrientation.Vertical, 8),
            Actions:
            [
                new AgentUiNavigateAction("Go to 12s", "beutl://time/12", Primary: true),
                new AgentUiPromptAction("Fix exposure", "Lower highlights on the main clip by 10%"),
                new AgentUiCopyAction("Copy notes", "Highlights clip at 0:12")
            ]);

        Assert.That(AgentUiSurfaceValidator.Validate(surface), Is.Empty);

        string json = AgentUiSurfaceCodec.Serialize(surface);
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
        var surface = new AgentUiSurface(
            "s-1",
            "Status",
            new AgentUiTextNode("Everything looks good."));
        string envelope = JsonSerializer.Serialize(new
        {
            isSuccess = true,
            value = new
            {
                uiVersion = 1,
                surface = AgentUiSurfaceCodec.ToJsonElement(surface)
            }
        });

        Assert.That(AgentUiSurfaceCodec.TryParseFromToolOutput(envelope, out AgentUiSurface? parsed), Is.True);
        Assert.That(parsed!.SurfaceId, Is.EqualTo("s-1"));
        Assert.That(parsed.Title, Is.EqualTo("Status"));

        string errorEnvelope = JsonSerializer.Serialize(new
        {
            isSuccess = false,
            error = new { code = "validation_rejected", message = "Bad schema" }
        });
        Assert.That(AgentUiSurfaceCodec.TryParseFromToolOutput(errorEnvelope, out _), Is.False);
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
            Actions: [new AgentUiNavigateAction("Open", uri)]);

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
        Assert.That(AgentUiSurfaceValidator.Validate(deepSurface),
            Has.Some.Contains("maximum nesting depth"));

        AgentUiNode[] manyChildren = Enumerable.Range(0, AgentUiSurfaceLimits.MaxNodeCount + 2)
            .Select(i => (AgentUiNode)new AgentUiTextNode($"Item {i}"))
            .ToArray();
        var wideSurface = new AgentUiSurface("wide", "Wide", new AgentUiStackNode(manyChildren));
        Assert.That(AgentUiSurfaceValidator.Validate(wideSurface),
            Has.Some.Contains("maximum of"));
    }

    [TestCase("""{"surfaceId":"s","title":"T","body":{}}""")]
    [TestCase("""{"surfaceId":"s","title":"T","body":{"kind":"text","text":"Body"},"actions":[{"label":"Go"}]}""")]
    public void TryDeserializeReturnsFalseForMissingDiscriminators(string json)
    {
        Assert.That(AgentUiSurfaceCodec.TryDeserialize(json, out AgentUiSurface? surface), Is.False);
        Assert.That(surface, Is.Null);
        Assert.That(AgentUiSurfaceCodec.TryParseFromToolOutput(json, out _), Is.False);
    }

    [Test]
    public void ValidatorLimitsMetricAndActionListText()
    {
        string longTitle = new('t', AgentUiSurfaceLimits.MaxTitleLength + 1);
        string longText = new('x', AgentUiSurfaceLimits.MaxTextLength + 1);
        var surface = new AgentUiSurface(
            "long-text",
            "Long text",
            new AgentUiStackNode(
            [
                new AgentUiMetricListNode([new AgentUiMetricItem(longTitle, longText, longText)]),
                new AgentUiActionListNode([new AgentUiActionListItem(longTitle, longText, longTitle)])
            ]));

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
            new AgentUiStackNode(
            [
                new AgentUiMetricListNode([new AgentUiMetricItem("Clips", "12")]),
                new AgentUiActionListNode([new AgentUiActionListItem("Opening title")])
            ]));
        Assert.That(AgentUiSurfaceValidator.Validate(shortSurface), Is.Empty);
    }

    private static string SurfaceJson(int? version, string bodyKind = "text")
    {
        var surface = new JsonObject
        {
            ["surfaceId"] = "persisted",
            ["title"] = "Persisted card",
            ["body"] = new JsonObject { ["kind"] = bodyKind, ["text"] = "Saved by an earlier build." }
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
            // A surface without "version" predates every bump and is read as version 1, then upgraded.
            Assert.That(AgentUiSurfaceCodec.TryReadPersisted(unversioned.RootElement, out AgentUiSurface? legacy), Is.True);
            Assert.That(legacy?.Version, Is.EqualTo(AgentUiSurfaceLimits.CurrentSchemaVersion));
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
            Assert.That(AgentUiSurfaceValidator.Validate(new AgentUiSurface("s", "T", body, Version: AgentUiSurfaceLimits.MinSupportedSchemaVersion - 1)),
                Has.Some.Contains("Unsupported uiVersion"));
            Assert.That(AgentUiSurfaceValidator.Validate(new AgentUiSurface("s", "T", body, Version: AgentUiSurfaceLimits.CurrentSchemaVersion + 1)),
                Has.Some.Contains("Unsupported uiVersion"));
        });
    }

    [Test]
    public void EverySupportedOlderVersionHasAMigrationStep()
    {
        // Raising CurrentSchemaVersion without a step from the previous version would drop every saved card.
        for (int version = AgentUiSurfaceLimits.MinSupportedSchemaVersion; version < AgentUiSurfaceLimits.CurrentSchemaVersion; version++)
            Assert.That(AgentUiSurfaceMigrations.Steps.ContainsKey(version), Is.True, $"No migration step from version {version}.");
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
                surface["badge"] = surface["subtitle"]!.GetValue<string>().Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return surface;
            }
        };

        JsonObject upgraded = AgentUiSurfaceMigrations.Upgrade(JsonNode.Parse(SurfaceJson(1))!.AsObject(), 1, 3, steps)!;
        Assert.Multiple(() =>
        {
            Assert.That(calls, Is.EqualTo(new[] { 1, 2 }));
            Assert.That(upgraded["version"]!.GetValue<int>(), Is.EqualTo(3));
            Assert.That(upgraded["subtitle"]!.GetValue<string>(), Is.EqualTo("added by step 1"));
            Assert.That(upgraded["badge"]!.GetValue<string>(), Is.EqualTo("15"));
            Assert.That(AgentUiSurfaceMigrations.Upgrade(JsonNode.Parse(SurfaceJson(1))!.AsObject(), 1, 4, steps), Is.Null);
        });
    }

    [Test]
    public void ToolOutputReportsAnUnreadableSurfacePayload()
    {
        static string Envelope(int uiVersion, string surfaceJson)
            => $$$"""{"isSuccess":true,"value":{"uiVersion":{{{uiVersion}}},"surface":{{{surfaceJson}}}}}""";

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
                Assert.That(AgentUiSurfaceCodec.TryParseFromToolOutput(output, out AgentUiSurface? surface, out bool payload),
                    Is.EqualTo(parsed), output);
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
            new AgentUiPropertyEditorNode(
            [
                new AgentUiPropertyTarget(objectId, "Opacity", elementId, sceneId, "Title opacity"),
                new AgentUiPropertyTarget(objectId, "Width")
            ]));
        Assert.That(AgentUiSurfaceValidator.Validate(surface), Is.Empty);

        string json = AgentUiSurfaceCodec.Serialize(surface);
        JsonObject body = JsonNode.Parse(json)!["body"]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(body["kind"]!.GetValue<string>(), Is.EqualTo("propertyEditor"));
            Assert.That(body["targets"]![0]!["objectId"]!.GetValue<string>(), Is.EqualTo(objectId));
            Assert.That(body["targets"]![0]!["propertyName"]!.GetValue<string>(), Is.EqualTo("Opacity"));
            // Nothing but the ids, the names and the label is stored.
            Assert.That(body["targets"]![0]!.AsObject().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "objectId", "propertyName", "elementId", "sceneId", "label" }));
            Assert.That(body["targets"]![1]!.AsObject().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "objectId", "propertyName" }));
        });

        using var doc = JsonDocument.Parse(json);
        Assert.That(AgentUiSurfaceCodec.TryDeserialize(json, out AgentUiSurface? strict), Is.True);
        Assert.That(AgentUiSurfaceCodec.TryReadPersisted(doc.RootElement, out AgentUiSurface? persisted), Is.True);
        string envelope = $$$"""{"isSuccess":true,"value":{"uiVersion":{{{AgentUiSurfaceLimits.CurrentSchemaVersion}}},"surface":{{{json}}}}}""";
        Assert.That(AgentUiSurfaceCodec.TryParseFromToolOutput(envelope, out AgentUiSurface? fromTool), Is.True);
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

        IReadOnlyList<string> Errors(params AgentUiPropertyTarget[] targets)
            => AgentUiSurfaceValidator.Validate(new AgentUiSurface("s", "T", new AgentUiPropertyEditorNode(targets)));

        Assert.Multiple(() =>
        {
            Assert.That(Errors(), Has.Some.Contains("targets must contain at least one target"));
            Assert.That(AgentUiSurfaceValidator.Validate(new AgentUiSurface("s", "T", new AgentUiPropertyEditorNode(null!))),
                Has.Some.Contains("targets must contain at least one target"));
            Assert.That(Errors(Enumerable.Repeat(new AgentUiPropertyTarget(id, "Opacity"), AgentUiSurfaceLimits.MaxPropertyEditorTargets).ToArray()),
                Is.Empty);
            Assert.That(Errors(Enumerable.Repeat(new AgentUiPropertyTarget(id, "Opacity"), AgentUiSurfaceLimits.MaxPropertyEditorTargets + 1).ToArray()),
                Has.Some.Contains($"exceeds maximum of {AgentUiSurfaceLimits.MaxPropertyEditorTargets}"));
            Assert.That(Errors(new AgentUiPropertyTarget("not-a-guid", "Opacity")), Has.Some.Contains("targets[0].objectId"));
            Assert.That(Errors(new AgentUiPropertyTarget(Guid.Empty.ToString(), "Opacity")), Has.Some.Contains("targets[0].objectId"));
            Assert.That(Errors(new AgentUiPropertyTarget(null!, "Opacity")), Has.Some.Contains("targets[0].objectId"));
            Assert.That(Errors(new AgentUiPropertyTarget(id, "Opacity", ElementId: "12")), Has.Some.Contains("targets[0].elementId"));
            Assert.That(Errors(new AgentUiPropertyTarget(id, "Opacity", SceneId: "")), Has.Some.Contains("targets[0].sceneId"));
            Assert.That(Errors(new AgentUiPropertyTarget(id, " ")), Has.Some.Contains("targets[0].propertyName must not be empty"));
            Assert.That(Errors(new AgentUiPropertyTarget(id, longText)), Has.Some.Contains("targets[0].propertyName exceeds"));
            Assert.That(Errors(new AgentUiPropertyTarget(id, "Fill.Color")), Has.Some.Contains("targets[0].propertyName must be a property name"));
            Assert.That(Errors(new AgentUiPropertyTarget(id, "1Width")), Has.Some.Contains("targets[0].propertyName must be a property name"));
            Assert.That(Errors(new AgentUiPropertyTarget(id, "Opacity", Label: " ")), Has.Some.Contains("targets[0].label must not be blank"));
            Assert.That(Errors(new AgentUiPropertyTarget(id, "Opacity", Label: longText)), Has.Some.Contains("targets[0].label exceeds"));
            Assert.That(Errors(new AgentUiPropertyTarget(id, "Opacity"), null!), Has.Some.Contains("targets[1] must not be null"));
        });

        // An invalid card from an agent is rejected on both read paths rather than shown half-bound.
        string invalid = """{"surfaceId":"s","title":"T","version":1,"body":{"kind":"propertyEditor","targets":[{"objectId":"x","propertyName":"Opacity"}]}}""";
        using var doc = JsonDocument.Parse(invalid);
        Assert.Multiple(() =>
        {
            Assert.That(AgentUiSurfaceCodec.TryDeserialize(invalid, out _), Is.False);
            Assert.That(AgentUiSurfaceCodec.TryReadPersisted(doc.RootElement, out _), Is.False);
        });
    }

    private static AgentUiOption Option(string id, string? image = "/renders/option.png", AgentUiAction? action = null)
        => new(id, $"Option {id}", image!, Action: action);

    [Test]
    public void OptionGalleryAndCompareNodesRoundTripThroughStrictAndPersistedPaths()
    {
        var surface = new AgentUiSurface(
            "title-looks",
            "Title card looks",
            new AgentUiStackNode(
            [
                new AgentUiOptionGalleryNode(
                [
                    new AgentUiOption("warm", "Warm", "/renders/warm.png", "Orange glow", "A",
                        new AgentUiPromptAction("Use warm", "Apply the warm title look.")),
                    new AgentUiOption("cool", "Cool", "file:///renders/cool.png",
                        Action: new AgentUiNavigateAction("Show", "beutl://time/2")),
                    new AgentUiOption("mono", "Mono", "renders/mono.png")
                ]),
                new AgentUiCompareNode(
                    new AgentUiCompareImage("/renders/before.png", "Original"),
                    new AgentUiCompareImage("/renders/after.png"),
                    AgentUiCompareMode.SideBySide)
            ]));
        Assert.That(AgentUiSurfaceValidator.Validate(surface), Is.Empty);

        string json = AgentUiSurfaceCodec.Serialize(surface);
        JsonArray children = JsonNode.Parse(json)!["body"]!["children"]!.AsArray();
        Assert.Multiple(() =>
        {
            Assert.That(children[0]!["kind"]!.GetValue<string>(), Is.EqualTo("optionGallery"));
            Assert.That(children[0]!["options"]![0]!.AsObject().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "id", "title", "image", "detail", "badge", "action" }));
            Assert.That(children[1]!["kind"]!.GetValue<string>(), Is.EqualTo("compare"));
            Assert.That(children[1]!["mode"]!.GetValue<string>(), Is.EqualTo("sideBySide"));
            Assert.That(children[1]!["after"]!.AsObject().Select(pair => pair.Key), Is.EquivalentTo(new[] { "image" }));
        });

        using var doc = JsonDocument.Parse(json);
        Assert.That(AgentUiSurfaceCodec.TryDeserialize(json, out AgentUiSurface? strict), Is.True);
        Assert.That(AgentUiSurfaceCodec.TryReadPersisted(doc.RootElement, out AgentUiSurface? persisted), Is.True);
        string envelope = $$$"""{"isSuccess":true,"value":{"uiVersion":{{{AgentUiSurfaceLimits.CurrentSchemaVersion}}},"surface":{{{json}}}}}""";
        Assert.That(AgentUiSurfaceCodec.TryParseFromToolOutput(envelope, out AgentUiSurface? fromTool), Is.True);
        var expected = (AgentUiStackNode)surface.Body;
        foreach (AgentUiSurface? restored in new[] { strict, persisted, fromTool })
        {
            var stack = (AgentUiStackNode)restored!.Body;
            Assert.That(((AgentUiOptionGalleryNode)stack.Children[0]).Options,
                Is.EqualTo(((AgentUiOptionGalleryNode)expected.Children[0]).Options));
            Assert.That(stack.Children[1], Is.EqualTo(expected.Children[1]));
        }

        // An unversioned surface from before uiVersion existed reads the new kinds as well.
        string unversioned = """{"surfaceId":"s","title":"T","body":{"kind":"compare","before":{"image":"/a.png"},"after":{"image":"/b.png"}}}""";
        using var legacy = JsonDocument.Parse(unversioned);
        Assert.That(AgentUiSurfaceCodec.TryReadPersisted(legacy.RootElement, out AgentUiSurface? legacySurface), Is.True);
        Assert.That(((AgentUiCompareNode)legacySurface!.Body).Mode, Is.EqualTo(AgentUiCompareMode.Split));
    }

    [Test]
    public void ValidatorRejectsMalformedOptionGalleries()
    {
        string longText = new('x', AgentUiSurfaceLimits.MaxTitleLength + 1);

        IReadOnlyList<string> Errors(params AgentUiOption[] options)
            => AgentUiSurfaceValidator.Validate(new AgentUiSurface("s", "T", new AgentUiOptionGalleryNode(options)));

        AgentUiOption[] Options(int count) => Enumerable.Range(0, count).Select(i => Option($"o{i}")).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(Errors(Options(AgentUiSurfaceLimits.MinGalleryOptions)), Is.Empty);
            Assert.That(Errors(Options(AgentUiSurfaceLimits.MaxGalleryOptions)), Is.Empty);
            Assert.That(Errors(Options(AgentUiSurfaceLimits.MinGalleryOptions - 1)),
                Has.Some.Contains($"options must contain at least {AgentUiSurfaceLimits.MinGalleryOptions} options"));
            Assert.That(AgentUiSurfaceValidator.Validate(new AgentUiSurface("s", "T", new AgentUiOptionGalleryNode(null!))),
                Has.Some.Contains("options must contain at least"));
            Assert.That(Errors(Options(AgentUiSurfaceLimits.MaxGalleryOptions + 1)),
                Has.Some.Contains($"options exceeds maximum of {AgentUiSurfaceLimits.MaxGalleryOptions}"));

            Assert.That(Errors(Option("a"), Option("a")), Has.Some.Contains("options[1].id 'a' is used by another option"));
            Assert.That(Errors(Option(" "), Option("b")), Has.Some.Contains("options[0].id must not be empty"));
            Assert.That(Errors(Option(longText), Option("b")), Has.Some.Contains("options[0].id exceeds"));
            Assert.That(Errors(Option("a") with { Title = "" }, Option("b")), Has.Some.Contains("options[0].title must not be empty"));
            Assert.That(Errors(Option("a") with { Detail = new string('x', AgentUiSurfaceLimits.MaxTextLength + 1) }, Option("b")),
                Has.Some.Contains("options[0].detail exceeds"));
            Assert.That(Errors(Option("a"), null!), Has.Some.Contains("options[1] must not be null"));

            // Every option needs a local image; the Agent tab never fetches remote or inline images.
            Assert.That(Errors(Option("a", image: null), Option("b")), Has.Some.Contains("options[0].image must not be empty"));
            Assert.That(Errors(Option("a", image: ""), Option("b")), Has.Some.Contains("options[0].image must not be empty"));
            Assert.That(Errors(Option("a", image: "https://example.com/a.png"), Option("b")),
                Has.Some.Contains("options[0].image must be a local image file path"));
            Assert.That(Errors(Option("a", image: "data:image/png;base64,AAAA"), Option("b")),
                Has.Some.Contains("options[0].image must be a local image file path"));
            Assert.That(Errors(Option("a", image: @"C:\renders\a.png"), Option("b", image: "file:///renders/b.png")), Is.Empty);

            Assert.That(Errors(Option("a", action: new AgentUiCopyAction("Copy", "x")), Option("b")),
                Has.Some.Contains("options[0].action must be a navigate or sendPrompt action"));
            Assert.That(Errors(Option("a", action: new AgentUiNavigateAction("Go", "https://example.com")), Option("b")),
                Has.Some.Contains("options[0].action.uri"));
        });

        // Option ids are unique across the surface, so a stored choice names one option.
        var twoGalleries = new AgentUiSurface("s", "T", new AgentUiStackNode(
        [
            new AgentUiOptionGalleryNode([Option("a"), Option("b")]),
            new AgentUiOptionGalleryNode([Option("b"), Option("c")])
        ]));
        Assert.That(AgentUiSurfaceValidator.Validate(twoGalleries), Has.Some.Contains("children[1].options[0].id 'b'"));

        string invalid = """{"surfaceId":"s","title":"T","version":1,"body":{"kind":"optionGallery","options":[{"id":"a","title":"A","image":"/a.png"}]}}""";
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
        IReadOnlyList<string> Errors(AgentUiCompareImage? before, AgentUiCompareImage? after)
            => AgentUiSurfaceValidator.Validate(new AgentUiSurface("s", "T", new AgentUiCompareNode(before!, after!)));

        var valid = new AgentUiCompareImage("/renders/a.png");
        Assert.Multiple(() =>
        {
            Assert.That(Errors(valid, valid with { Label = "Graded" }), Is.Empty);
            Assert.That(Errors(null, valid), Has.Some.Contains("body.before is required"));
            Assert.That(Errors(valid, new AgentUiCompareImage("")), Has.Some.Contains("body.after.image must not be empty"));
            Assert.That(Errors(valid, new AgentUiCompareImage("http://example.com/b.png")),
                Has.Some.Contains("body.after.image must be a local image file path"));
            Assert.That(Errors(valid with { Label = " " }, valid), Has.Some.Contains("body.before.label must not be blank"));
            Assert.That(Errors(valid with { Label = new string('x', AgentUiSurfaceLimits.MaxTitleLength + 1) }, valid),
                Has.Some.Contains("body.before.label exceeds"));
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
            new AgentUiStackNode(
            [
                new AgentUiEasingNode(Spline: [0.22, 1, 0.36, 1],
                    Target: new AgentUiEasingTarget(objectId, "Width", elementId, KeyFrameIndex: 1), Label: "Title slide-in"),
                new AgentUiEasingNode("BackEaseOut",
                    Target: new AgentUiEasingTarget(objectId, "Height", KeyTimeSeconds: 0.4)),
                new AgentUiEasingNode("LinearEasing")
            ]));
        Assert.That(AgentUiSurfaceValidator.Validate(surface), Is.Empty);

        string json = AgentUiSurfaceCodec.Serialize(surface);
        JsonArray children = JsonNode.Parse(json)!["body"]!["children"]!.AsArray();
        Assert.Multiple(() =>
        {
            Assert.That(children.Select(child => child!["kind"]!.GetValue<string>()), Has.All.EqualTo("easing"));
            Assert.That(children[0]!.AsObject().Select(pair => pair.Key), Is.EquivalentTo(new[] { "kind", "spline", "target", "label" }));
            Assert.That(children[0]!["spline"]!.AsArray().Select(value => value!.GetValue<double>()), Is.EqualTo(new[] { 0.22, 1, 0.36, 1 }));
            // Only the ids, the name and which keyframe are stored; nothing live.
            Assert.That(children[0]!["target"]!.AsObject().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "objectId", "propertyName", "elementId", "keyFrameIndex" }));
            Assert.That(children[1]!["preset"]!.GetValue<string>(), Is.EqualTo("BackEaseOut"));
            Assert.That(children[1]!["target"]!["keyTimeSeconds"]!.GetValue<double>(), Is.EqualTo(0.4));
            Assert.That(children[2]!.AsObject().Select(pair => pair.Key), Is.EquivalentTo(new[] { "kind", "preset" }));
        });

        using var doc = JsonDocument.Parse(json);
        Assert.That(AgentUiSurfaceCodec.TryDeserialize(json, out AgentUiSurface? strict), Is.True);
        Assert.That(AgentUiSurfaceCodec.TryReadPersisted(doc.RootElement, out AgentUiSurface? persisted), Is.True);
        string envelope = $$$"""{"isSuccess":true,"value":{"uiVersion":{{{AgentUiSurfaceLimits.CurrentSchemaVersion}}},"surface":{{{json}}}}}""";
        Assert.That(AgentUiSurfaceCodec.TryParseFromToolOutput(envelope, out AgentUiSurface? fromTool), Is.True);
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

        // An unversioned surface from before uiVersion existed reads the new kind as well.
        string unversioned = """{"surfaceId":"s","title":"T","body":{"kind":"easing","preset":"SineEaseInOut"}}""";
        using var legacy = JsonDocument.Parse(unversioned);
        Assert.That(AgentUiSurfaceCodec.TryReadPersisted(legacy.RootElement, out AgentUiSurface? legacySurface), Is.True);
        Assert.That(((AgentUiEasingNode)legacySurface!.Body).Preset, Is.EqualTo("SineEaseInOut"));
    }

    [Test]
    public void ValidatorRejectsMalformedEasingNodes()
    {
        string id = Guid.NewGuid().ToString("D");
        string longText = new('x', AgentUiSurfaceLimits.MaxTitleLength + 1);
        var target = new AgentUiEasingTarget(id, "Opacity", KeyFrameIndex: 0);

        IReadOnlyList<string> Errors(AgentUiEasingNode node)
            => AgentUiSurfaceValidator.Validate(new AgentUiSurface("s", "T", node));

        Assert.Multiple(() =>
        {
            Assert.That(Errors(new AgentUiEasingNode("CubicEaseOut", Target: target)), Is.Empty);
            Assert.That(Errors(new AgentUiEasingNode("HoldEasing", Target: target with { KeyFrameIndex = null, KeyTimeSeconds = -1.5 })), Is.Empty);
            Assert.That(Errors(new AgentUiEasingNode(Spline: [0, -2, 1, 3])), Is.Empty);

            // The curve: exactly one of a known preset or four spline numbers.
            Assert.That(Errors(new AgentUiEasingNode()), Has.Some.Contains("body must give the curve as a preset or a spline"));
            Assert.That(Errors(new AgentUiEasingNode("CubicEaseOut", [0, 0, 1, 1])), Has.Some.Contains("either a preset or a spline, not both"));
            Assert.That(Errors(new AgentUiEasingNode("EaseOutCubic")), Has.Some.Contains("body.preset 'EaseOutCubic' is not a Beutl easing"));
            Assert.That(Errors(new AgentUiEasingNode("cubicEaseOut")), Has.Some.Contains("is not a Beutl easing"));
            Assert.That(Errors(new AgentUiEasingNode("SplineEasing")), Has.Some.Contains("is not a Beutl easing"));
            Assert.That(Errors(new AgentUiEasingNode("Beutl.Animation.Easings.CubicEaseOut")), Has.Some.Contains("is not a Beutl easing"));
            Assert.That(Errors(new AgentUiEasingNode(Spline: [0.2, 0.1, 0.3])), Has.Some.Contains("body.spline must be four numbers"));
            Assert.That(Errors(new AgentUiEasingNode(Spline: [0.2, 0.1, 0.3, 1, 0])), Has.Some.Contains("body.spline must be four numbers"));
            Assert.That(Errors(new AgentUiEasingNode(Spline: [1.2, 0, 0.5, 1])), Has.Some.Contains("body.spline[0] is an x coordinate"));
            Assert.That(Errors(new AgentUiEasingNode(Spline: [0.2, 0, -0.1, 1])), Has.Some.Contains("body.spline[2] is an x coordinate"));
            Assert.That(Errors(new AgentUiEasingNode(Spline: [0.2, double.NaN, 0.5, 1])), Has.Some.Contains("body.spline[1] must be a finite number"));
            Assert.That(Errors(new AgentUiEasingNode(Spline: [0.2, 0, 0.5, double.PositiveInfinity])), Has.Some.Contains("body.spline[3] must be a finite number"));
            Assert.That(Errors(new AgentUiEasingNode(Spline: [0.2, 11, 0.5, 1])), Has.Some.Contains("body.spline[1] must be between"));
            Assert.That(Errors(new AgentUiEasingNode("LinearEasing", Label: " ")), Has.Some.Contains("body.label must not be blank"));
            Assert.That(Errors(new AgentUiEasingNode("LinearEasing", Label: longText)), Has.Some.Contains("body.label exceeds"));

            // The target: ids, a property name, and exactly one way to name the keyframe.
            Assert.That(Errors(new AgentUiEasingNode("LinearEasing", Target: target with { ObjectId = "x" })), Has.Some.Contains("body.target.objectId"));
            Assert.That(Errors(new AgentUiEasingNode("LinearEasing", Target: target with { ObjectId = Guid.Empty.ToString() })), Has.Some.Contains("body.target.objectId"));
            Assert.That(Errors(new AgentUiEasingNode("LinearEasing", Target: target with { ElementId = "12" })), Has.Some.Contains("body.target.elementId"));
            Assert.That(Errors(new AgentUiEasingNode("LinearEasing", Target: target with { SceneId = "" })), Has.Some.Contains("body.target.sceneId"));
            Assert.That(Errors(new AgentUiEasingNode("LinearEasing", Target: target with { PropertyName = " " })), Has.Some.Contains("body.target.propertyName must not be empty"));
            Assert.That(Errors(new AgentUiEasingNode("LinearEasing", Target: target with { PropertyName = "Transform.X" })), Has.Some.Contains("body.target.propertyName must be a property name"));
            Assert.That(Errors(new AgentUiEasingNode("LinearEasing", Target: target with { KeyFrameIndex = null })), Has.Some.Contains("with keyFrameIndex or keyTimeSeconds"));
            Assert.That(Errors(new AgentUiEasingNode("LinearEasing", Target: target with { KeyTimeSeconds = 1 })), Has.Some.Contains("not both"));
            Assert.That(Errors(new AgentUiEasingNode("LinearEasing", Target: target with { KeyFrameIndex = -1 })), Has.Some.Contains("body.target.keyFrameIndex must be between"));
            Assert.That(Errors(new AgentUiEasingNode("LinearEasing", Target: target with { KeyFrameIndex = AgentUiSurfaceLimits.MaxKeyFrameIndex + 1 })), Has.Some.Contains("body.target.keyFrameIndex must be between"));
            Assert.That(Errors(new AgentUiEasingNode("LinearEasing", Target: target with { KeyFrameIndex = null, KeyTimeSeconds = double.NaN })), Has.Some.Contains("body.target.keyTimeSeconds"));
            Assert.That(Errors(new AgentUiEasingNode("LinearEasing", Target: target with { KeyFrameIndex = null, KeyTimeSeconds = 1e9 })), Has.Some.Contains("body.target.keyTimeSeconds"));
        });

        // An invalid card from an agent is rejected on both read paths rather than drawn with a guessed curve.
        string invalid = """{"surfaceId":"s","title":"T","version":1,"body":{"kind":"easing","preset":"EaseOutQuint"}}""";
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
            var entry = new AgentUiSurfaceStateChanged(thread.Id, null, DateTimeOffset.UtcNow, surfaceTurn, "toolu_1", "title-looks", "warm");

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
}
