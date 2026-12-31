using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Serialization;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Editor.Services.Captions;
using Beutl.Language;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.Speech;
using Beutl.Speech.Editing;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed record TranscribeSceneResponse(string State, string Language, double NotTranscribedSeconds)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Phase { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Progress { get; init; }
}

public sealed record TranscriptRecording(string Id, string Path, string Language, int WordCount);

public sealed record TranscriptPart(string Recording, int Layer, double? StartSeconds, double? EndSeconds, string Text);

public sealed record ReadTranscriptResponse(
    IReadOnlyList<TranscriptRecording> Recordings, IReadOnlyList<TranscriptPart> Paragraphs, int ParagraphCount, int FillerCount, int SilenceCount,
    double NotTranscribedSeconds)
{
    // Of the timeline; subtract this for the scene-relative times that links and render_still use.
    public double SceneStartSeconds { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? NextParagraph { get; init; }
}

public sealed record EditTranscriptResponse(bool Changed, int Places, double Seconds, double SpeechEndSeconds)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? CreatedElementIds { get; init; }
}

public sealed record TranscriptCorrection(
    [property: Description("The words that were heard wrong, such as \"k7d2:12\" or \"k7d2:12-13\".")] string Words,
    [property: Description("What was said, with its punctuation.")] string Text);

public sealed record CorrectTranscriptResponse(int CorrectedCount, IReadOnlyList<TranscriptRecording> Recordings);

public sealed record AddTranscriptSubtitlesResponse(bool Added, IReadOnlyList<string> CreatedElementIds);

[McpServerToolType]
public sealed class TranscriptTools(
    AgentSessionManager sessions, TranscriptionService transcription, TranscriptionJobs jobs, ObjectTemplateService templates,
    GlobalConfiguration configuration, DecoderRegistry decoders) : ToolBase
{
    private const string WordsDescription = "Words by their recording and number in read_transcript, such as \"k7d2:12\", or \"k7d2:12-15\" with all between them.";
    private const string StartDescription = "Only from this timeline second on, such as when the same recording is in two places.";
    private const string EndDescription = "Only up to this timeline second.";

    [McpServerTool(Name = "transcribe_scene")]
    [Description("Writes down what is said in the scene's sound, on this computer, for read_transcript. What was transcribed before is kept and not heard again. Returns state 'finished', or 'running' with the progress after waitSeconds: call it again with the same arguments to go on waiting. A call with other arguments stops one that is running.")]
    public ValueTask<ToolResult<TranscribeSceneResponse>> TranscribeScene(
        [Description("The language that is spoken: ja, en, zh, ko, fr, de, es, it, pt, nl, pl, el, vi, or ar. The wrong one gives a useless text for Japanese speech or for any other speech taken for Japanese, so ask when nothing tells.")]
        string language,
        [Description("Timeline layer indices (ZIndex) with speech. Omit for all sound; leave music with words out.")]
        int[]? layers = null,
        [Description("Transcribe everything again, such as in another language. Corrections of the words are lost; undo brings them back.")]
        bool again = false,
        [Description("Download the models when they are not on this computer: about 790 MB for Japanese, 590 MB for all other languages together.")]
        bool downloadModels = false,
        [Description("How long to wait for the end, from 0 to 3600 seconds.")]
        double waitSeconds = 45,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(async () =>
        {
            if (!SpeechLanguages.All.Contains(language))
                throw ReconcileException.Rejected($"Choose one of these languages: {string.Join(", ", SpeechLanguages.All)}.", nameof(language));
            if (!double.IsFinite(waitSeconds) || waitSeconds is < 0 or > 3600)
                throw ReconcileException.Rejected("Supply a wait between 0 and 3600 seconds.", nameof(waitSeconds));
            if (!transcription.IsAvailable)
                throw ReconcileException.Rejected(Strings.Transcript_Unavailable_Description);

            IEditingSession session = sessions.RequireSession();
            string project = await LoadAsync(session, cancellationToken).ConfigureAwait(false);
            HashSet<int>? selected = layers?.ToHashSet();
            string request = $"{language}|{again}|{(selected == null ? "" : string.Join(',', selected.Order()))}";
            // Copies of a project have scenes with the same ID.
            Scene scene = session.ReadOnSession(() => RequireSceneRoot(session));
            (string, Guid) place = (project, scene.Id.Value);
            TranscriptionJob? job = jobs.Find(place);
            if (job == null || job.Request != request || job.IsStopping)
            {
                bool isEmpty = ReadParts().Count == 0;
                SpeechModelStatus models = transcription.GetModelStatus(language);
                if (!isEmpty && models.State != SpeechModelState.Ready && !downloadModels)
                {
                    throw ReconcileException.Rejected(
                        $"The models for this language are not on this computer. The download has {Math.Round(models.BytesTotal / 1e6)} MB.", nameof(downloadModels),
                        "Pass downloadModels: true to download them first.");
                }

                if (job != null)
                    await jobs.StopAsync(place, job).ConfigureAwait(false);
                if (isEmpty)
                    return Finished();
                IReadOnlyList<TranscriptionRequest> parts = ReadParts();
                (string, Transcript?)[] before = again ? ReadScene(editor => editor.Remember(project, parts)) : [];
                job = jobs.Start(place, request, project, language, parts, () => RecordAgainAsync(session, scene, project, before));
            }

            try
            {
                await job.Task.WaitAsync(TimeSpan.FromSeconds(waitSeconds), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException) when (!job.Task.IsCompleted)
            {
                (string phase, double progress) = job.Status;
                return new TranscribeSceneResponse("running", language, GetMissingSeconds()) { Phase = phase, Progress = Math.Round(progress, 3) };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Whoever stops the agent wants this to stop too.
                await jobs.StopAsync(place, job).ConfigureAwait(false);
                throw;
            }
            catch (IOException ex)
            {
                jobs.Remove(place, job);
                throw ReconcileException.Rejected(ex.Message, nameof(downloadModels), "Check the network connection and call it again.");
            }
            catch
            {
                jobs.Remove(place, job);
                throw;
            }

            jobs.Remove(place, job);
            return Finished();

            // The session can go on to another scene meanwhile.
            T ReadScene<T>(Func<TranscriptEditor, T> read) => session.ReadOnSession(() => read(CreateEditor(scene, session.History)));

            IReadOnlyList<TranscriptionRequest> ReadParts() => ReadScene(editor =>
            {
                SpeechTimeline timeline = editor.CreateTimeline(project, selected);
                if (timeline.Clips.Count == 0)
                    throw ReconcileException.Rejected("No element on these layers has sound from a file.", nameof(layers));
                return again ? timeline.GetAll() : timeline.Missing;
            });

            TranscribeSceneResponse Finished() => new("finished", language, GetMissingSeconds());

            double GetMissingSeconds() => Math.Round(ReadScene(editor => editor.CreateTimeline(project, selected).MissingSeconds), 1);
        });

    [McpServerTool(Name = "read_transcript", ReadOnly = true)]
    [Description("Reads what is said in the scene as text in paragraphs. Each word has its number in front: [12]today. ~ marks a filler word such as um, x a word that is cut, (1.4s) a silence. Name a word to the other transcript tools by its paragraph's recording and that number, such as k7d2:12. Times are timeline seconds. Call transcribe_scene first when notTranscribedSeconds is not 0.")]
    public ValueTask<ToolResult<ReadTranscriptResponse>> ReadTranscript(
        [Description("Optional timeline layer indices (ZIndex). Omit for all layers.")]
        int[]? layers = null,
        [Description("False for the plain text of what is in the scene, which is about a third as long: to find out what it is about, or to quote it.")]
        bool numbers = true,
        [Description("The first paragraph to return, from nextParagraph of the call before.")]
        int fromParagraph = 0,
        [Description("Stop after the paragraph with this many words, from 1 to 20000.")]
        int maxWords = 1500,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(async () =>
        {
            if (fromParagraph < 0)
                throw ReconcileException.Rejected("Supply 0 or more.", nameof(fromParagraph));
            if (maxWords is < 1 or > 20000)
                throw ReconcileException.Rejected("Supply a number from 1 to 20000.", nameof(maxWords));
            IEditingSession session = sessions.RequireSession();
            string project = await LoadAsync(session, cancellationToken).ConfigureAwait(false);
            return session.ReadOnSession(() =>
            {
                Scene scene = RequireSceneRoot(session);
                TranscriptText text = CreateText(scene, project, layers);
                TranscriptParagraph[] all = [.. text.Timeline.Paragraphs.Where(paragraph => paragraph.Items.Any(static item => !item.IsSilence))];
                var parts = new List<TranscriptPart>();
                int next = fromParagraph;
                for (int count = 0; next < all.Length && count < maxWords; next++)
                {
                    TranscriptParagraph paragraph = all[next];
                    count += paragraph.Items.Count(static item => !item.IsSilence);
                    string written = text.Write(paragraph, numbers);
                    if (written.Length == 0)
                        continue;
                    TranscriptItem[] there = [.. paragraph.Items.Where(static item => item is { IsCut: false, IsSilence: false })];
                    parts.Add(new TranscriptPart(
                        text.GetName(paragraph), paragraph.Items[0].Clip.Element.ZIndex.Value,
                        there.Length > 0 ? Round(there[0].SceneStart) : null, there.Length > 0 ? Round(there[^1].SceneEnd) : null, written));
                }

                return new ReadTranscriptResponse(
                    Describe(text), parts, all.Length, text.Timeline.Items.Count(static item => item is { IsFiller: true, IsCut: false }),
                    text.Timeline.Items.Count(static item => item is { IsSilence: true, IsCut: false }), Round(text.Timeline.MissingSeconds))
                {
                    SceneStartSeconds = scene.Start.Value.ToSeconds(),
                    NextParagraph = next < all.Length ? next : null,
                };
            });
        });

    [McpServerTool(Name = "cut_transcript_words")]
    [Description("Cuts words out of the scene with their picture and sound, closes the gaps on all layers, and has the subtitles of add_transcript_subtitles follow, in one undo step. Linked elements are cut together, and what goes on over a cut, such as music, stays whole. The words stay in the transcript, marked x, and restore_transcript_words brings them back. Pass all cuts of one pass in one call.")]
    public ValueTask<ToolResult<EditTranscriptResponse>> CutTranscriptWords(
        [Description(WordsDescription)]
        string[]? words = null,
        [Description("Also cut all filler words, those marked ~.")]
        bool fillers = false,
        [Description("Also cut all silences of 0.75 seconds or more. 0.3 seconds of each one stay.")]
        bool silences = false,
        [Description(StartDescription)]
        double? startSeconds = null,
        [Description(EndDescription)]
        double? endSeconds = null,
        CancellationToken cancellationToken = default)
        => ChangeWords(CommandNames.CutWords, words, startSeconds, endSeconds, fillers || silences,
            item => item is { IsCut: false } && ((fillers && item.IsFiller) || (silences && item.IsSilence)),
            static item => !item.IsCut, "These words are cut already.",
            static (editor, project, selection) => editor.Cut(project, selection), cancellationToken);

    [McpServerTool(Name = "restore_transcript_words")]
    [Description("Brings words back that were cut, with their picture and sound, and moves what follows, in one undo step. A recording whose words are all cut is gone from the scene; only undo brings it back.")]
    public ValueTask<ToolResult<EditTranscriptResponse>> RestoreTranscriptWords(
        [Description(WordsDescription + " Those marked x.")]
        string[] words,
        [Description(StartDescription)]
        double? startSeconds = null,
        [Description(EndDescription)]
        double? endSeconds = null,
        CancellationToken cancellationToken = default)
        => ChangeWords(CommandNames.RestoreWords, words, startSeconds, endSeconds, hasGroups: false, static _ => false,
            static item => item.IsCut, "These words are not cut.",
            static (editor, project, selection) => editor.Restore(project, selection), cancellationToken);

    [McpServerTool(Name = "correct_transcript_words")]
    [Description("Writes other letters for words that were heard wrong, such as names, in one undo step. Picture and sound stay as they are, and linked subtitles change with them. The recording has another ID afterwards, which is returned, and the words after a correction other numbers: call read_transcript again before naming more words.")]
    public ValueTask<ToolResult<CorrectTranscriptResponse>> CorrectTranscriptWords(
        [Description("Each with the words and the text that takes their place.")]
        TranscriptCorrection[] corrections,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(async () =>
        {
            if (corrections is not { Length: > 0 })
                throw ReconcileException.Rejected("Supply at least one correction.", nameof(corrections));
            IEditingSession session = sessions.RequireSession();
            string project = await LoadAsync(session, cancellationToken).ConfigureAwait(false);
            return await EditAsync(session, CommandNames.CorrectWords, (scene, editor) =>
            {
                TranscriptText text = CreateText(scene, project);
                var found = new List<(TranscriptItem[] Words, string Text)>();
                foreach (TranscriptCorrection correction in corrections)
                {
                    if (string.IsNullOrWhiteSpace(correction?.Text))
                        throw ReconcileException.Rejected("Supply the text that was said. cut_transcript_words takes words out.", correction?.Words);
                    TranscriptItem[] named = [.. text.Find(correction.Words).Where(static item => !item.IsSilence)];
                    // Every place that plays all of them has the same words, so the first one will do.
                    int count = named.Select(static item => item.Word).Distinct().Count();
                    TranscriptItem[] items = named.GroupBy(static item => (item.Clip, item.Cut)).Select(static place => place.ToArray()).FirstOrDefault(place => place.Length == count)
                        ?? throw ReconcileException.Rejected(
                            "These words are divided by a cut.", correction.Words, "Correct the words on each side of the cut by themselves.");
                    if (found.Any(other => other.Words.Any(word => items.Any(item => item.Word == word.Word && item.Clip.Media == word.Clip.Media))))
                        throw ReconcileException.Rejected("Name each word in one correction.", correction.Words);
                    if (TranscriptEditor.IsCorrection(items, correction.Text))
                        found.Add((items, correction.Text));
                }

                foreach ((TranscriptItem[] items, string corrected) in found)
                    editor.Correct(project, items, corrected);
                return (found.Count > 0, new CorrectTranscriptResponse(found.Count, Describe(CreateText(scene, project))));
            }, cancellationToken).ConfigureAwait(false);
        });

    [McpServerTool(Name = "add_transcript_subtitles")]
    [Description("Adds subtitles for the words that have none, divided by sentences and pauses, in one undo step. They follow later cuts, corrections and restored words by themselves, unless their text or length is edited. When every word has one, templateId gives them another look. Use list_subtitles to read them.")]
    public ValueTask<ToolResult<AddTranscriptSubtitlesResponse>> AddTranscriptSubtitles(
        [Description("Optional saved text object, element, or element-set template ID from list_templates or list_element_templates. Omit for the look of the subtitles that are there, or the editor's default.")]
        string? templateId = null,
        [Description("Optional timeline layer indices (ZIndex) of the speech. Omit for all layers.")]
        int[]? layers = null,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(async () =>
        {
            IEditingSession session = sessions.RequireSession();
            string project = await LoadAsync(session, cancellationToken).ConfigureAwait(false);
            HashSet<int>? selected = layers?.ToHashSet();
            return await EditAsync(session, CommandNames.AddSubtitles, (scene, editor) =>
            {
                SpeechTimeline timeline = editor.CreateTimeline(project);
                if (!timeline.Items.Any(static item => item is { IsCut: false, IsSilence: false }))
                    throw ReconcileException.Rejected("The scene has no transcript yet.", null, "Call transcribe_scene first.");
                List<SubtitleLine> lines = editor.ReadSubtitles(timeline, media => Find(project, media));
                bool isFirst = TranscriptSubtitles.HasWordsWithout(timeline, lines, selected);
                if (!isFirst && templateId == null)
                    return (false, new AddTranscriptSubtitlesResponse(false, []));
                CaptionTemplate template = FindTemplate(editor, templateId ?? lines.Select(static line => line.Subtitle.Template).FirstOrDefault(), templateId != null);
                HashSet<Element> before = [.. scene.Children];
                editor.SetSubtitles(project, template, selected);
                return (true, new AddTranscriptSubtitlesResponse(isFirst, ElementIds(scene.Children.Where(element => !before.Contains(element)))));
            }, cancellationToken).ConfigureAwait(false);
        });

    private ValueTask<ToolResult<EditTranscriptResponse>> ChangeWords(
        string name, string[]? words, double? startSeconds, double? endSeconds, bool hasGroups, Func<TranscriptItem, bool> isInGroup,
        Func<TranscriptItem, bool> isWanted, string nothingLeft, Action<TranscriptEditor, string, TranscriptSelection> change,
        CancellationToken cancellationToken)
        => ExecuteAsync(async () =>
        {
            if (words is not { Length: > 0 } && !hasGroups)
                throw ReconcileException.Rejected("Supply at least one word from read_transcript.", nameof(words));
            IEditingSession session = sessions.RequireSession();
            string project = await LoadAsync(session, cancellationToken).ConfigureAwait(false);
            return await EditAsync(session, name, (scene, editor) =>
            {
                TranscriptText text = CreateText(scene, project);
                var selected = new HashSet<TranscriptItem>(ReferenceEqualityComparer.Instance);
                foreach (string named in words ?? [])
                {
                    TranscriptItem[] items = [.. text.Find(named).Where(item => IsInRange(item) && isWanted(item))];
                    if (items.Length == 0)
                        throw ReconcileException.Rejected(nothingLeft, named);
                    // A recording, or a part of it, can be in the scene more than once.
                    double[] places =
                    [
                        .. items.Where(static item => item.Word != null).GroupBy(static item => item.Word)
                            .MaxBy(static word => word.Count())?.Select(static item => item.SceneStart) ?? [],
                    ];
                    if (places.Length > 1)
                    {
                        throw ReconcileException.Rejected(
                            $"The scene plays these words in {places.Length} places: at {string.Join(", ", places.Select(static at => at.ToString("0.0", CultureInfo.InvariantCulture)))} seconds.",
                            named, "Pass startSeconds and endSeconds around one of them.");
                    }

                    selected.UnionWith(items);
                }

                selected.UnionWith(text.Timeline.Items.Where(item => isInGroup(item) && IsInRange(item)));
                if (selected.FirstOrDefault(static item => item.Clip.IsLocked) is { } locked)
                    throw LockedEdit(scene, locked.Clip.Element);
                var selection = new TranscriptSelection(text.Timeline, text.Timeline.Items, selected);
                if (selected.Count == 0)
                    return (false, new EditTranscriptResponse(false, 0, 0, Round(text.Timeline.End)));
                HashSet<Element> before = [.. scene.Children];
                (int count, double seconds) = (selection.Runs.Count, selection.Seconds);
                change(editor, project, selection);
                return (true, new EditTranscriptResponse(true, count, Round(seconds), Round(editor.CreateTimeline(project).End))
                {
                    CreatedElementIds = ElementIds(scene.Children.Where(element => !before.Contains(element))) is { Length: > 0 } created ? created : null,
                });
            }, cancellationToken).ConfigureAwait(false);

            bool IsInRange(TranscriptItem item)
                => (startSeconds is not { } start || item.SceneStart >= start - 0.001) && (endSeconds is not { } end || item.SceneEnd <= end + 0.001);
        });

    // The transcripts are read from the disk before the thread of the scene asks for them.
    private async ValueTask<string> LoadAsync(IEditingSession session, CancellationToken cancellationToken)
    {
        (string? project, string[] media) = Read(session, editor => editor.FindProjectFolder() is { } folder
            ? (folder, editor.CreateTimeline(folder).Clips.Select(static clip => clip.Media).Distinct().ToArray())
            : ((string?)null, []));
        if (project == null)
            throw ReconcileException.Rejected("Save the project first: its transcripts are kept beside it.");
        await Task.Run(() => Array.ForEach(media, file => transcription.Find(project, file)), cancellationToken).ConfigureAwait(false);
        return project;
    }

    private T Read<T>(IEditingSession session, Func<TranscriptEditor, T> read)
        => session.ReadOnSession(() => read(CreateEditor(RequireSceneRoot(session), session.History)));

    // However the transcription ended, as what it has written down stays.
    private async Task RecordAgainAsync(IEditingSession session, Scene scene, string project, (string, Transcript?)[] before)
    {
        if (before.Length == 0)
            return;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await MutateSceneAsync(session, (current, history) =>
                {
                    // A session that has gone on to another scene has let go of the history of this one, whose subtitles still follow.
                    using HistoryManager? own = current == scene ? null : new HistoryManager(new OperationSequenceGenerator());
                    return Edit(scene, own ?? history, CommandNames.TranscribeAgain, (_, editor) =>
                    {
                        editor.RecordAgain(project, before);
                        return (true, true);
                    }, CancellationToken.None);
                }, CancellationToken.None).ConfigureAwait(false);
                return;
            }
            catch (UserEditingException) when (attempt < 5)
            {
                // It has waited for the end of the user's drag already.
            }
        }
    }

    private ValueTask<T> EditAsync<T>(
        IEditingSession session, string name, Func<Scene, TranscriptEditor, (bool Changed, T Response)> edit, CancellationToken cancellationToken)
        => MutateSceneAsync(session, (scene, history) => Edit(scene, history, name, edit, cancellationToken), cancellationToken);

    // One undo step, or nothing when a part of it cannot be done.
    private (bool Changed, T Response) Edit<T>(
        Scene scene, HistoryManager history, string name, Func<Scene, TranscriptEditor, (bool Changed, T Response)> edit, CancellationToken cancellationToken)
    {
        (bool Changed, T Response) result = default;
        try
        {
            history.ExecuteInTransaction(() =>
            {
                Action? validate = scene.HasTransitions ? CaptureLockedTransitionValidation(scene) : null;
                result = edit(scene, CreateEditor(scene, history));
                if (result.Changed) validate?.Invoke();
            }, name, cancellationToken: cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            // Something that is linked is locked, or would be left with less than a frame.
            throw ReconcileException.Rejected(ex.Message);
        }

        return result;
    }

    private TranscriptEditor CreateEditor(Scene scene, HistoryManager history)
        => new(scene, history, transcription, templates, configuration.EditorConfig, decoders);

    private TranscriptText CreateText(Scene scene, string project, int[]? layers = null) => new(scene, media => Find(project, media), layers?.ToHashSet());

    private Transcript? Find(string project, string media) => transcription.TryFind(project, media, out Transcript? transcript) ? transcript : null;

    private static TranscriptRecording[] Describe(TranscriptText text)
        =>
        [
            .. text.Recordings.Select(static recording => new TranscriptRecording(
                recording.Name, recording.Media, recording.Transcript.Language ?? SpeechLanguages.Japanese, recording.Transcript.Words.Length)),
        ];

    private static CaptionTemplate FindTemplate(TranscriptEditor editor, string? id, bool isRequired)
    {
        IReadOnlyList<CaptionTemplate> all = editor.GetTemplates();
        return all.FirstOrDefault(template => template.Descriptor.Id.Value == id)
            ?? (isRequired
                ? throw new ReconcileException(new ToolError(
                    ErrorCode.StaleHandle, string.Format(CultureInfo.CurrentCulture, Strings.TemplateNotFound, id), "templateId"))
                : all[0]);
    }

    private static double Round(double seconds) => Math.Round(seconds, 2);
}
