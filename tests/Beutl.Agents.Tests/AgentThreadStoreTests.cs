using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Agents;

namespace Beutl.Agents.Tests;

public sealed class AgentThreadStoreTests
{
    [Test]
    public async Task OrganizesThreadsAndSearchesPersistedTitlesAndMessageBodies()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-organization-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            var store = new AgentThreadStore(directory.FullName);
            var opening = await store.CreateAsync(project, "codex", "Opening", AgentPermissionMode.Auto);
            var titleOnly = await store.CreateAsync(project, "claude", "Needle reference", AgentPermissionMode.Auto);
            var archived = await store.CreateAsync(project, "claude", "Old cuts", AgentPermissionMode.Auto);
            var now = DateTimeOffset.UtcNow;
            var turn = Guid.NewGuid();
            await store.AppendAsync(
                project,
                new AgentUserMessage(
                    opening.Id,
                    turn,
                    now,
                    "Review the first scene",
                    Notes:
                    [
                        new AgentReviewNote(Guid.NewGuid(), 1),
                        new AgentReviewNote(Guid.NewGuid(), 2.4, "The wordmark is too close to the edge"),
                    ]
                )
            );
            await store.AppendAsync(
                project,
                new AgentAssistantMessageCompleted(
                    opening.Id,
                    turn,
                    now,
                    new string('a', 80) + " The NEEDLE\n  is in the second scene. " + new string('b', 130)
                )
            );
            await store.AppendAsync(project, new AgentTurnCompleted(opening.Id, turn, now));
            await store.AppendAsync(project, new AgentUserMessage(archived.Id, turn, now, "Imported needle footage"));
            await store.SetPinnedAsync(project, opening.Id, true);
            await store.SetArchivedAsync(project, archived.Id, true);

            var reopened = new AgentThreadStore(directory.FullName);
            var listed = await reopened.ListAsync(project);
            Assert.Multiple(() =>
            {
                Assert.That(listed[0].Id, Is.EqualTo(opening.Id));
                Assert.That(listed[0].IsPinned, Is.True);
                Assert.That(listed[0].IsUnread, Is.True);
                Assert.That(listed.Single(thread => thread.Id == archived.Id).IsArchived, Is.True);
                var legacy = listed.Single(thread => thread.Id == titleOnly.Id);
                Assert.That(legacy.LastReadAt, Is.Null);
                Assert.That(legacy.IsPinned, Is.False);
                Assert.That(legacy.IsArchived, Is.False);
                Assert.That(legacy.IsUnread, Is.False);
            });

            var search = await reopened.SearchThreadsAsync(project, "  needle ", false);
            Assert.Multiple(() =>
            {
                Assert.That(search.Select(hit => hit.Thread.Id), Is.EqualTo(new[] { opening.Id }));
                Assert.That(
                    search[0].MatchSnippet,
                    Does.StartWith("…").And.Contain("NEEDLE is in the second scene").And.EndWith("…")
                );
                Assert.That(search[0].MatchSnippet, Has.Length.LessThanOrEqualTo(130));
            });
            Assert.That(
                (await reopened.SearchThreadsAsync(project, "wordmark", false)).Single().MatchSnippet,
                Is.EqualTo("The wordmark is too close to the edge")
            );
            Assert.That(
                (await reopened.SearchThreadsAsync(project, "needle", true)).Select(hit => hit.Thread.Id),
                Does.Contain(archived.Id)
            );

            var read = await reopened.MarkReadAsync(project, opening.Id);
            var persisted = (await store.GetAsync(project, opening.Id))!;
            Assert.That(persisted.LastReadAt, Is.EqualTo(read.LastReadAt));
            Assert.That(persisted.IsUnread, Is.False);
            Assert.That(read.UpdatedAt, Is.EqualTo(listed[0].UpdatedAt));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task PersistsSentAttachmentsTurnMetricsAndCheckpointChangesWithLegacyDefaults()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-phase3-store-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            var store = new AgentThreadStore(directory.FullName);
            var thread = await store.CreateAsync(project, "claude", "Opening title", AgentPermissionMode.Auto);
            Guid turn = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            AgentUserAttachment[] attachments =
            [
                new(Path.Combine(directory.FullName, "frame.png"), "Current frame", "image/png", "PNG", true),
                new(Path.Combine(directory.FullName, "notes.txt"), "Pasted text", "text/plain", "30 lines", false),
            ];
            var completed = new AgentTurnCompleted(thread.Id, turn, now, 3460, 1000, 240, 800, "claude-opus");
            var phase = new AgentTurnPhaseChanged(thread.Id, turn, now, AgentTurnPhase.Compacting);
            var usage = new AgentTurnUsageUpdated(thread.Id, turn, now, 1000, 240, 800, "claude-opus");
            AgentTimelineEvent[] entries =
            [
                new AgentUserMessage(thread.Id, turn, now, "Use these references", attachments),
                new AgentUserMessage(thread.Id, turn, now, "A legacy prompt"),
                phase,
                usage,
                completed,
                new AgentTurnHistoryRecorded(thread.Id, turn, now, 2, ["Move title", "Add fade"]),
                new AgentTurnHistoryRecorded(thread.Id, turn, now, 1),
                new AgentTurnCompleted(thread.Id, turn, now),
            ];
            foreach (var entry in entries)
                await store.AppendAsync(project, entry);
            var timeline = await new AgentThreadStore(directory.FullName).ReadTimelineAsync(project, thread.Id);
            Assert.Multiple(() =>
            {
                Assert.That(((AgentUserMessage)timeline[0]).Attachments, Is.EqualTo(attachments));
                Assert.That(((AgentUserMessage)timeline[1]).Attachments, Is.Null);
                Assert.That(timeline.Skip(2).Take(3), Is.EqualTo(new AgentTimelineEvent[] { phase, usage, completed }));
                Assert.That(
                    ((AgentTurnHistoryRecorded)timeline[5]).Changes,
                    Is.EqualTo(new[] { "Move title", "Add fade" })
                );
                Assert.That(((AgentTurnHistoryRecorded)timeline[6]).Changes, Is.Null);
                Assert.That(((AgentTurnCompleted)timeline[7]).DurationMs, Is.Null);
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task SkipsTranscriptLinesItCannotReadAndKeepsTheRest()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-unreadable-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            var store = new AgentThreadStore(directory.FullName);
            var thread = await store.CreateAsync(project, "claude", "Opening", AgentPermissionMode.Auto);
            Guid turn = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            var prompt = new AgentUserMessage(thread.Id, turn, now, "Review the opening");
            var completed = new AgentTurnCompleted(thread.Id, turn, now, 1200);
            await store.AppendAsync(project, prompt);
            string[] unreadable =
            [
                JsonSerializer.Serialize(
                    new
                    {
                        type = "futureEvent",
                        threadId = thread.Id,
                        turnId = turn,
                        timestamp = now,
                    }
                ),
                // A status this build does not know reads as the default instead of hiding the line.
                JsonSerializer.Serialize(
                    new
                    {
                        type = "toolCallCompleted",
                        threadId = thread.Id,
                        turnId = turn,
                        timestamp = now,
                        toolCallId = "task",
                        status = "killed",
                    }
                ),
                JsonSerializer.Serialize(
                    new
                    {
                        type = "turnCompleted",
                        threadId = thread.Id,
                        turnId = turn,
                        timestamp = now,
                        durationMs = 3420.5,
                    }
                ),
                "{not json",
                "null",
            ];
            string path = Path.Combine(store.ProjectDirectory(project), $"{thread.Id:N}.jsonl");
            await File.AppendAllTextAsync(path, string.Join('\n', unreadable) + "\n");
            await store.AppendAsync(project, completed);

            var timeline = await new AgentThreadStore(directory.FullName).ReadTimelineAsync(project, thread.Id);
            Assert.That(
                timeline,
                Is.EqualTo(
                    new AgentTimelineEvent[]
                    {
                        prompt,
                        new AgentToolCallCompleted(thread.Id, turn, now, "task", default),
                        completed,
                    }
                )
            );
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task AppendsStreamedEventsWithoutReadingTheIndex()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-deltas-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            var store = new AgentThreadStore(directory.FullName);
            var thread = await store.CreateAsync(project, "codex", "Opening", AgentPermissionMode.Auto);
            Guid turn = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            await store.AppendAsync(project, new AgentUserMessage(thread.Id, turn, now, "Review the opening"));

            // An index that cannot be read shows that these appends never read it.
            await File.WriteAllTextAsync(Path.Combine(store.ProjectDirectory(project), "index.json"), "{");
            var delta = new AgentAssistantTextDelta(thread.Id, turn, now, "Looking at the title", "message");
            var thought = new AgentReasoningDelta(thread.Id, turn, now, "Checking the safe area");
            var tool = new AgentToolCallUpdated(thread.Id, turn, now, "render", AgentToolStatus.Running, "Rendering");
            await store.AppendAsync(project, delta);
            await store.AppendAsync(project, thought);
            await store.AppendAsync(project, tool);

            var timeline = await store.ReadTimelineAsync(project, thread.Id);
            Assert.That(timeline.Skip(1), Is.EqualTo(new AgentTimelineEvent[] { delta, thought, tool }));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task AppendsStreamedEventsWhileTheIndexIsLockedAndFallsBackToItForTheFirstEvent()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-locked-index-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            var store = new AgentThreadStore(directory.FullName);
            var thread = await store.CreateAsync(project, "codex", "Opening", AgentPermissionMode.Auto);
            var fresh = await store.CreateAsync(project, "codex", "Fresh", AgentPermissionMode.Auto);
            Guid turn = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            await store.AppendAsync(project, new AgentUserMessage(thread.Id, turn, now, "Review the opening"));
            var delta = new AgentAssistantTextDelta(thread.Id, turn, now, "Looking at the title", "message");
            var thought = new AgentReasoningDelta(thread.Id, turn, now, "Checking the safe area");
            string index = Path.Combine(store.ProjectDirectory(project), "index.json");

            using (new FileStream(index, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                // Streamed events do not change the index, so a lock on it must not hold them up.
                await store.AppendAsync(project, delta);
                await store.AppendAsync(project, thought);

                // The first event of a thread still takes the full path, which reads the index.
                await Assert.ThatAsync(
                    () =>
                        store.AppendAsync(
                            project,
                            new AgentAssistantTextDelta(fresh.Id, turn, now, "First", "message")
                        ),
                    Throws.TypeOf<IOException>()
                );
            }

            await store.AppendAsync(project, new AgentAssistantTextDelta(fresh.Id, turn, now, "First", "message"));
            var timeline = await store.ReadTimelineAsync(project, thread.Id);
            var freshTimeline = await store.ReadTimelineAsync(project, fresh.Id);
            var metadata = await store.GetAsync(project, thread.Id);
            Assert.Multiple(() =>
            {
                Assert.That(timeline.Skip(1), Is.EqualTo(new AgentTimelineEvent[] { delta, thought }));
                Assert.That(metadata!.Title, Is.EqualTo("Opening"));
                Assert.That(freshTimeline, Has.Count.EqualTo(1));
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task CompactingAnEndedTurnJoinsItsAdjacentDeltasAndKeepsEverythingElse()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-compact-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            var store = new AgentThreadStore(directory.FullName);
            var thread = await store.CreateAsync(project, "codex", "Opening", AgentPermissionMode.Auto);
            Guid earlier = Guid.NewGuid();
            Guid turn = Guid.NewGuid();
            var t = DateTimeOffset.UtcNow;
            var id = thread.Id;
            await store.AppendAsync(project, new AgentAssistantTextDelta(id, earlier, t, "Earlier ", "old"));
            await store.AppendAsync(project, new AgentAssistantTextDelta(id, earlier, t, "reply", "old"));
            AgentTimelineEvent[] stream =
            [
                new AgentUserMessage(id, turn, t, "Trim the intro"),
                new AgentReasoningDelta(id, turn, t.AddSeconds(1), "Checking "),
                new AgentReasoningDelta(id, turn, t.AddSeconds(2), "the cut"),
                new AgentAssistantTextDelta(id, turn, t.AddSeconds(3), "Trimmed ", "first"),
                new AgentAssistantTextDelta(id, turn, t.AddSeconds(4), "the intro.", "first"),
                new AgentToolCallStarted(id, turn, t.AddSeconds(5), "render", "render_still"),
                new AgentAssistantTextDelta(id, turn, t.AddSeconds(6), " Done", "first"),
                new AgentAssistantMessageCompleted(id, turn, t.AddSeconds(7), "Trimmed the intro. Done", "first"),
                new AgentAssistantTextDelta(id, turn, t.AddSeconds(8), "Next, ", "second"),
            ];
            foreach (var entry in stream)
                await store.AppendAsync(project, entry);
            string path = Path.Combine(store.ProjectDirectory(project), $"{id:N}.jsonl");
            string newer = $$"""{"type":"fromANewerBuild","threadId":"{{id}}","turnId":"{{turn}}"}""";
            await File.AppendAllTextAsync(path, newer + "\n");
            await store.AppendAsync(
                project,
                new AgentAssistantTextDelta(id, turn, t.AddSeconds(9), "the outro", "second")
            );
            await store.AppendAsync(project, new AgentTurnCancelled(id, turn, t.AddSeconds(10)));
            string[] before = await File.ReadAllLinesAsync(path);

            await store.CompactTurnAsync(project, id, turn);

            string[] after = await File.ReadAllLinesAsync(path);
            Assert.That(after.Take(2), Is.EqualTo(before.Take(2)), "lines of another turn stay as written");
            Assert.That(after, Does.Contain(newer));
            Assert.That(
                (await store.ReadTimelineAsync(project, id)).Skip(2),
                Is.EqualTo(
                    new AgentTimelineEvent[]
                    {
                        stream[0],
                        new AgentReasoningDelta(id, turn, t.AddSeconds(1), "Checking the cut"),
                        new AgentAssistantTextDelta(id, turn, t.AddSeconds(3), "Trimmed the intro.", "first"),
                        stream[5],
                        new AgentAssistantMessageCompleted(
                            id,
                            turn,
                            t.AddSeconds(6),
                            "Trimmed the intro. Done",
                            "first"
                        ),
                        stream[8],
                        new AgentAssistantTextDelta(id, turn, t.AddSeconds(9), "the outro", "second"),
                        new AgentTurnCancelled(id, turn, t.AddSeconds(10)),
                    }
                )
            );
            Assert.That(
                (await store.SearchThreadsAsync(project, "intro. Done", false)).Single().MatchSnippet,
                Is.EqualTo("Trimmed the intro. Done")
            );

            await store.CompactTurnAsync(project, id, turn);
            Assert.That(await File.ReadAllLinesAsync(path), Is.EqualTo(after));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    // A command that a turn left in the background ends among the entries of the turns that follow.
    [Test]
    public async Task ForksAndRewindsKeepWhatACommandInTheBackgroundCameToAndNotTheTurnsAroundIt()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-fork-background-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            var store = new AgentThreadStore(directory.FullName);
            var thread = await store.CreateAsync(project, "claude", "Render", AgentPermissionMode.Supervised);
            Guid[] turns = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
            var now = DateTimeOffset.UtcNow;
            foreach (Guid turn in turns)
            {
                await store.AppendAsync(project, new AgentTurnStarted(thread.Id, turn, now));
                await store.AppendAsync(
                    project,
                    new AgentUserMessage(thread.Id, turn, now, $"Prompt {Array.IndexOf(turns, turn)}")
                );
                if (turn == turns[0])
                    await store.AppendAsync(
                        project,
                        new AgentToolCallStarted(thread.Id, turn, now, "render", "Bash", IsBackground: true)
                    );
                if (turn == turns[1])
                    await store.AppendAsync(
                        project,
                        new AgentToolCallCompleted(thread.Id, turns[0], now, "render", AgentToolStatus.Completed)
                    );
                await store.AppendAsync(project, new AgentTurnCompleted(thread.Id, turn, now));
            }

            var fork = await store.ForkThreadAsync(project, thread.Id, turns[0], "Fork");
            var forked = await store.ReadTimelineAsync(project, fork.Id);
            Assert.Multiple(() =>
            {
                Assert.That(forked.Select(entry => entry.TurnId), Is.All.EqualTo(turns[0]));
                Assert.That(forked.Last(), Is.TypeOf<AgentToolCallCompleted>());
                Assert.That(forked, Has.Count.EqualTo(5));
            });

            var rewound = await store.RewindTurnAsync(project, thread.Id, turns[1]);
            Assert.That(rewound.Timeline.Select(entry => entry with { ThreadId = fork.Id }), Is.EqualTo(forked));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ForkAndRewindSaveTheRequestedTurnBoundaryAndClearResumeState()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-fork-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            var store = new AgentThreadStore(directory.FullName);
            var thread = await store.CreateAsync(
                project,
                "codex",
                "Opening",
                AgentPermissionMode.Supervised,
                "gpt-6.2-sol"
            );
            Guid first = Guid.NewGuid();
            Guid second = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            await store.AppendAsync(
                project,
                new AgentSessionStateChanged(thread.Id, null, now, AgentSessionState.Open, "old-session")
            );
            await store.AppendAsync(project, new AgentTurnStarted(thread.Id, first, now));
            await store.AppendAsync(project, new AgentUserMessage(thread.Id, first, now, "First prompt"));
            await store.AppendAsync(project, new AgentUserMessage(thread.Id, first, now, "Steered prompt"));
            await store.AppendAsync(
                project,
                new AgentPermissionRequested(thread.Id, first, now, new("approval", thread.Id, first, "Edit"))
            );
            await store.AppendAsync(project, new AgentTurnCompleted(thread.Id, first, now, 234));
            await store.AppendAsync(project, new AgentTurnHistoryRecorded(thread.Id, first, now, 1, ["Add title"]));
            await store.SetModelAsync(project, thread.Id, thread.Model, "high", CancellationToken.None);
            await store.AppendAsync(project, new AgentTurnStarted(thread.Id, second, now));
            await store.AppendAsync(project, new AgentUserMessage(thread.Id, second, now, "Second prompt"));
            await store.AppendAsync(project, new AgentTurnCompleted(thread.Id, second, now));

            var fork = await store.ForkThreadAsync(project, thread.Id, first, "Fork");
            var beforeFirst = await store.ForkThreadAsync(
                project,
                thread.Id,
                first,
                "Before first",
                includeTurn: false
            );
            var reopened = new AgentThreadStore(directory.FullName);
            var prefix = await reopened.ReadTimelineAsync(project, fork.Id);
            Assert.That(await reopened.ReadTimelineAsync(project, beforeFirst.Id), Is.Empty);
            Assert.Multiple(() =>
            {
                Assert.That(fork.Id, Is.Not.EqualTo(thread.Id));
                Assert.That(fork.Model, Is.EqualTo(thread.Model));
                Assert.That(fork.ExternalSessionId, Is.Null);
                Assert.That(fork.RestorePreviousMessages, Is.True);
                Assert.That(prefix.All(entry => entry.ThreadId == fork.Id && entry.TurnId == first), Is.True);
                Assert.That(prefix.OfType<AgentPermissionRequested>().Single().Request.ThreadId, Is.EqualTo(fork.Id));
                Assert.That(
                    prefix.OfType<AgentUserMessage>().Select(entry => entry.Text),
                    Is.EqualTo(new[] { "First prompt", "Steered prompt" })
                );
                Assert.That(prefix.Last(), Is.TypeOf<AgentTurnHistoryRecorded>());
            });
            Assert.That((await reopened.GetAsync(project, thread.Id))!.ExternalSessionId, Is.EqualTo("old-session"));
            Assert.That(
                (await reopened.ReadTimelineAsync(project, thread.Id)).OfType<AgentTurnCompleted>(),
                Has.Exactly(2).Items
            );

            var rewound = await reopened.RewindTurnAsync(project, thread.Id, second);
            Assert.That(rewound.Thread.ExternalSessionId, Is.Null);
            Assert.That(rewound.Timeline.Last(), Is.TypeOf<AgentThreadModelChanged>());
            Assert.That(
                rewound.Timeline.SkipLast(1).Select(entry => entry.GetType()),
                Is.EqualTo(prefix.Select(entry => entry.GetType()))
            );
            Assert.That(await store.GetAsync(project, thread.Id), Is.EqualTo(rewound.Thread));
            Assert.That(
                (await store.ReadTimelineAsync(project, thread.Id))
                    .Where(entry => entry.TurnId.HasValue)
                    .Select(entry => entry.TurnId),
                Is.All.EqualTo(first)
            );
            await Assert.ThatAsync(
                () => store.RewindTurnAsync(project, thread.Id, second),
                Throws.TypeOf<KeyNotFoundException>()
            );
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    // Each turn's session point is "session" and the name of the turn.
    [Test]
    public async Task AForkOrRewindGoesOnWhereTheTurnsThatStayEndedInASessionOfTheThreadsProvider()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-fork-point-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            var store = new AgentThreadStore(directory.FullName);
            var now = DateTimeOffset.UtcNow;
            async Task<Guid> Turn(Guid thread, string? name)
            {
                Guid turn = Guid.NewGuid();
                await store.AppendAsync(project, new AgentTurnStarted(thread, turn, now));
                await store.AppendAsync(project, new AgentUserMessage(thread, turn, now, "Prompt"));
                if (name is not null)
                    await store.AppendAsync(
                        project,
                        new AgentSessionStateChanged(thread, turn, now, AgentSessionState.Open, "session", name)
                    );
                await store.AppendAsync(project, new AgentTurnCompleted(thread, turn, now));
                return turn;
            }
            async Task<string?> ForkEntry(Guid thread, Guid? turn, bool includeTurn = true) =>
                (await store.ForkThreadAsync(project, thread, turn, "Fork", includeTurn)).ForkFrom?.EntryId;

            var plain = await store.CreateAsync(project, "claude", "Plain", AgentPermissionMode.Auto);
            Guid one = await Turn(plain.Id, "one");
            Guid two = await Turn(plain.Id, "two");
            Guid unknown = await Turn(plain.Id, null);
            Assert.Multiple(async () =>
            {
                Assert.That(await ForkEntry(plain.Id, one), Is.EqualTo("one"));
                Assert.That(await ForkEntry(plain.Id, one, includeTurn: false), Is.Null);
                Assert.That(await ForkEntry(plain.Id, two), Is.EqualTo("two"));
                Assert.That(await ForkEntry(plain.Id, two, includeTurn: false), Is.EqualTo("one"));
                Assert.That(await ForkEntry(plain.Id, unknown), Is.Null, "No session is known to have the last turn.");
            });
            var fork = await store.ForkThreadAsync(project, plain.Id, two, "Fork");
            Assert.That(
                await ForkEntry(fork.Id, one),
                Is.EqualTo("one"),
                "A fork can be forked where its source could."
            );
            Assert.That(
                (await store.RewindTurnAsync(project, plain.Id, unknown)).Thread.ForkFrom,
                Is.EqualTo(new AgentSessionPoint("session", "two"))
            );

            // The session that branched off has the whole conversation, and later turns resume it.
            Assert.That((fork.ExternalSessionId, fork.RestorePreviousMessages), Is.EqualTo(((string?)null, true)));
            await store.AppendAsync(
                project,
                new AgentSessionStateChanged(fork.Id, null, now, AgentSessionState.Open, "branch")
            );
            fork = (await store.GetAsync(project, fork.Id))!;
            Assert.That(
                (fork.ExternalSessionId, fork.ForkFrom, fork.RestorePreviousMessages),
                Is.EqualTo(("branch", (AgentSessionPoint?)null, false))
            );

            // What the agent was made to forget stays forgotten.
            var cleared = await store.CreateAsync(project, "claude", "Cleared", AgentPermissionMode.Auto);
            await Turn(cleared.Id, "one");
            await store.ResetContextAsync(
                project,
                new AgentContextCleared(cleared.Id, null, now),
                false,
                CancellationToken.None
            );
            Assert.That(await ForkEntry(cleared.Id, null), Is.Null);
            var handedOff = await store.CreateAsync(project, "claude", "Handed off", AgentPermissionMode.Auto);
            await Turn(handedOff.Id, "one");
            await store.ResetContextAsync(
                project,
                new AgentCompactionCompleted(handedOff.Id, Guid.NewGuid(), now, UsedHandoff: true),
                true,
                CancellationToken.None
            );
            Assert.That(await ForkEntry(handedOff.Id, null), Is.Null);
            var compacted = await store.CreateAsync(project, "claude", "Compacted", AgentPermissionMode.Auto);
            await Turn(compacted.Id, "one");
            Guid compaction = Guid.NewGuid();
            await store.AppendAsync(project, new AgentCompactionStarted(compacted.Id, compaction, now));
            await store.AppendAsync(
                project,
                new AgentSessionStateChanged(
                    compacted.Id,
                    compaction,
                    now,
                    AgentSessionState.Open,
                    "session",
                    "summary"
                )
            );
            await store.AppendAsync(project, new AgentCompactionCompleted(compacted.Id, compaction, now));
            Assert.That(await ForkEntry(compacted.Id, null), Is.EqualTo("summary"));

            // Another provider cannot go on in the session, on either side of the change.
            var switched = await store.CreateAsync(project, "claude", "Switched", AgentPermissionMode.Auto);
            Guid before = await Turn(switched.Id, "claude");
            await store.SetProviderAsync(project, switched.Id, "codex", null, null);
            Assert.That(await ForkEntry(switched.Id, null), Is.Null);
            Guid after = await Turn(switched.Id, "codex");
            Assert.Multiple(async () =>
            {
                Assert.That(await ForkEntry(switched.Id, before), Is.Null);
                Assert.That(await ForkEntry(switched.Id, after), Is.EqualTo("codex"));
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task TellsTheAgentOnceOfTheEditsOfTurnsThatLeftAndAgainWhenTheTurnThatWasToldLeavesToo()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-kept-edits-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            var store = new AgentThreadStore(directory.FullName);
            var thread = await store.CreateAsync(project, "claude", "Title", AgentPermissionMode.Auto);
            var now = DateTimeOffset.UtcNow;
            async Task<Guid> Turn(bool completes = true)
            {
                Guid turn = Guid.NewGuid();
                await store.AppendAsync(project, new AgentUserMessage(thread.Id, turn, now, "Add a title"));
                await store.AppendAsync(
                    project,
                    completes
                        ? new AgentTurnCompleted(thread.Id, turn, now)
                        : new AgentTurnCancelled(thread.Id, turn, now)
                );
                return turn;
            }
            async Task<(string Changes, Guid? ToldIn)[]> Kept(Guid? id = null) =>
                [
                    .. (
                        (await new AgentThreadStore(directory.FullName).GetAsync(project, id ?? thread.Id))!.KeptEdits
                        ?? []
                    ).Select(edits => (string.Join(",", edits.Changes), edits.ToldInTurnId)),
                ];

            await Turn();
            Guid second = await Turn();
            await store.RewindTurnAsync(project, thread.Id, second, keptEdits: ["title 1"]);
            Assert.That(await Kept(), Is.EqualTo(new[] { ("title 1", (Guid?)null) }));
            await Turn(completes: false);
            Assert.That(
                await Kept(),
                Is.EqualTo(new[] { ("title 1", (Guid?)null) }),
                "A stopped turn may not have read it."
            );
            Guid told = await Turn();
            Assert.That(await Kept(), Is.EqualTo(new[] { ("title 1", (Guid?)told) }));

            var wholeFork = await store.ForkThreadAsync(project, thread.Id, null, "Fork");
            Assert.That(await Kept(wholeFork.Id), Is.EqualTo(new[] { ("title 1", (Guid?)told) }));
            await store.RewindTurnAsync(project, thread.Id, told, keptEdits: ["title 2"]);
            Assert.That(await Kept(), Is.EqualTo(new[] { ("title 1,title 2", (Guid?)null) }));
            Guid retold = await Turn();
            Guid last = await Turn();
            await store.RewindTurnAsync(project, thread.Id, last, keptEdits: ["title 3"]);
            Assert.That(await Kept(), Is.EqualTo(new[] { ("title 1,title 2", (Guid?)retold), ("title 3", null) }));
            await store.ResetContextAsync(
                project,
                new AgentContextCleared(thread.Id, null, now),
                false,
                CancellationToken.None
            );
            Assert.That(await Kept(), Is.Empty);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task PlaceholderTitleMarkLastsUntilTheThreadIsRenamedAndSkipsForks()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-titles-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            var store = new AgentThreadStore(directory.FullName);
            var untitled = await store.CreateAsync(
                project,
                "codex",
                "Placeholder",
                AgentPermissionMode.Auto,
                hasPlaceholderTitle: true
            );
            var named = await store.CreateAsync(project, "codex", "Opening", AgentPermissionMode.Auto);
            await store.AppendAsync(
                project,
                new AgentUserMessage(untitled.Id, Guid.NewGuid(), DateTimeOffset.UtcNow, "Hi")
            );
            var fork = await store.ForkThreadAsync(project, untitled.Id, null, "Fork");

            var index = JsonNode
                .Parse(await File.ReadAllTextAsync(Path.Combine(store.ProjectDirectory(project), "index.json")))!
                .AsArray();
            Assert.That(
                index.Select(item => (bool?)item!["hasPlaceholderTitle"]),
                Is.EqualTo(new bool?[] { true, null, null })
            );
            var reopened = new AgentThreadStore(directory.FullName);
            Assert.That((await reopened.GetAsync(project, untitled.Id))!.HasPlaceholderTitle, Is.True);
            Assert.That((await reopened.GetAsync(project, named.Id))!.HasPlaceholderTitle, Is.False);
            Assert.That(fork.HasPlaceholderTitle, Is.False);

            var renamed = await reopened.RenameAsync(project, untitled.Id, "Placeholder");
            Assert.That(renamed.HasPlaceholderTitle, Is.False);
            Assert.That((await store.GetAsync(project, untitled.Id))!.HasPlaceholderTitle, Is.False);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task AutomaticTitleMarkLastsWhileTheThreadGoesOnInItsFirstSession()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-automatic-titles-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            var store = new AgentThreadStore(directory.FullName);
            var turns = new[] { Guid.NewGuid(), Guid.NewGuid() };
            async Task<AgentThreadMetadata> StartAsync()
            {
                var thread = await store.CreateAsync(
                    project,
                    "claude",
                    "First line",
                    AgentPermissionMode.Auto,
                    hasAutomaticTitle: true
                );
                foreach (Guid turn in turns)
                    await store.AppendAsync(
                        project,
                        new AgentUserMessage(thread.Id, turn, DateTimeOffset.UtcNow, "Hi")
                    );
                return thread;
            }

            var thread = await StartAsync();
            string index = Path.Combine(store.ProjectDirectory(project), "index.json");
            Assert.That(
                JsonNode.Parse(await File.ReadAllTextAsync(index))![0]!["hasAutomaticTitle"]?.GetValue<bool>(),
                Is.True
            );
            Assert.That(
                (await store.SetModelAsync(project, thread.Id, "haiku", null, CancellationToken.None))
                    .Thread
                    .HasAutomaticTitle,
                Is.True
            );
            Assert.That(
                (await store.ForkThreadAsync(project, thread.Id, null, "First line (fork)")).HasAutomaticTitle,
                Is.False
            );
            // Going back to the first message begins the conversation anew, and to a later one goes on with it.
            Assert.That((await store.RewindTurnAsync(project, thread.Id, turns[1])).Thread.HasAutomaticTitle, Is.False);
            var restarted = await StartAsync();
            Assert.That(
                (await store.RewindTurnAsync(project, restarted.Id, turns[0])).Thread.HasAutomaticTitle,
                Is.True
            );
            var moved = await StartAsync();
            Assert.That(
                (await store.SetProviderAsync(project, moved.Id, "codex", null, null)).Thread.HasAutomaticTitle,
                Is.False
            );
            var cleared = await StartAsync();
            var marker = new AgentContextCleared(cleared.Id, null, DateTimeOffset.UtcNow);
            Assert.That(
                (await store.ResetContextAsync(project, marker, false, CancellationToken.None)).HasAutomaticTitle,
                Is.False
            );
            var renamed = await StartAsync();
            Assert.That((await store.RenameAsync(project, renamed.Id, "Mine")).HasAutomaticTitle, Is.False);
            Assert.That(
                await File.ReadAllTextAsync(index),
                Does.Not.Contain("\"hasAutomaticTitle\":false").And.Not.Contain("\"hasAutomaticTitle\": false")
            );
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ReloadsTimelineAndSessionSeparatelyForEachProject()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-store-");
        try
        {
            string project = Path.Combine(directory.FullName, "first.beutl");
            string otherProject = Path.Combine(directory.FullName, "second.beutl");
            var store = new AgentThreadStore(directory.FullName);
            var thread = await store.CreateAsync(project, "codex", "Original", AgentPermissionMode.Supervised);
            var turnId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            var user = new AgentUserMessage(thread.Id, turnId, now, "第一行\nsecond line");
            var session = new AgentSessionStateChanged(
                thread.Id,
                null,
                now,
                AgentSessionState.Open,
                "provider-session"
            );
            await store.AppendAsync(project, user);
            await store.AppendAsync(project, session);

            var reopened = new AgentThreadStore(directory.FullName);
            string index = directory.GetFiles("index.json", SearchOption.AllDirectories).Single().FullName;
            Assert.That(await File.ReadAllTextAsync(index), Does.Not.Contain("reasoningEffort"));
            Assert.That((await reopened.GetAsync(project, thread.Id))!.ReasoningEffort, Is.Null);
            await reopened.RenameAsync(project, thread.Id, "Renamed");
            await reopened.SetPermissionModeAsync(project, thread.Id, AgentPermissionMode.Auto);
            var (_, change) = await reopened.SetModelAsync(
                project,
                thread.Id,
                "gpt-6.2-sol",
                "high",
                CancellationToken.None
            );
            Assert.That(change, Is.Not.Null);
            var (_, unchanged) = await reopened.SetModelAsync(
                project,
                thread.Id,
                "gpt-6.2-sol",
                "high",
                CancellationToken.None
            );
            Assert.That(unchanged, Is.Null);
            var metadata = (await new AgentThreadStore(directory.FullName).ListAsync(project)).Single();
            Assert.Multiple(() =>
            {
                Assert.That(metadata.ExternalSessionId, Is.EqualTo("provider-session"));
                Assert.That(metadata.Title, Is.EqualTo("Renamed"));
                Assert.That(metadata.PermissionMode, Is.EqualTo(AgentPermissionMode.Auto));
                Assert.That(metadata.Model, Is.EqualTo("gpt-6.2-sol"));
                Assert.That(metadata.ReasoningEffort, Is.EqualTo("high"));
            });
            Assert.That(
                await reopened.ReadTimelineAsync(project, thread.Id),
                Is.EqualTo(new AgentTimelineEvent[] { user, session, change! })
            );
            Assert.That(await reopened.ListAsync(otherProject), Is.Empty);
            Assert.That(await reopened.DeleteAsync(project, thread.Id), Is.True);
            Assert.That(await reopened.GetAsync(project, thread.Id), Is.Null);
            Assert.That(await reopened.ReadTimelineAsync(project, thread.Id), Is.Empty);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ReloadsScopedEventsAndReadsLegacyAndRichQuestionOptions()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-nesting-");
        try
        {
            string project = Path.Combine(directory.FullName, "scene.beutl");
            var store = new AgentThreadStore(directory.FullName);
            var thread = await store.CreateAsync(project, "claude", "Review this scene", AgentPermissionMode.Auto);
            Guid turn = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            var subagent = new AgentToolCallStarted(
                thread.Id,
                turn,
                now,
                "agent",
                "Agent",
                Subagent: new("reviewer", "Review titles")
            );
            var nested = new AgentToolCallStarted(
                thread.Id,
                turn,
                now,
                "shell",
                "Bash",
                ParentToolCallId: "agent",
                IsBackground: true,
                BackgroundTitle: "render-preview"
            );
            var updated = new AgentToolCallUpdated(
                thread.Id,
                turn,
                now,
                "shell",
                AgentToolStatus.Running,
                "Rendering",
                "agent"
            );
            var completed = new AgentToolCallCompleted(
                thread.Id,
                turn,
                now,
                "shell",
                AgentToolStatus.Completed,
                ParentToolCallId: "agent"
            );
            var chunk = new AgentAssistantTextDelta(thread.Id, turn, now, "Looking", "message", "agent");
            var response = new AgentAssistantMessageCompleted(thread.Id, turn, now, "Looks good", "message", "agent");
            var reasoning = new AgentReasoningDelta(thread.Id, turn, now, "Check timing", "agent");
            var rich = new AgentQuestion(
                "q",
                "Which effects?",
                [new("Fade", "Smooth out the cut")],
                Header: "Effects",
                MultiSelect: true
            );

            AgentTimelineEvent[] events = [subagent, nested, updated, completed, chunk, response, reasoning];
            foreach (var entry in events)
                await store.AppendAsync(project, entry);
            await store.AppendAsync(
                project,
                new AgentUserQuestionRequested(thread.Id, turn, now, new("rich", thread.Id, turn, [rich]))
            );
            await store.AppendAsync(project, new AgentUserQuestionResolved(thread.Id, turn, now, "rich", true));

            var timeline = await new AgentThreadStore(directory.FullName).ReadTimelineAsync(project, thread.Id);
            Assert.That(timeline.Take(events.Length), Is.EqualTo(events));
            Assert.That(timeline.OfType<AgentUserQuestionResolved>().Single().Answered, Is.True);
            var questions = timeline
                .OfType<AgentUserQuestionRequested>()
                .Select(entry => entry.Request.Questions.Single())
                .ToArray();
            Assert.That(questions[0].Options, Is.EqualTo(rich.Options));
            Assert.That(questions[0].Header, Is.EqualTo(rich.Header));
            Assert.That(questions[0].MultiSelect, Is.True);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task RecoversIncompleteTailAndSerializesConcurrentAppends()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-timeline-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.beutl");
            var first = new AgentThreadStore(directory.FullName);
            var second = new AgentThreadStore(directory.FullName);
            var thread = await first.CreateAsync(project, "acp", "Thread", AgentPermissionMode.Supervised);
            var entry = new AgentAssistantTextDelta(thread.Id, Guid.NewGuid(), DateTimeOffset.UtcNow, "first");
            await first.AppendAsync(project, entry);
            string log = directory.GetFiles("*.jsonl", SearchOption.AllDirectories).Single().FullName;
            await File.AppendAllTextAsync(log, "{\"type\":\"assistant");
            Assert.That(await second.ReadTimelineAsync(project, thread.Id), Is.EqualTo(new[] { entry }));

            await Task.WhenAll(
                first.AppendAsync(project, entry with { Text = "second" }),
                second.AppendAsync(project, entry with { Text = "third" })
            );
            var entries = await first.ReadTimelineAsync(project, thread.Id);
            Assert.That(
                entries.Cast<AgentAssistantTextDelta>().Select(item => item.Text),
                Is.EquivalentTo(new[] { "first", "second", "third" })
            );
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ThreadsAndDraftsStayWithTheProjectWhenItsFileMoves()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-project-id-");
        try
        {
            string project = Path.Combine(directory.FullName, "Opening", "Opening.bep");
            string moved = Path.Combine(directory.FullName, "Renamed", "Final cut.bep");
            Guid projectId = Guid.NewGuid();
            WriteProjectFile(project, projectId);
            var thread = await new AgentThreadStore(directory.FullName).CreateAsync(
                project,
                "codex",
                "Opening",
                AgentPermissionMode.Auto
            );
            await new AgentDraftStore(directory.FullName).SaveByKeyAsync(
                project,
                AgentDraftStore.Key(thread.Id),
                new AgentDraft("Unsent", [])
            );

            Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
            File.Move(project, moved);
            var reopened = new AgentThreadStore(directory.FullName);
            Assert.That((await reopened.ListAsync(moved)).Select(item => item.Id), Is.EqualTo(new[] { thread.Id }));
            var draft = await new AgentDraftStore(directory.FullName).LoadByKeyAsync(
                moved,
                AgentDraftStore.Key(thread.Id)
            );
            Assert.That(draft.Draft!.Prompt, Is.EqualTo("Unsent"));
            Assert.That(
                reopened.ProjectDirectory(moved),
                Is.EqualTo(Path.Combine(directory.FullName, "agent-threads", projectId.ToString("N")))
            );
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ThreadsOfASceneEditedOnItsOwnJoinTheProjectThatHasIt()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-lone-scene-");
        try
        {
            string scene = Path.Combine(directory.FullName, "Lone", "Lone.scene");
            string project = Path.Combine(directory.FullName, "Edit", "Edit.bep");
            WriteProjectFile(scene, Guid.NewGuid());
            WriteProjectFile(project, Guid.NewGuid());
            var store = new AgentThreadStore(directory.FullName);
            var thread = await store.CreateAsync(scene, "codex", "Before the project", AgentPermissionMode.Auto);
            await new AgentDraftStore(directory.FullName).SaveByKeyAsync(
                scene,
                AgentDraftStore.Key(thread.Id),
                new AgentDraft("Unsent", [])
            );
            string own = store.ProjectDirectory(scene);

            store.SetProjectScenes(project, [scene]);

            Assert.That((await store.ListAsync(project)).Select(item => item.Id), Is.EqualTo(new[] { thread.Id }));
            var draft = await new AgentDraftStore(directory.FullName).LoadByKeyAsync(
                project,
                AgentDraftStore.Key(thread.Id)
            );
            Assert.That(draft.Draft!.Prompt, Is.EqualTo("Unsent"));
            Assert.That(Directory.Exists(own), Is.False);

            // The scene can be edited on its own again, and its project takes what was written then too.
            var later = await store.CreateAsync(scene, "codex", "On its own again", AgentPermissionMode.Auto);
            Assert.That(
                (await store.ListAsync(project)).Select(item => item.Id),
                Is.EquivalentTo(new[] { thread.Id, later.Id })
            );
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    // A tab shows one thread that is not sent yet, so where the project has one, the scene's stays with the scene.
    [TestCase(false)]
    [TestCase(true)]
    public async Task AnUnsentThreadOfASceneEditedOnItsOwnIsNotLost(bool projectHasOneToo)
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-lone-scene-");
        try
        {
            string scene = Path.Combine(directory.FullName, "Lone", "Lone.scene");
            string project = Path.Combine(directory.FullName, "Edit", "Edit.bep");
            WriteProjectFile(scene, Guid.NewGuid());
            WriteProjectFile(project, Guid.NewGuid());
            var store = new AgentThreadStore(directory.FullName);
            var drafts = new AgentDraftStore(directory.FullName);
            var thread = await store.CreateAsync(scene, "codex", "Before the project", AgentPermissionMode.Auto);
            await drafts.SaveByKeyAsync(scene, AgentDraftStore.DefaultDraftKey, new AgentDraft("For the scene", []));
            if (projectHasOneToo)
                await drafts.SaveByKeyAsync(
                    project,
                    AgentDraftStore.DefaultDraftKey,
                    new AgentDraft("For the project", [])
                );

            store.SetProjectScenes(project, [scene]);

            Assert.That((await store.ListAsync(project)).Select(item => item.Id), Is.EqualTo(new[] { thread.Id }));
            Assert.That(await UnsentAsync(project), Is.EqualTo(projectHasOneToo ? "For the project" : "For the scene"));
            Assert.That(await UnsentAsync(scene), Is.EqualTo(projectHasOneToo ? "For the scene" : null));

            // The project's is sent, and its tab, which is still open, goes on empty.
            await drafts.SaveByKeyAsync(project, AgentDraftStore.DefaultDraftKey, null);
            await store.ListAsync(project);
            Assert.That(await UnsentAsync(project), Is.Null);
            Assert.That(await UnsentAsync(scene), Is.EqualTo(projectHasOneToo ? "For the scene" : null));

            async Task<string?> UnsentAsync(string path) =>
                (await drafts.LoadByKeyAsync(path, AgentDraftStore.DefaultDraftKey)).Draft?.Prompt;
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task MovesThreadsKeptUnderEachFormerPathIntoTheProjectFolder()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-project-move-");
        try
        {
            // With no project file yet, the store keeps the folder named after the path, as builds before the Id did.
            string first = Path.Combine(directory.FullName, "Opening", "Opening.bep");
            string copy = Path.Combine(directory.FullName, "Copy", "Opening.bep");
            var store = new AgentThreadStore(directory.FullName);
            var drafts = new AgentDraftStore(directory.FullName);
            var opening = await store.CreateAsync(first, "codex", "Opening", AgentPermissionMode.Auto);
            await store.AppendAsync(
                first,
                new AgentUserMessage(opening.Id, Guid.NewGuid(), DateTimeOffset.UtcNow, "Trim the intro")
            );
            await drafts.SaveByKeyAsync(
                first,
                AgentDraftStore.DefaultDraftKey,
                new AgentDraft("From the first path", [])
            );
            var cutaway = await store.CreateAsync(copy, "claude", "Cutaway", AgentPermissionMode.Auto);
            await drafts.SaveByKeyAsync(copy, AgentDraftStore.DefaultDraftKey, new AgentDraft("From the copy", []));
            await drafts.SaveByKeyAsync(copy, AgentDraftStore.Key(cutaway.Id), new AgentDraft("Cutaway draft", []));
            string[] formerFolders = [store.ProjectDirectory(first), store.ProjectDirectory(copy)];

            Guid projectId = Guid.NewGuid();
            WriteProjectFile(first, projectId);
            WriteProjectFile(copy, projectId);
            var reopened = new AgentThreadStore(directory.FullName);
            Assert.That(
                (await reopened.ListAsync(first)).Select(thread => thread.Id),
                Is.EqualTo(new[] { opening.Id })
            );
            Assert.That(
                (await reopened.ListAsync(copy)).Select(thread => thread.Id),
                Is.EquivalentTo(new[] { opening.Id, cutaway.Id })
            );
            Assert.That(
                (await reopened.ReadTimelineAsync(copy, opening.Id)).OfType<AgentUserMessage>().Single().Text,
                Is.EqualTo("Trim the intro")
            );
            var reloaded = new AgentDraftStore(directory.FullName);
            Assert.That(
                (await reloaded.LoadByKeyAsync(copy, AgentDraftStore.DefaultDraftKey)).Draft!.Prompt,
                Is.EqualTo("From the first path")
            );
            Assert.That(
                (await reloaded.LoadByKeyAsync(first, AgentDraftStore.Key(cutaway.Id))).Draft!.Prompt,
                Is.EqualTo("Cutaway draft")
            );
            Assert.That(formerFolders.Where(Directory.Exists), Is.Empty);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    internal static void WriteProjectFile(string path, Guid id)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $$"""{"Id":"{{id}}","Name":"","items":[],"$type":"[Beutl.Core]Beutl:Project"}""");
    }
}
