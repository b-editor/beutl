using Beutl.Animation;
using Beutl.Audio.Graph;
using Beutl.Media;

namespace Beutl.ProjectSystem;

// Leads from the moments of the timeline that a placement is on to those of its scene, and back.
internal abstract class SceneClock : IDisposable
{
    public abstract MediaTime ToScene(MediaTime time);

    public abstract MediaTime FromScene(MediaTime time);

    public virtual void Dispose()
    {
    }

    // The clock of a scene that plays at its own speed. offset leads from its moments to those of the timeline.
    public static SceneClock CreateShifted(MediaTime offset) => new ShiftedClock(offset);

    private sealed class ShiftedClock(MediaTime offset) : SceneClock
    {
        public override MediaTime ToScene(MediaTime time) => time - offset;

        public override MediaTime FromScene(MediaTime time) => time + offset;
    }
}

// The clock of a placed sound, which its nodes play the scene by.
internal sealed class SceneSoundClock : SceneClock
{
    private readonly AudioSpeedMapping _speed = new();
    private MediaTime _start;
    private MediaTime _duration;
    private MediaTime _sceneStart;

    // An offset or a speed that an expression gives holds for the window that starts at time.
    public void BeginWindow(SceneSound sound, Scene scene, MediaTime time, AnimationSampler sampler, int sampleRate)
    {
        _start = sound.Start;
        _duration = sound.Duration;
        if (time < _start) time = _start;
        _sceneStart = scene.FromWindowTime(sound.OffsetPosition.HasExpression
            ? sampler.EvaluateExpression(sound.OffsetPosition, time)
            : sound.OffsetPosition.Value);
        _speed.Speed = sound.Speed;
        _speed.Configure(sampleRate);
        _speed.BeginWindow(new AudioProcessContext(new TimeRange(time - _start, MediaTime.Zero), sampleRate, sampler, null));
    }

    public override MediaTime ToScene(MediaTime time) => _sceneStart + _speed.MapOutputTimeToSource(time - _start);

    public override MediaTime FromScene(MediaTime time) => _start + _speed.MapSourceTimeToOutput(time - _sceneStart, _duration);

    public override void Dispose() => _speed.Dispose();
}
