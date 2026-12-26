using System.Text.Json.Nodes;
using Beutl.Agents;

namespace Beutl.Agents.Tests;

public sealed class AgentDraftStoreTests
{
    [Test]
    public async Task ReloadSeparatesThreadAndNewDraftsAndKeepsRecentSentPrompts()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-drafts-");
        try
        {
            var store = new AgentDraftStore(directory.FullName);
            string project = Path.Combine(directory.FullName, "project.beutl");
            Guid thread = Guid.NewGuid();
            Guid other = Guid.NewGuid();
            AgentAttachedFile[] attachments =
            [
                new(Path.Combine(directory.FullName, "frame.png"), "image/png"),
                new(Path.Combine(directory.FullName, "notes.txt")),
            ];
            await store.SaveByKeyAsync(project, AgentDraftStore.DefaultDraftKey, new AgentDraft("New thread", []));
            await store.SaveByKeyAsync(
                project,
                AgentDraftStore.Key(thread),
                new AgentDraft("Existing thread", attachments, false)
            );
            await store.SaveByKeyAsync(project, AgentDraftStore.Key(other), new AgentDraft("Other thread", []));
            for (int i = 0; i < AgentDraftStore.HistoryLimit + 1; i++)
                await store.RecordPromptAsync(project, thread, $"Prompt {i}");
            await store.RecordPromptAsync(project, thread, $"Prompt {AgentDraftStore.HistoryLimit}");

            var reloaded = new AgentDraftStore(directory.FullName);
            var restored = await reloaded.LoadByKeyAsync(project, AgentDraftStore.Key(thread));
            Assert.That(restored.Draft!.Prompt, Is.EqualTo("Existing thread"));
            Assert.That(restored.Draft.Attachments, Is.EqualTo(attachments));
            Assert.That(restored.Draft.IncludeSceneContext, Is.False);
            string json = await File.ReadAllTextAsync(
                Path.Combine(new AgentThreadStore(directory.FullName).ProjectDirectory(project), "drafts.json")
            );
            var saved = JsonNode.Parse(json)![AgentDraftStore.Key(thread)]!["draft"]!.AsObject();
            Assert.That(
                saved.Select(property => property.Key),
                Is.EquivalentTo(new[] { "prompt", "attachments", "includeSceneContext" })
            );
            var savedAttachments = saved["attachments"]!.AsArray();
            Assert.That(
                savedAttachments.Select(item => (string?)item!["path"]),
                Is.EqualTo(attachments.Select(file => file.Path))
            );
            Assert.That(
                savedAttachments.Select(item => (string?)item!["mediaType"]),
                Is.EqualTo(new[] { "image/png", null })
            );
            Assert.That(
                restored.History,
                Is.EqualTo(Enumerable.Range(1, AgentDraftStore.HistoryLimit).Select(i => $"Prompt {i}"))
            );
            Assert.That(
                (await reloaded.LoadByKeyAsync(project, AgentDraftStore.DefaultDraftKey)).Draft!.Prompt,
                Is.EqualTo("New thread")
            );
            Assert.That(
                (await reloaded.LoadByKeyAsync(project, AgentDraftStore.Key(other))).Draft!.Prompt,
                Is.EqualTo("Other thread")
            );
            Assert.That(
                (
                    await reloaded.LoadByKeyAsync(
                        Path.Combine(directory.FullName, "other.beutl"),
                        AgentDraftStore.Key(thread)
                    )
                ).Draft,
                Is.Null
            );
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ConcurrentStoreInstancesPublishDraftAndHistoryTogetherAndCancelledSaveLeavesFileIntact()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-drafts-");
        try
        {
            var store = new AgentDraftStore(directory.FullName);
            var otherStore = new AgentDraftStore(directory.FullName);
            string project = Path.Combine(directory.FullName, "project.beutl");
            Guid thread = Guid.NewGuid();
            await Task.WhenAll(
                store.SaveByKeyAsync(project, AgentDraftStore.Key(thread), new AgentDraft("Unsent", [])),
                otherStore.RecordPromptAsync(project, thread, "Sent")
            );
            string projectDirectory = new AgentThreadStore(directory.FullName).ProjectDirectory(project);
            string path = Path.Combine(projectDirectory, "drafts.json");
            byte[] before = await File.ReadAllBytesAsync(path);

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThatAsync(
                () =>
                    otherStore.SaveByKeyAsync(
                        project,
                        AgentDraftStore.Key(thread),
                        new AgentDraft("Incomplete", []),
                        cancelled.Token
                    ),
                Throws.InstanceOf<OperationCanceledException>()
            );
            Assert.That(await File.ReadAllBytesAsync(path), Is.EqualTo(before));
            Assert.That(Directory.GetDirectories(projectDirectory, ".beutl-output-*"), Is.Empty);
            var restored = await new AgentDraftStore(directory.FullName).LoadByKeyAsync(
                project,
                AgentDraftStore.Key(thread)
            );
            Assert.That(restored.Draft!.Prompt, Is.EqualTo("Unsent"));
            Assert.That(restored.History, Is.EqualTo(new[] { "Sent" }));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task DraftWithoutAttachmentsMemberLoadsWithNone()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-drafts-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            string projectDirectory = new AgentThreadStore(directory.FullName).ProjectDirectory(project);
            Directory.CreateDirectory(projectDirectory);
            await File.WriteAllTextAsync(
                Path.Combine(projectDirectory, "drafts.json"),
                $$$"""{"{{{AgentDraftStore.DefaultDraftKey}}}":{"draft":{"prompt":"Kept"},"history":[]}}"""
            );

            var draft = (
                await new AgentDraftStore(directory.FullName).LoadByKeyAsync(project, AgentDraftStore.DefaultDraftKey)
            ).Draft!;
            Assert.That(draft.Prompt, Is.EqualTo("Kept"));
            Assert.That(draft.Attachments, Is.Empty);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
