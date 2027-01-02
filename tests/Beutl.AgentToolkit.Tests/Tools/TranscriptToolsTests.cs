using System.Collections.Immutable;
using System.Text.Json;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Audio;
using Beutl.Graphics.Shapes;
using Beutl.Matting;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.RuntimeComponents;
using Beutl.Speech;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;

namespace Beutl.AgentToolkit.Tests.Tools;

// Words with known times in place of the models, which are too large for a test.
public sealed class TranscriptToolsTests
{
    private static readonly SpeechWord[] s_words =
    [
        new("Um, ", 0.5, 1, IsFiller: true), new("today ", 1, 2), new("it ", 2, 2.5), new("is ", 2.5, 3), new("suny. ", 3, 4),
        new("Uh, ", 6, 6.5, IsFiller: true), new("tomorrow ", 6.5, 7.5), new("too. ", 7.5, 8.5),
    ];

    [Test]
    public async Task Stdio_advertises_transcript_inputs_and_routes()
    {
        var schemas = new (string Name, string[] Required, string[] Optional, bool ReadOnly)[]
        {
            ("transcribe_scene", ["language"], ["layers", "again", "downloadModels", "waitSeconds"], false),
            ("read_transcript", [], ["layers", "numbers", "fromParagraph", "maxWords"], true),
            ("cut_transcript_words", [], ["words", "fillers", "silences", "startSeconds", "endSeconds"], false),
            ("restore_transcript_words", ["words"], ["startSeconds", "endSeconds"], false),
            ("correct_transcript_words", ["corrections"], [], false),
            ("add_transcript_subtitles", [], ["templateId", "layers"], false),
        };
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(TestWorkspace.CreateDirectory());
        IList<McpClientTool> tools = await server.Client.ListToolsAsync();
        foreach (var expected in schemas)
        {
            McpClientTool tool = tools.Single(tool => tool.Name == expected.Name);
            JsonElement schema = tool.JsonSchema;
            IEnumerable<string?> required = schema.TryGetProperty("required", out JsonElement property)
                ? property.EnumerateArray().Select(item => item.GetString())
                : [];
            Assert.Multiple(() =>
            {
                Assert.That(required, Is.EquivalentTo(expected.Required), expected.Name);
                Assert.That(schema.GetProperty("properties").EnumerateObject().Select(item => item.Name),
                    Is.EquivalentTo(expected.Required.Concat(expected.Optional).Concat(["sceneId", "instanceId"])), expected.Name);
                Assert.That(tool.ProtocolTool.Annotations?.ReadOnlyHint ?? false, Is.EqualTo(expected.ReadOnly), expected.Name);
            });
        }
    }

    [Test]
    public async Task Words_are_read_cut_and_restored_with_their_picture_and_subtitles()
    {
        await using Workspace work = await Workspace.OpenAsync();

        ReadTranscriptResponse read = await work.Read();
        string name = read.Recordings.Single().Id;
        Assert.Multiple(() =>
        {
            Assert.That(read.Paragraphs.Select(part => part.Text), Is.EqualTo(new[]
            {
                "[0~]Um, [1]today [2]it [3]is [4]suny. (2.0s)", "[5~]Uh, [6]tomorrow [7]too. (1.5s)",
            }));
            Assert.That(read.Paragraphs[1].StartSeconds, Is.EqualTo(6));
            Assert.That(read.FillerCount, Is.EqualTo(2));
            Assert.That(read.SilenceCount, Is.EqualTo(2));
            Assert.That(read.NotTranscribedSeconds, Is.Zero);
            Assert.That(read.Recordings.Single().Language, Is.EqualTo("en"));
        });

        var subtitles = Success(await work.Call<AddTranscriptSubtitlesResponse>("add_transcript_subtitles"));
        Assert.That(subtitles.CreatedElementIds, Has.Count.EqualTo(2));
        int steps = work.Session.History.UndoCount;

        var cut = Success(await work.Call<EditTranscriptResponse>("cut_transcript_words", ("words", new[] { $"{name}:2-3" }), ("fillers", true)));
        read = await work.Read();
        Assert.Multiple(() =>
        {
            Assert.That(cut.Places, Is.EqualTo(3));
            Assert.That(cut.Seconds, Is.EqualTo(2).Within(0.05));
            Assert.That(cut.SpeechEndSeconds, Is.EqualTo(8).Within(0.05));
            Assert.That(read.Recordings.Single().Id, Is.EqualTo(name), "a cut leaves the names as they are");
            Assert.That(read.Paragraphs[0].Text, Does.StartWith("[0x]Um, [1]today [2x]it [3x]is [4]suny."));
            Assert.That(work.Subtitles, Is.EqualTo(new[] { "today suny.", "tomorrow too." }));
            Assert.That(work.Pictures, Has.Length.EqualTo(4), "the linked picture is cut with the sound");
            Assert.That(work.Session.History.UndoCount, Is.EqualTo(steps + 1));
            Assert.That(work.Session.IsDirty, Is.True);
        });
        string plain = string.Join(' ', (await work.Read(("numbers", false))).Paragraphs.Select(part => part.Text));
        Assert.That(plain, Is.EqualTo("today suny. tomorrow too."));

        Success(await work.Call<EditTranscriptResponse>("restore_transcript_words", ("words", new[] { $"{name}:2-3" })));
        Assert.That(work.Subtitles[0], Is.EqualTo("today it is suny."));
        Assert.That((await work.Call<EditTranscriptResponse>("restore_transcript_words", ("words", new[] { $"{name}:2" }))).Error?.Code,
            Is.EqualTo(ErrorCode.ValidationRejected), "it is there already");
    }

    [Test]
    public async Task Corrections_change_the_subtitles_and_make_older_names_invalid()
    {
        await using Workspace work = await Workspace.OpenAsync();
        string name = (await work.Read()).Recordings.Single().Id;
        Success(await work.Call<AddTranscriptSubtitlesResponse>("add_transcript_subtitles"));

        var corrected = Success(await work.Call<CorrectTranscriptResponse>("correct_transcript_words", ("corrections", new[]
        {
            new { words = $"{name}:4", text = "sunny." }, new { words = $"{name}:6-7", text = "tomorrow, too." },
        })));

        Assert.That(corrected.CorrectedCount, Is.EqualTo(2));
        Assert.That(work.Subtitles, Is.EqualTo(new[] { "Um, today it is sunny.", "Uh, tomorrow, too." }));
        Assert.That(corrected.Recordings.Single().Id, Is.Not.EqualTo(name));
        var stale = await work.Call<EditTranscriptResponse>("cut_transcript_words", ("words", new[] { $"{name}:6" }));
        Assert.That(stale.Error?.Hint, Does.Contain("read_transcript"));
        Assert.That(work.Pictures, Has.Length.EqualTo(1));
    }

    [Test]
    public async Task A_correction_does_not_go_over_a_cut()
    {
        await using Workspace work = await Workspace.OpenAsync();
        string name = (await work.Read()).Recordings.Single().Id;
        Success(await work.Call<EditTranscriptResponse>("cut_transcript_words", ("words", new[] { $"{name}:2" })));

        var divided = await work.Call<CorrectTranscriptResponse>("correct_transcript_words", ("corrections", new[] { new { words = $"{name}:1-4", text = "now it is sunny." } }));

        Assert.That(divided.Error?.Hint, Does.Contain("each side"));
        Assert.That((await work.Read()).Recordings.Single().Id, Is.EqualTo(name), "nothing has changed");
    }

    [Test]
    public async Task Words_in_two_places_need_a_time_and_locked_ones_stay()
    {
        await using Workspace work = await Workspace.OpenAsync();
        work.AddPicture(20);
        work.AddSound(20);
        string word = (await work.Read()).Recordings.Single().Id + ":1";

        var both = await work.Call<EditTranscriptResponse>("cut_transcript_words", ("words", new[] { word }));
        Assert.That(both.Error?.Message, Does.Contain("1.0, 21.0"));
        Success(await work.Call<EditTranscriptResponse>("cut_transcript_words", ("words", new[] { word }), ("startSeconds", 20)));
        var partly = await work.Call<EditTranscriptResponse>("cut_transcript_words", ("words", new[] { word + "-2" }));
        Assert.That(partly.Error?.Message, Does.Contain("2 places"), "only the second word is there twice");
        Assert.That(string.Concat((await work.Read(("numbers", false))).Paragraphs.Select(part => part.Text)).Split("today"), Has.Length.EqualTo(2));

        work.Session.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 1 }, IsLocked = { Value = true } });
        work.Session.History.Commit("Lock");
        var locked = await work.Call<EditTranscriptResponse>("cut_transcript_words", ("fillers", true));
        Assert.That(locked.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
    }

    [Test]
    public async Task Transcribing_asks_before_a_download_and_goes_on_between_the_calls()
    {
        await using Workspace work = await Workspace.OpenAsync(isHeard: false);

        var missing = await work.Call<TranscribeSceneResponse>("transcribe_scene", ("language", "en"));
        Assert.That(missing.Error?.Hint, Does.Contain("downloadModels"));
        Assert.That((await work.Call<TranscribeSceneResponse>("transcribe_scene", ("language", "xx"))).Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));

        // The server of this test never answers.
        var running = Success(await work.Call<TranscribeSceneResponse>(
            "transcribe_scene", ("language", "en"), ("downloadModels", true), ("waitSeconds", 0)));
        Assert.That((running.State, running.Phase, running.NotTranscribedSeconds), Is.EqualTo(("running", "downloading_models", 10d)));
        TranscriptionJobs jobs = work.Server.Services.GetRequiredService<TranscriptionJobs>();
        TranscriptionJob job = jobs.Find(work.Place)!;
        Success(await work.Call<TranscribeSceneResponse>("transcribe_scene", ("language", "en"), ("downloadModels", true), ("waitSeconds", 0)));
        Assert.That(jobs.Find(work.Place), Is.SameAs(job), "the same call waits for the one that is running");

        Success(await work.Call<TranscribeSceneResponse>("transcribe_scene", ("language", "ja"), ("downloadModels", true), ("waitSeconds", 0)));
        Assert.That(job.Task.IsCompleted, Is.True, "another one stops it");
        // Longer than the download of the first one takes to end.
        running = Success(await work.Call<TranscribeSceneResponse>(
            "transcribe_scene", ("language", "en"), ("downloadModels", true), ("waitSeconds", 0.5)));
        Assert.That(running.State, Is.EqualTo("running"), "it does not join the download that was stopped");

        using var stop = new CancellationTokenSource();
        Task<ToolResult<TranscribeSceneResponse>> waiting = work.Call<TranscribeSceneResponse>(
            "transcribe_scene", stop.Token, ("language", "fr"), ("downloadModels", true), ("waitSeconds", 3600));
        // The server has the call once the job is there.
        await TestLimits.UntilAsync(() => waiting.IsCompleted || jobs.Find(work.Place)?.Language == "fr");
        Assert.That(waiting.IsCompleted, Is.False, () => waiting.Result.Error?.Message ?? "");
        job = jobs.Find(work.Place)!;
        await stop.CancelAsync();
        Assert.That(async () => await waiting, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(async () => await job.Task, Throws.InstanceOf<OperationCanceledException>(), "stopping the call stops it too");
    }

    [Test]
    public async Task Words_heard_again_can_be_undone_when_the_transcription_is_stopped()
    {
        await using Workspace work = await Workspace.OpenAsync();
        Success(await work.Call<AddTranscriptSubtitlesResponse>("add_transcript_subtitles"));
        string[] subtitles = work.Subtitles;
        string name = (await work.Read()).Recordings.Single().Id;
        Success(await work.Call<TranscribeSceneResponse>(
            "transcribe_scene", ("language", "ja"), ("again", true), ("downloadModels", true), ("waitSeconds", 0)));

        // As far as it has come.
        work.Hear([new SpeechWord("rain.", 1, 1.5)]);
        Success(await work.Call<TranscribeSceneResponse>(
            "transcribe_scene", ("language", "en"), ("again", true), ("downloadModels", true), ("waitSeconds", 0)));
        Assert.That(work.Subtitles, Is.EqualTo(new[] { "rain." }));
        TranscriptionJobs jobs = work.Server.Services.GetRequiredService<TranscriptionJobs>();
        TranscriptionJob job = jobs.Find(work.Place)!;
        Assert.That(Success(await work.Call<TranscribeSceneResponse>("transcribe_scene", ("language", "en"))).State, Is.EqualTo("finished"));
        Assert.That(job.Task.IsCompleted, Is.True, "nothing is left to hear, so nothing goes on");

        work.Session.History.Undo();
        Assert.That(work.Subtitles, Is.EqualTo(subtitles));
        Assert.That((await work.Read()).Recordings.Single().Id, Is.EqualTo(name));

        // The agent goes on to another scene meanwhile.
        Success(await work.Call<TranscribeSceneResponse>(
            "transcribe_scene", ("language", "en"), ("again", true), ("downloadModels", true), ("waitSeconds", 0)));
        ((string, Guid) place, Scene scene) = (work.Place, work.Session.Scene);
        Success(await work.Call<AddSceneResponse>("add_scene",
            ("session", work.Session.SessionId), ("width", 640), ("height", 360), ("start", "0"), ("duration", "10")));
        work.Hear([new SpeechWord("snow.", 1, 1.5)]);
        await jobs.StopAsync(place, jobs.Find(place)!);
        Assert.That(Workspace.GetSubtitles(scene), Is.EqualTo(new[] { "snow." }));
        Assert.That((work.Subtitles, work.Session.History.CanUndo), Is.EqualTo((Array.Empty<string>(), false)));
    }

    // Cleaning up unused assets needs to know all that the history keeps.
    [Test]
    public async Task Edits_of_the_transcript_leave_the_references_of_the_history_known()
    {
        await using Workspace work = await Workspace.OpenAsync();
        string name = (await work.Read()).Recordings.Single().Id;
        Success(await work.Call<AddTranscriptSubtitlesResponse>("add_transcript_subtitles"));
        Success(await work.Call<EditTranscriptResponse>("cut_transcript_words", ("words", new[] { $"{name}:2" })));
        Success(await work.Call<CorrectTranscriptResponse>("correct_transcript_words", ("corrections", new[]
        {
            new { words = $"{name}:4", text = "sunny." },
        })));
        Success(await work.Call<TranscribeSceneResponse>(
            "transcribe_scene", ("language", "ja"), ("again", true), ("downloadModels", true), ("waitSeconds", 0)));
        work.Hear([new SpeechWord("rain.", 1, 1.5)]);
        TranscriptionJobs jobs = work.Server.Services.GetRequiredService<TranscriptionJobs>();
        await jobs.StopAsync(work.Place, jobs.Find(work.Place)!);
        Assert.That(work.Subtitles, Is.EqualTo(new[] { "rain." }));

        var operations = work.Session.History.GetRetainedOperations().ToArray();
        Assert.That(operations.OfType<Beutl.Editor.Operations.CustomOperation>().Count(), Is.GreaterThanOrEqualTo(5));
        Assert.That(operations.Where(operation => Beutl.Editor.Operations.ChangeOperationTargets.RetainedValues(operation) is null), Is.Empty);
        Assert.That(Beutl.Editor.ProjectAssetReferences.Capture(work.Session.Project, [], operations, CancellationToken.None).Incomplete, Is.False);
    }

    private static T Success<T>(ToolResult<T> result)
    {
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        return result.Value!;
    }

    // A picture and its sound of ten seconds, which are linked.
    private sealed class Workspace : IAsyncDisposable
    {
        private readonly string _home = TestWorkspace.CreateDirectory();
        private readonly RuntimeComponentManager _components;
        private readonly TranscriptionService _service;
        private string _media = "";

        private Workspace()
        {
            _components = new RuntimeComponentManager(_home, static () => new Silent());
            _components.Register(new OnnxRuntimeComponent(_home, OnnxRuntimeDistribution.Current));
            _service = TranscriptionService.Create(_components, static () => throw new InvalidOperationException("Nothing is to be read."), _home);
        }

        public InProcessAgentToolkitServer Server { get; private set; } = null!;

        public FileEditingSession Session { get; private set; } = null!;

        public (string Project, Guid Scene) Place => (Path.GetDirectoryName(Session.Project.Uri!.LocalPath)!, Session.Scene.Id.Value);

        public Element[] Pictures => [.. Session.Scene.Children.Where(static element => element.Objects.Any(static value => value is RectShape))];

        public string[] Subtitles => GetSubtitles(Session.Scene);

        public static string[] GetSubtitles(Scene scene)
            =>
            [
                .. scene.Children.OrderBy(static element => element.Start.Value)
                    .SelectMany(static element => element.Objects.OfType<TextBlock>()).Select(static text => text.Text.Value!),
            ];

        public static async Task<Workspace> OpenAsync(bool isHeard = true)
        {
            var work = new Workspace();
            work.Server = await InProcessAgentToolkitServer.StartAsync(TestWorkspace.CreateDirectory(), services => services.AddSingleton(work._service));
            string folder = TestWorkspace.CreateDirectory();
            Success(await work.Call<CreateProjectResponse>("create_project",
                ("path", Path.Combine(folder, "Talk.bep")), ("width", 640), ("height", 360), ("frameRate", 30), ("duration", "00:00:40")));
            work.Session = (FileEditingSession)work.Server.Services.GetRequiredService<AgentSessionManager>().RequireSession();
            work._media = Path.Combine(folder, "talk.wav");
            await File.WriteAllTextAsync(work._media, "speech");
            Element picture = work.AddPicture(0), sound = work.AddSound(0);
            work.Session.Scene.Groups.Add(ImmutableHashSet.Create(picture.Id.Value, sound.Id.Value));
            work.Session.History.Commit("Seed");
            if (isHeard)
                work.Hear(s_words);
            return work;
        }

        // What the transcription service writes down.
        public void Hear(IReadOnlyList<SpeechWord> words)
            => _service.Update(Place.Project, _media, known => known.With(new SpeechRange(0, 10), words) with { Language = "en" });

        public Element AddPicture(double at) => Add(at, 0, new RectShape());

        public Element AddSound(double at) => Add(at, 1, new SourceSound { Source = { Value = SoundSource.Open(_media) } });

        public async Task<ReadTranscriptResponse> Read(params (string Name, object? Value)[] args)
            => Success(await Call<ReadTranscriptResponse>("read_transcript", args));

        public Task<ToolResult<T>> Call<T>(string tool, params (string Name, object? Value)[] args) => Call<T>(tool, CancellationToken.None, args);

        public async Task<ToolResult<T>> Call<T>(string tool, CancellationToken cancellationToken, params (string Name, object? Value)[] args)
            => ToolResultReader.Read<T>(await Server.Client.CallToolAsync(
                tool, args.ToDictionary(static arg => arg.Name, static arg => arg.Value), cancellationToken: cancellationToken));

        public async ValueTask DisposeAsync()
        {
            await Server.DisposeAsync();
            _components.Dispose();
        }

        private Element Add(double at, int layer, Beutl.Engine.EngineObject content)
        {
            Element element = TestWorkspace.AddElement(
                Session.Scene, MediaTime.FromSeconds(at), MediaTime.FromSeconds(10), $"{Guid.NewGuid():N}.belm");
            element.ZIndex.Value = layer;
            element.AddObject(content);
            Session.History.Commit("Add");
            return element;
        }
    }

    private sealed class Silent : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            // A download takes a moment to end, in which nobody may join it.
            await Task.Delay(200, CancellationToken.None);
            throw new OperationCanceledException(cancellationToken);
        }
    }
}
