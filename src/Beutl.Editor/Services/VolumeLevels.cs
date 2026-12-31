using Beutl.Animation;
using Beutl.Audio;
using Beutl.Audio.Graph;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

// What several elements are brought to: the loudness of one group of them, their average, or a value in LUFS.
internal readonly record struct VolumeTarget(VolumeGroup? Group = null, double? Lufs = null)
{
    public const double LeastLufs = -40;
    public const double MostLufs = -5;

    public static VolumeTarget Average => default;
}

// Elements that get the same change: all cuts of one recording, so that a quiet word stays quiet and the noise behind the voice does not
// jump at the cuts, or a single element.
internal sealed record VolumeGroup(Uri? Source, IReadOnlyList<Element> Elements);

// Lufs is null where a group is silent or too short to be measured.
internal sealed record VolumeChange(VolumeGroup Group, double? Lufs, double GainDb)
{
    // What is less is not heard.
    public bool IsNeeded => Math.Abs(GainDb) >= 0.05;
}

// By how much the volume of each element changes, which of them get a limiter, and how many cannot be changed.
internal sealed record VolumeResult(IReadOnlyDictionary<Element, double> Changes, IReadOnlyCollection<Element> Loud, int Skipped)
{
    public int Limited => Loud.Count;
}

// Brings elements to one loudness by their volumes. It keeps what was measured until an edit changes the sound of an element. It is used
// on the thread that edits the scene, and measures on others.
internal sealed class VolumeLevels : IDisposable
{
    // More would only bring up the noise of something that is hardly there.
    private const double MostGainDb = 30;
    // What the limiter leaves free below 0 dB, as the conversion to a compressed format can make a peak louder.
    private const float LimitDb = -1;
    private const double ToleranceDb = 0.2;
    private const int MostPasses = 4;

    private readonly Scene _scene;
    private readonly FontManager _fonts;
    private readonly DecoderRegistry? _decoders;
    private readonly Element[] _elements;
    private readonly EventHandler[] _handlers;
    private readonly Dictionary<Element, (ElementLoudness? Loudness, Heard Heard)> _measured = new(ReferenceEqualityComparer.Instance);
    private int _version;

    public VolumeLevels(Scene scene, IEnumerable<Element> elements, FontManager fonts, DecoderRegistry? decoders)
    {
        _scene = scene;
        _fonts = fonts;
        _decoders = decoders;
        _elements = [.. elements];
        _handlers = [.. _elements.Select(element => new EventHandler((sender, e) => OnEdited(element, sender, e)))];
        for (int i = 0; i < _elements.Length; i++) _elements[i].Edited += _handlers[i];
    }

    // An element was edited. What was measured of it is gone where its sound has changed.
    public event EventHandler? Edited;

    // Without those that were deleted.
    public IEnumerable<Element> Elements => _elements.Where(element => ReferenceEquals(element.HierarchicalParent, _scene));

    public bool IsMeasured => Elements.All(_measured.ContainsKey);

    // What of the selected elements can be heard, in the order of time. A picture stands for the sounds that it is linked with.
    public static Element[] FindTargets(Scene scene, IEnumerable<Element> selected)
    {
        var targets = new HashSet<Element>(ReferenceEqualityComparer.Instance);
        foreach (Element element in selected)
        {
            if (HasSound(element))
                targets.Add(element);
            else if (scene.FindGroup(element.Id.Value) is { } linked)
                targets.UnionWith(scene.Children.Where(other => linked.Contains(other.Id.Value) && HasSound(other)));
        }

        return [.. targets.OrderBy(element => element.Start.Value).ThenBy(element => element.ZIndex.Value)];
    }

    public static bool HasSound(Element element)
        => SilenceWaveform.HasAnalyzableAudio(element) && SoundVolume.SoundsOf(element).Any();

    // Elements that get the same change. Where there is only one recording, such as an answer and a question from far away, its cuts are
    // brought to each other.
    public static VolumeGroup[] Group(IEnumerable<Element> elements)
    {
        IGrouping<object, Element>[] groups = [.. elements.GroupBy(FindSource)];
        return groups.Length > 1
            ? [.. groups.Select(group => new VolumeGroup(group.Key as Uri, [.. group]))]
            : [.. groups.SelectMany(group => group).Select(element => new VolumeGroup(null, [element]))];
    }

    public double? GetLoudness(IEnumerable<Element> elements)
    {
        ElementLoudness[] parts = [.. elements.Select(element => _measured.GetValueOrDefault(element).Loudness).OfType<ElementLoudness>()];
        return parts.Length > 0 ? ElementLoudness.Integrate(parts) : null;
    }

    // Measures what is not known yet.
    public async Task MeasureAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        while (Elements.Where(element => !_measured.ContainsKey(element)).ToArray() is { Length: > 0 } elements)
        {
            int version = _version;
            TimeRange[] ranges = [.. elements.Select(element => element.Range)];
            Heard[] heard = [.. elements.Select(Heard.Of)];
            ElementAudioComposition composition = await CreateCompositionAsync(elements, cancellationToken);
            await using (composition)
            {
                ElementLoudness?[] parts = await MeasureAsync(composition, ranges, progress, cancellationToken);
                // An edit in the meantime is not in it.
                if (version != _version) continue;
                for (int i = 0; i < parts.Length; i++) _measured[elements[i]] = (parts[i], heard[i]);
            }
        }
    }

    // What each group needs to get to target, which Lufs is. Null where the target itself is silent or too short.
    public (IReadOnlyList<VolumeChange> Changes, double? Lufs) Plan(IReadOnlyCollection<VolumeGroup> groups, VolumeTarget target)
    {
        (VolumeGroup Group, double? Lufs)[] measured = [.. groups.Select(group => (group, GetLoudness(group.Elements)))];
        double? lufs = target.Lufs ?? (target.Group is { } own ? GetLoudness(own.Elements) : measured.Average(entry => entry.Lufs));
        return ([.. measured.Select(entry => new VolumeChange(entry.Group, entry.Lufs, lufs - entry.Lufs is { } gain ? Math.Min(MostGainDb, gain) : 0))], lufs);
    }

    // The highest peak that the plan would give an element.
    public double GetPeakDb(VolumeChange change)
        => change.Group.Elements.Max(GetPeakDb) + change.GainDb;

    private double GetPeakDb(Element element) => PeakOf(_measured.GetValueOrDefault(element).Loudness);

    private static double PeakOf(ElementLoudness? loudness) => loudness?.PeakDb ?? double.NegativeInfinity;

    // Changes the volumes in one step of the history. Null where the target cannot be told.
    public Task<VolumeResult?> LevelAsync(
        IReadOnlyCollection<VolumeGroup> groups, VolumeTarget target, HistoryManager history, IProgress<double>? progress,
        CancellationToken cancellationToken)
        => FindAsync(groups, target, progress, cancellationToken, result =>
        {
            if (result.Changes.Count > 0)
                history.ExecuteInTransaction(() => Apply(result), CommandNames.LevelVolume, cancellationToken: cancellationToken);
        });

    // What LevelAsync would change, without changing it.
    public Task<VolumeResult?> FindAsync(
        IReadOnlyCollection<VolumeGroup> groups, VolumeTarget target, IProgress<double>? progress, CancellationToken cancellationToken)
        => FindAsync(groups, target, progress, cancellationToken, found: null);

    // The caller makes what this changes a step of the history.
    public static void Apply(VolumeResult result)
    {
        foreach ((Element element, double gain) in result.Changes) SoundVolume.Scale(element, ToRatio(gain));
        foreach (Sound sound in result.Loud.SelectMany(SoundVolume.SoundsOf).ToArray()) SoundVolume.AddLimiter(sound, LimitDb);
    }

    // Found is called before anything can edit the elements that were measured.
    private async Task<VolumeResult?> FindAsync(
        IReadOnlyCollection<VolumeGroup> groups, VolumeTarget target, IProgress<double>? progress, CancellationToken cancellationToken,
        Action<VolumeResult>? found)
    {
        while (true)
        {
            // What is given to an effect is measured again.
            double share = groups.SelectMany(group => group.Elements).Any(SoundVolume.HasEffects) ? 0.5 : 1;
            await MeasureAsync(progress is null ? null : new Part(progress, 0, share), cancellationToken);
            HashSet<Element> present = [.. Elements];
            (IReadOnlyList<VolumeChange> changes, double? lufs) = Plan(
                [
                    .. groups.Select(group => group with { Elements = [.. group.Elements.Where(present.Contains)] }).Where(group => group.Elements.Count > 0),
                ],
                target);
            if (lufs is not { } wanted) return null;

            int version = _version;
            var peaks = new Dictionary<Element, double>(ReferenceEqualityComparer.Instance);
            var final = new List<VolumeChange>();
            foreach (VolumeChange change in changes)
            {
                if (change.IsNeeded && change.Lufs is { } now && change.Group.Elements.Any(SoundVolume.HasEffects))
                {
                    (double gain, double[] reached) = await RefineAsync(
                        change.Group.Elements, now, change.GainDb, wanted, progress is null ? null : new Part(progress, share, 1), cancellationToken);
                    if (!IsCurrent()) break;
                    final.Add(change with { GainDb = gain });
                    foreach ((Element element, double peak) in change.Group.Elements.Zip(reached)) peaks[element] = peak;
                }
                else
                {
                    final.Add(change);
                    foreach (Element element in change.Group.Elements) peaks[element] = GetPeakDb(element) + change.GainDb;
                }
            }

            if (IsCurrent())
            {
                VolumeResult result = Decide(final, peaks);
                found?.Invoke(result);
                return result;
            }

            // An element can be deleted while the effects of another one are tried.
            bool IsCurrent() => version == _version && present.SetEquals(Elements);
        }
    }

    public void Dispose()
    {
        for (int i = 0; i < _elements.Length; i++) _elements[i].Edited -= _handlers[i];
    }

    private VolumeResult Decide(IReadOnlyList<VolumeChange> changes, Dictionary<Element, double> peaks)
    {
        var changed = new Dictionary<Element, double>(ReferenceEqualityComparer.Instance);
        int skipped = changes.Where(change => change.Lufs is null).Sum(change => change.Group.Elements.Count);
        foreach (VolumeChange change in changes.Where(change => change.IsNeeded))
        {
            foreach (Element element in change.Group.Elements)
            {
                if (_scene.IsElementLocked(element) || !SoundVolume.CanScale(element)) skipped++;
                else changed.Add(element, change.GainDb);
            }
        }

        return new VolumeResult(changed, [.. changed.Keys.Where(element => peaks[element] > 0)], skipped);
    }

    // An effect such as a compressor gives out less than what it gets more, so the gain is tried on a copy until the result is right.
    private async Task<(double GainDb, double[] Peaks)> RefineAsync(
        IReadOnlyList<Element> elements, double lufs, double gain, double target, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        TimeRange[] ranges = [.. elements.Select(element => element.Range)];
        ElementAudioComposition composition = await CreateCompositionAsync(elements, cancellationToken);
        await using var _ = composition;
        double before = 0;
        for (int pass = 1; ; pass++)
        {
            for (int i = 0; i < elements.Count; i++)
            {
                // Without a copy to try it on, what is known has to do.
                if (!await composition.TryScaleVolumeAsync(i, ToRatio(gain - before), cancellationToken))
                    return (gain, [.. elements.Select(element => GetPeakDb(element) + gain)]);
            }

            ElementLoudness?[] parts = await MeasureAsync(
                composition, ranges, progress is null ? null : new Part(progress, 1 - Math.Pow(0.5, pass - 1), 1 - Math.Pow(0.5, pass)), cancellationToken);
            if (ElementLoudness.Integrate([.. parts.OfType<ElementLoudness>()]) is not { } now
                || Math.Abs(target - now) <= ToleranceDb || pass == MostPasses)
                return (gain, [.. parts.Select(PeakOf)]);

            double slope = Math.Clamp((now - lufs) / (gain - before), 0.1, 1.5);
            double next = Math.Min(MostGainDb, gain + ((target - now) / slope));
            if (Math.Abs(next - gain) < 0.01) return (gain, [.. parts.Select(PeakOf)]);
            (before, lufs, gain) = (gain, now, next);
        }
    }

    // With all of the peaks, which the limiter of the mix would hide.
    private Task<ElementAudioComposition> CreateCompositionAsync(IReadOnlyList<Element> elements, CancellationToken cancellationToken)
        => ElementAudioComposition.CreateAsync(
            _fonts, _scene, elements, _scene.GetSampleRate(), _decoders, cancellationToken, hasMasterLimiter: false);

    // Null for an element whose file cannot be read.
    private static Task<ElementLoudness?[]> MeasureAsync(
        ElementAudioComposition composition, TimeRange[] ranges, IProgress<double>? progress, CancellationToken cancellationToken)
        => Task.Run(async () =>
        {
            int sampleRate = composition.SampleRate;
            double total = ranges.Sum(range => range.Duration.ToSeconds()), done = 0;
            var results = new ElementLoudness?[ranges.Length];
            using var silence = new AudioBuffer(sampleRate, composition.ChannelLayout.ChannelCount, sampleRate);
            for (int i = 0; i < ranges.Length; i++)
            {
                var meter = new ElementLoudnessMeter(sampleRate, composition.ChannelLayout);
                long samples = ranges[i].Duration.ToSamples(sampleRate, MidpointRounding.ToZero);
                try
                {
                    for (long at = 0; at < samples; at += sampleRate)
                    {
                        int count = (int)Math.Min(sampleRate, samples - at);
                        var window = new TimeRange(
                            ranges[i].Start + MediaTime.FromSamples(at, sampleRate), AudioProcessContext.GetDurationForSampleCount(count, sampleRate));
                        using AudioBuffer? buffer = await composition.ComposeAsync(i, window, cancellationToken).ConfigureAwait(false);
                        meter.Append(buffer ?? silence, Math.Min(count, (buffer ?? silence).SampleCount));
                        progress?.Report((done + ((double)(at + count) / sampleRate)) / total);
                    }

                    results[i] = meter.Finish();
                }
                catch (InvalidDataException)
                {
                }

                done += ranges[i].Duration.ToSeconds();
            }

            return results;
        }, cancellationToken);

    private static double ToRatio(double gain) => Math.Pow(10, gain / 20);

    // The file that an element plays, or itself where it plays something else.
    private static object FindSource(Element element)
        => SoundVolume.SoundsOf(element).ToArray() is [SourceSound { Source: { HasExpression: false, Value: { HasUri: true, Uri: var uri } } }] ? uri : element;

    // A move, which reaches the objects of the element as well, changes nothing of what is heard, unless keyframes follow the time of the scene.
    private void OnEdited(Element element, object? sender, EventArgs e)
    {
        bool isSilent = sender == element
            ? _measured.TryGetValue(element, out (ElementLoudness? Loudness, Heard Heard) known) && known.Heard.Equals(Heard.Of(element))
            : element.Objects.Any(content => sender == content.TimeRange || sender == content.ZIndex);
        if (!isSilent)
        {
            _version++;
            _measured.Remove(element);
        }

        Edited?.Invoke(this, EventArgs.Empty);
    }

    // What an edit of the element itself can change of its sound.
    private readonly record struct Heard(MediaTime Length, bool IsEnabled, int Objects, MediaTime? Start)
    {
        public static Heard Of(Element element)
            => new(element.Length.Value, element.IsEnabled.Value, element.Objects.Count, FollowsScene(element) ? element.Start.Value : null);

        private static bool FollowsScene(Element element)
            => ChildObjects.Walk(element, static obj => obj is ProjectItem).OfType<IKeyFrameAnimation>().Any(animation => animation.UseGlobalClock.Value);
    }

    // Gives a part of the whole from start to end.
    private sealed class Part(IProgress<double> whole, double start, double end) : IProgress<double>
    {
        public void Report(double value) => whole.Report(start + (value * (end - start)));
    }
}
