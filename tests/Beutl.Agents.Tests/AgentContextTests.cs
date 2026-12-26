using System.Text.Json;

namespace Beutl.Agents.Tests;

public sealed class AgentContextTests
{
    [Test]
    public void SnapshotsWithoutMentionsKeepTheExistingJsonShape()
    {
        var snapshot = new AgentContextSnapshot(
            "instance",
            "project.bproj",
            "Demo",
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            [],
            []
        );
        var json = AgentJson.ToElement(snapshot);

        Assert.That(json.TryGetProperty("mentions", out _), Is.False);
        Assert.That(AgentJson.Read<AgentContextSnapshot>(json).Mentions, Is.Null);
    }

    [Test]
    public void SnapshotsWithoutOutsideEditsKeepTheExistingJsonShape()
    {
        var snapshot = new AgentContextSnapshot(
            "instance",
            "project.bproj",
            "Demo",
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            [],
            []
        );
        var json = AgentJson.ToElement(snapshot);

        Assert.Multiple(() =>
        {
            Assert.That(json.TryGetProperty("mentions", out _), Is.False);
            Assert.That(json.TryGetProperty("editsSinceLastTurn", out _), Is.False);
            Assert.That(json.TryGetProperty("undoneSelfEditsCount", out _), Is.False);
            var read = AgentJson.Read<AgentContextSnapshot>(json);
            Assert.That(read.Mentions, Is.Null);
            Assert.That(read.EditsSinceLastTurn, Is.Null);
            Assert.That(read.UndoneSelfEditsCount, Is.Null);
        });
    }

    [Test]
    public void OutsideEditsAndUndoneSelfEditsRoundTripThroughJson()
    {
        var edits = new[]
        {
            new AgentManualEditSummary("42", "User retime", "user", ["Element 'Title': Start 0s -> 2s"], "User"),
            new AgentManualEditSummary(
                "43",
                "Other agent",
                "agent_turn",
                ["Element 'Title': Opacity 1 -> 0.5"],
                "thread-id"
            ),
        };
        var snapshot = new AgentContextSnapshot(
            "instance",
            "project.bproj",
            "Demo",
            "scene",
            "Scene",
            1920,
            1080,
            24,
            10,
            0,
            [],
            [],
            EditsSinceLastTurn: edits,
            UndoneSelfEditsCount: 2
        );

        var json = AgentJson.ToElement(snapshot);
        var read = AgentJson.Read<AgentContextSnapshot>(json);

        Assert.Multiple(() =>
        {
            Assert.That(json.TryGetProperty("editsSinceLastTurn", out _), Is.True);
            Assert.That(json.TryGetProperty("undoneSelfEditsCount", out _), Is.True);
            (string, string?, string, string?)[] expected =
            [
                .. edits.Select(edit => (edit.TransactionId, edit.Name, edit.OriginKind, edit.OriginDetail)),
            ];
            Assert.That(
                read.EditsSinceLastTurn!.Select(edit =>
                    (edit.TransactionId, edit.Name, edit.OriginKind, edit.OriginDetail)
                ),
                Is.EqualTo(expected)
            );
            Assert.That(
                read.EditsSinceLastTurn!.SelectMany(edit => edit.Changes),
                Is.EqualTo(edits.SelectMany(edit => edit.Changes))
            );
            Assert.That(read.UndoneSelfEditsCount, Is.EqualTo(2));
        });
    }

    [Test]
    public void LegacyElementMentionsKeepTheirJsonShape()
    {
        using var json = JsonDocument.Parse(
            """
            {"kind":"element","name":"Title","targetId":"element-id","token":"@Title","sceneId":"scene-id"}
            """
        );
        var mention = AgentJson.Read<AgentContextMention>(json.RootElement);

        Assert.That(
            mention,
            Is.EqualTo(
                new AgentContextMention(
                    AgentContextMentionKind.Element,
                    "Title",
                    "element-id",
                    Token: "@Title",
                    SceneId: "scene-id"
                )
            )
        );
        Assert.That(JsonElement.DeepEquals(AgentJson.ToElement(mention), json.RootElement), Is.True);
    }

    [Test]
    public void MentionTokensRequireAWhitespaceBoundaryAndCanFilterByRelativePath()
    {
        Assert.That(AgentComposerToken.TryFind("user@example.com", 9, out _), Is.False);
        const string prompt = "look at @assets/clip.mp4 now";
        int caret = prompt.IndexOf("clip.mp4", StringComparison.Ordinal) + 4;
        Assert.That(AgentComposerToken.TryFind(prompt, caret, out var token), Is.True);
        Assert.That(token.Prefix, Is.EqualTo("assets/clip"));
        Assert.That(prompt[token.Start..token.End], Is.EqualTo("@assets/clip.mp4"));
        Assert.That(
            AgentComposerToken.InvokedNames("@assets/clip.mp4 /review $edit"),
            Is.EqualTo(new[] { "review", "edit" })
        );
    }
}
