using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Beutl.Agents;

namespace Beutl.Agents.Tests;

// Version 1 of the agent's saved formats. A change that breaks one of these fixtures needs a new version and a reader
// that keeps reading this one.
public sealed class AgentFormatVersion1Tests
{
    [Test]
    public void EveryTimelineEventTypeReadsBackToTheSameJson()
    {
        var types = new HashSet<string>();
        foreach (string line in File.ReadLines(Fixture("agent-thread-v1.jsonl")))
        {
            var entry = JsonSerializer.Deserialize<AgentTimelineEvent>(line, AgentJson.Options)!;
            Assert.That(
                JsonNode.DeepEquals(JsonSerializer.SerializeToNode(entry, AgentJson.Options), JsonNode.Parse(line)),
                Is.True,
                line
            );
            types.Add(JsonNode.Parse(line)!["type"]!.GetValue<string>());
        }
        Assert.That(types, Is.EquivalentTo(Discriminators(typeof(AgentTimelineEvent))));
    }

    [Test]
    public void EverySurfacePartReadsBackFromItsToolOutputToTheSameJson()
    {
        string output = File.ReadAllText(Fixture("agent-ui-present-v1.json"));
        Assert.That(AgentUiSurfaceCodec.TryParseFromToolOutput(output, out AgentUiSurface? surface, out _), Is.True);
        var saved = JsonNode.Parse(output)!["value"]!["surface"]!;
        Assert.That(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(surface, AgentJson.Options), saved), Is.True);

        var kinds = new HashSet<string>();
        var types = new HashSet<string>();
        Collect(saved, kinds, types);
        Assert.That(kinds, Is.SupersetOf(Discriminators(typeof(AgentUiNode))));
        Assert.That(
            types,
            Is.SupersetOf(Discriminators(typeof(AgentUiFormField)).Concat(Discriminators(typeof(AgentUiAction))))
        );
    }

    [Test]
    public async Task TheIndexAndDraftsReadBackToTheSameJsonWhereTheStoreKeepsThem()
    {
        string index = File.ReadAllText(Fixture("agent-index-v1.json"));
        string drafts = File.ReadAllText(Fixture("agent-drafts-v1.json"));
        var threads = JsonSerializer.Deserialize<List<AgentThreadMetadata>>(index, AgentJson.Options);
        var entries = JsonSerializer.Deserialize<Dictionary<string, AgentDraftEntry>>(drafts, AgentJson.Options);
        Assert.That(
            JsonNode.DeepEquals(JsonSerializer.SerializeToNode(threads, AgentJson.Options), JsonNode.Parse(index)),
            Is.True
        );
        Assert.That(
            JsonNode.DeepEquals(JsonSerializer.SerializeToNode(entries, AgentJson.Options), JsonNode.Parse(drafts)),
            Is.True
        );

        var directory = Directory.CreateTempSubdirectory("beutl-agent-format-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            var store = new AgentThreadStore(directory.FullName);
            string folder = store.ProjectDirectory(project);
            Directory.CreateDirectory(folder);
            File.Copy(Fixture("agent-index-v1.json"), Path.Combine(folder, "index.json"));
            File.Copy(Fixture("agent-drafts-v1.json"), Path.Combine(folder, "drafts.json"));

            var listed = await store.ListAsync(project);
            Assert.That(
                listed.Select(thread => (thread.Title, thread.PermissionMode, thread.Version)),
                Is.EqualTo(
                    new[]
                    {
                        ("Opening trim", AgentPermissionMode.AutoAcceptEdits, 1),
                        ("New thread", AgentPermissionMode.Supervised, 1),
                    }
                )
            );
            var draft = await new AgentDraftStore(directory.FullName).LoadByKeyAsync(
                project,
                AgentDraftStore.Key(listed[0].Id)
            );
            Assert.That(
                draft.Draft!.Attachments.Select(file => file.MediaType),
                Is.EqualTo(new[] { "text/plain", null })
            );
            Assert.That(draft.History, Has.Length.EqualTo(2));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task RowsOfANewerBuildKeepTheirVersionAndMembersAndUnknownNamesReadAsDefaults()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-format-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            var store = new AgentThreadStore(directory.FullName);
            string folder = store.ProjectDirectory(project);
            Directory.CreateDirectory(folder);
            Guid id = Guid.NewGuid();
            Guid turn = Guid.NewGuid();
            await File.WriteAllTextAsync(
                Path.Combine(folder, "index.json"),
                $$$"""
                [{"id":"{{{id}}}","providerId":"codex","title":"Newer","createdAt":"2026-12-01T00:00:00+00:00",
                  "updatedAt":"2026-12-01T00:00:00+00:00","permissionMode":"askEveryTime","folder":"Reviews","version":2}]
                """
            );
            await File.WriteAllTextAsync(
                Path.Combine(folder, $"{id:N}.jsonl"),
                $$$"""
                {"type":"toolCallUpdated","toolCallId":"call","status":"waitingForReview","threadId":"{{{id}}}","turnId":"{{{turn}}}","timestamp":"2026-12-01T00:00:01+00:00"}

                """
            );
            await File.WriteAllTextAsync(
                Path.Combine(folder, "drafts.json"),
                $$$"""
                {"{{{AgentDraftStore.Key(
                    id
                )}}}":{"draft":null,"history":["Older"],"pinnedPrompts":["Keep"],"version":2}}
                """
            );

            var thread = (await store.ListAsync(project)).Single();
            Assert.That((thread.PermissionMode, thread.Version), Is.EqualTo((default(AgentPermissionMode), 2)));
            Assert.That(
                ((AgentToolCallUpdated)(await store.ReadTimelineAsync(project, id)).Single()).Status,
                Is.EqualTo(default(AgentToolStatus))
            );
            await store.SetPinnedAsync(project, id, true);
            await new AgentDraftStore(directory.FullName).RecordPromptAsync(project, id, "Newest");

            var row = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "index.json")))![0]!;
            var entry = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "drafts.json")))![
                AgentDraftStore.Key(id)
            ]!;
            Assert.Multiple(() =>
            {
                Assert.That((string?)row["folder"], Is.EqualTo("Reviews"));
                Assert.That((int?)row["version"], Is.EqualTo(2));
                Assert.That((bool?)row["isPinned"], Is.True);
                Assert.That(entry["pinnedPrompts"]!.ToJsonString(), Is.EqualTo("""["Keep"]"""));
                Assert.That((int?)entry["version"], Is.EqualTo(2));
                Assert.That(
                    entry["history"]!.AsArray().Select(item => (string?)item),
                    Is.EqualTo(new[] { "Older", "Newest" })
                );
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ClearingADraftKeepsTheMembersOfANewerBuildUntilTheThreadIsDeleted()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-format-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            string folder = new AgentThreadStore(directory.FullName).ProjectDirectory(project);
            Directory.CreateDirectory(folder);
            Guid id = Guid.NewGuid();
            string path = Path.Combine(folder, "drafts.json");
            await File.WriteAllTextAsync(
                path,
                $$$"""
                {"{{{AgentDraftStore.Key(
                    id
                )}}}":{"draft":{"prompt":"Unsent"},"history":[],"pinnedPrompts":["Keep"],"version":2}}
                """
            );
            var drafts = new AgentDraftStore(directory.FullName);

            await drafts.SaveByKeyAsync(project, AgentDraftStore.Key(id), null);
            var entry = JsonNode.Parse(await File.ReadAllTextAsync(path))![AgentDraftStore.Key(id)];
            Assert.That(entry, Is.Not.Null);
            Assert.Multiple(() =>
            {
                Assert.That(entry!["draft"], Is.Null);
                Assert.That(entry["pinnedPrompts"]!.ToJsonString(), Is.EqualTo("""["Keep"]"""));
                Assert.That((int?)entry["version"], Is.EqualTo(2));
            });

            await drafts.DeleteAsync(project, id);
            Assert.That(JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject(), Is.Empty);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static string Fixture(string name) =>
        Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", name);

    private static IEnumerable<string> Discriminators(Type type) =>
        type.GetCustomAttributes<JsonDerivedTypeAttribute>().Select(attribute => (string)attribute.TypeDiscriminator!);

    private static void Collect(JsonNode? node, HashSet<string> kinds, HashSet<string> types)
    {
        switch (node)
        {
            case JsonObject obj:
                if (obj["kind"] is JsonValue kind && kind.TryGetValue(out string? kindName))
                    kinds.Add(kindName);
                if (obj["type"] is JsonValue type && type.TryGetValue(out string? typeName))
                    types.Add(typeName);
                foreach (var (_, child) in obj)
                    Collect(child, kinds, types);
                break;
            case JsonArray array:
                foreach (var child in array)
                    Collect(child, kinds, types);
                break;
        }
    }
}
