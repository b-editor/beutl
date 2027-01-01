using Beutl.Animation;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

internal static partial class SlippableMedia
{
    internal sealed record Node(EngineObject Object, IReadOnlyList<Node> Inputs, bool Opaque = false, bool FlowResolved = false, bool PortalInput = false);

    // What the last of Links plays: the objects of the element that are on the clock it gives, which can hold further controllers.
    internal sealed class Content(Element element, IReadOnlyList<MediaTimeMapping.ControllerLink> links, IReadOnlyList<EngineObject> objects)
    {
        public IReadOnlyList<EngineObject> Objects { get; } = objects;

        // As the controllers are now.
        public MediaTimeMapping CreateMapping() => new(element, links[^1].Target, Property.CreateValue(100f), links, 60);
    }

    internal sealed class Target(IProperty<MediaTime> offset, MediaTime? total, MediaTimeMapping mapping, MediaTime length)
    {
        public IProperty<MediaTime> Offset { get; } = offset;
        public MediaTime? Total { get; } = total;
        public MediaTime InitialOffset { get; } = offset.Value;
        public MediaTimeMapping Mapping { get; } = mapping;
        public List<MediaTimeMapping> SampleMappings { get; } = [mapping];
        public MediaTime Length { get; } = length;

        public bool IsSupported => SampleMappings.All(m => m.IsSupported);
        public bool IsMappingSupported => SampleMappings.All(m => m.IsMappingSupported);
        // Whether the time controllers over the source tell its clock, even where the source itself plays by an expression.
        public bool HasClock => SampleMappings.All(m => m.AreControllersSupported);
        public bool CanWriteOffsets => IsSupported && Mapping.CanWriteOffsets;
        public bool HasVariableDuration => SampleMappings.Any(m => m.HasVariableDuration);
        public bool HasSharedClock => SampleMappings.Any(m => m.HasSharedClock);

        // A trim that keeps the pictures in place does so in the time controller where that one plays on after a cut.
        public MediaTime SourceDelta(MediaTime delta, bool trim)
            => trim && Mapping.PlaysOn(delta) != null ? MediaTime.Zero : Mapping.Range(delta, delta, extrapolate: delta < MediaTime.Zero, conservative: false, sourceOffset: true).Min
                - Mapping.Range(MediaTime.Zero, MediaTime.Zero, trim ? delta : MediaTime.Zero,
                    trim ? -delta : MediaTime.Zero, conservative: false, sourceOffset: true).Min;

        public MediaTime ContextTime(MediaTime localTime)
            => Mapping.MapControllerTime(localTime);

        // This target as it plays localTime, with each speed and controller expression at the value it gives then. Null
        // when a value cannot place a position.
        public Target? AtMoment(MediaTime localTime)
            => Mapping.AtMoment(localTime) is { } moment ? new Target(Offset, Total, moment, Length) : null;

        // The position playback shows, after any wrap the source applies.
        public MediaTime SourcePosition(MediaTime localTime)
            => Mapping.Range(localTime, localTime, extrapolate: false, conservative: false).Min;

        public bool CanSlip(MediaTime delta)
        {
            if (!IsSupported) return false;
            MediaTime change = SourceDelta(delta, trim: false);
            return Fits(Length, MediaTime.Zero, change, clampEnd: true, allowRecovery: true);
        }

        public bool CanTrim(MediaTime delta, bool clampEnd)
            => IsSupported && Fits(Length - delta, delta, SourceDelta(delta, trim: true), clampEnd, allowRecovery: true, keepsPictures: true);

        public MediaTime ClampSlip(MediaTime requested)
        {
            if (!IsSupported) return MediaTime.Zero;
            if (requested == MediaTime.Zero || CanSlip(requested)) return requested;
            MediaTime minimum = -InitialOffset;
            MediaTime maximum = MediaTime.MaxValue;
            foreach (MediaTimeMapping sampleMapping in SampleMappings)
            {
                // A window that loops all through stays in the source whatever the offset, so it limits no slip.
                if (sampleMapping.LoopsThrough(MediaTime.Zero, Length)) continue;
                // Where a loop flag changes within the window, only the plain part moves with the offset.
                MediaTimeMapping.Interval window = InitialWindow(sampleMapping, plainOnly: true);
                (MediaTime lower, MediaTime? upper) = SourceLimits(sampleMapping, clampEnd: true, allowRecovery: true);
                if (lower - window.Min > minimum) minimum = lower - window.Min;
                if (upper is { } end && end - window.Max < maximum) maximum = end - window.Max;
            }
            if (minimum > maximum) return MediaTime.Zero;
            var valid = new MediaTimeMapping.Interval(minimum, maximum).Shift(
                Mapping.Range(MediaTime.Zero, MediaTime.Zero, conservative: false, sourceOffset: true).Min);
            long sign = requested < MediaTime.Zero ? -1 : 1;
            long magnitude = requested.Flicks == long.MinValue ? long.MaxValue : Math.Abs(requested.Flicks);
            return Find(0, magnitude) ?? MediaTime.Zero;

            MediaTime? Find(long low, long high)
            {
                MediaTime atHigh = new MediaTime(sign * high);
                if (CanSlip(atHigh)) return atHigh;
                MediaTime atLow = new MediaTime(sign * low);
                // Audio estimates widen a conservative range by thousands of flicks, so the
                // search would visit every flick next to the limit. CanSlip uses the unwidened
                // offset change, so prune with that same mapping.
                MediaTimeMapping.Interval range = Mapping.Range(atLow, atHigh, extrapolate: sign < 0, conservative: false, sourceOffset: true);
                if (range.Max < valid.Min || range.Min > valid.Max) return null;
                if (high - low <= 1 || range.Max.Flicks - range.Min.Flicks <= 1)
                    return CanSlip(atLow) ? atLow + ClampDelta(atHigh - atLow, d => CanSlip(atLow + d)) : null;
                long middle = low + (high - low) / 2;
                // Prune whole invalid source-time ranges, searching nearest the
                // requested end first. A failed midpoint must not discard later loops.
                return Find(middle, high) ?? Find(low, middle);
            }
        }

        public bool Fits(MediaTime length, MediaTime startDelta = default, MediaTime offsetDelta = default,
            bool clampEnd = true, bool allowRecovery = false, bool forwardOnly = false, bool keepsPictures = false)
        {
            if (!IsSupported) return false;
            MediaTime offset = InitialOffset + offsetDelta;
            // A split in a loop can leave the back piece an offset from before the file, which the loop wraps. No edit makes one.
            if (offset < MediaTime.Zero && (offset < InitialOffset || !SampleMappings.All(m => m.LoopsThrough(MediaTime.Zero, length)))) return false;
            foreach (MediaTimeMapping sampleMapping in SampleMappings)
            {
                // Where the controller plays on, a trim leaves what the rest of the clip reads as it is.
                bool isWindow = keepsPictures && sampleMapping.PlaysOn(startDelta) != null;
                (MediaTime from, MediaTime move, MediaTime growth) = isWindow
                    ? (startDelta, MediaTime.Zero, MediaTime.Zero) : (MediaTime.Zero, startDelta, length - Length);
                if (sampleMapping.SampledRange(from, from + length, move, growth, offset: offset, forwardOnly: forwardOnly) is not { } range) continue;
                if (allowRecovery)
                {
                    MediaTimeMapping.Interval nominal = sampleMapping.SampledRange(from, from + length, move,
                        growth, conservative: false, offset: offset, forwardOnly: forwardOnly)!.Value;
                    MediaTimeMapping.Interval before = InitialWindow(sampleMapping, conservative: false, forwardOnly: forwardOnly);
                    MediaTime minimum = before.Min < MediaTime.Zero ? before.Min : MediaTime.Zero;
                    MediaTime? maximum = clampEnd ? Total : null;
                    if (maximum is { } limit && before.Max > limit) maximum = before.Max;
                    if (nominal.Min < minimum || maximum is { } end && nominal.Max > end) return false;
                }
                (MediaTime lower, MediaTime? upper) = SourceLimits(sampleMapping, clampEnd, allowRecovery, forwardOnly);
                if (range.Min < lower || upper is { } sourceEnd && range.Max > sourceEnd) return false;
            }
            return true;
        }

        private (MediaTime Lower, MediaTime? Upper) SourceLimits(
            MediaTimeMapping sampleMapping, bool clampEnd, bool allowRecovery, bool forwardOnly = false)
        {
            // Conservative source bounds round down, so the source start can be one flick below zero.
            MediaTime lower = allowRecovery ? MediaTime.Zero : new MediaTime(-1);
            MediaTime? upper = clampEnd ? Total : null;
            if (allowRecovery)
            {
                // Existing projects may already be out of range. Permit a trim/slip
                // towards valid media without granting any additional overrun.
                MediaTimeMapping.Interval before = InitialWindow(sampleMapping, forwardOnly: forwardOnly);
                // Admit the current numerical allowance while the separate nominal
                // check prevents any additional nominal overrun.
                if (before.Min < lower) lower = before.Min;
                if (upper is { } limit && before.Max > limit) upper = before.Max;
            }
            return (lower, upper);
        }

        private MediaTimeMapping.Interval InitialWindow(
            MediaTimeMapping sampleMapping, bool conservative = true, bool plainOnly = false, bool forwardOnly = false)
            => sampleMapping.SampledRange(
                    MediaTime.Zero, Length, conservative: conservative, offset: InitialOffset, plainOnly: plainOnly, forwardOnly: forwardOnly)
                ?? new MediaTimeMapping.Interval(MediaTime.Zero, MediaTime.Zero);
    }

    public static List<Target> Collect(Element element, DecoderRegistry decoders, IReadOnlySet<Element>? timingPeers = null,
        bool ignoreLoops = false, IReadOnlyDictionary<Element, MediaTimeMapping.TrimRole>? timingRoles = null, SplitBatch? batch = null, bool forSplit = false,
        List<Target>? followers = null)
        => new TargetCollector(element, decoders, timingPeers, ignoreLoops, timingRoles, batch: batch, forSplit: forSplit, followers: followers).Collect();

    // For a split at time, with what the element's time controllers play, the outer ones first. portals tells what its portals bring in then.
    public static List<Target> CollectForSplit(
        Element element, DecoderRegistry decoders, SplitBatch? batch, Dictionary<ITimeMappedSource, MediaTime?>? durations,
        PortalInputs? portals, MediaTime time, out List<Content> contents)
        => new TargetCollector(element, decoders, null, false, null, sourceDurations: durations, batch: batch, forSplit: true, portals: portals,
            contents: contents = [], contentTime: time).Collect();

    public static MediaTime ClampSharedDelta(IReadOnlyList<Target> targets, MediaTime delta)
    {
        if (targets.Count == 0 || targets.Any(t => !t.CanWriteOffsets)) return MediaTime.Zero;
        MediaTime previous;
        do
        {
            previous = delta;
            foreach (Target target in targets)
                delta = target.ClampSlip(delta);
            // A loop is not monotonic. Another stream's tighter bound can move an
            // earlier stream off a valid loop boundary, so recheck the shared delta.
        } while (delta != MediaTime.Zero && delta != previous);
        return delta;
    }

    // Plan every write before mutating anything. A shared source referenced through
    // incompatible clocks cannot accept two different offsets in a single operation.
    public static bool TryGetOffsetChanges(IEnumerable<Target> targets, MediaTime delta, bool trim,
        out Dictionary<IProperty<MediaTime>, MediaTime> changes)
    {
        changes = new();
        foreach (Target target in targets)
        {
            if (!target.CanWriteOffsets) return false;
            if (trim && target.Mapping.LeavesSource(delta)) continue;
            MediaTime change = target.SourceDelta(delta, trim);
            if (changes.TryGetValue(target.Offset, out MediaTime existing) && existing != change)
                return false;
            changes[target.Offset] = change;
        }
        return true;
    }

    // Takes along what does not limit the edit, as far as the start of its file.
    public static void AddFollowerChanges(IEnumerable<Target> followers, MediaTime delta, bool trim,
        Dictionary<IProperty<MediaTime>, MediaTime> changes)
    {
        foreach (Target follower in followers.Where(static follower => follower.CanWriteOffsets))
        {
            MediaTime change = follower.SourceDelta(delta, trim);
            if (change < MediaTime.Zero && change < -follower.InitialOffset) change = -follower.InitialOffset;
            changes.TryAdd(follower.Offset, change);
        }
    }

    // The start of an element moves by delta while its pictures stay: its time controllers that play on have played by so much more.
    public static void KeepPlayingOn(IEnumerable<Target> targets, MediaTime delta)
    {
        foreach ((DrawableTimeController controller, MediaTime played, MediaTime keys) in targets.Select(target => target.Mapping.PlaysOn(delta))
                     .OfType<(DrawableTimeController, MediaTime, MediaTime)>().DistinctBy(static entry => entry.Item1))
        {
            controller.PlayedDuration.Value += played;
            if (controller.Speed.GetKeyFrameAnimation() is { } speed) ElementStructureService.ShiftLocalKeyFrames(speed, keys);
        }
    }

    public static void ApplyOffsetChanges(Dictionary<IProperty<MediaTime>, MediaTime> changes)
    {
        foreach ((IProperty<MediaTime> offset, MediaTime delta) in changes)
            if (delta != MediaTime.Zero) offset.Value += delta;
    }

    public static MediaTime OutPointRoom(IReadOnlyList<Target> targets, MediaTime elementLength, MediaTime limit)
    {
        foreach (Target target in targets)
            limit = ClampDelta(limit, delta => target.Fits(elementLength + delta, allowRecovery: true));
        return limit;
    }

    public static MediaTime ClampInPointDelta(IReadOnlyList<Target> targets, MediaTime delta, bool clampEnd)
    {
        foreach (Target target in targets)
            delta = ClampDelta(delta, d => target.CanTrim(d, clampEnd));
        return delta;
    }

    public static ResizeConstraints CreateResizeConstraints(Element element, DecoderRegistry decoders, IReadOnlySet<Element>? timingPeers = null)
        => new(element.Start.Value, element.Length.Value, CollectResizeTargets(element, decoders, timingPeers), GetProviderDuration(element, decoders),
            sharedClock: element.Objects.OfType<PortalObject>().Any(p => p.IsEnabled.Value));

    private static List<Target> CollectResizeTargets(Element element, DecoderRegistry decoders, IReadOnlySet<Element>? timingPeers = null, bool ignoreLoops = false)
        => new TargetCollector(element, decoders, timingPeers, ignoreLoops, null, forResize: true).Collect();

    public static MediaTime ClampSharedResizeDelta(IReadOnlyList<ResizeConstraints> constraints, MediaTime delta, bool leftEdge)
    {
        MediaTime previous;
        do
        {
            previous = delta;
            foreach (ResizeConstraints constraint in constraints)
                delta = constraint.ClampEdgeDelta(delta, leftEdge);
            // A peer's tighter limit can select an unsafe intermediate loop phase.
            // Keep the shared edge and all clocks on the same validated delta.
        } while (delta != MediaTime.Zero && delta != previous);
        return delta;
    }

    public static bool HasOriginalDuration(Element element, DecoderRegistry decoders)
    {
        return CollectResizeTargets(element, decoders).Any(t => t.Total.HasValue) || GetProviderDuration(element, decoders).HasValue;
    }

    public static MediaTime? GetOriginalDuration(Element element, DecoderRegistry decoders)
    {
        List<Target> mapped = CollectResizeTargets(element, decoders);
        MediaTime? maximum = new ResizeConstraints(element.Start.Value, element.Length.Value, mapped,
            GetProviderDuration(element, decoders)).GetMaximumDuration();
        if (maximum.HasValue) return maximum;
        // Repetition can be unbounded while the underlying source still has an
        // original length. Offer one cycle; a frozen source falls back to source time.
        List<Target> targets = CollectResizeTargets(element, decoders, ignoreLoops: true);
        MediaTime? duration = new ResizeConstraints(element.Start.Value, element.Length.Value, targets,
            GetProviderDuration(element, decoders)).GetMaximumDuration();
        if (duration.HasValue) return duration;
        foreach (Target target in targets)
        {
            if (target.Total is not { } total) continue;
            MediaTime start = target.Mapping.SampledRange(MediaTime.Zero, MediaTime.Zero, offset: target.InitialOffset)?.Min ?? target.InitialOffset;
            MediaTime remaining = total > start ? total - start : MediaTime.Zero;
            if (duration == null || remaining < duration) duration = remaining;
        }
        return duration;
    }

    private static MediaTime? GetProviderDuration(Element element, DecoderRegistry decoders)
    {
        MediaTime? duration = null;
        foreach (EngineObject obj in element.Objects)
        {
            if (obj is ITimeMappedSource || obj is not IOriginalDurationProvider provider) continue;
            if (provider.HasOriginalDuration() && provider.TryGetOriginalDuration(out MediaTime value, decoders) && value >= MediaTime.Zero
                && (duration == null || value < duration)) duration = value;
        }
        return duration;
    }

    internal static MediaTime ClampDelta(MediaTime requested, Func<MediaTime, bool> fits)
    {
        if (requested == MediaTime.Zero || fits(requested)) return requested;
        long low = 0;
        long high = requested.Flicks == long.MinValue ? long.MaxValue : Math.Abs(requested.Flicks);
        long sign = requested < MediaTime.Zero ? -1 : 1;
        while (high - low > 1)
        {
            long mid = low + (high - low) / 2;
            if (fits(new MediaTime(sign * mid))) low = mid;
            else high = mid;
        }
        return new MediaTime(sign * low);
    }
}
