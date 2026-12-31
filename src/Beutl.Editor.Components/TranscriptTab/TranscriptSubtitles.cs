using System.Collections.Immutable;
using Beutl.Configuration;
using Beutl.Editor.Services;
using Beutl.Editor.Services.Captions;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Speech;

namespace Beutl.Editor.Components.TranscriptTab;

// A subtitle with what it has in the scene now: its elements, and its words that are not cut. One that is kept was edited by hand or is locked,
// and does not follow the words. `At` is where its elements were when it was read.
internal sealed record SubtitleLine(string Media, SpeechSubtitle Subtitle, Element[] Elements, TranscriptItem[] Words, MediaTime At, bool IsKept);

// Makes subtitles from the words, and changes them with the words. The caller owns the transaction of the history.
internal sealed class TranscriptSubtitles(Scene scene, EditorConfig configuration)
{
    // Two lines of a common length, after which one could not read along.
    private const int MaximumLetters = 32;
    // So that one can read the last word to its end, unless the next one follows.
    private const double Hold = 0.2;

    // The subtitles of this scene, but for those that were deleted from it.
    public List<SubtitleLine> Read(SpeechTimeline timeline, Func<string, Transcript?> find)
    {
        var lines = new List<SubtitleLine>();
        Dictionary<Guid, Element>? elements = null;
        foreach (string media in timeline.Clips.Select(static clip => clip.Media).Distinct())
        {
            if (find(media) is not { Subtitles.Length: > 0 } transcript)
                continue;
            elements ??= scene.Children.ToDictionary(static element => element.Id.Value);
            List<TranscriptItem[]> uses = FindUses(timeline, media);
            foreach (SpeechSubtitle subtitle in transcript.Subtitles)
            {
                if (subtitle.Scene != scene.Id.Value)
                    continue;
                Element[] own = [.. subtitle.Elements.Select(id => elements.GetValueOrDefault(id)).OfType<Element>()];
                if (own.Length == 0 && subtitle.Elements.Length > 0)
                    continue;
                MediaTime at = own.Length > 0 ? GetRange(own).Start : MediaTime.FromSeconds(subtitle.At);
                lines.Add(new SubtitleLine(
                    media, subtitle, own, FindWords(uses, subtitle, at.ToSeconds()), at, IsEdited(subtitle, own) || own.Any(scene.IsElementLocked)));
            }
        }

        return lines;
    }

    // Whether there are words that no subtitle has, in the layers that are looked at.
    public static bool HasWordsWithout(SpeechTimeline timeline, List<SubtitleLine> lines, IReadOnlySet<int>? layers)
    {
        HashSet<TranscriptItem> covered = [.. lines.SelectMany(static line => line.Words)];
        return timeline.Items.Any(item => item is { IsCut: false, IsSilence: false } && !covered.Contains(item) && IsIn(item, layers));
    }

    public void Add(SpeechTimeline timeline, List<SubtitleLine> lines, CaptionTemplate template, IReadOnlySet<int>? layers, Action<string, Func<Transcript, Transcript>> change)
    {
        var made = new List<(string Media, SpeechSubtitle Subtitle)>();
        TranscriptItem[] words = FindSaid(timeline);
        Element? beside = lines.SelectMany(static line => line.Elements).MinBy(static element => element.ZIndex.Value);
        foreach (TranscriptItem[] part in Divide(timeline, [.. lines.SelectMany(static line => line.Words)], layers))
        {
            string text = GetText(part);
            if (text.Length == 0)
                continue;
            TimeRange range = GetRange(part, words);
            Element[] elements = Create(template, text, range, beside);
            beside ??= elements.MinBy(static element => element.ZIndex.Value);
            made.Add((part[0].Clip.Media, new SpeechSubtitle(
                scene.Id.Value, [.. elements.Select(static element => element.Id.Value)], part[0].Word!.Start, part[^1].Word!.End, text,
                range.Duration.ToSeconds(), range.Start.ToSeconds(), template.Descriptor.Id.Value)));
        }

        foreach (IGrouping<string, (string Media, SpeechSubtitle Subtitle)> media in made.GroupBy(static line => line.Media))
        {
            change(media.Key, transcript => transcript with { Subtitles = [.. transcript.Subtitles, .. media.Select(static line => line.Subtitle)] });
        }
    }

    // After the words were cut, brought back or corrected. The lines are those from before. With `all` also those whose words are the same.
    public void Update(
        List<SubtitleLine> lines, Func<string, Transcript?> find, Func<string, CaptionTemplate> getTemplate,
        Action<string, Func<Transcript, Transcript>> change, bool all = false)
    {
        if (lines.Count == 0)
            return;
        SpeechTimeline timeline = SpeechTimeline.Create(scene, find);
        var now = new Dictionary<SpeechSubtitle, SubtitleLine>(ReferenceEqualityComparer.Instance);
        foreach (SubtitleLine line in Read(timeline, find))
            now[line.Subtitle] = line;
        TranscriptItem[] words = FindSaid(timeline);
        Element? beside = lines.SelectMany(static line => line.Elements).MinBy(static element => element.ZIndex.Value);
        var changed = new Dictionary<SpeechSubtitle, SpeechSubtitle>(ReferenceEqualityComparer.Instance);
        foreach (SubtitleLine before in lines)
        {
            if (before.IsKept)
                continue;
            if (!now.TryGetValue(before.Subtitle, out SubtitleLine? line))
            {
                // Nothing in the scene plays the recording any more.
                if (timeline.Clips.Any(clip => clip.Media == before.Media))
                    continue;
                line = before with { Words = [] };
            }

            if (!all && before.Subtitle.Text == GetText(line.Words) && AreSaidAlike(before.Words, line.Words))
            {
                Follow(before, line);
                continue;
            }

            SpeechSubtitle subtitle = before.Subtitle;
            string text = GetText(line.Words);
            if (text.Length == 0)
            {
                if (line.Elements.Length == 0)
                    continue;
                double at = GetRange(line.Elements).Start.ToSeconds();
                Remove(line.Elements);
                changed[subtitle] = subtitle with { Elements = [], Text = "", Length = 0, At = at };
                continue;
            }

            TimeRange range = GetRange(line.Words, words);
            Element[] elements = line.Elements;
            if (elements.Length == 0)
                elements = Create(getTemplate(subtitle.Template), text, range, beside);
            else
                Move(elements, range);
            SetText(elements, subtitle.Text, text);
            changed[subtitle] = subtitle with
            {
                Elements = [.. elements.Select(static element => element.Id.Value)],
                Text = text,
                Length = range.Duration.ToSeconds(),
                At = range.Start.ToSeconds(),
            };
        }

        Trim(lines, changed);
        Save(lines, changed, change);
    }

    // A cut in what another voice says moves everything that comes later, but not words that were being said meanwhile.
    private void Follow(SubtitleLine before, SubtitleLine line)
    {
        if (line.Words.Length == 0 || line.Elements.Length == 0)
            return;
        MediaTime way = MediaTime.FromSeconds(line.Words[0].SceneStart - before.Words[0].SceneStart)
            .RoundToFrame(scene.GetFrameRate(), MidpointRounding.AwayFromZero);
        MediaTime rest = before.At + way - GetRange(line.Elements).Start;
        if (Math.Abs(rest.ToSeconds()) < SceneTimeRangeService.GetFrameDuration(scene).ToSeconds() * 1.5)
            return;
        foreach (Element element in line.Elements)
            element.Start.Value += rest;
    }

    // Another look for all that follow the words.
    public void ChangeTemplate(List<SubtitleLine> lines, CaptionTemplate template, Action<string, Func<Transcript, Transcript>> change)
    {
        var changed = new Dictionary<SpeechSubtitle, SpeechSubtitle>(ReferenceEqualityComparer.Instance);
        SubtitleLine[] own = [.. lines.Where(static line => !line.IsKept)];
        Element? beside = lines.SelectMany(static line => line.Elements).MinBy(static element => element.ZIndex.Value);
        int? layer = beside?.ZIndex.Value;
        (SubtitleLine Line, TimeRange Range)[] places = [.. own.Where(static line => line.Elements.Length > 0).Select(static line => (line, GetRange(line.Elements)))];
        Remove([.. places.SelectMany(static place => place.Line.Elements)]);
        foreach ((SubtitleLine line, TimeRange range) in places)
        {
            Element[] elements = Create(template, line.Subtitle.Text, range, null, layer);
            changed[line.Subtitle] = line.Subtitle with
            {
                Elements = [.. elements.Select(static element => element.Id.Value)],
                Template = template.Descriptor.Id.Value,
            };
        }

        foreach (SubtitleLine line in own.Where(static line => line.Elements.Length == 0))
            changed[line.Subtitle] = line.Subtitle with { Template = template.Descriptor.Id.Value };
        Save(lines, changed, change);
    }

    private static void Save(
        List<SubtitleLine> lines, Dictionary<SpeechSubtitle, SpeechSubtitle> changed, Action<string, Func<Transcript, Transcript>> change)
    {
        foreach (string media in lines.Where(line => changed.ContainsKey(line.Subtitle)).Select(static line => line.Media).Distinct())
        {
            change(media, transcript => transcript with
            {
                Subtitles = [.. transcript.Subtitles.Select(subtitle => changed.GetValueOrDefault(subtitle, subtitle))],
            });
        }
    }

    // One that goes on into the next one ends with it. A cut can leave that of one that was edited by hand, which keeps its words.
    private void Trim(List<SubtitleLine> lines, Dictionary<SpeechSubtitle, SpeechSubtitle> changed)
    {
        Dictionary<Guid, Element> byId = scene.Children.ToDictionary(static element => element.Id.Value);
        var shown = lines.Select(line => (line.Subtitle, line.IsKept, Elements: changed.GetValueOrDefault(line.Subtitle, line.Subtitle).Elements
                .Select(id => byId.GetValueOrDefault(id)).OfType<Element>().ToArray()))
            .Where(static line => line.Elements.Length > 0).OrderBy(static line => GetRange(line.Elements).Start).ToArray();
        for (int i = 1; i < shown.Length; i++)
        {
            TimeRange range = GetRange(shown[i - 1].Elements);
            MediaTime next = GetRange(shown[i].Elements).Start;
            if (range.End <= next || range.Start >= next || !shown[i - 1].Elements.Any(a => shown[i].Elements.Any(b => a.ZIndex.Value == b.ZIndex.Value)))
                continue;
            if (shown[i - 1].Elements.Any(scene.IsElementLocked))
                continue;
            Move(shown[i - 1].Elements, TimeRange.FromRange(range.Start, next));
            if (!shown[i - 1].IsKept)
            {
                SpeechSubtitle subtitle = shown[i - 1].Subtitle;
                changed[subtitle] = changed.GetValueOrDefault(subtitle, subtitle) with { Length = (next - range.Start).ToSeconds() };
            }
        }
    }

    private Element[] Create(CaptionTemplate template, string text, TimeRange range, Element? beside, int? layer = null)
    {
        layer ??= beside?.ZIndex.Value;
        Element[] elements = Make(layer ?? scene.GetFirstFreeLayer(), out ImmutableHashSet<Guid>[] groups);
        // Beside the others, or on the next layer that has room for it, which the ones after it then find too.
        while (elements.Any(element => scene.IsLayerLocked(element.ZIndex.Value) || scene.Children.Any(
                   other => other.ZIndex.Value == element.ZIndex.Value && other.Start.Value < range.End && other.Range.End > range.Start)))
        {
            foreach (Element element in elements)
                element.ZIndex.Value++;
        }

        foreach (Element element in elements)
        {
            if (scene.Uri is { } uri)
                element.Uri = ElementFileNaming.GetUri(uri, element.Id.Value);
            scene.AddChild(element, ElementOverlapHandling.Allow, configuration.AutoAdjustSceneDuration.Value);
        }

        scene.Groups.AddRange(groups);
        return elements;

        Element[] Make(int first, out ImmutableHashSet<Guid>[] groups)
        {
            var context = new CaptionElementContext(
                first, Strings.Subtitles, new Point(0, scene.FrameSize.Value.Height * 0.35f), SceneTimeRangeService.GetFrameDuration(scene))
            {
                FrameSize = scene.FrameSize.Value,
            };
            var cue = new CaptionCue(range.Start.ToTimeSpan(), range.End.ToTimeSpan(), text);
            var parts = template.CreateElements(cue, context).Select(static description => ElementDescriptionMaterializer.Materialize(description)).ToArray();
            groups = [.. parts.SelectMany(static part => part.Groups)];
            Element[] elements = [.. parts.SelectMany(static part => part.Elements)];
            SetText(elements, "", text);
            // To the frame, which a cue does not know.
            Move(elements, range);
            return elements;
        }
    }

    private void Remove(Element[] elements)
    {
        foreach (Element element in elements)
            scene.RemoveChild(element);
        scene.RemoveElementsFromGroups([.. elements.Select(static element => element.Id.Value)]);
    }

    // What lasts as long as the subtitle goes on to do so. Something shorter, such as a flourish, keeps its length where there is room.
    private static void Move(Element[] elements, TimeRange range)
    {
        TimeRange before = GetRange(elements);
        foreach (Element element in elements)
        {
            MediaTime start = element.Start.Value == before.Start ? range.Start : range.Start + (element.Start.Value - before.Start);
            MediaTime end = element.Range.End == before.End ? range.End : start + element.Length.Value;
            if (end > range.End)
                end = range.End;
            if (start >= end)
                start = range.Start;
            element.Start.Value = start;
            element.Length.Value = end - start;
        }
    }

    // The timeline shows the words too, unless the element was given another name.
    private static void SetText(Element[] elements, string before, string text)
    {
        string held = CaptionTextUtilities.ToTextObjectText(text);
        foreach (Element element in elements)
        {
            bool hasText = false;
            foreach (TextBlock block in CaptionTextUtilities.FindTextBlocks(element))
            {
                hasText = true;
                if (block.Text.Value != held)
                    block.Text.Value = held;
            }

            if (hasText && (before.Length == 0 || element.Name.Value == before))
                element.Name.Value = text;
        }
    }

    // Its place and its look can be changed by hand, and it still follows the words.
    private bool IsEdited(SpeechSubtitle subtitle, Element[] elements)
    {
        if (elements.Length == 0)
            return false;
        string held = CaptionTextUtilities.ToTextObjectText(subtitle.Text);
        TextBlock[] blocks = [.. elements.SelectMany(static element => CaptionTextUtilities.FindTextBlocks(element))];
        return elements.Length != subtitle.Elements.Length || blocks.Length == 0
            || blocks.Any(block => block.Text.HasExpression || block.Text.Value != held)
            || Math.Abs(GetRange(elements).Duration.ToSeconds() - subtitle.Length) > SceneTimeRangeService.GetFrameDuration(scene).ToSeconds() / 2;
    }

    private static TimeRange GetRange(Element[] elements)
        => TimeRange.FromRange(elements.Min(static element => element.Start.Value), elements.Max(static element => element.Range.End));

    // From its first word to a moment after its last one, or to the next word that is said.
    private TimeRange GetRange(TranscriptItem[] part, TranscriptItem[] words)
    {
        Rational rate = scene.GetFrameRate();
        double end = part[^1].SceneEnd + Hold;
        // Of the same voice, and not of one that speaks at the same time on another layer.
        int layer = part[^1].Clip.Element.ZIndex.Value;
        if (words.Skip(Array.IndexOf(words, part[^1]) + 1).FirstOrDefault(item => item.Clip.Element.ZIndex.Value == layer) is { } next)
            end = Math.Min(end, next.SceneStart);
        MediaTime first = MediaTime.FromSeconds(part[0].SceneStart).RoundToFrame(rate, MidpointRounding.AwayFromZero);
        MediaTime last = MediaTime.FromSeconds(end).RoundToFrame(rate, MidpointRounding.AwayFromZero);
        MediaTime frame = SceneTimeRangeService.GetFrameDuration(scene);
        return TimeRange.FromRange(first, last > first ? last : first + frame);
    }

    private static TranscriptItem[] FindSaid(SpeechTimeline timeline)
        => [.. timeline.Items.Where(static item => item is { IsCut: false, IsSilence: false }).OrderBy(static item => item.SceneStart)];

    private static bool IsIn(TranscriptItem item, IReadOnlySet<int>? layers) => layers?.Contains(item.Clip.Element.ZIndex.Value) != false;

    // Whether they are the same words with the same pauses between them. Where they are in the scene does not matter, as they move with it.
    private static bool AreSaidAlike(TranscriptItem[] words, TranscriptItem[] others)
        => words.Length == others.Length && words.Zip(others).All(pair => pair.First.Word!.Start == pair.Second.Word!.Start && pair.First.Text == pair.Second.Text
            && Math.Abs(pair.First.SceneStart - words[0].SceneStart - (pair.Second.SceneStart - others[0].SceneStart)) < 0.001);

    // Without the punctuation at its end, as subtitles are written.
    private static string GetText(IEnumerable<TranscriptItem> words)
        => string.Concat(words.Select(static item => item.Text)).TrimEnd('、', '。').Trim();

    // The words of a recording, cut ones too, for each time that the scene plays it.
    private static List<TranscriptItem[]> FindUses(SpeechTimeline timeline, string media)
    {
        var uses = new List<TranscriptItem[]>();
        var current = new List<TranscriptItem>();
        foreach (TranscriptItem item in timeline.Items.Where(item => !item.IsSilence && item.Clip.Media == media))
        {
            if (current.Count > 0 && item.Word!.Start <= current[^1].Word!.Start)
            {
                uses.Add([.. current]);
                current.Clear();
            }

            current.Add(item);
        }

        uses.Add([.. current]);
        return uses;
    }

    private static TranscriptItem[] FindWords(List<TranscriptItem[]> uses, SpeechSubtitle subtitle, double at)
        => uses.Select(use =>
            {
                int from = FindFirst(use, subtitle.Start);
                return use[from..Math.Max(from, FindFirst(use, subtitle.End))];
            })
            .Where(static words => words.Length > 0)
            .OrderBy(words => Math.Abs(words[0].SceneStart - at))
            .FirstOrDefault([]).Where(static item => !item.IsCut).ToArray();

    // The first word whose middle is not before a time of the recording.
    private static int FindFirst(TranscriptItem[] words, double time)
    {
        (int low, int high) = (0, words.Length);
        while (low < high)
        {
            int middle = (low + high) / 2;
            if ((words[middle].Word!.Start + words[middle].Word!.End) / 2 < time)
                low = middle + 1;
            else
                high = middle;
        }

        return low;
    }

    // The words by sentences and pauses, and long sentences in parts of about the same length.
    private static IEnumerable<TranscriptItem[]> Divide(SpeechTimeline timeline, HashSet<TranscriptItem> covered, IReadOnlySet<int>? layers)
    {
        var sentences = new List<List<TranscriptItem>>();
        List<TranscriptItem>? sentence = null;
        foreach (TranscriptItem item in timeline.Items.Where(static item => !item.IsCut))
        {
            if (item.IsSilence || covered.Contains(item) || !IsIn(item, layers))
            {
                sentence = null;
                continue;
            }

            // The words of one element come before those of the next one, also where both speak at the same time.
            if (sentence != null && (sentence[^1].Clip.Media != item.Clip.Media || item.Word!.Start <= sentence[^1].Word!.Start
                || item.SceneStart < sentence[^1].SceneStart
                || item.SceneStart - sentence[^1].SceneEnd > SpeechTimeline.ShownSilence))
            {
                sentence = null;
            }

            if (sentence == null)
                sentences.Add(sentence = []);
            sentence.Add(item);
            if (item.Text is [.., '。' or '?' or '？' or '!' or '！'])
                sentence = null;
        }

        return sentences.SelectMany(DivideSentence);
    }

    // Rather after a comma or where the voice pauses, also when the parts are not quite as long as each other then.
    private static IEnumerable<TranscriptItem[]> DivideSentence(List<TranscriptItem> sentence)
    {
        const double PauseSeconds = 0.25;
        const int LettersForPause = 10;
        int from = 0;
        int rest = sentence.Sum(static item => item.Text.Length);
        while (rest > MaximumLetters)
        {
            double target = rest / Math.Ceiling((double)rest / MaximumLetters);
            (int best, int bestLetters, double bestScore) = (from, sentence[from].Text.Length, double.MaxValue);
            int letters = 0;
            for (int i = from; i < sentence.Count - 1; i++)
            {
                letters += sentence[i].Text.Length;
                if (letters > MaximumLetters)
                    break;
                bool isPause = sentence[i].Text.EndsWith('、') || sentence[i + 1].SceneStart - sentence[i].SceneEnd > PauseSeconds;
                double score = Math.Abs(letters - target) + (isPause ? 0 : LettersForPause);
                if (score < bestScore)
                    (best, bestLetters, bestScore) = (i, letters, score);
            }

            yield return [.. sentence[from..(best + 1)]];
            from = best + 1;
            rest -= bestLetters;
            if (from == sentence.Count)
                yield break;
        }

        yield return [.. sentence[from..]];
    }
}
