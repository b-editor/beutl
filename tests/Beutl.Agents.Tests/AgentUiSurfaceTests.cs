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
}
