using Beutl.Animation;
using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Speech.Editing;

// An element with sound from a file. Media times and scene times are in seconds.
internal sealed record SpeechClip(
    Element Element, string Media, double MediaStart, double MediaEnd, double SceneStart, double Speed, bool IsLocked)
{
    public double SceneEnd => SceneStart + (MediaEnd - MediaStart) / Speed;

    public double ToScene(double media) => SceneStart + (media - MediaStart) / Speed;

    public double ToMedia(double scene) => MediaStart + (scene - SceneStart) * Speed;

    // Whether this goes on with the same recording right where the other one ends. A long part between them was cut out by its words, or this
    // is another part of a long recording that has nothing to do with it.
    public bool Follows(SpeechClip other, Transcript transcript)
        => other.Media == Media && other.Element.ZIndex.Value == Element.ZIndex.Value && other.Speed == Speed
            && Math.Abs(SceneStart - other.SceneEnd) < CutPlace.Tolerance && MediaStart > other.MediaEnd - CutPlace.Tolerance
            && (MediaStart - other.MediaEnd < 300 || transcript.Cuts.Any(
                cut => cut.Start < other.MediaEnd + CutPlace.Tolerance && cut.End > MediaStart - CutPlace.Tolerance));
}

// A part of the recording that was cut out right after a clip, or before one that nothing goes on to. Media times.
internal sealed record CutPlace(SpeechClip Clip, bool IsBefore, double Start, double End)
{
    // More than a frame, as cuts are on frames and words are not.
    public const double Tolerance = 0.05;

    public double SceneTime => IsBefore ? Clip.SceneStart : Clip.SceneEnd;
}

// A word or a silence of the text. What was cut stands where the cut is.
internal sealed class TranscriptItem(SpeechClip clip, double mediaStart, double mediaEnd)
{
    public SpeechClip Clip { get; } = clip;

    public double MediaStart { get; } = mediaStart;

    public double MediaEnd { get; } = mediaEnd;

    // Null for a silence.
    public SpeechWord? Word { get; init; }

    // Null for what is in the scene.
    public CutPlace? Cut { get; init; }

    public bool IsCut => Cut != null;

    public bool IsSilence => Word == null;

    public bool IsFiller => Word is { IsFiller: true };

    public string Text => Word?.Text ?? string.Format(Strings.Transcript_Seconds, MediaEnd - MediaStart);

    public double SceneStart => Cut?.SceneTime ?? Clip.ToScene(MediaStart);

    public double SceneEnd => Cut?.SceneTime ?? Clip.ToScene(MediaEnd);
}

internal sealed record TranscriptParagraph(int Index, IReadOnlyList<TranscriptItem> Items)
{
    public static TranscriptParagraph Empty { get; } = new(0, []);

    // Of what is still in the scene.
    public double? SceneStart => Items.FirstOrDefault(static item => !item.IsCut)?.SceneStart;
}

// The text of a scene as it is cut now, made from the transcripts of its media and the elements that play them.
internal sealed record SpeechTimeline(
    IReadOnlyList<SpeechClip> Clips, IReadOnlyList<TranscriptParagraph> Paragraphs, IReadOnlyList<TranscriptionRequest> Missing)
{
    // Silences from here on are shown. A cut one leaves a breath on each side, as long as the padding of the tab that splits at
    // silences.
    public const double ShownSilence = 0.75;
    public const double DefaultBreath = EditorConfig.DefaultSilencePaddingMilliseconds / 1000d;
    private const double ParagraphSilence = 1.2;
    // As many letters as an alphabet needs for what kanji and kana say in one.
    public const double LettersPerWide = 2.6;
    private const int ParagraphLetters = 60;

    public static SpeechTimeline Empty { get; } = new([], [], []);

    // The next item of the same element or cut, and the items that have one before them.
    private readonly Lazy<(Dictionary<TranscriptItem, TranscriptItem> Next, HashSet<TranscriptItem> Preceded)> _neighbors = new(() =>
    {
        var next = new Dictionary<TranscriptItem, TranscriptItem>(ReferenceEqualityComparer.Instance);
        var preceded = new HashSet<TranscriptItem>(ReferenceEqualityComparer.Instance);
        TranscriptItem? previous = null;
        foreach (TranscriptItem item in Paragraphs.SelectMany(static paragraph => paragraph.Items))
        {
            if (previous != null && previous.Clip == item.Clip && previous.Cut == item.Cut)
            {
                next[previous] = item;
                preceded.Add(item);
            }

            previous = item;
        }

        return (next, preceded);
    });

    public IEnumerable<TranscriptItem> Items => Paragraphs.SelectMany(static paragraph => paragraph.Items);

    public TranscriptItem? FindNext(TranscriptItem item) => _neighbors.Value.Next.GetValueOrDefault(item);

    public bool IsPreceded(TranscriptItem item) => _neighbors.Value.Preceded.Contains(item);

    // Where the last element with speech ends in the scene.
    public double End => Clips.Count == 0 ? 0 : Clips.Max(static clip => clip.SceneEnd);

    public double MissingSeconds => Missing.Sum(static request => request.Range.End - request.Range.Start);

    // Everything that is said, whether somebody has listened to it or not.
    public IReadOnlyList<TranscriptionRequest> GetAll()
    {
        var all = new List<TranscriptionRequest>();
        foreach (SpeechClip clip in Clips)
            AddMissing(all, clip.Media, GetHeard(clip), Transcript.Empty);
        return all;
    }

    // The layers that have sound from a file.
    public static int[] FindLayers(Scene scene) => [.. FindClips(scene).Select(static clip => clip.Element.ZIndex.Value).Distinct().Order()];

    // Of all layers, or only of some.
    public static SpeechTimeline Create(Scene scene, Func<string, Transcript?> find, IReadOnlySet<int>? layers = null)
    {
        List<SpeechClip> clips = [.. FindClips(scene).Where(clip => layers?.Contains(clip.Element.ZIndex.Value) != false).OrderBy(static clip => clip.SceneStart).ThenBy(static clip => clip.Element.ZIndex.Value)];
        var transcripts = new Dictionary<string, Transcript>();
        var missing = new List<TranscriptionRequest>();
        var items = new List<TranscriptItem>();
        foreach (SpeechClip clip in clips)
        {
            if (!transcripts.TryGetValue(clip.Media, out Transcript? transcript))
                transcripts[clip.Media] = transcript = find(clip.Media) ?? Transcript.Empty;
            foreach (SpeechRange range in transcript.FindMissing(GetHeard(clip)))
                AddMissing(missing, clip.Media, range, transcript);
            // Between two pieces of a recording the part that is missing was cut out. At the other edges only what the cuts say: there the
            // rest of a long recording may simply not have been used.
            if (!clips.Exists(other => clip.Follows(other, transcript)))
            {
                double start = transcript.Cuts.Where(cut => cut.Start < clip.MediaStart && cut.End > clip.MediaStart - CutPlace.Tolerance)
                    .Select(static cut => cut.Start).DefaultIfEmpty(clip.MediaStart).Min();
                AddItems(items, clip, transcript, start, clip.MediaStart, new CutPlace(clip, IsBefore: true, start, clip.MediaStart));
            }

            AddItems(items, clip, transcript, clip.MediaStart, clip.MediaEnd, cut: null);
            double end = clips.Find(next => next.Follows(clip, transcript)) is { } next
                ? next.MediaStart
                : transcript.Cuts.Where(cut => cut.End > clip.MediaEnd && cut.Start < clip.MediaEnd + CutPlace.Tolerance)
                    .Select(static cut => cut.End).DefaultIfEmpty(clip.MediaEnd).Max();
            AddItems(items, clip, transcript, clip.MediaEnd, end, new CutPlace(clip, IsBefore: false, clip.MediaEnd, end));
        }

        return new SpeechTimeline(clips, Divide(items), missing);
    }

    // An element may start before its recording does, with an offset below zero.
    private static SpeechRange GetHeard(SpeechClip clip) => new(Math.Max(0, clip.MediaStart), Math.Max(0, clip.MediaEnd));

    private static IEnumerable<SpeechClip> FindClips(Scene scene)
    {
        foreach (Element element in scene.Children)
        {
            if (element.IsEnabled.Value && FindClip(element, scene.IsElementLocked(element)) is { } clip)
                yield return clip;
        }
    }

    public static SpeechClip? FindClip(Element element, bool isLocked)
    {
        foreach (SourceSound sound in element.Objects.OfType<SourceSound>())
        {
            // A speed that changes would need the words to be placed along its curve, and what an expression gives is not known here.
            if (!sound.IsEnabled.Value || sound.Source.HasExpression || sound.OffsetPosition.HasExpression
                || sound.Source.Value is not { HasUri: true, Uri: { IsFile: true } uri }
                || sound.Speed.GetKeyFrameAnimation() != null || sound.Speed.HasExpression || sound.Speed.Value <= 0
                || sound.EffectSpeedFactor is not { } faster)
            {
                continue;
            }

            double speed = sound.Speed.Value / 100 * faster;
            double start = sound.OffsetPosition.Value.ToSeconds();
            return new SpeechClip(
                element, uri.LocalPath, start, start + element.Length.Value.ToSeconds() * speed, element.Start.Value.ToSeconds(), speed, isLocked);
        }

        return null;
    }

    // Pieces of one recording ask for it together, but not over what is known between them: it may have been corrected.
    private static void AddMissing(List<TranscriptionRequest> missing, string media, SpeechRange range, Transcript transcript)
    {
        int at = missing.FindIndex(request => request.Media == media
            && request.Range.Start - range.End < 5 && range.Start - request.Range.End < 5
            && !transcript.Ranges.Any(known => known.Start < Math.Max(request.Range.Start, range.Start)
                && known.End > Math.Min(request.Range.End, range.End)));
        if (at < 0)
        {
            missing.Add(new TranscriptionRequest(media, range));
            return;
        }

        SpeechRange known = missing[at].Range;
        missing[at] = missing[at] with { Range = new SpeechRange(Math.Min(known.Start, range.Start), Math.Max(known.End, range.End)) };
    }

    private static void AddItems(List<TranscriptItem> items, SpeechClip clip, Transcript transcript, double from, double to, CutPlace? cut)
    {
        if (to <= from)
            return;
        double at = from;
        bool isKnown = transcript.FindMissing(new SpeechRange(Math.Max(0, from), Math.Max(0, to))).Count == 0;
        bool hasWords = false;
        foreach (SpeechWord word in transcript.Words)
        {
            double middle = (word.Start + word.End) / 2;
            if (middle < from)
                continue;
            if (middle >= to)
                break;
            AddSilence(word.Start);
            items.Add(new TranscriptItem(clip, Math.Max(from, word.Start), Math.Min(to, word.End)) { Word = word, Cut = cut });
            at = word.End;
            hasWords = true;
        }

        AddSilence(to);

        void AddSilence(double end)
        {
            // What was cut out of a silence is shorter than it was, and cuts are on frames. One that was cut by this text is there
            // however much of it stayed.
            double shown = cut == null || hasWords ? ShownSilence
                : transcript.Cuts.Any(known => known.Start < at + CutPlace.Tolerance && known.End > end - CutPlace.Tolerance) ? CutPlace.Tolerance
                : Math.Max(0.1, ShownSilence - 2 * DefaultBreath * clip.Speed - 0.05);
            if (isKnown && end - at >= shown)
                items.Add(new TranscriptItem(clip, at, end) { Cut = cut });
        }
    }

    private static List<TranscriptParagraph> Divide(List<TranscriptItem> items)
    {
        var paragraphs = new List<TranscriptParagraph>();
        var current = new List<TranscriptItem>();
        int letters = 0;
        bool isWide = false;
        for (int i = 0; i < items.Count; i++)
        {
            TranscriptItem item = items[i];
            if (current.Count > 0 && current[^1].Clip.Media != item.Clip.Media)
                Finish();
            current.Add(item);
            letters += item.Word?.Text.Length ?? 0;
            isWide |= item.Word?.Text.Any(SpeechText.IsWide) == true;
            bool endsSentence = item.Word is { } word && SpeechText.EndsSentence(word.Text);
            if ((item.IsSilence && !item.IsCut && item.MediaEnd - item.MediaStart >= ParagraphSilence)
                || (endsSentence && letters >= (isWide ? ParagraphLetters : ParagraphLetters * LettersPerWide) && !(i + 1 < items.Count && items[i + 1].IsSilence)))
            {
                Finish();
            }
        }

        Finish();
        return paragraphs;

        void Finish()
        {
            if (current.Count > 0)
                paragraphs.Add(new TranscriptParagraph(paragraphs.Count, [.. current]));
            current.Clear();
            letters = 0;
            isWide = false;
        }
    }
}
