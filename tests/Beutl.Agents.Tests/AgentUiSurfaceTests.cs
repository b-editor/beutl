using System.Text.Json;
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
}
