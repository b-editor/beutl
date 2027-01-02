using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Services.SoundSync;

// What came of it: whether the scene was changed, by how many seconds elements have moved, what has no common sound, what would be before the
// start of the timeline, everything of the events in which recordings run apart, and the sounds of the cameras that a separate recording
// takes the place of.
internal sealed record SyncResult(
    bool HasMatch,
    bool HasChanged,
    IReadOnlyDictionary<Element, double> Moves,
    IReadOnlyList<Element> Unmatched,
    IReadOnlyList<Element> WithoutRoom,
    IReadOnlyList<SyncPlacement> RunningApart,
    IReadOnlyList<Element> CameraSounds);

// Puts recordings of one event where their sounds fit. It is used on the thread that edits the scene, and listens on others.
internal sealed class SoundSyncer(
    Scene scene, HistoryManager history, EditorConfig configuration, DecoderRegistry decoders, IElementStructureService structure)
{
    // Of the time it takes, for reading the files.
    private const double ReadShare = 0.7;
    private const int MostReaders = 3;
    // In seconds. A place that differs by less is the same.
    private const double Same = 0.001;
    // So near to a frame, a sound starts with it. Nobody hears it, and the files need not start elsewhere for it.
    private static readonly MediaTime s_leastOffset = MediaTime.FromSeconds(0.0005);
    private static readonly ILogger s_logger = Log.CreateLogger<SoundSyncer>();

    public static bool CanSync(Scene scene, IEnumerable<Element> elements)
        => SyncBlock.Create(scene, elements) is { Count: > 1 } blocks && blocks.Exists(static block => !block.IsLocked);

    // The elements can be edited meanwhile: what counts is where they are when all is heard.
    public async Task<SyncResult> SyncAsync(IReadOnlyCollection<Element> elements, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        string[] files = [.. SyncBlock.Create(scene, elements).SelectMany(static block => block.Sources).Select(static source => source.Path).Distinct()];
        IReadOnlyDictionary<string, SoundTrack> tracks = await ReadAsync(files, progress, cancellationToken);
        var matches = new Dictionary<(string, string), SoundMatch?>();
        while (true)
        {
            (string First, string Second)? unknown = null;
            List<SyncBlock> blocks = SyncBlock.Create(scene, elements);
            List<SyncGroup> groups = SyncPlan.Create(blocks.Where(HasSound), Match);
            if (unknown is not { } next) return Apply(groups, [.. blocks.Where(block => !HasSound(block))], cancellationToken);

            matches[next] = await Task.Run(() => SoundMatcher.Find(tracks[next.First], tracks[next.Second], cancellationToken), cancellationToken);
            progress?.Report(ReadShare + ((1 - ReadShare) * matches.Count / Math.Max(matches.Count + 1, files.Length - 1)));

            SoundMatch? Match(string first, string second)
            {
                if (matches.TryGetValue((first, second), out SoundMatch? known)) return known;
                if (matches.TryGetValue((second, first), out known)) return known?.Invert();
                if (tracks.ContainsKey(first) && tracks.ContainsKey(second)) unknown ??= (first, second);
                return null;
            }
        }

        bool HasSound(SyncBlock block) => block.Sources.Any(source => tracks.ContainsKey(source.Path));
    }

    // Lets the recordings run as fast as what they were placed by. What was placed by them is placed again, as they have another speed now.
    public void CorrectSpeed(IReadOnlyList<SyncPlacement> placements)
        => history.ExecuteInTransaction(() =>
        {
            foreach (SyncPlacement placement in placements) PlaceAgain(placement);
            Cover(placements);
        }, CommandNames.CorrectSpeed);

    private void PlaceAgain(SyncPlacement placement)
    {
        (SyncSource anchor, SyncSource own, SoundMatch match) = (placement.Anchor, placement.Own, placement.Match);
        double time = SyncPlacement.FindMiddle(anchor, own, match);
        double at = anchor.Start + ((time - anchor.Offset) / anchor.Speed);
        double before = own.Speed;
        double start = own.Start;
        double? speed = placement.IsDrifting ? anchor.Speed * (1 - match.Drift!.Value) : null;
        foreach (IGrouping<Element, SyncSource> sources in placement.Block.Sources.Where(source => source.Path == own.Path).GroupBy(static source => source.Element))
        {
            foreach (SyncSource source in sources)
            {
                if (speed is { } value) source.SetSpeed(value);
            }

            SyncSource first = sources.First();
            double exact = at - ((time - match.ShiftAt(time) - first.Offset) / first.Speed);
            PlaceOnFrame(sources.Key, [.. sources], MediaTime.FromSeconds(exact), MediaTime.FromSeconds(first.Length * before / first.Speed));
        }

        // What else is linked with it goes along.
        MediaTime step = MediaTime.FromSeconds(own.Start - start).RoundToFrame(scene.GetFrameRate(), MidpointRounding.AwayFromZero);
        foreach (Element element in placement.Block.Elements.Where(element => !placement.Block.Sources.Any(source => source.Element == element && source.Path == own.Path)))
        {
            if (element.Start.Value + step >= MediaTime.Zero) element.Start.Value += step;
        }
    }

    // One that was locked meanwhile stays as it is.
    public void Mute(IReadOnlyList<Element> sounds)
        => history.ExecuteInTransaction(() =>
        {
            foreach (Element element in sounds.Where(element => !scene.IsElementLocked(element))) element.IsEnabled.Value = false;
        }, CommandNames.MuteCameraSound);

    private async Task<IReadOnlyDictionary<string, SoundTrack>> ReadAsync(string[] files, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var tracks = new SoundTrack?[files.Length];
        var done = new double[files.Length];
        await Parallel.ForAsync(0, files.Length, new ParallelOptions { MaxDegreeOfParallelism = MostReaders, CancellationToken = cancellationToken }, (i, token) =>
        {
            try
            {
                tracks[i] = SoundTrack.Read(files[i], decoders, new FileProgress(ratio => Report(i, ratio)), token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                s_logger.LogWarning(ex, "The sound of a file could not be read.");
            }

            Report(i, 1);
            return ValueTask.CompletedTask;
        });
        return files.Zip(tracks).Where(static pair => pair.Second is not null).ToDictionary(static pair => pair.First, static pair => pair.Second!);

        void Report(int file, double ratio)
        {
            lock (done)
            {
                done[file] = ratio;
                progress?.Report(ReadShare * done.Average());
            }
        }
    }

    // Unlike Progress<T>, it reports at once.
    private sealed class FileProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    private SyncResult Apply(List<SyncGroup> groups, List<SyncBlock> silent, CancellationToken cancellationToken)
    {
        var moves = new Dictionary<Element, double>(ReferenceEqualityComparer.Instance);
        // Nothing of an element would be left on the timeline.
        SyncBlock[] withoutRoom =
        [
            .. groups.SelectMany(static group => group.Placements)
                .Where(static placement => placement.Block.Elements.Any(element => element.Range.End.ToSeconds() + placement.Move <= 0)).Select(static placement => placement.Block),
        ];
        SyncGroup[] matched = [.. groups.Where(static group => group.Placements.Count > 0)];
        long version = history.ChangeVersion;
        history.ExecuteInTransaction(() =>
        {
            SyncPlacement[] moving =
            [
                .. groups.SelectMany(static group => group.Placements).Where(placement => Math.Abs(placement.Move) >= Same && !withoutRoom.Contains(placement.Block)),
            ];
            GroupBoxKeeper? boxes = GroupBoxKeeper.Capture(scene, moving.SelectMany(static placement => placement.Block.Elements));
            HashSet<Element> leaving = [.. moving.SelectMany(static placement => placement.Block.Elements)];
            foreach (SyncPlacement placement in moving)
            {
                leaving.ExceptWith(placement.Block.Elements);
                Move(placement, leaving);
                // A picture shows by itself where it is. Its sound tells it, or the picture where there is none.
                Element[] told = [.. placement.Block.Sources.Where(source => !source.IsPicture).Select(static source => source.Element).Distinct()];
                foreach (Element element in told.Length > 0 ? told : [placement.Block.Lead]) moves[element] = placement.Move;
            }

            if (moving.Length > 0)
            {
                Cover(moving);
                boxes?.Apply();
            }

            foreach (SyncGroup group in matched) Link([.. group.Blocks.Except(withoutRoom)]);
        }, CommandNames.SyncSound, cancellationToken: cancellationToken);

        // Where nothing fits, the first group is what the others were compared with. A group can also be several cuts of one file.
        IEnumerable<SyncBlock> unmatched = groups.Skip(matched.Length == 0 ? 1 : 0).Except(matched).SelectMany(static group => group.Blocks);
        return new SyncResult(
            matched.Length > 0,
            history.ChangeVersion != version,
            moves,
            [.. unmatched.Where(static block => !block.IsLocked).Concat(silent).Select(static block => block.Lead)],
            [.. withoutRoom.Select(static block => block.Lead)],
            [.. matched.Where(static group => group.Placements.Exists(static placement => placement.IsDrifting)).SelectMany(static group => group.Placements).Where(placement => !withoutRoom.Contains(placement.Block))],
            [.. matched.SelectMany(group => FindCameraSounds(group.Blocks.Except(withoutRoom)))]);
    }

    private void Cover(IEnumerable<SyncPlacement> placements)
        => scene.ExtendDurationToCover(
            placements.SelectMany(static placement => placement.Block.Elements).Max(static element => element.Range.End), configuration.AutoAdjustSceneDuration.Value);

    // What can be heard of the cameras and muted, where something else than a camera can be heard at the same time.
    private IEnumerable<Element> FindCameraSounds(IEnumerable<SyncBlock> blocks)
    {
        SyncSource[] sources = [.. blocks.SelectMany(static block => block.Sources)];
        HashSet<string> pictures = [.. sources.Where(static source => source.IsPicture).Select(static source => source.Path)];
        Element[] recordings = [.. sources.Where(source => !pictures.Contains(source.Path) && source.Element.IsEnabled.Value).Select(static source => source.Element)];
        return sources.Where(source => pictures.Contains(source.Path) && source.Element.IsEnabled.Value && source.Element.Objects.All(static content => content is Sound))
            .Select(static source => source.Element).Distinct()
            .Where(sound => !scene.IsElementLocked(sound) && Array.Exists(recordings, recording => recording.Range.Intersects(sound.Range)));
    }

    // So that a later move does not take them apart. What is in a group goes along with it.
    private void Link(IReadOnlyList<SyncBlock> blocks)
    {
        if (blocks.Count < 2) return;

        Element[] elements = [.. blocks.SelectMany(static block => block.Elements)];
        GroupElement[] groups = [.. elements.Select(GroupElement.Of).OfType<GroupElement>()];
        Guid[] ids = [.. elements.Where(element => !Array.Exists(groups, group => group.Holds(element))).Select(static element => element.Id.Value)];
        if (scene.FindGroup(ids[0]) is { } known && known.IsSupersetOf(ids)) return;

        structure.Group(scene, ids);
    }

    private void Move(SyncPlacement placement, HashSet<Element> leaving)
    {
        SyncBlock block = placement.Block;
        Element own = placement.Own.Element;
        MediaTime exact = own.Start.Value + MediaTime.FromSeconds(placement.Move);
        MediaTime start = FindFrame(exact, block.Sources);
        MediaTime step = start - own.Start.Value;
        MediaTime rest = exact - start;
        int rows = FindFreeRows(block.Elements, step, leaving);
        List<(Element Matte, Element Source)> mattes = rows > 0 ? Scene.FindMatteSourcesAmong(block.Elements) : [];
        foreach (Element element in block.Elements)
        {
            // What does not fit before the start is cut off, and comes back when the edge is drawn out.
            MediaTime cut = -(element.Start.Value + step);
            if (cut > MediaTime.Zero)
            {
                cut -= new ElementResizeService(history, configuration, decoders).ApplyStartTrim(scene, element, cut);
                element.Start.Value += cut;
                element.Length.Value -= cut;
            }

            element.Start.Value += step;
            element.ZIndex.Value += rows;
        }

        foreach ((Element matte, Element source) in mattes) matte.MatteSourceZIndex.Value = source.ZIndex.Value;
        foreach (IGrouping<Element, SyncSource> sources in block.Sources.GroupBy(static source => source.Element))
            ShiftFiles(sources.Key, sources, rest);
    }

    // Elements start with a frame, and the sound does not. What is left goes to where the files start, which is not before their start.
    private MediaTime FindFrame(MediaTime exact, IEnumerable<SyncSource> sources)
    {
        Rational rate = scene.GetFrameRate();
        MediaTime nearest = exact.RoundToFrame(rate, MidpointRounding.AwayFromZero);
        if (IsNothing(exact - nearest)) return nearest;

        MediaTime before = exact.RoundToFrame(rate, MidpointRounding.ToNegativeInfinity);
        return sources.All(source => source.Media.OffsetPosition.Value >= Scale(exact - before, source.Speed))
            ? before : exact.RoundToFrame(rate, MidpointRounding.ToPositiveInfinity);
    }

    private static bool IsNothing(MediaTime offset) => offset < s_leastOffset && offset > -s_leastOffset;

    // Gives an element its place, which need not be the start of a frame, beside what is there already.
    private void PlaceOnFrame(Element element, IReadOnlyList<SyncSource> sources, MediaTime exact, MediaTime length)
    {
        MediaTime start = FindFrame(exact, sources);
        MediaTime end = (exact + length).RoundToFrame(scene.GetFrameRate(), MidpointRounding.ToNegativeInfinity);
        if (start < MediaTime.Zero) start = MediaTime.Zero;
        foreach (Element other in scene.Children)
        {
            if (other == element || other.ZIndex.Value != element.ZIndex.Value) continue;
            if (other.Start.Value < element.Start.Value && other.Range.End > start) start = other.Range.End;
            if (other.Start.Value > element.Start.Value && other.Start.Value < end) end = other.Start.Value;
        }

        // Nothing would be left of a cut of one frame.
        if (end <= start) return;

        element.Start.Value = start;
        element.Length.Value = end - start;
        ShiftFiles(element, sources, exact - start);
    }

    // The files of an element start earlier by that much, as the element does. A part after the end of a file is not shown.
    private void ShiftFiles(Element element, IEnumerable<SyncSource> sources, MediaTime earlier)
    {
        if (IsNothing(earlier)) return;

        foreach (SyncSource source in sources) source.Media.OffsetPosition.Value -= Scale(earlier, source.Speed);
        if (earlier < MediaTime.Zero && SlippableMedia.GetOriginalDuration(element, decoders) is { } most && element.Length.Value > most)
        {
            MediaTime length = most.RoundToFrame(scene.GetFrameRate(), MidpointRounding.ToNegativeInfinity);
            if (length > MediaTime.Zero) element.Length.Value = length;
        }
    }

    // How many rows down the elements find room, all by the same number.
    private int FindFreeRows(IReadOnlyCollection<Element> elements, MediaTime step, HashSet<Element> leaving)
    {
        int rows = 0;
        while (!elements.All(element => IsFree(element, element.ZIndex.Value + rows))) rows++;
        return rows;

        bool IsFree(Element element, int row)
        {
            TimeRange range = TimeRange.FromRange(MediaTime.Zero > element.Start.Value + step ? MediaTime.Zero : element.Start.Value + step, element.Range.End + step);
            return !scene.IsPlaceLocked(element, row, range)
                && !scene.Children.Any(other => other.ZIndex.Value == row && !elements.Contains(other) && !leaving.Contains(other) && other.Range.Intersects(range))
                && !scene.GroupElements.Any(group => !elements.Contains(group.Element) && !group.Holds(element) && group.Span.Holds(element, row, range));
        }
    }

    private static MediaTime Scale(MediaTime time, double speed) => new((long)Math.Round(time.Flicks * speed));
}
