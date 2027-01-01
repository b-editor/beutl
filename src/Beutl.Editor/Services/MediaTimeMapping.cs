using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

// An operation-local snapshot. Both the bounds and the eventual offset write must use
// the pre-edit clocks, even after another participating element has been resized.
internal sealed partial class MediaTimeMapping
{
    internal enum TrimRole { Front, Middle, Back }

    internal readonly record struct Interval(MediaTime Min, MediaTime Max)
    {
        public static Interval Between(MediaTime a, MediaTime b) => a <= b ? new(a, b) : new(b, a);

        public Interval Shift(MediaTime delta) => new(Add(Min, delta), Add(Max, delta));
    }

    private readonly TimeRange _elementRange;
    private readonly Clock _sourceClock;
    private readonly bool _sharesTargetClock;
    private SpeedMap _speed;
    private Controller[] _controllers;
    // The source, where it is a sound, after the sounds it is heard through, the outermost one first.
    private readonly (Sound Sound, Clock Clock)[] _sounds;
    private Stretch[] _stretches;
    private readonly MediaTime? _videoDuration;
    private readonly bool _loopVideo;
    private readonly KeyFrameAnimation<bool>? _loopAnimation;
    private readonly bool _countsOneCycle;
    private readonly bool _sourceSupported;
    private readonly bool _timelineKnown;
    private readonly bool _sourceLocked;
    private readonly bool _opaquePortal;
    private readonly bool _isSourceOther;
    private readonly bool _clipToSourceRange;

    // Target is what the controller plays. KeepsSceneTime: it holds something that reads the time of the scene, so a cut moves it by the
    // elapsed time alone. IsFixed: a cut cannot move it, as an expression gives where its source starts.
    internal readonly record struct ControllerLink(
        DrawableTimeController Controller, Drawable Target, bool KeepsSceneTime = false, bool IsFixed = false);

    public MediaTimeMapping(Element element, EngineObject source, IProperty<float> speed,
        IReadOnlyList<ControllerLink> controllers, int sampleRate, MediaTime? sourceDuration = null,
        IReadOnlySet<Element>? timingPeers = null, bool ignoreLoops = false,
        IReadOnlyDictionary<Element, TrimRole>? timingRoles = null, bool portalInput = false,
        IReadOnlyList<Sound>? heardThrough = null)
    {
        _elementRange = element.Range;
        _sourceClock = new Clock(element, source, timingPeers, timingRoles);
        _sharesTargetClock = controllers.Count > 0 && CompositionContext.SharesTargetClock(source, controllers[^1].Target);
        // Drawables share SpeedAdjustedTime's speed arithmetic.
        _speed = new SpeedMap(speed, sampleRate, videoPlayback: source is Drawable);
        _controllers = controllers.Select(c => new Controller(element, c, timingPeers, ignoreLoops, timingRoles)).ToArray();
        _sounds = heardThrough == null ? [] : [.. heardThrough.Select(s => (s, new Clock(element, s, timingPeers, timingRoles)))];
        _stretches = [.. _sounds.SelectMany(s => GetStretches(s.Sound).Select(effect => new Stretch(effect, s.Clock, sampleRate)))];
        // SourceVideo wraps its position into the file: it loops while IsLoop is set, and
        // otherwise plays a negative position back from the end.
        _videoDuration = source is SourceVideo ? sourceDuration : null;
        _loopVideo = !ignoreLoops && source is SourceVideo video && video.IsLoop.Value;
        _loopAnimation = !ignoreLoops && source is SourceVideo animatedVideo ? animatedVideo.IsLoop.GetKeyFrameAnimation() : null;
        _countsOneCycle = ignoreLoops && source is SourceVideo looping
            && (looping.IsLoop.Value || looping.IsLoop.GetKeyFrameAnimation() != null);
        _opaquePortal = source is PortalObject;
        _clipToSourceRange = portalInput || source is Sound;
        _isSourceOther = !ReferenceEquals(FlowNode.GetClipOwner(source), element);
        // Referenced/portal media can belong to a locked element even when the
        // consumer is editable. Its clock still supplies bounds for ordinary resize.
        Element? owner = source.FindHierarchicalParent<Element>();
        _sourceLocked = owner != null && (owner.IsLocked.Value
            || owner.HierarchicalParent is Scene scene && scene.IsElementLocked(owner));
        // A stored source or property value does not describe an evaluated source
        // switch/expression. Keep these edits atomic until their mapping is bounded.
        _sourceSupported = source switch
        {
            ITimeMappedSource mapped => !mapped.HasDynamicMapping,
            DrawableTimeController controller => !controller.Target.HasExpression,
            IPresenter<Drawable> presenter => !presenter.Target.HasExpression,
            PortalObject => false,
            _ => true
        };
        // An expression that picks the timeline hides only its length.
        _timelineKnown = source is not ITimeMappedSource { HasDynamicTimeline: true };
    }

    public bool IsSupported => _timelineKnown && _sourceSupported && _speed.IsSupported && _controllers.All(c => c.IsSupported)
        && _stretches.All(s => s.Speed.IsSupported);

    public bool HasSameClockPath(MediaTimeMapping other)
    {
        if (_controllers.Length != other._controllers.Length
            || _sharesTargetClock != other._sharesTargetClock
            || _clipToSourceRange != other._clipToSourceRange
            || !_stretches.Select(s => s.Effect).SequenceEqual(other._stretches.Select(s => s.Effect)))
            return false;
        for (int i = 0; i < _controllers.Length; i++)
        {
            if (!ReferenceEquals(_controllers[i].Owner, other._controllers[i].Owner)
                || !ReferenceEquals(_controllers[i].Target, other._controllers[i].Target))
                return false;
        }
        return true;
    }

    // A split continues whichever timeline plays and reads speed and controller expressions at the cut, so unlike other
    // edits it needs neither a length nor the stored values.
    public bool IsMappingSupported => _sourceSupported && _speed.IsMappingSupported && IsClockSupported;

    // The same for what gives the source its time, whatever it plays.
    public bool IsClockSupported => _controllers.All(c => c.IsMappingSupported) && _stretches.All(s => s.Speed.IsMappingSupported);

    // Whether an expression decides what time this controller plays, which a split reads on the back piece too.
    public static bool HasTimeExpression(DrawableTimeController controller)
        => controller.Speed.HasExpression || HasMappingExpression(controller);

    private static bool HasMappingExpression(DrawableTimeController controller)
        => controller.OffsetPosition.HasExpression || controller.AdjustTimeRange.HasExpression
            || controller.Reverse.HasExpression || controller.Loop.HasExpression || controller.HoldFirstFrame.HasExpression
            || controller.HoldLastFrame.HasExpression || controller.FrameRate.HasExpression;

    public bool CanWriteOffsets => !_sourceLocked && IsSupported && _speed.CanWriteOffsets && _stretches.All(s => s.Speed.CanWriteOffsets);

    public bool HasVariableDuration => _controllers.Any(c => c.HasVariableDuration);

    // Unknown portal inputs may belong to another resized participant. Keep the
    // group together when that unresolved constraint refuses a geometry change.
    public bool HasSharedClock => _opaquePortal || _sourceClock.UsesPeerClock || _controllers.Any(c => c.HasSharedClock);

    public (long Phase, long DurationOffset)? DurationLoopPhase(MediaTime startDelta = default)
    {
        var geometry = new TimeRange(_elementRange.Start + startDelta, _elementRange.Duration);
        Interval time = new(geometry.Start, geometry.Start);
        foreach (Controller controller in _controllers)
        {
            if (controller.DurationLoopPhase(time, geometry, _elementRange.Duration) is { } phase) return phase;
            if (controller.HasVariableDuration) break;
            time = controller.Map(time, geometry);
        }
        return null;
    }

    public Interval Range(MediaTime from, MediaTime to, MediaTime startDelta = default, MediaTime lengthDelta = default,
        bool extrapolate = false, bool conservative = true, bool sourceOffset = false)
    {
        var elementRange = new TimeRange(_elementRange.Start + startDelta, _elementRange.Duration + lengthDelta);
        Interval range = Interval.Between(from, to).Shift(elementRange.Start);
        return Map(range, elementRange, extrapolate, conservative, sourceOffset);
    }

    public MediaTime MapControllerTime(MediaTime localTime)
        => MapControllers(localTime).Min - _sourceClock.GetRange(_elementRange).Start;

    private Interval MapControllers(MediaTime localTime)
    {
        var time = new Interval(_elementRange.Start + localTime, _elementRange.Start + localTime);
        foreach (Controller controller in _controllers)
            time = controller.Map(time, _elementRange);
        return time;
    }

    // Grid offsets for the back piece's controllers: frame-counting controllers keep the uncut clip's grid, and
    // controllers whose back piece begins before their target keep whether the uncut clip had begun (#3894, #6296).
    public List<(DrawableTimeController Controller, MediaTime GridOffset)>? ContinuedGridOffsets(MediaTime cut, MediaTimeMapping back)
    {
        if (_controllers.Length != back._controllers.Length) return null;
        var offsets = new List<(DrawableTimeController, MediaTime)>();
        var uncutTime = new Interval(_elementRange.Start + cut, _elementRange.Start + cut);
        var backTime = new Interval(back._elementRange.Start, back._elementRange.Start);
        for (int i = 0; i < _controllers.Length; i++)
        {
            Controller uncut = _controllers[i];
            Controller next = back._controllers[i];
            if (!next.PlaysOn && uncut.TimeBeforeFrames(uncutTime, _elementRange) is { } before
                && next.TimeBeforeFrames(backTime, back._elementRange) is { } after)
            {
                MediaTime offset = uncut.GridOffset + before - after;
                if (next.CountsFrames || (after < MediaTime.Zero && offset > MediaTime.Zero))
                {
                    next = next.WithGridOffset(offset);
                    offsets.Add((next.Owner, next.GridOffset));
                }
            }
            uncutTime = uncut.Map(uncutTime, _elementRange);
            backTime = next.Map(backTime, back._elementRange);
        }
        return offsets;
    }

    // The outermost controller, where it plays on as the uncut clip did, and how much more it had played after delta. Moving the start of
    // its element by that much then keeps every picture, without a change to what it plays. Keys is how far its speed keys, which count
    // from the start of the element, have to go along.
    public (DrawableTimeController Controller, MediaTime Played, MediaTime Keys)? PlaysOn(MediaTime delta)
        => _controllers is not [var first, ..] ? null
            : first.CountsFromCutClip ? (first.Owner, MediaTime.Zero, MediaTime.Zero)
            : first.PlaysOn ? (first.Owner, first.PlayedIn(delta, _elementRange), -delta) : null;

    // Whether such a move is no matter of the source, which another element holds.
    public bool LeavesSource(MediaTime delta) => _isSourceOther && PlaysOn(delta) != null;

    // What a cut writes into a controller of the piece before it (IsFront) or after it. Wait is what is left of a wait that a keyed speed
    // had not finished: the back piece's offset and keys keep it. Keys is how far its speed keys go back to where they were.
    public readonly record struct ControllerCut(DrawableTimeController Controller, bool IsFront,
        MediaTime Played, MediaTime UncutDuration, MediaTime GridOffset, MediaTime? Wait = null, MediaTime Keys = default);

    // The controllers that have to play on with the uncut clip's time after a cut, because no shift of what they play puts every picture
    // right. This mapping is the one at the moment of the cut.
    public List<ControllerCut> CutControllers(MediaTime cut)
    {
        var cuts = new List<ControllerCut>();
        var front = new TimeRange(_elementRange.Start, cut);
        var back = new TimeRange(_elementRange.Start + cut, _elementRange.Duration - cut);
        MediaTime uncutTime = back.Start;
        MediaTime backTime = back.Start;
        var frontTimes = new Interval(front.Start, front.End);
        var backTimes = new Interval(back.Start, back.End);
        foreach (Controller controller in _controllers)
        {
            if (!controller.Cut(cuts, _elementRange, front, back, frontTimes, backTimes, ref uncutTime, ref backTime)) break;
            frontTimes = controller.Map(frontTimes, _elementRange);
            backTimes = controller.Map(backTimes, _elementRange);
        }
        return cuts;
    }

    // This mapping as it plays localTime, with each speed and controller expression at the value it gives then, which is
    // how playback applies it. Null when a value cannot place a position.
    public MediaTimeMapping? AtMoment(MediaTime localTime)
    {
        var moment = (MediaTimeMapping)MemberwiseClone();
        moment._controllers = new Controller[_controllers.Length];
        var time = new Interval(_elementRange.Start + localTime, _elementRange.Start + localTime);
        for (int i = 0; i < _controllers.Length; i++)
        {
            if (_controllers[i].AtMoment(time.Min, _elementRange) is not { } controller) return null;
            moment._controllers[i] = controller;
            time = controller.Map(time, _elementRange);
        }
        moment._stretches = new Stretch[_stretches.Length];
        for (int i = 0; i < _stretches.Length; i++)
        {
            if (_stretches[i].AtMoment(time.Min, _elementRange) is not { } stretch) return null;
            moment._stretches[i] = stretch;
            time = stretch.Map(time, _elementRange);
        }
        MediaTime elapsed = time.Min - _sourceClock.GetRange(_elementRange).Start;
        if (_speed.AtMoment(time.Min, elapsed) is not { } speed) return null;
        moment._speed = speed;
        return moment;
    }

    // The positions the source reads over the range with OffsetPosition at offset. With plainOnly, those it would
    // read without looping, which are what moves with the offset. forwardOnly leaves out what a video reads back from its end
    // before it starts, which is the same for each length.
    public Interval? SampledRange(MediaTime from, MediaTime to, MediaTime startDelta = default, MediaTime lengthDelta = default,
        bool conservative = true, MediaTime offset = default, bool plainOnly = false, bool forwardOnly = false)
    {
        var elementRange = new TimeRange(_elementRange.Start + startDelta, _elementRange.Duration + lengthDelta);
        Interval range = Interval.Between(from, to).Shift(elementRange.Start);
        if (_clipToSourceRange)
        {
            // Audio is evaluated only within its own range; portal input is supplied
            // only while its provider is active, before any controller remaps time.
            TimeRange visible = _sourceClock.GetRange(elementRange);
            if (range.Max <= visible.Start || range.Min >= visible.End) return null;
            range = new Interval(Max(range.Min, visible.Start), Min(range.Max, visible.End));
        }
        return Map(range, elementRange, extrapolate: false, conservative, sourceOffset: false, offset, plainOnly, forwardOnly);
    }

    // Whether the source loops all through the range, so that it reads any offset within its duration.
    public bool LoopsThrough(MediaTime from, MediaTime to)
    {
        if (_videoDuration is not { } duration || duration <= MediaTime.Zero) return false;
        Interval range = Interval.Between(from, to).Shift(_elementRange.Start);
        foreach (Controller controller in _controllers)
            range = controller.Map(range, _elementRange);
        (bool loop, bool plain) = LoopModes(range, _sourceClock.GetRange(_elementRange).Start);
        return loop && !plain;
    }

    private Interval Map(Interval range, TimeRange elementRange, bool extrapolate, bool conservative, bool sourceOffset,
        MediaTime offset = default, bool plainOnly = false, bool forwardOnly = false)
    {
        bool continuesBeforeStart = false;
        bool waits = false;
        foreach (Controller controller in _controllers)
        {
            range = controller.Map(range, elementRange, out bool continued, out bool replaces);
            continuesBeforeStart = replaces ? continued : continuesBeforeStart | continued;
            waits = replaces && !continued;
        }
        foreach (Stretch stretch in _stretches)
            range = stretch.Map(range, elementRange, extrapolate, conservative);

        TimeRange sourceRange = _sourceClock.GetRange(elementRange);
        Interval sourceTime = range;
        // Playback checks the innermost remapped target, even when an outer controller set the flag.
        bool isBeforeTarget = _sharesTargetClock && range.Min < sourceRange.Start
            && _controllers[^1].TargetStart(elementRange) == sourceRange.Start;
        continuesBeforeStart &= isBeforeTarget;
        range = range.Shift(-sourceRange.Start);
        if (waits && isBeforeTarget && _speed.HasLocalKeys)
        {
            // Until the uncut clip begins, a keyed speed stays where it started, which the cut moved before this start.
            MediaTime uncutStart = -_controllers[^1].UncutOffset(elementRange);
            range = new Interval(Max(range.Min, uncutStart), Max(range.Max, uncutStart));
            continuesBeforeStart = true;
        }
        // On the scene's clock it plays nothing before the scene starts, so nothing is read back from the end there either.
        if (waits && isBeforeTarget && _speed.HasSceneKeys && sourceRange.Start <= _controllers[^1].UncutOffset(elementRange))
            continuesBeforeStart = true;
        range = _speed.Map(range, sourceRange.Start, extrapolate || (continuesBeforeStart && _speed.HasLocalKeys), conservative);
        // Offset writes use the speed integral, while bounds use the positions SourceVideo reads:
        // a loop wraps the position with OffsetPosition added, and plain playback adds it last.
        if (sourceOffset) return range;
        (bool loop, bool plain) = LoopModes(sourceTime, sourceRange.Start);
        Interval? wrapped = loop && _videoDuration is { } duration && duration > MediaTime.Zero
            ? Loop(range.Shift(offset), duration)
            : null;
        if (wrapped.HasValue && !plain && !plainOnly) return wrapped.Value;
        if (!extrapolate && !continuesBeforeStart && _videoDuration is { } original && range.Min < MediaTime.Zero)
        {
            // A cycle of a loop is counted from what is read first, also from there.
            range = forwardOnly && !_countsOneCycle ? new Interval(MediaTime.Zero, Max(range.Max, MediaTime.Zero))
                : range.Max < MediaTime.Zero ? range.Shift(original)
                : Interval.Between(Min(range.Min + original, MediaTime.Zero), Max(original, range.Max));
        }
        range = range.Shift(offset);
        // Counted without its loop, a video plays one cycle from where the loop starts reading.
        if (_countsOneCycle && _videoDuration is { } cycle && cycle > MediaTime.Zero)
            range = range.Shift(Loop(new Interval(range.Min, range.Min), cycle).Min - range.Min);
        return wrapped is { } looped && !plainOnly
            ? new Interval(Min(range.Min, looped.Min), Max(range.Max, looped.Max))
            : range;
    }

    private (bool Loop, bool Plain) LoopModes(Interval time, MediaTime ownerStart)
    {
        if (_loopAnimation == null) return (_loopVideo, !_loopVideo);
        if (!_loopAnimation.UseGlobalClock.Value) time = time.Shift(-ownerStart);
        if (time.Min == time.Max)
        {
            bool value = _loopAnimation.Interpolate(time.Min);
            return (value, !value);
        }
        if (_loopAnimation is not KeyFrameAnimation<bool> keys) return (true, true);
        if (keys.KeyFrames.Count == 0) return (false, true);
        int modes = (_loopAnimation.Interpolate(time.Min) ? 1 : 2) | (_loopAnimation.Interpolate(time.Max) ? 1 : 2);
        KeyFrame<bool>? previous = null;
        foreach (IKeyFrame frame in keys.KeyFrames)
        {
            if (frame is not KeyFrame<bool> key) return (true, true);
            if (key.KeyTime.Value < time.Min) previous = key;
            else
            {
                // Linear/hold boolean interpolation keeps the preceding value until
                // the next key. Other easings can reach the next value early.
                if (key.KeyTime.Value > time.Max && key.Easing.Value is LinearEasing or HoldEasing) break;
                modes |= key.Value.Value ? 1 : 2;
                if (key.KeyTime.Value > time.Max) break;
            }
        }
        if (previous != null) modes |= previous.Value.Value ? 1 : 2;
        return ((modes & 1) != 0, (modes & 2) != 0);
    }

    private sealed class Clock
    {
        private readonly TimeRange _range;
        private readonly TimeRange _elementRange;
        private readonly bool _followsElement;
        private readonly TrimRole? _elementRole;
        private readonly TrimRole? _ownerRole;

        public bool ChangesWithElement => _followsElement;

        public bool UsesPeerClock { get; }

        public Clock(Element element, EngineObject obj, IReadOnlySet<Element>? timingPeers = null,
            IReadOnlyDictionary<Element, TrimRole>? timingRoles = null)
        {
            _range = obj.TimeRange.Value;
            _elementRange = element.Range;
            // Top-level objects always receive Element.Range. Descendants can opt out
            // using IsTimeAnchor; presenter references can belong to another element.
            IHierarchical? current = obj;
            Element? clockOwner = null;
            while (current != null)
            {
                if (current is EngineObject engine)
                {
                    bool ownedHere = element.Objects.Contains(engine);
                    Element? peerOwner = ownedHere ? null : timingPeers?.FirstOrDefault(peer => peer.Objects.Contains(engine));
                    if (ownedHere || peerOwner != null)
                    {
                        _followsElement = true;
                        UsesPeerClock = !ownedHere;
                        clockOwner = ownedHere ? element : peerOwner;
                        break;
                    }
                    if (engine.IsTimeAnchor.Value) break;
                }
                if (current == element || current is Element peer && timingPeers?.Contains(peer) == true)
                {
                    _followsElement = true;
                    UsesPeerClock = current != element;
                    clockOwner = (Element)current;
                    break;
                }
                current = current.HierarchicalParent;
            }
            if (timingRoles?.TryGetValue(element, out TrimRole elementRole) == true) _elementRole = elementRole;
            if (clockOwner != null && timingRoles?.TryGetValue(clockOwner, out TrimRole ownerRole) == true) _ownerRole = ownerRole;
        }

        public TimeRange GetRange(TimeRange elementRange)
        {
            if (!_followsElement) return _range;
            MediaTime startDelta = elementRange.Start - _elementRange.Start;
            MediaTime lengthDelta = elementRange.Duration - _elementRange.Duration;
            if (UsesPeerClock && _elementRole is { } role && _ownerRole is { } ownerRole)
            {
                // Fronts grow, middles move, and backs move while shrinking. A
                // reference to another role cannot reuse this element's geometry.
                MediaTime delta = role == TrimRole.Front ? lengthDelta : startDelta;
                startDelta = ownerRole == TrimRole.Front ? MediaTime.Zero : delta;
                lengthDelta = ownerRole switch
                {
                    TrimRole.Front => delta,
                    TrimRole.Back => -delta,
                    _ => MediaTime.Zero
                };
            }
            return new TimeRange(_range.Start + startDelta, _range.Duration + lengthDelta);
        }
    }

    private sealed class Controller
    {
        private readonly Clock _clock;
        private readonly Clock? _targetClock;
        private readonly DrawableTimeController _controller;
        private readonly Drawable _target;
        private readonly bool _ignoreLoops;
        private SpeedMap _speed;
        private MediaTime _offset;
        private bool _adjust;
        private bool _reverse;
        private bool _loop;
        private bool _holdFirst;
        private bool _holdLast;
        private float _frameRate;
        private MediaTime _gridOffset;
        private readonly MediaTime _played;
        private readonly MediaTime _uncutDuration;
        // Another element holds the target, and tells itself how it was cut.
        private readonly bool _isOther;
        private readonly MediaTime _cutOffset;
        private readonly MediaTime _cutLength;
        private readonly ControllerLink _link;
        private readonly bool _hasMappingExpression;

        public bool IsSupported => !_hasMappingExpression && _speed.IsSupported;

        public bool IsMappingSupported => _speed.IsMappingSupported;

        public bool HasVariableDuration => VariesWithTarget && (_loop || _reverse || _holdLast);

        // A piece that plays on as the uncut clip counts in that clip's length instead.
        private bool VariesWithTarget
            => _targetClock?.ChangesWithElement == true && _cutLength <= MediaTime.Zero && _uncutDuration <= MediaTime.Zero;

        public bool HasSharedClock => _clock.UsesPeerClock || _targetClock?.UsesPeerClock == true;

        public DrawableTimeController Owner => _controller;

        public Drawable Target => _target;

        // Whether its time counts from the start of a clip that a cut of its own element leaves as it is.
        private bool CountsFromOther => _isOther && _adjust;

        // The same for a trim, also where that clip is trimmed together with it.
        public bool CountsFromCutClip => CountsFromOther && _cutLength > MediaTime.Zero;

        public bool CountsFrames => _frameRate > 0;

        // Whether it plays on as the clip it was split from did, whose time then decides instead of the piece's own.
        public bool PlaysOn => _played != MediaTime.Zero || _uncutDuration > MediaTime.Zero;

        public MediaTime GridOffset => _gridOffset;

        // How much earlier than its target the uncut one began.
        public MediaTime UncutOffset(TimeRange elementRange) => _gridOffset + UncutTarget(elementRange).Offset;

        // How far the target begins after the uncut one that is played, and how long that one was.
        private (MediaTime Offset, MediaTime Duration) UncutTarget(TimeRange elementRange)
        {
            if (_cutLength > MediaTime.Zero) return (_cutOffset, _cutLength);
            return (MediaTime.Zero, _uncutDuration > MediaTime.Zero ? _uncutDuration : _targetClock!.GetRange(elementRange).Duration);
        }

        public Controller WithGridOffset(MediaTime offset)
        {
            var copy = (Controller)MemberwiseClone();
            copy._gridOffset = offset;
            return copy;
        }

        public (long Phase, long DurationOffset)? DurationLoopPhase(Interval time, TimeRange elementRange, MediaTime originalLength)
        {
            if (!_loop || !VariesWithTarget || !IsSupported) return null;
            TimeRange target = _targetClock!.GetRange(elementRange);
            TimeRange owner = _clock.GetRange(elementRange);
            Interval raw = Play(time.Shift(_offset - (_adjust ? target.Start - UncutTarget(elementRange).Offset : owner.Start)), owner.Start);
            long phase = raw.Min.Flicks == long.MinValue ? long.MaxValue : Math.Abs(raw.Min.Flicks);
            return (phase, (target.Duration - originalLength).Flicks);
        }

        public Controller(Element element, ControllerLink link, IReadOnlySet<Element>? timingPeers, bool ignoreLoops,
            IReadOnlyDictionary<Element, TrimRole>? timingRoles)
        {
            _link = link;
            (DrawableTimeController controller, Drawable target) = (link.Controller, link.Target);
            _clock = new Clock(element, controller, timingPeers, timingRoles);
            _targetClock = new Clock(element, target, timingPeers, timingRoles);
            _controller = controller;
            _target = target;
            _ignoreLoops = ignoreLoops;
            _speed = new SpeedMap(controller.Speed, 60, videoPlayback: true);
            _offset = controller.OffsetPosition.Value;
            _adjust = controller.AdjustTimeRange.Value;
            _reverse = controller.Reverse.Value;
            _loop = !ignoreLoops && controller.Loop.Value;
            _holdFirst = controller.HoldFirstFrame.Value;
            _holdLast = controller.HoldLastFrame.Value;
            _frameRate = controller.FrameRate.Value;
            _gridOffset = controller.GridOffset.Value;
            _played = controller.PlayedDuration.Value;
            _uncutDuration = controller.UncutDuration.Value;
            _isOther = !ReferenceEquals(FlowNode.GetClipOwner(target), FlowNode.GetClipOwner(controller));
            if (ICutClip.Find(controller, target) is { } clip) (_cutOffset, _cutLength) = (clip.UncutOffset, clip.UncutLength);
            _hasMappingExpression = HasMappingExpression(controller);
        }

        // This controller as it plays time, with each expression at the value it gives then.
        public Controller? AtMoment(MediaTime time, TimeRange elementRange)
        {
            var moment = (Controller)MemberwiseClone();
            if (_hasMappingExpression)
            {
                var context = new EvaluationContext(time);
                moment._offset = _controller.OffsetPosition.Evaluate(context);
                moment._adjust = _controller.AdjustTimeRange.Evaluate(context);
                moment._reverse = _controller.Reverse.Evaluate(context);
                moment._loop = !_ignoreLoops && _controller.Loop.Evaluate(context);
                moment._holdFirst = _controller.HoldFirstFrame.Evaluate(context);
                moment._holdLast = _controller.HoldLastFrame.Evaluate(context);
                moment._frameRate = _controller.FrameRate.Evaluate(context);
            }
            MediaTime origin = moment._adjust ? _targetClock!.GetRange(elementRange).Start - UncutTarget(elementRange).Offset
                : _clock.GetRange(elementRange).Start;
            if (_speed.AtMoment(time, Add(time, moment._offset - origin)) is not { } speed) return null;
            moment._speed = speed;
            return moment;
        }

        public Interval Map(Interval time, TimeRange elementRange) => Map(time, elementRange, out _, out _);

        public MediaTime TargetStart(TimeRange elementRange) => _targetClock!.GetRange(elementRange).Start;

        // continuesBeforeStart: the interval reaches the target before its start where the uncut clip had reached it.
        // replacesInherited: an uncut offset above zero places the uncut time before the target, so this answer replaces
        // the outer controller's instead of adding to it.
        public Interval Map(Interval time, TimeRange elementRange, out bool continuesBeforeStart, out bool replacesInherited)
        {
            continuesBeforeStart = false;
            replacesInherited = false;
            if (MapBeforeFrames(time, elementRange) is not ({ } local, var targetStart))
                return time;
            if (_frameRate > 0)
                local = new Interval(Quantize(local.Min), Quantize(local.Max));
            if (PlaysOn)
                local = local.Shift(-_gridOffset);
            MediaTime cutOffset = UncutTarget(elementRange).Offset;
            local = local.Shift(-cutOffset);
            if (_gridOffset + cutOffset > MediaTime.Zero && local.Min < MediaTime.Zero)
            {
                replacesInherited = true;
                continuesBeforeStart = Add(local.Min, _gridOffset + cutOffset) >= RoundingSlack;
            }
            return local.Shift(targetStart);
        }

        // Truncating speed in playback against rounding in the editor can leave the uncut time a flick or two below zero
        // at the frame the uncut clip begins.
        private static readonly MediaTime RoundingSlack = new(-2);

        // The time from its target's start that this controller plays at time, before it counts frames.
        public MediaTime? TimeBeforeFrames(Interval time, TimeRange elementRange)
            => MapBeforeFrames(time, elementRange) is ({ } local, _) ? local.Min : null;

        private (Interval? Local, MediaTime TargetStart) MapBeforeFrames(Interval time, TimeRange elementRange)
        {
            TimeRange? targetRange = _targetClock?.GetRange(elementRange);
            if (targetRange is not { } target || target.Duration <= MediaTime.Zero)
                return (null, default);

            TimeRange owner = _clock.GetRange(elementRange);
            (MediaTime cutOffset, MediaTime duration) = UncutTarget(elementRange);
            return (WithinTarget(Play(time.Shift(_offset - (_adjust ? target.Start - cutOffset : owner.Start)), owner.Start), duration),
                target.Start);
        }

        public MediaTime PlayedIn(MediaTime elapsed, TimeRange elementRange)
            => _speed.Map(new Interval(elapsed, elapsed), _clock.GetRange(elementRange).Start, extrapolate: true).Min;

        // What the speed makes of the time since the start, before the target's length counts. A cut leaves keys on the scene's clock
        // where they are, so nothing plays before the scene starts there.
        private Interval Play(Interval elapsed, MediaTime ownerStart)
            => _speed.Map(elapsed, ownerStart, extrapolate: _played > MediaTime.Zero && _speed.HasLocalKeys).Shift(_played);

        private Interval WithinTarget(Interval time, MediaTime duration)
        {
            if (_reverse)
                time = new Interval(duration - time.Max, duration - time.Min);
            if (_loop)
            {
                time = Loop(time, duration);
            }
            if (_holdFirst)
                time = new Interval(Max(time.Min, MediaTime.Zero), Max(time.Max, MediaTime.Zero));
            if (_holdLast)
                time = new Interval(Min(time.Min, duration), Min(time.Max, duration));
            return time;
        }

        private MediaTime Quantize(MediaTime time)
        {
            MediaTime grid = PlaysOn ? MediaTime.Zero : _gridOffset;
            return Add(MediaTime.FromSeconds(Math.Floor(Add(time, grid).ToSeconds() * _frameRate) / _frameRate), -grid);
        }

        // Adds what a cut has to write into this controller, and takes both times on to its target's clock: uncutTime is the cut in the
        // uncut clip, backTime the start of the back piece. Another element that holds the target tells itself how it was cut, so this
        // controller plays that one as if it were whole.
        public bool Cut(List<ControllerCut> cuts, TimeRange whole, TimeRange front, TimeRange back,
            Interval frontTimes, Interval backTimes, ref MediaTime uncutTime, ref MediaTime backTime)
        {
            TimeRange target = _targetClock!.GetRange(whole);
            if (target.Duration <= MediaTime.Zero) return false;

            TimeRange owner = _clock.GetRange(whole);
            MediaTime ownerBack = _clock.GetRange(back).Start;
            (MediaTime cutOffset, MediaTime duration) = UncutTarget(whole);
            MediaTime targetMove = _isOther ? MediaTime.Zero : _targetClock.GetRange(back).Start - target.Start;
            MediaTime durationBack = _isOther ? duration : _targetClock.GetRange(back).Duration;
            MediaTime durationFront = _isOther ? duration : _targetClock.GetRange(front).Duration;

            // The clip as it is now, told as one that plays on: nothing changes when these three are written into it. A loop and a held
            // first frame count from where this clip starts, so what an earlier cut left for the frame rate is no part of them.
            MediaTime grid = !PlaysOn && (_loop || _holdFirst || _isOther) ? MediaTime.Zero : _gridOffset;
            MediaTime played = PlaysOn ? _played : _reverse ? MediaTime.Zero : grid;
            if (!PlaysOn) duration += grid;
            MediaTime toElapsed = _offset - (_adjust ? target.Start - cutOffset : owner.Start);
            MediaTime toElapsedBack = _offset - (_adjust ? target.Start - cutOffset + targetMove : ownerBack);
            Interval Whole(Interval times) => Play(times.Shift(toElapsed), owner.Start).Shift(played - _played);

            MediaTime uncut = Whole(new Interval(uncutTime, uncutTime)).Min;
            // How much of the controller's own time is behind the cut. The cut moves its local keys by as much.
            MediaTime movedKeys = uncutTime - owner.Start - (backTime - ownerBack);
            MediaTime behind = CountsFromOther ? MediaTime.Zero : movedKeys;
            MediaTime keys = CountsFromOther && _speed.HasLocalKeys ? movedKeys : MediaTime.Zero;
            MediaTime elapsedBack = backTime + toElapsedBack;
            bool waits = _speed.HasLocalKeys && _played <= MediaTime.Zero && uncutTime + toElapsed < MediaTime.Zero
                && !_controller.OffsetPosition.HasExpression;
            MediaTime playedBack = waits ? played
                : _speed.HasLocalKeys
                    ? uncut - (Speed(behind + elapsedBack, owner.Start) - Speed(behind, owner.Start))
                    : uncut - Speed(elapsedBack, ownerBack);
            MediaTime position = WithinTarget(new Interval(uncut, uncut), duration).Min;
            MediaTime restarted = WithinTarget(new Interval(uncut - playedBack, uncut - playedBack), durationBack).Min;
            MediaTime plainMove = position - grid - restarted;

            // A held first frame alone depends on the time before the cut, which only the back piece loses.
            bool countsFromEnd = _reverse || _loop || _holdLast || _controller.Reverse.HasExpression
                || _controller.Loop.HasExpression || _controller.HoldLastFrame.HasExpression;
            bool dependsOnLength = countsFromEnd || _holdFirst || _controller.HoldFirstFrame.HasExpression;
            bool isKnown = !_hasMappingExpression && !_controller.Speed.HasExpression && !_reverse;
            // Without a wrap or a held time in either clip, the length makes no difference.
            bool StaysInside(Interval times, MediaTime shift, MediaTime length)
                => isKnown && Whole(times) is var plays && plays.Min >= MediaTime.Zero && plays.Max <= duration
                    && plays.Min >= shift && Add(plays.Max, -shift) <= length;

            bool changesFront = countsFromEnd && !_isOther && durationFront != target.Duration
                && !StaysInside(frontTimes, played, durationFront);
            if (changesFront && (_played, _uncutDuration) != (played, duration))
                cuts.Add(new ControllerCut(_controller, IsFront: true, played, duration, grid));

            bool keepsSceneTime = _link.KeepsSceneTime || _isOther;
            bool playsOn = PlaysOn || (_isOther && playedBack != played) || _link.IsFixed
                || (dependsOnLength && !StaysInside(backTimes, playedBack, durationBack))
                || (_speed.HasLocalKeys && !waits && elapsedBack < MediaTime.Zero)
                || (keepsSceneTime && (plainMove != targetMove || (CountsFrames && plainMove != MediaTime.Zero)));
            MediaTime move = playsOn ? keepsSceneTime ? targetMove : MediaTime.Zero : plainMove;
            if (_loop && !_controller.Loop.HasExpression && playsOn && !_isOther && duration > MediaTime.Zero)
                playedBack = new MediaTime(playedBack.Flicks - (long)Math.Floor((double)playedBack.Flicks / duration.Flicks) * duration.Flicks);
            if (playsOn)
            {
                cuts.Add(new ControllerCut(_controller, IsFront: false, playedBack, _isOther ? _uncutDuration : duration,
                    Add(grid, move), waits ? behind : null, keys));
            }
            else if (waits || keys != MediaTime.Zero)
            {
                cuts.Add(new ControllerCut(_controller, IsFront: false, _played, _uncutDuration, _gridOffset, waits ? behind : null, keys));
            }

            MediaTime reached = Map(new Interval(uncutTime, uncutTime), whole).Min - target.Start;
            uncutTime = target.Start + reached;
            backTime = target.Start + targetMove + reached - move;
            return true;

            MediaTime Speed(MediaTime elapsed, MediaTime ownerStart)
                => _speed.Map(new Interval(elapsed, elapsed), ownerStart, extrapolate: _speed.HasLocalKeys).Min;
        }
    }

    private static MediaTime Min(MediaTime a, MediaTime b) => a < b ? a : b;
    private static MediaTime Max(MediaTime a, MediaTime b) => a > b ? a : b;

    private static MediaTime Add(MediaTime a, MediaTime b)
        => new MediaTime((long)Math.Clamp((decimal)a.Flicks + b.Flicks, long.MinValue + 1m, long.MaxValue));

    private static Interval Loop(Interval time, MediaTime duration)
    {
        long period = duration.Flicks;
        long minCycle = (long)Math.Floor(time.Min.Flicks / (double)period);
        long maxCycle = (long)Math.Floor(time.Max.Flicks / (double)period);
        // A wrap inside the interval reaches both ends, even if its two endpoints
        // happen to request the very same frame.
        return minCycle == maxCycle
            ? new Interval(Modulo(time.Min), Modulo(time.Max))
            : new Interval(MediaTime.Zero, duration);

        MediaTime Modulo(MediaTime value)
        {
            long remainder = value.Flicks % period;
            return new MediaTime(remainder < 0 ? remainder + period : remainder);
        }
    }
}
