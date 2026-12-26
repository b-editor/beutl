using System.Text.Json.Nodes;
using Beutl.RemoteControl;

namespace Beutl.RemoteControl.Tests;

// The mobile apps generate their types from docs/remote-control/protocol.schema.json, so it must match the C# types.
public sealed class RemoteProtocolSchemaTests
{
    private const string UpdateVariable = "BEUTL_UPDATE_REMOTE_SCHEMA";

    [Test]
    public void TheCommittedSchemaMatchesTheMessageTypes()
    {
        string path = Path.Combine(FindRepositoryRoot(), "docs", "remote-control", RemoteProtocolSchema.FileName);
        string actual = RemoteProtocolSchema.Generate();

        if (Environment.GetEnvironmentVariable(UpdateVariable) == "1")
        {
            File.WriteAllText(path, actual);
            Assert.Pass($"Wrote {path}. Review the diff and commit it with the change.");
        }

        string expected = File.Exists(path) ? File.ReadAllText(path).ReplaceLineEndings("\n") : "";
        Assert.That(
            actual,
            Is.EqualTo(expected),
            $"""
            The remote control message types changed, so {path} is out of date. The mobile apps generate their types
            from it. Regenerate it and commit it with the change:

              {UpdateVariable}=1 dotnet test tests/Beutl.RemoteControl.Tests --filter "FullyQualifiedName~RemoteProtocolSchemaTests"
            """
        );
    }

    [Test]
    public void EveryFrameAndMessageIsANamedDefinition()
    {
        var definitions = JsonNode.Parse(RemoteProtocolSchema.Generate())!["$defs"]!.AsObject();

        Assert.That(
            definitions.Select(pair => pair.Key),
            Is.SupersetOf(
                new[]
                {
                    "RemoteFrame",
                    "RemoteHelloFrame",
                    "RemoteWelcomeFrame",
                    "RemoteRejectFrame",
                    "RemoteSealedFrame",
                    "RemoteSessionMessage",
                    "RemoteOpenMessage",
                    "RemoteOpenedMessage",
                    "RemoteDataMessage",
                    "RemoteAckMessage",
                    "RemoteCloseMessage",
                    "RemoteInitializeParams",
                    "RemoteInitializeResult",
                    "RemotePeerInfo",
                    "RemoteRejectReason",
                }
            )
        );
        Assert.That(
            definitions["RemoteHelloFrame"]!["properties"]!["type"]!["const"]!.GetValue<string>(),
            Is.EqualTo("hello")
        );
        Assert.That(
            definitions["RemoteOpenMessage"]!["properties"]!["resume"]!["$ref"]!.GetValue<string>(),
            Is.EqualTo("#/$defs/RemoteResume")
        );
    }

    // The code generators of the mobile apps follow no others.
    [Test]
    public void EveryReferenceNamesADefinition()
    {
        var schema = JsonNode.Parse(RemoteProtocolSchema.Generate())!;
        var definitions = schema["$defs"]!.AsObject().Select(pair => $"#/$defs/{pair.Key}").ToHashSet();
        var references = ReferencesIn(schema).ToArray();
        Assert.That(references, Is.Not.Empty);
        Assert.That(references.Where(reference => !definitions.Contains(reference)), Is.Empty);

        static IEnumerable<string> ReferencesIn(JsonNode? node) =>
            node switch
            {
                JsonObject schema => schema.SelectMany(member =>
                    member is { Key: "$ref", Value: JsonValue reference }
                        ? [reference.GetValue<string>()]
                        : ReferencesIn(member.Value)
                ),
                JsonArray items => items.SelectMany(ReferencesIn),
                _ => [],
            };
    }

    [Test]
    public void MembersWrittenOnlyWhenSetAreNotRequired()
    {
        var definitions = JsonNode.Parse(RemoteProtocolSchema.Generate())!["$defs"]!.AsObject();

        // An error notice outside a turn is stored without a turnId.
        var required = definitions["AgentErrorNotice"]!["required"]!.AsArray().Select(node => node!.GetValue<string>());
        Assert.That(required, Does.Not.Contain("turnId"));
        Assert.That(required, Does.Contain("threadId"));
        var surface = definitions["AgentUiSurfaceStateChanged"]!["required"]!
            .AsArray()
            .Select(node => node!.GetValue<string>());
        Assert.That(surface, Does.Not.Contain("selectedOptionId"));
    }

    [Test]
    public void AnOptionalEnumMemberStillNamesItsValues()
    {
        var definitions = JsonNode.Parse(RemoteProtocolSchema.Generate())!["$defs"]!.AsObject();

        // diagnosticKind defaults to null; the default must not stand in for the names it can take.
        var kind = definitions["AgentErrorNotice"]!["properties"]!["diagnosticKind"]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(
                kind["enum"]!.AsArray().Select(node => node?.GetValue<string>()),
                Does.Contain("authRequired").And.Contain(null)
            );
            Assert.That(
                kind["type"]!.AsArray().Select(node => node!.GetValue<string>()),
                Is.EqualTo(new[] { "string", "null" })
            );
            Assert.That(kind.ContainsKey("default"), Is.True);
            Assert.That(
                definitions["AgentErrorNotice"]!["required"]!.AsArray().Select(node => node!.GetValue<string>()),
                Does.Not.Contain("diagnosticKind")
            );
        });
    }

    [Test]
    public void AnOptionalReferenceToANamedEnumTakesNull()
    {
        var definitions = JsonNode.Parse(RemoteProtocolSchema.Generate())!["$defs"]!.AsObject();

        // threads/create's permissionMode is nullable, as is any optional named value.
        var mode = definitions["RemoteThreadCreateParams"]!["properties"]!["permissionMode"]!.AsObject();
        Assert.That(
            mode["anyOf"]?.ToJsonString(),
            Is.EqualTo("""[{"$ref":"#/$defs/RemotePermissionMode"},{"type":"null"}]""")
        );
    }

    [Test]
    public void AThreadRewindNotificationNamesTheRewoundAndKeptTurns()
    {
        var definitions = JsonNode.Parse(RemoteProtocolSchema.Generate())!["$defs"]!.AsObject();
        var definition = definitions["RemoteThreadRewound"]!.AsObject();
        var properties = definition["properties"]!.AsObject();
        var required = definition["required"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(required, Does.Contain("threadId"));
            Assert.That(required, Does.Contain("rewoundTurnId"));
            Assert.That(required, Does.Not.Contain("throughTurnId"));
            Assert.That(properties.ContainsKey("throughTurnId"), Is.True);
            Assert.That(
                properties["throughTurnId"]!["type"]!.AsArray().Select(node => node!.GetValue<string>()),
                Is.EqualTo(new[] { "string", "null" })
            );
        });
    }

    private static string FindRepositoryRoot()
    {
        for (
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            directory is not null;
            directory = directory.Parent
        )
        {
            if (File.Exists(Path.Combine(directory.FullName, "Beutl.slnx")))
                return directory.FullName;
        }
        throw new DirectoryNotFoundException("Beutl.slnx was not found above the test output.");
    }
}
