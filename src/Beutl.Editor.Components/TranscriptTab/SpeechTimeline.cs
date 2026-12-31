using Beutl.Animation;
using Beutl.Audio;
using Beutl.Engine;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Speech;

namespace Beutl.Editor.Components.TranscriptTab;

// An element with sound from a file. Media times and scene times are in seconds.
internal sealed record SpeechClip(
    Element Element, string Media, double MediaStart, double MediaEnd, double SceneStart, double Speed, bool IsLocked)
{
    public double SceneEnd => SceneStart + (MediaEnd - MediaStart) / Speed;

    public double ToScene(double media) => SceneStart + (media - MediaStart) / Speed;

    // Whether this goes on with the same recording right where the other one ends, with a part of it missing.
    public bool Continues(SpeechClip other)
        => other.Media == Media && other.Element.ZIndex.Value == Element.ZIndex.Value && other.Speed == Speed
            && Math.Abs(SceneStart - other.SceneEnd) < 0.05 && MediaStart > other.MediaEnd && MediaStart - other.MediaEnd < 300;
}

// A word or a silence of the text. What was cut stands where the cut is, and belongs to the clip before it.
internal sealed class TranscriptItem(SpeechClip clip, double mediaStart, double mediaEnd)
{
    public SpeechClip Clip { get; } = clip;

    public double MediaStart { get; } = mediaStart;

    public double MediaEnd { get; } = mediaEnd;

    // Null for a silence.
    public SpeechWord? Word { get; init; }

    public bool IsCut { get; init; }

    public bool IsSilence => Word == null;

    public bool IsFiller => Word is { IsFiller: true };

    public string Text => Word?.Text ?? string.Format(Strings.Transcript_Seconds, MediaEnd - MediaStart);

    public double SceneStart => IsCut ? Clip.SceneEnd : Clip.ToScene(MediaStart);

    public double SceneEnd => IsCut ? Clip.SceneEnd : Clip.ToScene(MediaEnd);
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
    // Silences from here on are shown. A cut one leaves a breath of half of the rest on each side.
    public const double ShownSilence = 0.75;
    public const double Breath = 0.15;
    private const double ParagraphSilence = 1.2;
    private const int ParagraphLetters = 60;

    public static SpeechTimeline Empty { get; } = new([], [], []);

    public IEnumerable<TranscriptItem> Items => Paragraphs.SelectMany(static paragraph => paragraph.Items);

    // Where the last element with speech ends in the scene.
    public double End => Clips.Count == 0 ? 0 : Clips.Max(static clip => clip.SceneEnd);

    public double MissingSeconds => Missing.Sum(static request => request.Range.End - request.Range.Start);

    // Everything that is said, whether somebody has listened to it or not.
    public IReadOnlyList<TranscriptionRequest> GetAll()
    {
        var all = new List<TranscriptionRequest>();
        foreach (SpeechClip clip in Clips)
            AddMissing(all, clip.Media, new SpeechRange(clip.MediaStart, clip.MediaEnd));
        return all;
    }

    public static SpeechTimeline Create(Scene scene, Func<string, Transcript?> find)
    {
        List<SpeechClip> clips = [.. FindClips(scene).OrderBy(static clip => clip.SceneStart).ThenBy(static clip => clip.Element.ZIndex.Value)];
        var transcripts = new Dictionary<string, Transcript>();
        var missing = new List<TranscriptionRequest>();
        var items = new List<TranscriptItem>();
        foreach (SpeechClip clip in clips)
        {
            if (!transcripts.TryGetValue(clip.Media, out Transcript? transcript))
                transcripts[clip.Media] = transcript = find(clip.Media) ?? Transcript.Empty;
            foreach (SpeechRange range in transcript.FindMissing(new SpeechRange(clip.MediaStart, clip.MediaEnd)))
                AddMissing(missing, clip.Media, range);
            AddItems(items, clip, transcript, clip.MediaStart, clip.MediaEnd, isCut: false);
            if (clips.FirstOrDefault(next => next.Continues(clip)) is { } next)
                AddItems(items, clip, transcript, clip.MediaEnd, next.MediaStart, isCut: true);
        }

        return new SpeechTimeline(clips, Divide(items), missing);
    }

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
            // A speed that changes would need the words to be placed along its curve.
            if (!sound.IsEnabled.Value || sound.Source.Value is not { HasUri: true, Uri: { IsFile: true } uri }
                || sound.Speed.GetKeyFrameAnimation() != null || sound.Speed.HasExpression || sound.Speed.Value <= 0)
            {
                continue;
            }

            double speed = sound.Speed.Value / 100;
            double start = Math.Max(0, sound.OffsetPosition.Value.ToSeconds());
            return new SpeechClip(
                element, uri.LocalPath, start, start + element.Length.Value.ToSeconds() * speed, element.Start.Value.ToSeconds(), speed, isLocked);
        }

        return null;
    }

    // Pieces of one recording ask for it together.
    private static void AddMissing(List<TranscriptionRequest> missing, string media, SpeechRange range)
    {
        int at = missing.FindIndex(request => request.Media == media
            && request.Range.Start - range.End < 5 && range.Start - request.Range.End < 5);
        if (at < 0)
        {
            missing.Add(new TranscriptionRequest(media, range));
            return;
        }

        SpeechRange known = missing[at].Range;
        missing[at] = missing[at] with { Range = new SpeechRange(Math.Min(known.Start, range.Start), Math.Max(known.End, range.End)) };
    }

    private static void AddItems(List<TranscriptItem> items, SpeechClip clip, Transcript transcript, double from, double to, bool isCut)
    {
        double at = from;
        bool isKnown = transcript.FindMissing(new SpeechRange(from, to)).Count == 0;
        bool hasWords = false;
        foreach (SpeechWord word in transcript.Words)
        {
            double middle = (word.Start + word.End) / 2;
            if (middle < from)
                continue;
            if (middle >= to)
                break;
            AddSilence(word.Start);
            items.Add(new TranscriptItem(clip, Math.Max(from, word.Start), Math.Min(to, word.End)) { Word = word, IsCut = isCut });
            at = word.End;
            hasWords = true;
        }

        AddSilence(to);

        void AddSilence(double end)
        {
            // What was cut out of a silence is shorter than it was, and cuts are on frames.
            double shown = isCut && !hasWords ? ShownSilence - 2 * Breath - 0.05 : ShownSilence;
            if (isKnown && end - at >= shown)
                items.Add(new TranscriptItem(clip, at, end) { IsCut = isCut });
        }
    }

    private static List<TranscriptParagraph> Divide(List<TranscriptItem> items)
    {
        var paragraphs = new List<TranscriptParagraph>();
        var current = new List<TranscriptItem>();
        int letters = 0;
        for (int i = 0; i < items.Count; i++)
        {
            TranscriptItem item = items[i];
            if (current.Count > 0 && current[^1].Clip.Media != item.Clip.Media)
                Finish();
            current.Add(item);
            letters += item.Word?.Text.Length ?? 0;
            bool endsSentence = item.Word?.Text is [.., '。' or '?' or '？' or '!' or '！'];
            if ((item.IsSilence && !item.IsCut && item.MediaEnd - item.MediaStart >= ParagraphSilence)
                || (endsSentence && letters >= ParagraphLetters && !(i + 1 < items.Count && items[i + 1].IsSilence)))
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
        }
    }
}
