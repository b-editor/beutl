using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Language;
using Beutl.Media;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// The notes in an Agent tab: in the draft of its thread, in the queue and in the thread's messages.
public sealed class AgentTabReviewNotesTests
{
    private static readonly byte[] s_png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="
    );

    [AvaloniaTest]
    public async Task NotesStayWithTheDraftOfTheirThreadInEveryTabThatShowsIt()
    {
        await using var workspace = new AgentTabTestWorkspace();
        AgentReviewNote first = await NoteAsync(workspace, 2.4, "Too close to the edge"),
            second = new(Guid.NewGuid(), 4, EndSeconds: 6.5);
        using (var closing = workspace.CreateWorkspace(workspace.Editor))
        {
            await closing.InitializeAsync();
            await closing.AddNoteAsync(first);
            await closing.AddNoteAsync(second);
            Assert.That(
                (closing.NotesTitle, closing.PromptPlaceholder, closing.CanSend),
                Is.EqualTo((string.Format(AgentStrings.ReviewNotesCount, 2), AgentStrings.ReviewNotesPrompt, true))
            );
        }
        // As after a restart, from the file.
        var saved = await new AgentDraftStore(workspace.Root).LoadByKeyAsync(
            workspace.ProjectPath,
            AgentDraftStore.DefaultDraftKey
        );
        Assert.That(
            saved.Draft!.Notes!.Select(note => (note.Id, note.Text, note.EndSeconds)),
            Is.EqualTo(new[] { (first.Id, "Too close to the edge", (double?)null), (second.Id, null, 6.5) })
        );

        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        Assert.That(
            model.Notes.Select(item => (item.Number, item.Note.Id)),
            Is.EqualTo(new[] { (1, first.Id), (2, second.Id) })
        );
        model.Prompt = "And check the rest";
        await model.SendAsync();
        Assert.That((model.HasNotes, model.Prompt), Is.EqualTo((false, (string?)null)));

        // Another tab with the thread shares its draft.
        using var other = workspace.CreateWorkspace(workspace.Editor);
        await other.InitializeAsync();
        await model.AddNoteAsync(second);
        Assert.That(other.Notes.Single().Note, Is.EqualTo(second));
        other.SetNoteText(second.Id, "  Faster  ");
        Assert.That(model.Notes.Single().Text, Is.EqualTo("Faster"));
        await model.NewThreadAsync();
        Assert.That((model.HasNotes, other.HasNotes), Is.EqualTo((false, true)));
        other.RemoveAllNotes();
        Assert.That(other.HasNotes, Is.False);
    }

    [AvaloniaTest]
    public async Task ThePictureOfANoteGoesWithItUnlessAMessageHasIt()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        AgentReviewNote removed = await NoteAsync(workspace, 1),
            sent = await NoteAsync(workspace, 2, "Wider");
        await model.AddNoteAsync(removed);
        await model.AddNoteAsync(sent);
        Assert.That(model.Notes[0].Picture, Is.Not.Null);
        model.RemoveNote(removed.Id);
        Assert.That((File.Exists(removed.ImagePath), File.Exists(sent.ImagePath)), Is.EqualTo((false, true)));

        await model.SendAsync();
        var item = model.Timeline.OfType<AgentUserItem>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(item.Notes.Single().Note, Is.EqualTo(sent));
            Assert.That(item.CopiedText, Is.EqualTo($"{item.Text}\n1. 0:02.0: Wider"));
            Assert.That(
                model.ThreadTitle,
                Is.EqualTo("Wider"),
                "What the first note says tells the thread from others."
            );
            Assert.That(model.Controller!.PromptHistory, Is.Empty, "The user has typed no message.");
        });
        // The note comes back with the message, and its picture stays with the thread.
        await model.EditFromMessageAsync(item);
        Assert.That((model.Prompt, model.Notes.Single().Note), Is.EqualTo(((string?)null, sent)));
        model.RemoveAllNotes();
        Assert.That(File.Exists(sent.ImagePath), Is.True);
    }

    [AvaloniaTest]
    public async Task QueuedSteeredAndRepeatedMessagesKeepTheirNotes()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var requests = new List<AgentTurnRequest>();
        var finish = new TaskCompletionSource();
        workspace.Bridge.Script = async (request, ct) =>
        {
            requests.Add(request);
            await finish.Task.WaitAsync(ct);
            workspace.Bridge.Emit(
                new AgentAssistantMessageCompleted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "Done")
            );
        };
        model.Prompt = "Trim the intro";
        Task run = model.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => requests.Count == 1);

        AgentReviewNote note = await NoteAsync(workspace, 2.4, "Wider");
        await model.AddNoteAsync(note);
        await model.SendAsync();
        var queued = model.QueuedMessages.Single();
        Assert.That(
            (queued.Preview, model.HasNotes, model.CanEditQueuedMessage),
            Is.EqualTo((string.Format(AgentStrings.ReviewNotesCount, 1), false, true))
        );
        await model.EditQueuedMessageAsync(queued);
        Assert.That(
            (model.Prompt, model.Notes.Single().Note, model.QueuedMessages.Count),
            Is.EqualTo(((string?)null, note, 0))
        );
        Assert.That(model.CanEditQueuedMessage, Is.False, "The composer is in use.");

        await model.SendAlternateAsync();
        Assert.That(workspace.Submissions[^1].Prompt, Is.EqualTo(string.Format(AgentStrings.ReviewNotesCount, 1)));
        finish.SetResult();
        await run;
        await HeadlessTestHelpers.WaitUntilAsync(() => !model.IsRunning);
        Assert.That(
            model.Timeline.OfType<AgentUserItem>().Select(item => item.Notes.Count),
            Is.EqualTo(new[] { 0, 1 })
        );

        await model.RetryMessageAsync(model.Timeline.OfType<AgentAssistantItem>().Last());
        await HeadlessTestHelpers.WaitUntilAsync(() => requests.Count == 2 && !model.IsRunning);
        Assert.That(requests[1].Notes, Is.EqualTo(new[] { note }));
    }

    [Test]
    public void ANoteSaysWhenItIsAndWhatItIsOn()
    {
        AgentNoteElement title = new("1", "Title"),
            ball = new("2", "Ball"),
            date = new("3", "Date"),
            wall = new("4", "Wall", IsBehind: true);
        string Detail(double start, double? end = null, params AgentNoteElement[] elements) =>
            AgentReviewNoteItem.DetailOf(new(Guid.NewGuid(), start, EndSeconds: end, Elements: elements));
        Assert.Multiple(() =>
        {
            Assert.That(Detail(2.433), Is.EqualTo("0:02.4"));
            Assert.That(Detail(59.96, 3725.5), Is.EqualTo("1:00.0–1:02:05.5"));
            Assert.That(Detail(0, null, title), Is.EqualTo("0:00.0 · Title"));
            Assert.That(
                Detail(75, null, ball, title, date, wall),
                Is.EqualTo("1:15.0 · Ball +2"),
                "A backdrop is not worth a mention."
            );
            Assert.That(Detail(75, null, wall), Is.EqualTo("1:15.0 · Wall"));
        });
    }

    [Test]
    public void ALineDrawnByHandKeepsItsShapeWithFewPoints()
    {
        double[] points =
        [
            .. Enumerable.Range(0, 1000).SelectMany(index => new[] { index * 0.5, Math.Sin(index * 0.01) * 100 + 100 }),
        ];
        AgentNoteRegion region = AgentNoteMarks.Path(points);
        Assert.Multiple(() =>
        {
            Assert.That(region.Path, Has.Count.LessThanOrEqualTo(242).And.Count.GreaterThan(100));
            Assert.That(
                region.Path!.Take(2).Concat(region.Path!.TakeLast(2)),
                Is.EqualTo(new[] { 0, 100, 499.5, Math.Round(points[^1], 1) })
            );
            Assert.That(
                (region.X, region.Y, region.Width, region.Height),
                Is.EqualTo((0.0, 0.0, 499.5, 200.0)).Within(0.2)
            );
        });
    }

    [Test]
    public void ThePictureOfALargeFrameIsScaledDownWithItsMark()
    {
        using var frame = new Bitmap(
            3840,
            2160,
            BitmapColorType.RgbaF16,
            BitmapAlphaType.Premul,
            BitmapColorSpace.LinearSrgb
        );
        using var stream = new MemoryStream();
        AgentNoteMarks.WritePicture(frame, AgentNoteMarks.Box(960, 540, 2880, 1620), stream);
        stream.Position = 0;
        using Bitmap picture = Bitmap.FromStream(stream);
        Assert.That((picture.Width, picture.Height), Is.EqualTo((1600, 900)));
        using Bitmap bgra = picture.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb);
        (int, int) RedAndBlue(int x, int y) => (bgra.GetRow(y)[x * 4 + 2], bgra.GetRow(y)[x * 4]);
        Assert.That(RedAndBlue(400, 450), Is.EqualTo((0x25, 0xEB)).Within(12));
        Assert.That(RedAndBlue(800, 450), Is.EqualTo((0, 0)).Within(12));
    }

    private static async Task<AgentReviewNote> NoteAsync(
        AgentTabTestWorkspace workspace,
        double seconds,
        string? text = null
    ) =>
        new(
            Guid.NewGuid(),
            seconds,
            text,
            ImagePath: (await workspace.SaveFrameImageAsync(s_png, CancellationToken.None)).Path
        );
}
