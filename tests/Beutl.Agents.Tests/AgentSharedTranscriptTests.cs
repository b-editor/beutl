using System.Text.Json;
using Beutl.Agents;

namespace Beutl.Agents.Tests;

// The transcript of a thread on its way from one computer to another.
public sealed class AgentSharedTranscriptTests
{
    private const string Private = "/Users/user/Pictures/private.png";

    private static string Write(params AgentTimelineEvent[] entries)
        => string.Concat(entries.Select(entry => JsonSerializer.Serialize(entry, AgentTimelineJson.Options) + "\n"));

    private static AgentUserMessage Say(string text, params string[] files)
        => new(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, text, [.. files.Select(file => new AgentUserAttachment(file, "file", null, null, IsImage: true))]);

    // The files that the threads of this computer would have in their messages.
    private static async Task<string[]> TakeInAsync(string transcript)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("beutl-shared-transcript-");
        try
        {
            string project = Path.Combine(directory.FullName, "project.bep");
            var store = new AgentThreadStore(directory.FullName);
            var thread = new AgentThreadMetadata(Guid.NewGuid(), "claude-code", "Title", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, AgentPermissionMode.Auto);
            string here = AgentSharedTranscript.Rename(AgentSharedTranscript.Check(transcript), name => $"there:{name}");
            await store.TakeSharedAsync(project, [new AgentSharedChange(thread.Id, thread, here)], "Laptop", AgentPermissionMode.Auto, default);
            return [.. (await store.ReadTimelineAsync(project, thread.Id)).OfType<AgentUserMessage>()
                .SelectMany(message => (message.Attachments ?? []).Select(file => file.Path).Concat((message.Notes ?? []).Select(note => note.ImagePath).OfType<string>()))];
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Test]
    public async Task A_transcript_stays_as_it_is_but_for_the_names_of_its_files()
    {
        AgentUserMessage message = Say("日本語 <b>\"quoted\"</b>\r\n+1", Private);
        string transcript = Write(new AgentTurnStarted(message.ThreadId, message.TurnId, message.Timestamp), message,
            new AgentAssistantMessageCompleted(message.ThreadId, message.TurnId, message.Timestamp, "Done\n"), new AgentTurnCompleted(message.ThreadId, message.TurnId, message.Timestamp));

        Assert.That(AgentSharedTranscript.Check(transcript), Is.EqualTo(transcript));
        Assert.That(AgentSharedTranscript.Rename(transcript, name => name), Is.EqualTo(transcript));
        Assert.That(AgentSharedTranscript.Rename(AgentSharedTranscript.Rename(transcript, _ => "there"), _ => Private), Is.EqualTo(transcript));
        Assert.That(await TakeInAsync(transcript), Is.EqualTo(new[] { $"there:{Private}" }));
    }

    // Nobody could read the thread any more, or give it to another computer.
    [Test]
    public async Task What_is_no_event_does_not_get_into_a_thread()
    {
        AgentUserMessage message = Say("Look", "/a.png");
        string line = Write(message).TrimEnd('\n'), broken = line.Replace("[{", "[null,{", StringComparison.Ordinal);
        Assert.That(broken, Is.Not.EqualTo(line));
        string transcript = $"{broken}\n{{\"type\":\"turnStarted\",\"turnId\":1}}\nnothing\n{line}\n";

        string taken = AgentSharedTranscript.Rename(AgentSharedTranscript.Check(transcript), name => $"there:{name}");

        Assert.That(await TakeInAsync(transcript), Is.EqualTo(new[] { "there:/a.png" }));
        Assert.That(() => AgentSharedTranscript.Create(taken.Split('\n', StringSplitOptions.RemoveEmptyEntries)), Throws.Nothing);
    }

    [Test]
    public void Another_thread_has_its_own_ID_and_says_the_same()
    {
        Guid other = Guid.NewGuid();
        AgentUserMessage message = Say("Look");
        message = message with { Text = $"In {message.ThreadId} and \"threadId\":\"{message.ThreadId}\"" };
        AgentToolCallStarted call = new(message.ThreadId, message.TurnId, message.Timestamp, "1", "read_thread", Input: JsonSerializer.SerializeToElement(new { threadId = message.ThreadId }));

        string reassigned = AgentSharedTranscript.Reassign(Write(message, call), message.ThreadId, other);

        Assert.That(reassigned, Is.EqualTo(Write(message with { ThreadId = other }, call with { ThreadId = other })));
    }

    // Something that is not what it looks like could make this computer give a file away that nobody here has sent.
    [TestCase("line")]
    [TestCase("escape")]
    [TestCase("order")]
    [TestCase("twice")]
    [TestCase("case")]
    [TestCase("bothCases")]
    [TestCase("note")]
    public async Task A_file_that_nobody_here_has_sent_is_not_in_a_message(string kind)
    {
        AgentUserMessage message = Say("Look", Private);
        string line = Write(message).TrimEnd('\n');
        string answer = Write(new AgentAssistantMessageCompleted(message.ThreadId, message.TurnId, message.Timestamp, "Done")).TrimEnd('\n');
        string files = $$"""[{"path":"{{Private}}","label":"file","isImage":true}]""";
        string sent = kind switch
        {
            "line" => $"{answer}\r{line}",
            "escape" => line.Replace("\"type\"", "\"\\u0074ype\"", StringComparison.Ordinal),
            "order" => line.Replace("\"type\":\"userMessage\",", "", StringComparison.Ordinal).Replace("\"text\":", "\"type\":\"userMessage\",\"text\":", StringComparison.Ordinal),
            "twice" => $$"""{{line[..^1]}},"attachments":{{files}}}""",
            "case" => line.Replace("\"attachments\"", "\"Attachments\"", StringComparison.Ordinal),
            "bothCases" => $$"""{{line[..^1]}},"Attachments":{{files}}}""",
            _ => Write(Say("Look") with { Notes = [new AgentReviewNote(Guid.NewGuid(), 1, "Here", ImagePath: Private)] }).Replace("\"imagePath\"", "\"ImagePath\"", StringComparison.Ordinal),
        };

        Assert.That(sent, Does.Contain(Private), "The test says nothing otherwise.");
        Assert.That(await TakeInAsync(sent + "\n"), Has.None.EqualTo(Private));
        Assert.That(AgentSharedTranscript.Rename(AgentSharedTranscript.Check(sent + "\n"), name => $"there:{name}"), Does.Not.Contain($"\"{Private}\""));
    }
}
