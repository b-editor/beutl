using Beutl.Animation;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

internal sealed partial class MediaTimeMapping
{
    // A Time Stretch effect that the source is heard through. It plays what is before it faster or slower, counted from the start of the
    // sound that has it.
    private sealed record Stretch(TimeStretchEffect Effect, Clock Clock, SpeedMap Speed)
    {
        public Stretch(TimeStretchEffect effect, Clock clock, int sampleRate)
            : this(effect, clock, new SpeedMap(effect.Speed, sampleRate, normalize: TimeStretchParameters.Normalize))
        {
        }

        public Interval Map(Interval time, TimeRange elementRange, bool extrapolate = false, bool conservative = false)
        {
            MediaTime start = Clock.GetRange(elementRange).Start;
            return Speed.Map(time.Shift(-start), start, extrapolate, conservative).Shift(start);
        }

        // This effect as it plays time, with an expression at the value it gives then.
        public Stretch? AtMoment(MediaTime time, TimeRange elementRange)
            => Speed.AtMoment(time, time - Clock.GetRange(elementRange).Start) is { } speed ? this with { Speed = speed } : null;
    }

    private static IEnumerable<TimeStretchEffect> GetStretches(Sound sound)
        => GetEffects(sound).Where(static item => item.IsHeard).Select(static item => item.Effect).OfType<TimeStretchEffect>();

    // The effects of a sound from the last one to the first, without the groups that hold them.
    private static IEnumerable<(AudioEffect Effect, bool IsHeard)> GetEffects(Sound sound)
    {
        return sound.Effect.Value is { } effect ? Walk(effect, true) : [];

        static IEnumerable<(AudioEffect, bool)> Walk(AudioEffect effect, bool isHeard)
        {
            isHeard &= effect.IsEnabled.Value;
            return effect is AudioEffectGroup group ? group.Children.Reverse().SelectMany(item => Walk(item, isHeard)) : [(effect, isHeard)];
        }
    }

    // Where the source is heard through a Time Stretch effect, the time at which each of the key frame animations of its sounds is read.
    // Those before the effect are read at the time of what it plays. The copy of a piece gives its own in the same order.
    public List<(IKeyFrameAnimation Animation, MediaTime Time)> GetKeyFrameTimes(MediaTime localTime)
    {
        var times = new List<(IKeyFrameAnimation, MediaTime)>();
        if (_stretches.Length == 0) return times;

        Interval time = MapControllers(localTime);
        int passed = 0;
        foreach ((Sound sound, Clock clock) in _sounds)
        {
            MediaTime start = clock.GetRange(_elementRange).Start;
            foreach ((AudioEffect effect, bool isHeard) in GetEffects(sound))
            {
                Add(effect, static obj => obj is ProjectItem);
                if (isHeard && effect is TimeStretchEffect) time = _stretches[passed++].Map(time, _elementRange);
            }
            Add(sound, obj => obj is ProjectItem or Sound || ReferenceEquals(obj, sound.Effect.Value));

            void Add(object root, Func<object, bool> skip)
                => times.AddRange(ChildObjects.Walk(root, skip).OfType<IKeyFrameAnimation>().Select(item => (item, time.Min - start)));
        }
        return times;
    }
}
