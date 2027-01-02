using System.Collections.Immutable;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Operations;
using Beutl.Editor.Services;
using Beutl.Editor.Services.Captions;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.Speech.Editing;

// Edits a scene by the text of what is said in it, for the tab and for agents. It runs on the thread of the scene. Each edit is one step of the
// history, or a part of the one that is under way, and throws an InvalidOperationException when a part of it cannot be done, as when something
// that is linked is locked.
internal sealed class TranscriptEditor
{
    private readonly Scene _scene;
    private readonly HistoryManager _history;
    private readonly TranscriptionService _service;
    private readonly ObjectTemplateService _templates;
    private readonly SceneRangeCutService _cuts;
    private readonly TranscriptSubtitles _subtitles;

    public TranscriptEditor(
        Scene scene, HistoryManager history, TranscriptionService service, ObjectTemplateService templates, EditorConfig configuration,
        DecoderRegistry decoders)
    {
        _scene = scene;
        _history = history;
        _service = service;
        _templates = templates;
        _cuts = new SceneRangeCutService(history, configuration, decoders);
        _subtitles = new TranscriptSubtitles(scene, configuration);
    }

    // Where the transcripts of the scene are kept, or null for one that is not saved.
    public string? FindProjectFolder()
    {
        string? folder = null;
        for (IHierarchical? item = _scene; item != null; item = item.HierarchicalParent)
        {
            if (item is CoreObject { Uri: { IsFile: true } uri })
                folder = Path.GetDirectoryName(uri.LocalPath);
        }

        return folder;
    }

    // The text of all layers, or only of some. A media file that was not looked at yet has none.
    public SpeechTimeline CreateTimeline(string project, IReadOnlySet<int>? layers = null)
        => SpeechTimeline.Create(_scene, media => Find(project, media), layers);

    public List<SubtitleLine> ReadSubtitles(SpeechTimeline timeline, Func<string, Transcript?> find) => _subtitles.Read(timeline, find);

    public IReadOnlyList<CaptionTemplate> GetTemplates() => CaptionFileImport.GetTemplates(_templates);

    public void Cut(string project, TranscriptSelection selection)
    {
        // On frames, so that what is kept of the cuts is what is missing afterwards.
        (SpeechClip Clip, IReadOnlyList<TimeRange> Ranges)[] cuts =
        [
            .. selection.Runs.Where(static run => !run[0].IsCut).Select(run => (run[0].Clip, Range: selection.GetRange(run)))
                .Where(static cut => cut.Range.End > cut.Range.Start)
                .GroupBy(static cut => cut.Clip)
                .Select(group => (group.Key, SceneRangeCutService.Plan(_scene, group.Key.Element, group.Select(cut => TimeRange.FromRange(
                    MediaTime.FromSeconds(cut.Clip.ToScene(cut.Range.Start)), MediaTime.FromSeconds(cut.Clip.ToScene(cut.Range.End))))))),
        ];
        List<SubtitleLine> lines = ReadSubtitles(project);
        _history.ExecuteInTransaction(() =>
        {
            if (!_cuts.Cut(_scene, [.. cuts.Select(static cut => new SceneRangeCut(cut.Clip.Element, cut.Ranges))], CommandNames.CutWords))
                return;
            foreach ((SpeechClip clip, IReadOnlyList<TimeRange> ranges) in cuts)
            {
                Change(project, clip.Media, transcript => ranges.Aggregate(transcript, (known, range) => known.WithCut(new SpeechRange(
                    clip.ToMedia(range.Start.ToSeconds()), clip.ToMedia(range.End.ToSeconds())))));
            }

            UpdateSubtitles(project, lines);
        }, CommandNames.CutWords);
    }

    public void Restore(string project, TranscriptSelection selection)
    {
        // From the last cut on, as each one that comes back moves what follows it.
        (CutPlace Place, SpeechRange[] Ranges)[] cuts =
        [
            .. selection.Runs.GroupBy(static run => run[0].Cut!)
                .OrderByDescending(static group => group.Key.Clip.SceneStart).ThenBy(static group => group.Key.IsBefore)
                .Select(group => (group.Key, group.Select(selection.GetRange).OrderBy(static range => range.Start).ToArray())),
        ];
        List<SubtitleLine> lines = ReadSubtitles(project);
        // In all layers, also those that are not shown.
        CutPlace[] known = [.. CreateTimeline(project).Items.Select(static item => item.Cut).OfType<CutPlace>().Distinct()];
        _history.ExecuteInTransaction(() =>
        {
            foreach ((CutPlace place, SpeechRange[] ranges) in cuts)
            {
                var stillOut = new List<TimeRange>();
                double at = place.Start;
                foreach (SpeechRange range in ranges.Append(new SpeechRange(place.End, place.End)))
                {
                    if (range.Start > at)
                        stillOut.Add(TimeRange.FromRange(ToTime(at), ToTime(range.Start)));
                    at = Math.Max(at, range.End);
                }

                if (place.IsBefore
                    ? _cuts.RestoreBefore(_scene, place.Clip.Element, ToTime(place.End), stillOut, CommandNames.RestoreWords)
                    : _cuts.Restore(_scene, place.Clip.Element, ToTime(place.End), stillOut, CommandNames.RestoreWords))
                {
                    // The same words can be cut in another place that plays the recording, and stay in its text.
                    CutPlace[] others = [.. known.Where(other => other != place && other.Clip.Media == place.Clip.Media)];
                    Change(project, place.Clip.Media, transcript => ranges
                        .Where(range => !others.Any(other => other.Start < range.End && range.Start < other.End))
                        .Aggregate(transcript, static (rest, range) => rest.WithoutCut(range)));
                }

                MediaTime ToTime(double media) => MediaTime.FromSeconds((media - place.Start) / place.Clip.Speed);
            }

            UpdateSubtitles(project, lines);
        }, CommandNames.RestoreWords);
    }

    public static bool IsCorrection(TranscriptItem[] run, string text)
        => text.Trim() is { Length: > 0 } corrected && string.Concat(run.Select(static item => item.Text)).TrimEnd() != corrected;

    // Other letters for words that follow each other in one element. Picture and sound stay as they are.
    public void Correct(string project, TranscriptItem[] run, string text)
    {
        string media = run[0].Clip.Media;
        // The space to the next word is not a part of what is corrected.
        string before = string.Concat(run.Select(static item => item.Text));
        text = text.Trim() + before[before.TrimEnd().Length..];
        // Only these words, as more of the file may be written down before this is undone.
        SpeechWord[] heard = [.. run.Select(static item => item.Word!)];
        SpeechWord[] corrected = [new SpeechWord(text, heard[0].Start, heard[^1].End)];
        _history.ExecuteInTransaction(() =>
        {
            // They may have been said in two subtitles, also in another scene.
            ImmutableArray<SpeechSubtitle> known = Find(project, media)?.Subtitles ?? [];
            _service.Update(project, media, transcript => transcript.WithOneSubtitle(new SpeechRange(corrected[0].Start, corrected[0].End)));
            ImmutableArray<SpeechSubtitle> after = Find(project, media)?.Subtitles ?? [];
            RecordRanges(project, media, known, after);
            List<SubtitleLine> lines = ReadSubtitles(project);
            _service.Update(project, media, transcript => transcript.Replace(heard, corrected));
            RecordWords(project, media, heard, corrected);
            UpdateSubtitles(project, lines);
        }, CommandNames.CorrectWords);
    }

    // These are methods of their own, so that the history keeps nothing but the service and the text.
    private void RecordRanges(string project, string media, ImmutableArray<SpeechSubtitle> before, ImmutableArray<SpeechSubtitle> after)
    {
        TranscriptionService service = _service;
        Record(
            () => service.Update(project, media, transcript => transcript.WithRanges(before, after)),
            () => service.Update(project, media, transcript => transcript.WithRanges(after, before)));
    }

    private void RecordWords(string project, string media, SpeechWord[] before, SpeechWord[] after)
    {
        TranscriptionService service = _service;
        Record(
            () => service.Update(project, media, transcript => transcript.Replace(before, after)),
            () => service.Update(project, media, transcript => transcript.Replace(after, before)));
    }

    // Transcripts hold no media, so cleaning up unused assets need not look into these.
    private void Record(Action apply, Action revert)
        => _history.Record(new CustomOperation(apply, revert) { RetainsNoValues = true, SequenceNumber = _history.GetNextSequenceNumber() });

    // Subtitles for the words that have none yet, or another look for those that are there. Whether it was the first.
    public bool SetSubtitles(string project, CaptionTemplate template, IReadOnlySet<int>? layers)
    {
        SpeechTimeline timeline = CreateTimeline(project);
        List<SubtitleLine> lines = _subtitles.Read(timeline, media => Find(project, media));
        if (TranscriptSubtitles.HasWordsWithout(timeline, lines, layers))
        {
            _history.ExecuteInTransaction(
                () => _subtitles.Add(timeline, lines, template, layers, (media, change) => Change(project, media, change)), CommandNames.AddSubtitles);
            return true;
        }

        _history.ExecuteInTransaction(
            () => _subtitles.ChangeTemplate(lines, template, (media, change) => Change(project, media, change)), CommandNames.ChangeSubtitles);
        return false;
    }

    // What is known of media files now, to have it back after they were listened to again.
    public (string Media, Transcript? Transcript)[] Remember(string project, IEnumerable<TranscriptionRequest> requests)
        => [.. requests.Select(static request => request.Media).Distinct().Select(media => (media, Find(project, media)))];

    // Words that were corrected by hand are heard anew, so this can be undone.
    public void RecordAgain(string project, (string Media, Transcript? Transcript)[] before)
    {
        (string Media, Transcript Before, Transcript After)[] changes =
        [
            .. from known in before
               let after = Find(project, known.Media)
               where known.Transcript != null && after != null && after != known.Transcript
               select (known.Media, known.Transcript, after),
        ];
        if (changes.Length == 0)
            return;
        List<SubtitleLine> lines = ReadSubtitles(project);
        _history.ExecuteInTransaction(() =>
        {
            RecordHeard(project, changes);
            UpdateSubtitles(project, lines, all: true);
        }, CommandNames.TranscribeAgain);
    }

    private void RecordHeard(string project, (string Media, Transcript Before, Transcript After)[] changes)
    {
        TranscriptionService service = _service;
        Record(
            () => Array.ForEach(changes, change => PutBack(change.Media, change.After)),
            () => Array.ForEach(changes, change => PutBack(change.Media, change.Before)));

        void PutBack(string media, Transcript transcript)
            => service.Update(project, media, known => known with { Ranges = transcript.Ranges, Words = transcript.Words, Language = transcript.Language });
    }

    // Goes back with the edit of the scene that it belongs to.
    private void Change(string project, string media, Func<Transcript, Transcript> change)
    {
        Transcript before = Find(project, media) ?? Transcript.Empty;
        _service.Update(project, media, change);
        Transcript after = Find(project, media) ?? Transcript.Empty;
        TranscriptionService service = _service;
        Guid scene = _scene.Id.Value;
        Record(() => PutBack(after), () => PutBack(before));

        // Another scene has a history of its own.
        void PutBack(Transcript known)
            => service.Update(project, media, transcript => transcript with
            {
                Cuts = known.Cuts,
                Subtitles =
                [
                    .. transcript.Subtitles.Where(subtitle => subtitle.Scene != scene),
                    .. known.Subtitles.Where(subtitle => subtitle.Scene == scene),
                ],
            });
    }

    // Those of all layers, as a cut in one moves the others too. They do not hold up what follows them.
    private List<SubtitleLine> ReadSubtitles(string project)
    {
        List<SubtitleLine> lines = _subtitles.Read(CreateTimeline(project), media => Find(project, media));
        _cuts.Yielding = lines.SelectMany(static line => line.Elements).Where(element => !_scene.IsElementLocked(element)).ToHashSet();
        return lines;
    }

    private void UpdateSubtitles(string project, List<SubtitleLine> lines, bool all = false)
        => _subtitles.Update(lines, media => Find(project, media), GetTemplate, (media, change) => Change(project, media, change), all);

    // The default one in place of one that was deleted.
    private CaptionTemplate GetTemplate(string id)
    {
        IReadOnlyList<CaptionTemplate> templates = GetTemplates();
        return templates.FirstOrDefault(template => template.Descriptor.Id.Value == id) ?? templates[0];
    }

    private Transcript? Find(string project, string media) => _service.TryFind(project, media, out Transcript? transcript) ? transcript : null;
}
